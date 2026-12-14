using System.Runtime.InteropServices;

// QNX libc for Tier 0 programs that talk to hardware or resource managers: files and devctl, device and typed memory,
// signal masks, and a memory barrier for device I/O. Thin bindings: arguments and results are libc's own (C strings
// as byte*, -1 plus errno, devctl's errno result), with the constants from QNX 8's headers.
//
// SAFETY MODULE: the raw libc API for drivers: pointers in, as in C. It is an unsafe API by design: a caller needs an
// unsafe context to pass its pointers, so its own QCLR2011 comment carries the reasoning for each call.
// Preconditions: callers pass pointers valid for the length they give (paths NUL-terminated, buffers at least length
// bytes, registers mapped and 4-byte aligned); CopyCString's capacity is the destination's real size.
// Tests: tests/uvc/UvcChecks:file_create, tests/uvc/UvcChecks:file_write, tests/vision/VisionChecks:shm_create
// (devctl and device memory have no automated test: the Ov5647 example exercises them on hardware only)
// Mitigations: the signatures match QNX 8's prototypes (64-bit off_t, size_t as nuint); open is variadic in C and is
// called with its fixed arguments only, which both ABIs (x86_64 SysV, AAPCS64) pass the same way; errno is read through
// qclr_rt_errno right after the call, with no runtime in between.
namespace QClr.Rt.Qnx
{
    /// <summary>Direct libc calls, as in C. Read <see cref="Errno"/> right after a call that failed.</summary>
    // SAFETY: each import is the libc function of the same name with QNX 8's prototype; it reads or writes only through
    // the pointers its caller passes, for the length passed (devctl: length bytes of data; mmap and friends: the
    // caller's mapping), and keeps none of them after returning. CopyCString checks the text's length against capacity
    // before writing capacity - 1 bytes at most plus the terminator.
    public static unsafe class Libc
    {
        #region Methods

        /// <summary>open(2) without a mode argument, so never with O_CREAT: a file descriptor, or -1.</summary>
        [DllImport("libc", EntryPoint = "open")]
        public static extern int Open(byte* path, int flags);

        [DllImport("libc", EntryPoint = "close")]
        public static extern int Close(int fd);

        /// <summary>creat(): creates or truncates a file for writing, with permission bits <paramref name="mode"/> (e.g. <see cref="FileMode644"/>). A file descriptor, or -1.</summary>
        [DllImport("libc", EntryPoint = "creat")]
        public static extern int Create(byte* path, int mode);

        /// <summary>write(): the bytes written (possibly fewer than <paramref name="length"/>), or -1.</summary>
        [DllImport("libc", EntryPoint = "write")]
        public static extern nint Write(int fd, byte* data, nuint length);

        /// <summary>memcpy(): non-overlapping copy. Returns <paramref name="destination"/>.</summary>
        [DllImport("libc", EntryPoint = "memcpy")]
        public static extern void* MemCopy(void* destination, void* source, nuint length);

        /// <summary>memmove(): copy that allows the ranges to overlap. Returns <paramref name="destination"/>.</summary>
        [DllImport("libc", EntryPoint = "memmove")]
        public static extern void* MemMove(void* destination, void* source, nuint length);

        /// <summary>devctl(): an errno value directly (0 on success), not -1. <paramref name="info"/> may be null.</summary>
        [DllImport("libc", EntryPoint = "devctl")]
        public static extern int Devctl(int fd, int command, void* data, nuint length, int* info);

        /// <summary>
        /// Maps <paramref name="length"/> bytes of physical address space (device registers); -1 (<see cref="MapFailed"/>)
        /// on failure. Needs root's memory abilities. Access the registers with <see cref="Read32"/> and
        /// <see cref="Write32"/>, not through the pointer: the compiler may cache or drop plain pointer reads, so a
        /// polling loop on one can spin forever.
        /// </summary>
        [Allocates]
        [DllImport("libc", EntryPoint = "mmap_device_memory")]
        public static extern void* MapDeviceMemory(void* address, nuint length, int protection, int flags, ulong physical);

        [Allocates]
        [DllImport("libc", EntryPoint = "munmap_device_memory")]
        public static extern int UnmapDeviceMemory(void* address, nuint length);

        /// <summary>posix_typed_mem_open(): a descriptor for a typed memory pool (e.g. <c>/sysram&amp;below1G</c>), or -1.</summary>
        [Allocates]
        [DllImport("libc", EntryPoint = "posix_typed_mem_open")]
        public static extern int TypedMemoryOpen(byte* name, int flags, int typedFlags);

        /// <summary>mmap(): -1 (<see cref="MapFailed"/>) on failure.</summary>
        [Allocates]
        [DllImport("libc", EntryPoint = "mmap")]
        public static extern void* Map(void* address, nuint length, int protection, int flags, int fd, long offset);

        [Allocates]
        [DllImport("libc", EntryPoint = "munmap")]
        public static extern int Unmap(void* address, nuint length);

        /// <summary>mem_offset(): the physical address behind <paramref name="address"/> (fd <see cref="NoFd"/>). 0 or -1.</summary>
        [DllImport("libc", EntryPoint = "mem_offset")]
        public static extern int MemoryOffset(void* address, int fd, nuint length, long* offset, nuint* contiguousLength);

        /// <summary>sigprocmask(): <see cref="SigBlock"/>, <see cref="SigUnblock"/> or <see cref="SigSetMask"/>; signal n is bit n - 1. 0 or -1.</summary>
        [DllImport("libc", EntryPoint = "sigprocmask")]
        public static extern int SignalMask(int how, ulong* set, ulong* previous);

        /// <summary>sigpending(): the signals blocked and waiting, signal n at bit n - 1. 0 or -1.</summary>
        [DllImport("libc", EntryPoint = "sigpending")]
        public static extern int SignalPending(ulong* set);

        /// <summary>errno, valid right after the failing call (nothing in between touches it: no runtime, no GC).</summary>
        [DllImport("libc", EntryPoint = "qclr_rt_errno")]
        public static extern int Errno();

        /// <summary>
        /// A full barrier for device I/O (dmb sy, mfence): every memory access before it, to device registers and
        /// uncached buffers included, is observed before any after it, and the compiler moves none across it. Use it
        /// between filling a DMA or mailbox buffer and writing the register that hands it over, and between reading
        /// the register that says it's back and reading the buffer.
        /// </summary>
        [DllImport("libc", EntryPoint = "qclr_rt_memory_barrier")]
        public static extern void MemoryBarrier();

        /// <summary>Reads a 32-bit device register: one real load every call. No barrier (see <see cref="MemoryBarrier"/>).</summary>
        [DllImport("libc", EntryPoint = "qclr_rt_read32")]
        public static extern uint Read32(uint* address);

        /// <summary>Writes a 32-bit device register: one real store every call. No barrier (see <see cref="MemoryBarrier"/>).</summary>
        [DllImport("libc", EntryPoint = "qclr_rt_write32")]
        public static extern void Write32(uint* address, uint value);

        /// <summary>Copies ASCII <paramref name="text"/> into <paramref name="destination"/> with a terminator: <paramref name="capacity"/> must exceed its length. False (nothing copied) if it doesn't, or for a non-ASCII or NUL character.</summary>
        public static bool CopyCString(string text, byte* destination, int capacity)
        {
            if (text.Length >= capacity)
            {
                return false;
            }

            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == 0 || text[i] > 0x7F)
                {
                    return false;
                }
            }

            for (int i = 0; i < text.Length; i++)
            {
                destination[i] = (byte)text[i];
            }

            destination[text.Length] = 0;
            return true;
        }

        #endregion

        #region Fields

        // open() flags (O_RDONLY, O_WRONLY, O_RDWR)
        public const int OpenReadOnly = 0;
        public const int OpenWriteOnly = 1;
        public const int OpenReadWrite = 2;

        /// <summary>Permission bits 0644 (owner read and write, others read), for <see cref="Create"/>.</summary>
        public const int FileMode644 = 0x1A4;

        public const int ProtRead = 0x100;
        public const int ProtWrite = 0x200;
        public const int ProtNoCache = 0x800;
        public const int MapShared = 1;
        public const int MapPrivate = 2;
        public const int MapAnonymous = 0x80000;
        public const nint MapFailed = -1;
        public const int TypedMemAllocate = 1;
        public const int TypedMemAllocateContiguous = 2;
        public const int NoFd = -1;

        public const int SigBlock = 0;
        public const int SigUnblock = 1;
        public const int SigSetMask = 2;
        public const int SIGHUP = 1;
        public const int SIGINT = 2;
        public const int SIGQUIT = 3;
        public const int SIGPIPE = 13;
        public const int SIGTERM = 15;

        public const int ENOENT = 2;
        public const int EIO = 5;
        public const int EBUSY = 16;
        public const int ENODEV = 19;
        public const int EINVAL = 22;
        public const int EPIPE = 32;
        public const int ETIMEDOUT = 260;

        #endregion
    }
}
