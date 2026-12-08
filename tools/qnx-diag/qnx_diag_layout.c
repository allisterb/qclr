/*
 * Prints the QNX 8 struct offsets and devctl commands that QClr.Qnx's Mono diagnostics (src/QClr.Qnx.Mono/
 * NativeDiagnostics.cs) hard-code, so they can be checked against the SDP headers on each architecture:
 *   qcc -Vgcc_ntox86_64 -o qnx_diag_layout qnx_diag_layout.c   (or -Vgcc_ntoaarch64le), then run it on the target.
 */
#include <devctl.h>
#include <errno.h>
#include <fcntl.h>
#include <stddef.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>
#include <sys/debug.h>
#include <sys/neutrino.h>
#include <sys/procfs.h>

#define OFF(type, field) printf("%-40s %zu\n", #type "." #field, offsetof(type, field))

int main(void)
{
    printf("%-40s 0x%08x\n", "DCMD_PROC_TIDSTATUS", (unsigned)DCMD_PROC_TIDSTATUS);
    printf("%-40s 0x%08x\n", "DCMD_PROC_INFO", (unsigned)DCMD_PROC_INFO);
    printf("%-40s %zu\n", "sizeof(debug_thread_t)", sizeof(debug_thread_t));
    printf("%-40s %zu\n", "sizeof(debug_process_t)", sizeof(debug_process_t));
    OFF(debug_thread_t, tid);
    OFF(debug_thread_t, priority);
    OFF(debug_thread_t, real_priority);
    OFF(debug_thread_t, policy);
    OFF(debug_thread_t, state);
    OFF(debug_thread_t, last_cpu);
    OFF(debug_thread_t, start_time);
    OFF(debug_thread_t, sutime);
    OFF(debug_process_t, num_threads);
    OFF(debug_process_t, utime);
    OFF(debug_process_t, stime);
    OFF(debug_process_t, private_mem);

    /* The error DCMD_PROC_TIDSTATUS returns past the last thread, which the natives treat as the end of the list. */
    int fd = open("/proc/self/ctl", O_RDONLY);
    debug_thread_t status;
    int threads = 0, error = EOK;
    for (pthread_t next = 1; fd != -1;)
    {
        memset(&status, 0, sizeof(status));
        status.tid = next;
        if ((error = devctl(fd, DCMD_PROC_TIDSTATUS, &status, sizeof(status), NULL)) != EOK)
        {
            break;
        }
        threads++;
        next = status.tid + 1;
    }
    printf("%-40s %d threads, then error %d (%s)\n", "DCMD_PROC_TIDSTATUS walk", threads, error, strerror(error));
    if (fd != -1)
    {
        close(fd);
    }
    return 0;
}
