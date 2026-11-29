/*
 * QNX message-passing test client and server for qflat's QFlat.Qnx test (tests/qnxipc/IpcTest.cs, task 0005).
 * Built with qcc by tools/nf_qnx_ipc_test.py and run on the QNX target. Prints lines in the test's format:
 *   [IPC] check name=<check> pass=<0|1> <details>
 *   [IPC] measure name=<M2|M3> ... n=<n> median_us=<x> p99_us=<x> max_us=<x>
 *
 *   qnx_ipc_client pulse  NAME COUNT INTERVAL_US PRIORITY   stamped pulses (code 2), then an end pulse (code 3)
 *   qnx_ipc_client send   NAME COUNT PATH LOAD             echo round trips (M3)
 *   qnx_ipc_client checks NAME                             error, size, system-type, throw, hold and unblock cases
 *   qnx_ipc_client prio   NAME PRIORITY inherit|fixed LABEL the server reports its runtime and base priority
 *   qnx_ipc_client pulseprio  NAME PRIORITY                 a pulse at PRIORITY (code 4) carrying PRIORITY
 *   qnx_ipc_client closecheck NAME PRIORITY                 a message the server never answers: expects EBADF
 *   qnx_ipc_client load   NAME MODE                        sets the server's load (0 idle, 1 busy, 2 alloc)
 *   qnx_ipc_client done   NAME                             ends the server
 *   qnx_ipc_client server NAME                             C echo server (0x1000, 0x1006 slow) until a done message
 */

#include <errno.h>
#include <pthread.h>
#include <sched.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/dispatch.h>
#include <sys/iomsg.h>
#include <sys/neutrino.h>
#include <time.h>
#include <unistd.h>

enum
{
    TypeEcho = 0x1000,
    TypeError = 0x1001,
    TypePriority = 0x1002,
    TypeLoad = 0x1003,
    TypeThrow = 0x1004,
    TypeHold = 0x1005,
    TypeSlow = 0x1006,
    TypeDone = 0x1FFF,
    CodeStamped = 2,
    CodeEnd = 3,
    CodePriority = 4,
    MessageSize = 64,
};

/* The layouts and values QFlat.Qnx's Mono P/Invokes assume (src/QFlat.Qnx.Mono/NativeIpc.cs): a mismatch fails
   this build, on each architecture the test runs on. */
_Static_assert(sizeof(struct _msg_info) == 64 && offsetof(struct _msg_info, pid) == 8 &&
                   offsetof(struct _msg_info, tid) == 12 && offsetof(struct _msg_info, priority) == 28 &&
                   offsetof(struct _msg_info, msglen) == 32 && offsetof(struct _msg_info, srcmsglen) == 40,
               "_msg_info");
_Static_assert(sizeof(struct _pulse) == 24 && offsetof(struct _pulse, code) == 4 &&
                   offsetof(struct _pulse, value) == 8 && offsetof(struct _pulse, scoid) == 16,
               "_pulse");
_Static_assert(offsetof(struct sched_param, sched_priority) == 0 &&
                   offsetof(struct sched_param, sched_curpriority) == 4 && sizeof(struct sched_param) <= 64,
               "sched_param");
_Static_assert(sizeof(struct timespec) == 16 && sizeof(rcvid_t) == 8 && sizeof(pid_t) == 4 && sizeof(long) == 8,
               "timespec, rcvid_t, long");
_Static_assert(CLOCK_MONOTONIC == 2 && _NTO_CHF_FIXED_PRIORITY == 1 && _NTO_CHF_UNBLOCK == 2 &&
                   _NTO_CHF_DISCONNECT == 8 && _NTO_SIDE_CHANNEL == 0x40000000 && NAME_FLAG_DETACH_SAVEDPP == 1 &&
                   _PULSE_CODE_UNBLOCK == -32 && _PULSE_CODE_DISCONNECT == -33 && _IO_CONNECT == 0x100 &&
                   _IO_MAX == 0x1FF && EMSGSIZE == 240 && ENOSYS == 89 && EINTR == 4 && EBADF == 9 && ESRCH == 3 &&
                   ENOMEM == 12 && EIO == 5 && EINVAL == 22,
               "constants");

static uint64_t now_ns(void)
{
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (uint64_t)t.tv_sec * 1000000000ULL + (uint64_t)t.tv_nsec;
}

static void check(const char *name, int pass, const char *details)
{
    printf("[IPC] check name=%s pass=%d %s\n", name, pass ? 1 : 0, details);
    fflush(stdout);
}

static int compare(const void *a, const void *b)
{
    const uint64_t x = *(const uint64_t *)a, y = *(const uint64_t *)b;
    return x < y ? -1 : x > y;
}

static void measure(const char *name, uint64_t *values, int n)
{
    qsort(values, (size_t)n, sizeof(*values), compare);
    printf("[IPC] measure name=%s n=%d median_us=%.1f p99_us=%.1f max_us=%.1f\n", name, n,
           values[n / 2] / 1000.0, values[(n * 99) / 100] / 1000.0, values[n - 1] / 1000.0);
    fflush(stdout);
}

static int open_name(const char *name)
{
    const int coid = name_open(name, 0);
    if (coid == -1)
    {
        fprintf(stderr, "qnx_ipc_client: name_open %s: %s\n", name, strerror(errno));
        exit(2);
    }

    return coid;
}

static void fill(uint8_t *message, int type, size_t length)
{
    message[0] = (uint8_t)type;
    message[1] = (uint8_t)(type >> 8);
    for (size_t i = 2; i < length; i++)
    {
        message[i] = (uint8_t)(i * 7);
    }
}

/* MsgSend of a small typed message; returns the status, or -errno. */
static long send_type(int coid, int type, uint8_t argument, void *reply, size_t reply_size)
{
    uint8_t message[MessageSize];
    fill(message, type, sizeof(message));
    message[2] = argument;
    const long status = MsgSend(coid, message, sizeof(message), reply, reply_size);
    return status == -1 ? -errno : status;
}

static int do_pulse(const char *name, int count, int interval_us, int priority)
{
    const int coid = open_name(name);
    for (int i = 0; i < count; i++)
    {
        if (MsgSendPulse(coid, priority, CodeStamped, (long)(uint32_t)(now_ns() / 1000)) == -1)
        {
            fprintf(stderr, "qnx_ipc_client: MsgSendPulse: %s\n", strerror(errno));
            return 1;
        }

        if (interval_us > 0)
        {
            usleep((useconds_t)interval_us);
        }
    }

    usleep(20000);
    MsgSendPulse(coid, priority, CodeEnd, count);
    usleep(20000);
    name_close(coid);
    return 0;
}

static int do_send(const char *name, int count, const char *path, const char *load)
{
    const int coid = open_name(name);
    uint64_t *rtt = calloc((size_t)count, sizeof(*rtt));
    uint8_t message[MessageSize], reply[MessageSize];
    int good = 0;
    fill(message, TypeEcho, sizeof(message));
    for (int i = 0; i < count; i++)
    {
        message[2] = (uint8_t)i;
        memset(reply, 0, sizeof(reply));
        const uint64_t start = now_ns();
        const long status = MsgSend(coid, message, sizeof(message), reply, sizeof(reply));
        rtt[i] = now_ns() - start;
        good += status == 0 && memcmp(message, reply, sizeof(message)) == 0;
    }

    char text[128], label[64];
    snprintf(text, sizeof(text), "good=%d", good);
    snprintf(label, sizeof(label), "echo_%s_%s", path, load);
    check(label, good == count, text);
    snprintf(label, sizeof(label), "M3 path=%s load=%s", path, load);
    measure(label, rtt, count);
    free(rtt);
    name_close(coid);
    return 0;
}

static int do_checks(const char *name)
{
    const int coid = open_name(name);
    char text[128];
    long r;

    r = send_type(coid, TypeError, 0, NULL, 0);
    snprintf(text, sizeof(text), "result=%ld", r);
    check("msg_error", r == -EINVAL, text);

    r = send_type(coid, TypeThrow, 0, NULL, 0);
    snprintf(text, sizeof(text), "result=%ld", r);
    check("handler_throws", r == -EIO, text);

    r = send_type(coid, 0x0010, 0, NULL, 0);
    snprintf(text, sizeof(text), "result=%ld", r);
    check("system_type", r == -ENOSYS, text);

    r = send_type(coid, 0x1234, 0, NULL, 0);
    snprintf(text, sizeof(text), "result=%ld", r);
    check("unknown_type", r == -ENOSYS, text);

    const size_t big = 64 * 1024 + 1;
    uint8_t *oversize = calloc(big, 1);
    fill(oversize, TypeEcho, big);
    r = MsgSend(coid, oversize, big, NULL, 0) == -1 ? -errno : 0;
    free(oversize);
    snprintf(text, sizeof(text), "result=%ld", r);
    check("oversize", r == -EMSGSIZE, text);

    static uint8_t largest[64 * 1024], back[64 * 1024];
    fill(largest, TypeEcho, sizeof(largest));
    r = MsgSend(coid, largest, sizeof(largest), back, sizeof(back));
    snprintf(text, sizeof(text), "result=%ld", r);
    check("largest", r == 0 && memcmp(largest, back, sizeof(back)) == 0, text);

    /* Replied by another managed thread after 100 ms. */
    uint8_t reply[MessageSize];
    uint64_t start = now_ns();
    r = send_type(coid, TypeHold, 1, reply, sizeof(reply));
    const uint64_t held_ms = (now_ns() - start) / 1000000;
    snprintf(text, sizeof(text), "result=%ld ms=%llu", r, (unsigned long long)held_ms);
    check("hold_reply", r == 0 && held_ms >= 90 && reply[2] == 1, text);

    /* Gives up after 20 ms: the server gets an unblock pulse and fails the send; its late reply finds no sender. */
    uint64_t timeout = 20000000ULL;
    start = now_ns();
    TimerTimeout(CLOCK_MONOTONIC, _NTO_TIMEOUT_SEND | _NTO_TIMEOUT_REPLY, NULL, &timeout, NULL);
    r = send_type(coid, TypeHold, 2, reply, sizeof(reply));
    const uint64_t unblock_ms = (now_ns() - start) / 1000000;
    snprintf(text, sizeof(text), "result=%ld ms=%llu", r, (unsigned long long)unblock_ms);
    check("unblock", (r == -EINTR || r == -ETIMEDOUT) && unblock_ms < 90, text);

    usleep(200000);
    name_close(coid);
    return 0;
}

/* The server replies with its handler's priority while handling the message, its base priority and its rule (fifth
   byte). inherit: nanoCLR's runtime thread (rule 0) runs at max(sender, base), a Mono handler thread (rule 1) at the
   sender's priority, as the kernel sets it; fixed (a FixedPriority channel): at its base. */
static int do_prio(const char *name, int priority, const char *mode, const char *label)
{
    const int coid = open_name(name);
    const int set = pthread_setschedprio(pthread_self(), priority);
    uint8_t reply[5] = {0};
    const long r = send_type(coid, TypePriority, 0, reply, sizeof(reply));
    const int seen = reply[0] | (reply[1] << 8), base = reply[2] | (reply[3] << 8), exact = reply[4];
    const int expect = strcmp(mode, "fixed") == 0 ? base : exact || priority > base ? priority : base;
    char text[160];
    snprintf(text, sizeof(text), "set=%d sender=%d runtime=%d base=%d rule=%d expect=%d result=%ld", set, priority, seen,
             base, exact, expect, r);
    check(label, set == 0 && r == 0 && base > 0 && seen == expect, text);
    name_close(coid);
    return 0;
}

/* A pulse at PRIORITY, carrying it as the value: the server checks the priority it was received with. */
static int do_pulseprio(const char *name, int priority)
{
    const int coid = open_name(name);
    const int r = MsgSendPulse(coid, priority, CodePriority, priority) == -1 ? -errno : 0;
    usleep(50000);
    name_close(coid);
    if (r != 0)
    {
        fprintf(stderr, "qnx_ipc_client: MsgSendPulse: %s\n", strerror(-r));
        return 1;
    }

    return 0;
}

/* The server disposes the channel without replying: MsgSend must fail with EBADF. */
static int do_closecheck(const char *name, int priority)
{
    const int coid = open_name(name);
    const int set = pthread_setschedprio(pthread_self(), priority);
    const long r = send_type(coid, TypeHold, 0, NULL, 0);
    char text[128];
    snprintf(text, sizeof(text), "set=%d result=%ld", set, r);
    check("close_pending", set == 0 && r == -EBADF, text);
    name_close(coid);
    return 0;
}

static int do_simple(const char *name, int type, int argument)
{
    const int coid = open_name(name);
    const long r = send_type(coid, type, (uint8_t)argument, NULL, 0);
    name_close(coid);
    if (r < 0)
    {
        fprintf(stderr, "qnx_ipc_client: send 0x%x: %s\n", type, strerror((int)-r));
        return 1;
    }

    return 0;
}

static int do_server(const char *name)
{
    name_attach_t *attach = name_attach(NULL, name, 0);
    if (attach == NULL)
    {
        fprintf(stderr, "qnx_ipc_client: name_attach %s: %s\n", name, strerror(errno));
        return 2;
    }

    static uint8_t buffer[64 * 1024];
    for (;;)
    {
        struct _msg_info info;
        const rcvid_t rcvid = MsgReceive(attach->chid, buffer, sizeof(buffer), &info);
        if (rcvid == -1)
        {
            if (errno == EINTR)
            {
                continue;
            }

            break;
        }

        if (rcvid == 0)
        {
            const struct _pulse *pulse = (const struct _pulse *)buffer;
            if (pulse->code == _PULSE_CODE_DISCONNECT)
            {
                ConnectDetach(pulse->scoid);
            }

            continue;
        }

        const int type = info.msglen >= 2 ? buffer[0] | (buffer[1] << 8) : 0;
        if (type == _IO_CONNECT)
        {
            MsgReply(rcvid, EOK, NULL, 0);
        }
        else if (type == TypeEcho || type == TypeSlow)
        {
            if (type == TypeSlow)
            {
                usleep(200000);
            }

            MsgReply(rcvid, EOK, buffer, (size_t)info.msglen);
        }
        else if (type == TypeDone)
        {
            MsgReply(rcvid, EOK, NULL, 0);
            break;
        }
        else
        {
            MsgError(rcvid, ENOSYS);
        }
    }

    name_detach(attach, 0);
    return 0;
}

int main(int argc, char **argv)
{
    const char *mode = argc > 2 ? argv[1] : "";
    const char *name = argc > 2 ? argv[2] : "";
    if (strcmp(mode, "pulse") == 0 && argc == 6)
    {
        return do_pulse(name, atoi(argv[3]), atoi(argv[4]), atoi(argv[5]));
    }

    if (strcmp(mode, "send") == 0 && argc == 6)
    {
        return do_send(name, atoi(argv[3]), argv[4], argv[5]);
    }

    if (strcmp(mode, "checks") == 0 && argc == 3)
    {
        return do_checks(name);
    }

    if (strcmp(mode, "prio") == 0 && argc == 6)
    {
        return do_prio(name, atoi(argv[3]), argv[4], argv[5]);
    }

    if (strcmp(mode, "pulseprio") == 0 && argc == 4)
    {
        return do_pulseprio(name, atoi(argv[3]));
    }

    if (strcmp(mode, "closecheck") == 0 && argc == 4)
    {
        return do_closecheck(name, atoi(argv[3]));
    }

    if (strcmp(mode, "load") == 0 && argc == 4)
    {
        return do_simple(name, TypeLoad, atoi(argv[3]));
    }

    if (strcmp(mode, "done") == 0 && argc == 3)
    {
        return do_simple(name, TypeDone, 0);
    }

    if (strcmp(mode, "server") == 0 && argc == 3)
    {
        return do_server(name);
    }

    fprintf(stderr, "usage: see the comment at the top of qnx_ipc_client.c\n");
    return 2;
}
