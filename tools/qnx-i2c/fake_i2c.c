/*
 * fake_i2c: a QNX resource manager that answers the I2C driver devctls (<hw/i2c.h>) with an emulated SunFounder
 * Robot HAT at address 0x14, so I2cDevice and the Robot HAT driver can be tested without hardware (task 0007).
 *
 * Usage: fake_i2c [-p PATH] [-v]     (default PATH /dev/qflat-i2c-fake; -v logs each transaction)
 *
 * At 0x14:
 *   - a 3-byte send [reg, high, low] stores the 16-bit value in register reg;
 *   - an ADC request (reg 0x10-0x17) queues that channel's value (channel 7 - (reg & 7)), high byte first, for the
 *     receives that follow, one or two bytes at a time;
 *   - reg 0x70 + n (0-7) sets the value the emulated ADC returns for channel n (a test hook);
 *   - a send of one register byte then a repeated-start receive (DCMD_I2C_SENDRECV) reads a register back, high byte
 *     first; register 0x7E reads the number of 3-byte sends so far, 0x7F the number of transactions;
 *   - other sends (1-4096 bytes) are accepted and counted.
 * Other addresses do not acknowledge: the devctl fails with EIO, as the real driver's does.
 *
 * It also pins, with static asserts, the constants and layouts src/QFlat.Qnx.Mono/NativeDevices.cs hard-codes.
 */
#include <devctl.h>
#include <errno.h>
#include <fcntl.h>
#include <hw/gpio_common.h>
#include <hw/i2c.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/dispatch.h>
#include <sys/iofunc.h>
#include <unistd.h>

_Static_assert(sizeof(i2c_send_t) == 16 && sizeof(i2c_recv_t) == 16 && sizeof(i2c_sendrecv_t) == 20, "i2c headers");
_Static_assert(offsetof(i2c_sendrecv_t, send_len) == 8 && offsetof(i2c_sendrecv_t, recv_len) == 12 &&
               offsetof(i2c_sendrecv_t, stop) == 16 && offsetof(i2c_send_t, stop) == 12, "i2c fields");
_Static_assert((unsigned)DCMD_I2C_SET_BUS_SPEED == 0x80040502u && (unsigned)DCMD_I2C_SEND == 0x80100505u &&
               (unsigned)DCMD_I2C_RECV == 0xC0100506u && (unsigned)DCMD_I2C_SENDRECV == 0xC0140507u, "DCMD_I2C_*");
_Static_assert(I2C_ADDRFMT_7BIT == 2 && MAX_I2C_DATA_LEN == 4096, "i2c values");
_Static_assert(O_RDWR == 2 && O_CLOEXEC == 0x2000, "open flags");
_Static_assert(sizeof(gpio_header_t) == 8 && GPIO_DIR_IN == 0 && GPIO_DIR_OUT == 1 && GPIO_LEVEL_LOW == 0 &&
               GPIO_LEVEL_HIGH == 1 && GPIO_PULL_NONE == 0 && GPIO_PULL_UP == 1 && GPIO_PULL_DOWN == 2, "gpio");
_Static_assert(EINTR == 4 && EIO == 5 && EINVAL == 22 && ENOSYS == 89, "errno");

#define HAT 0x14

static struct
{
    uint16_t regs[256];
    uint16_t adc[8];
    uint8_t queue[2];
    unsigned queued, next;
    unsigned writes, transactions;
} hat;

static int verbose;

static void dump(const char *what, unsigned addr, const uint8_t *data, unsigned len, int error)
{
    if (!verbose)
        return;
    printf("[FAKE] %s 0x%02x len %u%s", what, addr, len, error ? " NACK" : "");
    for (unsigned i = 0; i < len && i < 16; i++)
        printf(" %02x", data[i]);
    printf(len > 16 ? " ...\n" : "\n");
    fflush(stdout);
}

static int hat_send(unsigned addr, const uint8_t *data, unsigned len)
{
    if (addr != HAT)
        return EIO;
    hat.transactions++;
    if (len == 3) {
        uint8_t reg = data[0];
        uint16_t value = (uint16_t)(data[1] << 8 | data[2]);
        hat.writes++;
        if (reg >= 0x10 && reg <= 0x17) {
            uint16_t v = hat.adc[7 - (reg & 7)];
            hat.queue[0] = (uint8_t)(v >> 8);
            hat.queue[1] = (uint8_t)v;
            hat.queued = 2;
            hat.next = 0;
        } else if (reg >= 0x70 && reg <= 0x77) {
            hat.adc[reg - 0x70] = value;
        } else {
            hat.regs[reg] = value;
        }
    }
    return EOK;
}

static int hat_recv(unsigned addr, uint8_t *data, unsigned len)
{
    if (addr != HAT)
        return EIO;
    hat.transactions++;
    for (unsigned i = 0; i < len; i++)
        data[i] = hat.next < hat.queued ? hat.queue[hat.next++] : 0;
    return EOK;
}

static int hat_sendrecv(unsigned addr, uint8_t *data, unsigned send, unsigned recv)
{
    if (addr != HAT)
        return EIO;
    hat.transactions++;
    uint8_t reg = data[0];
    uint16_t value = reg == 0x7E ? (uint16_t)hat.writes : reg == 0x7F ? (uint16_t)hat.transactions : hat.regs[reg];
    (void)send;
    memset(data, 0, recv);
    data[0] = (uint8_t)(value >> 8);
    if (recv > 1)
        data[1] = (uint8_t)value;
    return EOK;
}

static int io_devctl(resmgr_context_t *ctp, io_devctl_t *msg, RESMGR_OCB_T *ocb)
{
    int status = iofunc_devctl_default(ctp, msg, ocb);
    if (status != _RESMGR_DEFAULT)
        return status;

    uint8_t *data = _DEVCTL_DATA(msg->i);
    const unsigned nbytes = msg->i.nbytes;
    unsigned out = 0;
    int error;
    switch (msg->i.dcmd) {
    case DCMD_I2C_SEND: {
        i2c_send_t *h = (i2c_send_t *)data;
        if (nbytes < sizeof *h || h->len == 0 || h->len > MAX_I2C_DATA_LEN || nbytes < sizeof *h + h->len)
            return EINVAL;
        error = hat_send(h->slave.addr, data + sizeof *h, h->len);
        dump("send", h->slave.addr, data + sizeof *h, h->len, error);
        break;
    }
    case DCMD_I2C_RECV: {
        i2c_recv_t *h = (i2c_recv_t *)data;
        if (nbytes < sizeof *h || h->len == 0 || h->len > MAX_I2C_DATA_LEN || nbytes < sizeof *h + h->len)
            return EINVAL;
        error = hat_recv(h->slave.addr, data + sizeof *h, h->len);
        dump("recv", h->slave.addr, data + sizeof *h, h->len, error);
        out = sizeof *h + h->len;
        break;
    }
    case DCMD_I2C_SENDRECV: {
        i2c_sendrecv_t *h = (i2c_sendrecv_t *)data;
        unsigned larger = h->send_len > h->recv_len ? h->send_len : h->recv_len;
        if (nbytes < sizeof *h || h->send_len == 0 || h->recv_len == 0 || larger > MAX_I2C_DATA_LEN ||
            nbytes < sizeof *h + larger)
            return EINVAL;
        uint8_t sent = data[sizeof *h];
        error = hat_sendrecv(h->slave.addr, data + sizeof *h, h->send_len, h->recv_len);
        dump("sendrecv", h->slave.addr, &sent, 1, error);
        out = sizeof *h + h->recv_len;
        break;
    }
    case DCMD_I2C_SET_BUS_SPEED: {
        if (nbytes < sizeof(unsigned))
            return EINVAL;
        unsigned speed = *(unsigned *)data;
        error = speed == 100000 || speed == 400000 ? EOK : EINVAL;
        break;
    }
    case DCMD_I2C_DRIVER_INFO: {
        if (nbytes < sizeof(i2c_driver_info_t))
            return EINVAL;
        i2c_driver_info_t *info = (i2c_driver_info_t *)data;
        memset(info, 0, sizeof *info);
        info->speed_mode = I2C_SPEED_STANDARD | I2C_SPEED_FAST;
        info->addr_mode = I2C_ADDRFMT_7BIT;
        error = EOK;
        out = sizeof *info;
        break;
    }
    default:
        return ENOTTY;
    }

    if (error != EOK)
        return error;
    memset(&msg->o, 0, sizeof msg->o);
    msg->o.nbytes = out;
    return _RESMGR_PTR(ctp, &msg->o, sizeof msg->o + out);
}

int main(int argc, char **argv)
{
    const char *path = "/dev/qflat-i2c-fake";
    for (int opt; (opt = getopt(argc, argv, "p:v")) != -1;) {
        if (opt == 'p')
            path = optarg;
        else if (opt == 'v')
            verbose = 1;
        else {
            fprintf(stderr, "usage: fake_i2c [-p PATH] [-v]\n");
            return 2;
        }
    }

    dispatch_t *dpp = dispatch_create();
    if (dpp == NULL) {
        perror("dispatch_create");
        return 1;
    }

    static resmgr_connect_funcs_t connect_funcs;
    static resmgr_io_funcs_t io_funcs;
    static iofunc_attr_t attr;
    iofunc_func_init(_RESMGR_CONNECT_NFUNCS, &connect_funcs, _RESMGR_IO_NFUNCS, &io_funcs);
    io_funcs.devctl = io_devctl;
    iofunc_attr_init(&attr, S_IFCHR | 0666, NULL, NULL);

    resmgr_attr_t rattr;
    memset(&rattr, 0, sizeof rattr);
    rattr.nparts_max = 1;
    rattr.msg_max_size = sizeof(io_devctl_t) + sizeof(i2c_sendrecv_t) + MAX_I2C_DATA_LEN;
    if (resmgr_attach(dpp, &rattr, path, _FTYPE_ANY, 0, &connect_funcs, &io_funcs, &attr) == -1) {
        perror("resmgr_attach");
        return 1;
    }

    dispatch_context_t *ctp = dispatch_context_alloc(dpp);
    printf("[FAKE] serving %s\n", path);
    fflush(stdout);
    for (;;) {
        if (dispatch_block(ctp) == NULL) {
            if (errno == EINTR)
                continue;
            perror("dispatch_block");
            return 1;
        }
        dispatch_handler(ctp);
    }
}
