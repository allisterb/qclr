/* Test-only helpers for VisionChecks (task 0023 step 1): what a buggy or hostile peer might do, which QClr.Rt rightly
   doesn't offer. */
#include <errno.h>
#include <fcntl.h>
#include <sys/mman.h>
#include <sys/neutrino.h>
#include <unistd.h>

/* Sends a pulse with any code, negative (kernel-range) ones included, which Pulses.Send refuses (0-127 only). */
int vision_checks_send_raw_pulse(int coid, int code, int value)
{
    return MsgSendPulse(coid, -1, code, value) == -1 ? errno : 0;
}

/* Opens /qclr-vc read-write and tries to resize it to `size` bytes: 0 if that worked, else the errno (open's as a
   negative number, or ftruncate's). */
int vision_checks_resize_vc(int size)
{
    int fd = shm_open("/qclr-vc", O_RDWR, 0);
    if (fd == -1)
    {
        return -errno;
    }
    int result = ftruncate(fd, size) == -1 ? errno : 0;
    close(fd);
    return result;
}
