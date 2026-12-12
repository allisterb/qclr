/*
 * QClr.Rt's native layer (QCLR task 0017): the process entry point, fail-fast, the static arena for GC static bases,
 * and the entry points ILCompiler-generated code calls that need no runtime in Tier 0 (no GC, no exception handling, no
 * thread suspension). Linked with the ILCompiler object and qclr_rt_<arch>.S by tools/qclr_native_build.py.
 *
 * SAFETY MODULE: the native layer under QClr.Rt: main(), fail-fast and fault handling, the static arena, and the QNX
 * calls libc has only inline or behind structs (clocks, scheduling, pulse receives).
 * Preconditions: callers (QClr.Rt's Native classes) pass pointers to their own locals or buffers with their sizes,
 * except read32/write32, whose address must be mapped and 4-byte aligned (the caller's contract, SharedMemory checks
 * it); the fault handler makes only async-signal-safe calls (write, _exit, memcpy, memset, sigaction, raise), and runs
 * on its own signal stack on the main thread (threads a program creates need their own, sigaltstack).
 * Tests: tools/qclr_tier0_test.py:hello-fail, tools/qclr_tier0_test.py:hello-bounds, tools/qclr_tier0_test.py:pulse_receive,
 * tools/qclr_tier0_test.py:overrun_missed, tools/qclr_tier0_test.py:qnx-errors-nohrtimer
 * Mitigations: every message buffer is bounded (fail-fast lines at 255 bytes, fault text at 127); the arena refuses a
 * request past its end (start-up then fails fast); a fault's address separates null references from bad pointers.
 */
#include <errno.h>
#include <pthread.h>
#include <sched.h>
#include <signal.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>

/* The ReadyToRun module headers ILCompiler emits into the __modules section; the linker brackets it. */
extern void *__start___modules[];
extern void *__stop___modules[];

/* The module headers, for QClr.Rt's start-up (StartupCodeHelpers.InitializeCommandLineArgs). */
void **qclr_rt_modules(int *count)
{
    *count = (int)(__stop___modules - __start___modules);
    return __start___modules;
}

/* ILCompiler's entry point: QClr.Rt's start-up (arguments, then the modules' statics and eager constructors), then the
   program's Main. */
extern int __managed__Main(int argc, char *argv[]);

/* Reason codes: QClr.Rt.Runtime.Reason*. */
#define QCLR_REASON_NULL_REFERENCE 65
#define QCLR_REASON_OVERFLOW 66
#define QCLR_REASON_DIVIDE_BY_ZERO 67
#define QCLR_REASON_UNSUPPORTED 72
#define QCLR_REASON_STACK_GUARD 74
#define QCLR_REASON_MEMORY_FAULT 75

/* Accesses below this address are null dereferences (a field of a null object, an element of a null array). */
#define QCLR_NULL_LIMIT 0x10000

/* GC static bases (objects holding a type's reference-type statics) are allocated here at start-up and never freed. */
#define QCLR_STATIC_ARENA_SIZE (256 * 1024)
static _Alignas(16) uint8_t s_staticArena[QCLR_STATIC_ARENA_SIZE];
static size_t s_staticArenaUsed;

void *qclr_rt_static_arena_allocate(size_t size)
{
    size = (size + 15) & ~(size_t)15;
    if (size > QCLR_STATIC_ARENA_SIZE - s_staticArenaUsed)
    {
        return NULL;
    }

    void *block = s_staticArena + s_staticArenaUsed;
    s_staticArenaUsed += size;
    return block; /* zeroed: .bss */
}

/* Stops the process: "qclr: fail-fast <reason>: <message>" on stderr, then _exit(reason). No unwinding, no atexit. An
   exit status keeps only 8 bits, so a reason outside 1..255 exits 255: never 0, which a supervisor would read as
   success. */
void qclr_rt_fail(int reason, const uint16_t *message, int length)
{
    char line[256];
    static const char prefix[] = "qclr: fail-fast ";
    size_t at = 0;

    memcpy(line, prefix, sizeof(prefix) - 1);
    at = sizeof(prefix) - 1;

    char digits[12];
    int n = 0;
    unsigned value = (unsigned)reason;
    do
    {
        digits[n++] = (char)('0' + value % 10);
        value /= 10;
    } while (value != 0 && n < (int)sizeof(digits));
    while (n > 0)
    {
        line[at++] = digits[--n];
    }

    line[at++] = ':';
    line[at++] = ' ';
    for (int i = 0; i < length && at < sizeof(line) - 1; i++)
    {
        line[at++] = message[i] < 128 ? (char)message[i] : '?';
    }
    line[at++] = '\n';

    (void)write(2, line, at);
    _exit(reason >= 1 && reason <= 255 ? reason : 255);
}

static void fail_ascii(int reason, const char *message)
{
    uint16_t wide[160];
    int length = 0;
    while (length < 160 && message[length] != '\0')
    {
        wide[length] = (uint16_t)message[length];
        length++;
    }
    qclr_rt_fail(reason, wide, length);
}

/* Stack guard cookie for methods with stackalloc buffers; seeded at start-up. */
uintptr_t __security_cookie = 0x2B992DDFA232ULL;

/* The stack guard check failed: a stack buffer overrun. */
void RhpFallbackFailFast(void)
{
    fail_ascii(QCLR_REASON_STACK_GUARD, "stack buffer overrun");
}

/* Polled by generated code to see whether the runtime wants threads to stop: never in Tier 0. */
uint32_t RhpTrapThreads = 0;

/* The GC poll the JIT inserts after a [SuppressGCTransition] P/Invoke: nothing to do with no GC. */
void RhpGcPoll(void)
{
}

/* P/Invoke and reverse P/Invoke transitions: with no GC there is nothing to tell. */
void RhpPInvoke(void *frame)
{
    (void)frame;
}

void RhpPInvokeReturn(void *frame)
{
    (void)frame;
}

void RhpReversePInvoke(void *frame)
{
    (void)frame;
}

void RhpReversePInvokeReturn(void *frame)
{
    (void)frame;
}

/* throw and rethrow: Tier 0 cannot unwind (a pre-allocated exception object could still reach here). */
void RhpThrowEx(void *exception)
{
    (void)exception;
    fail_ascii(QCLR_REASON_UNSUPPORTED, "throw");
}

void RhpRethrow(void)
{
    fail_ascii(QCLR_REASON_UNSUPPORTED, "rethrow");
}

void RhDebugBreak(void)
{
    __builtin_trap();
}

/* ---- QClr.Rt.Qnx helpers: what libc offers only as inline functions, macros or structures. ---- */

#include <sys/neutrino.h>
#include <sys/siginfo.h>
#include <sys/syspage.h>

/* errno, read by managed code right after the call that set it (DllImport SetLastError isn't supported). */
int qclr_rt_errno(void)
{
    return errno;
}

/* A full barrier for device I/O: orders every earlier memory access, device registers and uncached DMA buffers
   included, before every later one (dmb sy; mfence). The C compiler won't move accesses across it either. */
void qclr_rt_memory_barrier(void)
{
#if defined(__aarch64__)
    __asm__ __volatile__("dmb sy" ::: "memory");
#else
    __asm__ __volatile__("mfence" ::: "memory");
#endif
}

/* 32-bit device register access: one real load or store each call, never cached, merged or moved by either
   compiler (managed code has no volatile pointers). No barrier: pair with qclr_rt_memory_barrier where order matters. */
uint32_t qclr_rt_read32(const volatile uint32_t *address)
{
    return *address;
}

void qclr_rt_write32(volatile uint32_t *address, uint32_t value)
{
    *address = value;
}

/* ClockCycles() is an inline function (RDTSC / CNTVCT_EL0), synchronized across cores on QNX 8. */
uint64_t qclr_rt_clock_cycles(void)
{
    return ClockCycles();
}

uint64_t qclr_rt_cycles_per_second(void)
{
    return SYSPAGE_ENTRY(qtime)->cycles_per_sec;
}

/* The calling thread's policy and priority (SCHED_FIFO, SCHED_RR, SCHED_OTHER). Errno. */
int qclr_rt_set_scheduling(int policy, int priority)
{
    struct sched_param param;
    memset(&param, 0, sizeof(param));
    param.sched_priority = priority;
    return pthread_setschedparam(pthread_self(), policy, &param);
}

/* SCHED_SPORADIC: priority while it has budget, lowPriority once the budget is spent; budgetNs replenished every
   periodNs, at most maxReplenishments pending. Errno. */
int qclr_rt_set_sporadic(int priority, int lowPriority, int64_t budgetNs, int64_t periodNs, int maxReplenishments)
{
    struct sched_param param;
    memset(&param, 0, sizeof(param));
    param.sched_priority = priority;
    param.sched_ss_low_priority = lowPriority;
    param.sched_ss_init_budget.tv_sec = budgetNs / 1000000000;
    param.sched_ss_init_budget.tv_nsec = budgetNs % 1000000000;
    param.sched_ss_repl_period.tv_sec = periodNs / 1000000000;
    param.sched_ss_repl_period.tv_nsec = periodNs % 1000000000;
    param.sched_ss_max_repl = maxReplenishments;
    return pthread_setschedparam(pthread_self(), SCHED_SPORADIC, &param);
}

/* Sleeps until CLOCK_MONOTONIC reaches deadlineNs. A tolerance below the tick (1 ms) makes the wake-up high-resolution;
   it is set right before each _NTO_TIMEOUT_NANOSLEEP, as the TimerTimeout docs advise. Measured on QEMU (task 0017
   step 2): clock_nanosleep with only procmgr_timer_tolerance(1000) set stayed tick-bound (1 kHz loop median 977 us);
   per-call TIMER_TOLERANCE gave 133 us. Below the tick needs PROCMGR_AID_HIGH_RESOLUTION_TIMER (EPERM without).
   0 keeps tick timing. Signals resume the sleep. Errno. */
int qclr_rt_sleep_until(int64_t deadlineNs, uint64_t toleranceNs)
{
    if (deadlineNs < 0)
    {
        return EINVAL;
    }

    for (;;)
    {
        if (toleranceNs != 0 && TimerTimeout(CLOCK_MONOTONIC, TIMER_TOLERANCE, NULL, &toleranceNs, NULL) == -1)
        {
            return errno;
        }

        uint64_t deadline = (uint64_t)deadlineNs;
        if (TimerTimeout(CLOCK_MONOTONIC, TIMER_ABSTIME | _NTO_TIMEOUT_NANOSLEEP, NULL, &deadline, NULL) != -1 ||
            errno == ETIMEDOUT)
        {
            return 0;
        }

        if (errno != EINTR)
        {
            return errno;
        }
    }
}

/* The calling thread's priority now (inherited included), or -1. */
int qclr_rt_current_priority(void)
{
    struct sched_param param;
    return SchedGet(0, 0, &param) == -1 ? -1 : param.sched_curpriority;
}

/* Pins the calling thread to the CPUs in mask (bit n: CPU n). Errno. */
int qclr_rt_set_runmask(uint32_t mask)
{
    return ThreadCtl(_NTO_TCTL_RUNMASK, (void *)(uintptr_t)mask) == -1 ? errno : 0;
}

/* Waits for a pulse on chid. Errno; code and value get the pulse's. */
int qclr_rt_receive_pulse(int chid, int *code, int *value)
{
    struct _pulse pulse;
    for (;;)
    {
        if (MsgReceivePulse(chid, &pulse, sizeof(pulse), NULL) == -1)
        {
            if (errno == EINTR)
            {
                continue;
            }
            return errno;
        }

        *code = pulse.code;
        *value = pulse.value.sival_int;
        return 0;
    }
}

/* Waits for a pulse with code `code` on chid until CLOCK_MONOTONIC reaches deadlineNs (absolute; a passed deadline
   still takes a pulse already queued). Other codes (kernel pulses included) are dropped; signals resume the wait.
   0 with *value set, ETIMEDOUT, or errno. (task 0022) */
int qclr_rt_receive_pulse_until(int chid, int code, int64_t deadlineNs, int *value)
{
    struct _pulse pulse;
    if (deadlineNs < 0)
    {
        deadlineNs = 0;
    }

    for (;;)
    {
        uint64_t deadline = (uint64_t)deadlineNs;
        if (TimerTimeout(CLOCK_MONOTONIC, TIMER_ABSTIME | _NTO_TIMEOUT_RECEIVE, NULL, &deadline, NULL) == -1)
        {
            return errno;
        }

        if (MsgReceivePulse(chid, &pulse, sizeof(pulse), NULL) == -1)
        {
            if (errno == EINTR)
            {
                continue;
            }
            return errno;
        }

        if (pulse.code == code)
        {
            *value = pulse.value.sival_int;
            return 0;
        }
    }
}

/* One pulse of any code, kernel (negative) codes included, on chid until CLOCK_MONOTONIC reaches deadlineNs (absolute;
   a passed deadline still takes a queued pulse, so it polls). Nothing is dropped, so each call costs the caller exactly
   one pulse: a flood can't hold it here. 0 with *code, *value and *scoid (the sender's connection) set, ETIMEDOUT, or
   errno. (task 0023) */
int qclr_rt_receive_any_pulse_until(int chid, int64_t deadlineNs, int *code, int *value, int *scoid)
{
    struct _pulse pulse;
    if (deadlineNs < 0)
    {
        deadlineNs = 0;
    }

    for (;;)
    {
        uint64_t deadline = (uint64_t)deadlineNs;
        if (TimerTimeout(CLOCK_MONOTONIC, TIMER_ABSTIME | _NTO_TIMEOUT_RECEIVE, NULL, &deadline, NULL) == -1)
        {
            return errno;
        }

        if (MsgReceivePulse(chid, &pulse, sizeof(pulse), NULL) == -1)
        {
            if (errno == EINTR)
            {
                continue;
            }
            return errno;
        }

        *code = pulse.code;
        *value = pulse.value.sival_int;
        *scoid = pulse.scoid;
        return 0;
    }
}

/* The pid of the process behind a server connection id (a pulse's or message's scoid), from the kernel: the pid, or
   -errno. No group list is asked for, so the fixed-size structure suffices. (task 0023) */
int qclr_rt_sender_pid(int scoid)
{
    struct _client_info info;
    if (ConnectClientInfo(scoid, &info, 0) == -1)
    {
        return -errno;
    }
    return info.pid;
}

/* The size of the object behind fd (fstat's st_size), or -errno: SharedMemory checks its object after sealing. Here in
   C so struct stat's layout stays the SDP's. (task 0025) */
#include <sys/stat.h>
int64_t qclr_rt_fd_size(int fd)
{
    struct stat st;
    return fstat(fd, &st) == -1 ? -(int64_t)errno : (int64_t)st.st_size;
}

/* A channel with a private pool of `pulses` kernel pulses (ChannelCreatePulsePool). options = _NTO_CHO_CUSTOM_EVENT
   with a SIGEV_NONE event: when the pool is empty further sends fail with EAGAIN (measured on QNX 8); without it the
   kernel SIGKILLs the channel's owner. The chid, or -errno. (task 0023) */
int qclr_rt_channel_create_pool(unsigned flags, unsigned pulses)
{
    struct nto_channel_config config;
    memset(&config, 0, sizeof(config));
    SIGEV_NONE_INIT(&config.event);
    config.num_pulses = pulses;
    config.rearm_threshold = 0;
    config.options = _NTO_CHO_CUSTOM_EVENT;
    int chid = ChannelCreatePulsePool(flags, &config);
    return chid == -1 ? -errno : chid;
}

/*
 * Faults the program itself causes. The JIT relies on the hardware for implicit null checks (a load through null) and,
 * on x64, for integer division by zero, instead of calling the throw helpers. These handlers give such faults the same
 * fail-fast reasons and message, instead of a core dump. They only run on the faulting thread's own fault: the runtime
 * never signals a thread. Only async-signal-safe calls are made (write, _exit, memcpy, memset, sigaction, raise).
 */
/* "<text> (si_code <n>, address 0x<hex>)": the address is the faulting memory (SIGSEGV, SIGBUS) or instruction (SIGFPE),
   to match against ILCompiler's map. Integer formatting only: signal-safe. */
static void fail_fault(int reason, const char *text, const siginfo_t *info)
{
    char message[128];
    int at = 0;
    while (*text != '\0' && at < 64)
    {
        message[at++] = *text++;
    }

    static const char codeText[] = " (si_code ";
    for (const char *p = codeText; *p != '\0'; p++)
    {
        message[at++] = *p;
    }
    int code = info->si_code < 0 ? 0 : info->si_code;
    char digits[12];
    int n = 0;
    do
    {
        digits[n++] = (char)('0' + code % 10);
        code /= 10;
    } while (code != 0 && n < (int)sizeof(digits));
    while (n > 0)
    {
        message[at++] = digits[--n];
    }

    static const char addressText[] = ", address 0x";
    for (const char *p = addressText; *p != '\0'; p++)
    {
        message[at++] = *p;
    }
    uintptr_t address = (uintptr_t)info->si_addr;
    for (int shift = (int)sizeof(address) * 8 - 4; shift >= 0; shift -= 4)
    {
        message[at++] = "0123456789abcdef"[(address >> shift) & 0xF];
    }
    message[at++] = ')';
    message[at] = '\0';
    fail_ascii(reason, message);
}

static void on_fault(int signal, siginfo_t *info, void *context)
{
    (void)context;

    /* Sent by another process (kill, sigqueue), not a fault of this one: take the default action instead of reporting
       a bug that never happened. */
    if (info->si_code <= 0)
    {
        struct sigaction action;
        memset(&action, 0, sizeof(action));
        action.sa_handler = SIG_DFL;
        sigaction(signal, &action, NULL);
        raise(signal);
        return;
    }

    if (signal == SIGFPE)
    {
        if (info->si_code == FPE_INTDIV)
        {
            /* x64 traps MinValue / -1 the same way (no explicit check before idiv), so that overflow lands here too;
               arm64 checks explicitly and reports it as overflow. */
            fail_fault(QCLR_REASON_DIVIDE_BY_ZERO, "divide by zero (or MinValue / -1 on x64)", info);
        }
        fail_fault(QCLR_REASON_OVERFLOW, "arithmetic overflow", info);
    }

    /* A fault in native code (libc) is reported the same way: the address tells the two apart. */
    if ((uintptr_t)info->si_addr < QCLR_NULL_LIMIT)
    {
        fail_fault(QCLR_REASON_NULL_REFERENCE, "null reference", info);
    }
    fail_fault(QCLR_REASON_MEMORY_FAULT, "invalid memory access (a bad pointer, or a stack overflow)", info);
}

/* The main thread's alternate signal stack, so a stack overflow can still be reported. Threads a program creates need
   their own (sigaltstack) for that. */
static _Alignas(16) uint8_t s_signalStack[64 * 1024];

static void install_fault_handlers(void)
{
    stack_t stack = {0};
    stack.ss_sp = s_signalStack;
    stack.ss_size = sizeof(s_signalStack);
    (void)sigaltstack(&stack, NULL);

    struct sigaction action;
    memset(&action, 0, sizeof(action));
    action.sa_sigaction = on_fault;
    /* SA_RESETHAND: a fault inside the handler gets the default action (a core dump) instead of undefined behaviour. */
    action.sa_flags = SA_SIGINFO | SA_ONSTACK | SA_RESETHAND;
    sigemptyset(&action.sa_mask);
    (void)sigaction(SIGSEGV, &action, NULL);
    (void)sigaction(SIGBUS, &action, NULL);
    (void)sigaction(SIGFPE, &action, NULL);
}

int main(int argc, char *argv[])
{
    install_fault_handlers();

    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    __security_cookie ^= (uintptr_t)now.tv_nsec * 0x9E3779B97F4A7C15ULL ^ (uintptr_t)&now;

    return __managed__Main(argc, argv);
}
