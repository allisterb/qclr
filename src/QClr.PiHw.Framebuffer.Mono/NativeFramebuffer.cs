// SAFETY MODULE: the VideoCore firmware framebuffer for the Mono tier (task 0026): one mailbox exchange to allocate it,
// a mapping of it, and copies of the managed canvas into that mapping.
// Preconditions: all checked by Open before anything is mapped: an arm64 process on a board whose confstr(_CS_MACHINE)
// starts "RaspberryPi4" (BCM2711: the mailbox at 0xfe00b880, the property channel 8, bus addresses masked with
// 0x3FFFFFFF); no drm-rpi5 in this boot (/dev/dri absent); this process holds the system-wide lockf lock on
// /var/run/qclr-display.lock (root-only directory, opened O_NOFOLLOW: one Display at a time across processes; the mbox-bcm2711 CLI doesn't take it, so don't run
// it while a Display is open). Root is needed for the physical mappings (EPERM otherwise, as a DisplayException).
// Invariants: Validate accepts only 0 < width, height <= 8192, depth 32, pitch a multiple of 4 with width × 4 <= pitch
// and pitch × height <= the allocated size, and the buffer inside the first 1 GB (all in long), so Copy's writes (Height rows of Width × 4 bytes, Pitch apart)
// stay inside the mapping; Copy and Dispose hold the instance lock, so no copy runs after the unmap.
// Tests: tests/QClr.Debug.Tests/ScreenCanvasTests.cs:FramebufferValidate_AcceptsTheFirmwaresAnswer,
// tests/QClr.Debug.Tests/ScreenCanvasTests.cs:FramebufferValidate_RejectsHostileAnswers,
// tools/qclr_screen_test.py:hello_draws, tools/qclr_screen_test.py:second_process_refused
// Mitigations: every mailbox wait has a 1 s deadline, and other processes' answers can extend the answer loop to 2 s
// (3 s worst case in all); a firmware answer is used only if
// the response code, each tag's response bit and Validate check out; after the doorbell, a message page the firmware
// hasn't answered is leaked rather than freed (it may still write there); every other mapping and descriptor is
// released on each failure path and by Dispose, once.
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace QClr.PiHw.Framebuffer
{
    /// <summary>The firmware framebuffer behind <see cref="Display"/>, for Mono, over libc.</summary>
    internal sealed class NativeFramebuffer : IDisposable
    {
        #region Constructors

        private NativeFramebuffer(Mapping mapping, Geometry geometry, int lockFd)
        {
            this.mapping = mapping;
            this.lockFd = lockFd;
            Width = geometry.Width;
            Height = geometry.Height;
            Pitch = geometry.Pitch;
            SwapRedBlue = geometry.SwapRedBlue;
        }

        #endregion

        #region Properties

        public int Width { get; }

        public int Height { get; }

        /// <summary>Bytes from one row to the next.</summary>
        public int Pitch { get; }

        /// <summary>true when the firmware stores red in the low byte.</summary>
        public bool SwapRedBlue { get; }

        /// <summary>true when the framebuffer is mapped as normal non-cacheable memory, false for device memory.</summary>
        public bool WriteCombined => mapping.WriteCombined;

        #endregion

        #region Methods

        /// <summary>Allocates (or re-takes) the firmware framebuffer; width and height 0 keep the boot size.</summary>
        public static NativeFramebuffer Open(int width, int height)
        {
            CheckBoard();
            if (Directory.Exists("/dev/dri"))
                throw new InvalidOperationException(
                    "drm-rpi5 is running or ran in this boot (/dev/dri exists); the firmware framebuffer needs a fresh boot without it");

            int lockFd = TakeLock();
            IntPtr registers = IntPtr.Zero, message = IntPtr.Zero;
            bool unanswered = false;
            try
            {
                // SAFETY: maps RegisterBytes of the mailbox's device registers (CheckBoard: a BCM2711); only constant
                // offsets below RegisterBytes are touched, and the mapping is released in finally.
                registers = Libc.mmap_device_memory(IntPtr.Zero, (nuint)RegisterBytes, ProtReadWriteNocache, 0, MailboxBase);
                if (registers == MapFailed)
                {
                    registers = IntPtr.Zero;
                    throw Failure("mmap_device_memory (mailbox)");
                }
                message = MapMessageBuffer(out uint messagePhysical);

                if (width == 0)
                {
                    // the size the firmware set up at boot: get physical width/height
                    int[] query = { 0, 0, TagGetPhysicalSize, 8, 0, 0, 0, 0 };
                    Exchange(registers, message, messagePhysical, query, ref unanswered);
                    CheckTag(query, 2, 8, "get size");
                    width = query[5];
                    height = query[6];
                    if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide)
                        throw new DisplayException("mailbox", 0, "the firmware has no display size (" + width + "x" + height + ")");
                }

                int[] request = Request(width, height);
                Exchange(registers, message, messagePhysical, request, ref unanswered);
                Geometry geometry = Validate(request);
                var framebuffer = new NativeFramebuffer(Map(geometry.Bus, geometry.Bytes), geometry, lockFd);
                lockFd = -1;   // owned by the framebuffer now
                return framebuffer;
            }
            finally
            {
                // SAFETY: each mapping is released once, with the length it was mapped with; nothing keeps them. A message
                // page the firmware hasn't answered after the doorbell is leaked instead: it may still write its reply.
                if (message != IntPtr.Zero && !unanswered)
                    Libc.munmap(message, (nuint)MessageBytes);
                if (registers != IntPtr.Zero)
                    Libc.munmap_device_memory(registers, (nuint)RegisterBytes);
                // SAFETY: closes the lock descriptor once (releasing the lock) unless the framebuffer took it.
                if (lockFd >= 0)
                    Libc.close(lockFd);
            }
        }

        /// <summary>Copies pixels (Width × Height, row by row) to the framebuffer.</summary>
        public void Copy(int[] pixels)
        {
            if (pixels == null || pixels.Length != (long)Width * Height)
                throw new ArgumentException("pixels must be Width × Height");
            lock (gate)
            {
                if (mapping.Address == IntPtr.Zero)
                    throw new ObjectDisposedException("NativeFramebuffer");
                if (Pitch == Width * 4)
                {
                    // SAFETY: Width × Height × 4 bytes into the mapping, which Validate checked is at least Pitch × Height
                    // bytes; the lock keeps Dispose from unmapping it meanwhile.
                    Marshal.Copy(pixels, 0, mapping.Address, pixels.Length);
                    return;
                }
                for (int row = 0; row < Height; row++)
                {
                    // SAFETY: row < Height, so the row's Width × 4 bytes start at row × Pitch and end inside Pitch × Height
                    // (Validate); the lock keeps Dispose from unmapping it meanwhile.
                    Marshal.Copy(pixels, row * Width, mapping.Address + (nint)row * Pitch, Width);
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (mapping.Address == IntPtr.Zero)
                    return;
                // SAFETY: the framebuffer mapping is released once (Address is cleared) with its own length, under the
                // lock Copy holds; the firmware buffer itself stays allocated, so the screen keeps the last picture.
                Libc.munmap(mapping.Base, mapping.Length);
                mapping = default(Mapping);
                // SAFETY: closes the lock descriptor once, releasing the system-wide lock.
                Libc.close(lockFd);
            }
        }

        /// <summary>
        /// The geometry in a firmware answer to <see cref="Request"/>, or a DisplayException if any tag wasn't answered or
        /// the sizes aren't safe to copy Width × Height pixels into.
        /// </summary>
        internal static Geometry Validate(int[] answer)
        {
            if (answer == null || answer.Length != RequestWords)
                throw new DisplayException("mailbox", 0, "not an answer to the framebuffer request");
            CheckTag(answer, 2, 8, "set physical size");
            CheckTag(answer, 7, 8, "set virtual size");
            CheckTag(answer, 12, 8, "set virtual offset");
            CheckTag(answer, 17, 4, "set depth");
            CheckTag(answer, 21, 4, "set pixel order");
            CheckTag(answer, 25, 8, "allocate");
            CheckTag(answer, 30, 4, "get pitch");

            int width = answer[10], height = answer[11], depth = answer[20], order = answer[24], pitch = answer[33];
            uint bus = unchecked((uint)answer[28]), bytes = unchecked((uint)answer[29]);
            if (depth != 32 || width <= 0 || height <= 0 || width > MaxSide || height > MaxSide || pitch <= 0 || pitch % 4 != 0 ||
                pitch < (long)width * 4 || (long)pitch * height > bytes || (bus & 0x3FFFFFFFu) == 0 ||
                (long)(bus & 0x3FFFFFFFu) + bytes > 0x40000000L)
            {
                throw new DisplayException("mailbox", 0, "unusable framebuffer: " + width + "x" + height + " depth " + depth +
                                           " pitch " + pitch + " size " + bytes + " bus 0x" + bus.ToString("x8"));
            }
            return new Geometry(width, height, pitch, bus & 0x3FFFFFFFu, bytes, order == 1);
        }

        /// <summary>The allocation request: physical and virtual size, offset 0, 32 bpp, RGB order, a buffer, its pitch.</summary>
        internal static int[] Request(int width, int height) => new[]
        {
            0, 0,
            TagSetPhysicalSize, 8, 0, width, height,   // 2
            TagSetVirtualSize, 8, 0, width, height,    // 7
            TagSetVirtualOffset, 8, 0, 0, 0,           // 12
            TagSetDepth, 4, 0, 32,                     // 17
            TagSetPixelOrder, 4, 0, 1,                 // 21
            TagAllocate, 8, 0, 16, 0,                  // 25
            TagGetPitch, 4, 0, 0,                      // 30
            0,                                         // 34
        };

        // the board must be a Pi 4 before any physical address is mapped
        private static void CheckBoard()
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
                throw new InvalidOperationException("the firmware framebuffer needs a Raspberry Pi 4 (arm64)");
            var name = new byte[64];
            // SAFETY: confstr writes at most name.Length bytes, NUL included, into the pinned array.
            nuint length = Libc.confstr(_CS_MACHINE, name, (nuint)name.Length);
            int end = Array.IndexOf(name, (byte)0);
            string machine = length == 0 || end < 0 ? "" : System.Text.Encoding.ASCII.GetString(name, 0, end);
            if (!machine.StartsWith("RaspberryPi4", StringComparison.Ordinal))
                throw new InvalidOperationException("the firmware framebuffer needs a Raspberry Pi 4, not '" + machine + "'");
        }

        // the system-wide lock: lockf on a file, released by the OS if this process dies
        private static int TakeLock()
        {
            // SAFETY: the path is a marshalled copy; the descriptor is closed on every failure path below, or owned by
            // the NativeFramebuffer, which closes it once in Dispose.
            int fd = Libc.open(LockPath, O_RDWR | O_CREAT | O_NOFOLLOW | O_CLOEXEC, 0x180);   // 0600
            if (fd < 0)
                throw Failure("open " + LockPath);
            // SAFETY: lockf only takes the descriptor and values.
            if (Libc.lockf(fd, F_TLOCK, 0) != 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                // SAFETY: closes the descriptor opened above, once.
                Libc.close(fd);
                throw errno == EAGAIN || errno == EACCES
                    ? new InvalidOperationException("another process has the display (" + LockPath + ")")
                    : new DisplayException("lockf " + LockPath, errno, "failed");
            }
            return fd;
        }

        // Maps the framebuffer as normal non-cacheable memory (write-combining: tolerates unaligned stores, faster), or
        // falls back to device memory if the kernel refuses.
        private static Mapping Map(uint physical, uint bytes)
        {
            ulong pageBase = physical & ~0xFFFu;
            uint skew = physical - (uint)pageBase;
            nuint length = (nuint)(((ulong)skew + bytes + 0xFFF) & ~0xFFFUL);
            // SAFETY: SHM_ANON is the (char *)-1 sentinel; the descriptor is closed below on every path.
            int fd = Libc.shm_open(new IntPtr(-1), O_RDWR | O_CREAT, 0x180);
            if (fd >= 0)
            {
                try
                {
                    // SAFETY: describes exactly the page-rounded physical range of the firmware's buffer to the new object,
                    // which is then mapped with that length and released by Dispose with it.
                    if (Libc.shm_ctl_special(fd, SHMCTL_PHYS, pageBase, length, ARM_SHMCTL_NC) == 0)
                    {
                        // SAFETY: maps the object just described, with its length; Dispose unmaps it once.
                        IntPtr map = Libc.mmap(IntPtr.Zero, length, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
                        if (map != MapFailed)
                            return new Mapping(map, length, map + (nint)skew, true);
                    }
                }
                finally
                {
                    // SAFETY: closes the shared-memory descriptor once; the mapping doesn't need it.
                    Libc.close(fd);
                }
            }
            // SAFETY: the device-memory fallback maps exactly the firmware's bytes; Dispose unmaps them once.
            IntPtr device = Libc.mmap_device_memory(IntPtr.Zero, bytes, ProtReadWriteNocache, 0, physical);
            if (device == MapFailed)
                throw Failure("mmap_device_memory (framebuffer)");
            return new Mapping(device, bytes, device, false);
        }

        // An uncached, physically contiguous page below 1 GB (the firmware takes a 32-bit address) for the message.
        private static IntPtr MapMessageBuffer(out uint physical)
        {
            // SAFETY: the name is a marshalled copy; the descriptor is closed below on every path.
            int fd = Libc.posix_typed_mem_open("/sysram&below1G", O_RDWR, POSIX_TYPED_MEM_ALLOCATE_CONTIG);
            if (fd < 0)
                throw Failure("posix_typed_mem_open");
            IntPtr page;
            try
            {
                // SAFETY: a fresh MessageBytes mapping of typed memory; released by the caller or below on failure.
                page = Libc.mmap(IntPtr.Zero, (nuint)MessageBytes, ProtReadWriteNocache, MAP_SHARED, fd, 0);
                if (page == MapFailed)
                    throw Failure("mmap (message)");
            }
            finally
            {
                // SAFETY: closes the descriptor opened above, once; the mapping doesn't need it.
                Libc.close(fd);
            }
            // SAFETY: mem_offset writes one off_t and one size_t into the locals passed by reference.
            if (Libc.mem_offset(page, NOFD, 1, out long offset, out _) != 0)
            {
                DisplayException failure = Failure("mem_offset");
                // SAFETY: releases the page mapped above, once, before throwing.
                Libc.munmap(page, (nuint)MessageBytes);
                throw failure;
            }
            if (offset <= 0 || offset > 0x3FFFFFF0L || (offset & 0xF) != 0)
            {
                // SAFETY: releases the page mapped above, once, before throwing.
                Libc.munmap(page, (nuint)MessageBytes);
                throw new DisplayException("mem_offset", 0, "message buffer at 0x" + offset.ToString("x") + " isn't usable");
            }
            // as QNX's own mbox-bcm2711, the ARM physical address goes to the firmware as is
            physical = (uint)offset;
            return page;
        }

        // Writes words into the message buffer, rings the property channel, waits for the firmware's answer and copies
        // it back into words. unanswered is true from the doorbell until the matching answer arrives.
        private static void Exchange(IntPtr registers, IntPtr message, uint physical, int[] words, ref bool unanswered)
        {
            if (words.Length * 4 > MessageBytes)
                throw new ArgumentException("message too long");
            words[0] = words.Length * 4;
            words[1] = 0;
            // SAFETY: words.Length × 4 ≤ MessageBytes (checked above).
            Marshal.Copy(words, 0, message, words.Length);

            WaitFor(registers, ToVcStatus, Full, "mailbox full");
            // orders the CPU's writes to the message before the doorbell (as the BSP's own C code relies on: both
            // mappings are uncached)
            Interlocked.MemoryBarrier();
            unanswered = true;
            // SAFETY: ToVcWrite is a register offset below RegisterBytes.
            Marshal.WriteInt32(registers, ToVcWrite, unchecked((int)((physical & ~0xFu) | PropertyChannel)));
            long deadline = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency;
            while (true)
            {
                WaitFor(registers, FromVcStatus, Empty, "no answer from the firmware");
                // SAFETY: FromVcRead is a register offset below RegisterBytes.
                int answer = Marshal.ReadInt32(registers, FromVcRead);
                if ((answer & 0xF) == PropertyChannel && (uint)(answer & ~0xF) == (physical & ~0xFu))
                    break;
                if (Stopwatch.GetTimestamp() > deadline)
                    throw new DisplayException("mailbox", 0, "no answer from the firmware (other answers only)");
            }
            unanswered = false;
            Interlocked.MemoryBarrier();
            // SAFETY: reads back the same words.Length × 4 bytes written above (≤ MessageBytes).
            Marshal.Copy(message, words, 0, words.Length);
            if (words[1] != unchecked((int)0x80000000))
                throw new DisplayException("mailbox", 0, "the firmware answered 0x" + words[1].ToString("x8"));
        }

        // A tag answered: its response bit is set and it returned at least expected bytes.
        private static void CheckTag(int[] answer, int tagWord, int expected, string what)
        {
            int status = answer[tagWord + 2];
            if ((status & unchecked((int)0x80000000)) == 0 || (status & 0x7FFFFFFF) < expected)
                throw new DisplayException("mailbox", 0, "the firmware didn't answer '" + what + "' (0x" + status.ToString("x8") + ")");
        }

        // waits up to 1 s for the status register's bit to clear
        private static void WaitFor(IntPtr registers, int statusOffset, int bit, string what)
        {
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            while (true)
            {
                // SAFETY: statusOffset is a register offset below RegisterBytes.
                if ((Marshal.ReadInt32(registers, statusOffset) & bit) == 0)
                    return;
                if (Stopwatch.GetTimestamp() > deadline)
                    throw new DisplayException("mailbox", 0, what);
                Thread.Sleep(1);
            }
        }

        private static DisplayException Failure(string call) => new DisplayException(call, Marshal.GetLastPInvokeError(), "failed");

        #endregion

        #region Fields

        internal const int MaxSide = 8192;
        internal const int RequestWords = 35;

        private const uint MailboxBase = 0xfe00b880;
        private const int RegisterBytes = 0x40;
        private const int MessageBytes = 4096;
        private const int FromVcRead = 0x00, FromVcStatus = 0x18, ToVcWrite = 0x20, ToVcStatus = 0x38;
        private const int Full = unchecked((int)0x80000000), Empty = 0x40000000;
        private const uint PropertyChannel = 8;
        // a root-only directory (root:root 755 on the Pi image), so no other user can create or hold the lock
        private const string LockPath = "/var/run/qclr-display.lock";

        private const int TagGetPhysicalSize = 0x40003;
        private const int TagSetPhysicalSize = 0x48003;
        private const int TagSetVirtualSize = 0x48004;
        private const int TagSetVirtualOffset = 0x48009;
        private const int TagSetDepth = 0x48005;
        private const int TagSetPixelOrder = 0x48006;
        private const int TagAllocate = 0x40001;
        private const int TagGetPitch = 0x40008;

        // <fcntl.h>, <sys/mman.h>, <unistd.h>, <confname.h>, <aarch64/mmu.h>, <errno.h> (QNX 8)
        private const int O_RDWR = 2, O_CREAT = 0x100, O_NOFOLLOW = 0x1000, O_CLOEXEC = 0x2000;
        private const int MAP_SHARED = 0x1;
        private const int PROT_READ = 0x100, PROT_WRITE = 0x200, PROT_NOCACHE = 0x800;
        private const int ProtReadWriteNocache = PROT_READ | PROT_WRITE | PROT_NOCACHE;
        private const int POSIX_TYPED_MEM_ALLOCATE_CONTIG = 0x2;
        private const int SHMCTL_PHYS = 0x2;
        private const uint ARM_SHMCTL_NC = 0x40;
        private const int NOFD = -1;
        private const int F_TLOCK = 2;
        private const int _CS_MACHINE = 5;
        private const int EACCES = 13, EAGAIN = 11;
        private static readonly IntPtr MapFailed = new IntPtr(-1);

        private readonly object gate = new object();
        private readonly int lockFd;
        private Mapping mapping;

        #endregion

        #region Child types

        /// <summary>A checked firmware answer: the geometry and where the buffer is (ARM physical address).</summary>
        internal readonly struct Geometry
        {
            public Geometry(int width, int height, int pitch, uint bus, uint bytes, bool swapRedBlue)
            {
                Width = width;
                Height = height;
                Pitch = pitch;
                Bus = bus;
                Bytes = bytes;
                SwapRedBlue = swapRedBlue;
            }

            public int Width { get; }
            public int Height { get; }
            public int Pitch { get; }
            public uint Bus { get; }
            public uint Bytes { get; }
            public bool SwapRedBlue { get; }
        }

        // a mapping: what to unmap (Base, Length) and where the buffer starts (Address)
        private readonly struct Mapping
        {
            public Mapping(IntPtr @base, nuint length, IntPtr address, bool writeCombined)
            {
                Base = @base;
                Length = length;
                Address = address;
                WriteCombined = writeCombined;
            }

            public IntPtr Base { get; }
            public nuint Length { get; }
            public IntPtr Address { get; }
            public bool WriteCombined { get; }
        }

        // SAFETY: each import takes values and the caller's own pointers, arrays or out locals: the mappings are created
        // and released only in this file, with matching lengths; mem_offset writes one off_t and one size_t; confstr
        // writes at most len bytes into the pinned array; strings are marshalled NUL-terminated copies.
        private static class Libc
        {
            private const string Lib = "libc";

            [DllImport(Lib, SetLastError = true)]
            internal static extern IntPtr mmap_device_memory(IntPtr addr, nuint length, int prot, int flags, ulong physical);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int munmap_device_memory(IntPtr addr, nuint length);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int posix_typed_mem_open([MarshalAs(UnmanagedType.LPUTF8Str)] string name, int oflag, int tflag);

            [DllImport(Lib, SetLastError = true)]
            internal static extern IntPtr mmap(IntPtr addr, nuint length, int prot, int flags, int fd, long offset);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int munmap(IntPtr addr, nuint length);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int mem_offset(IntPtr addr, int fd, nuint length, out long offset, out nuint contiguous);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int shm_open(IntPtr path, int oflag, int mode);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int shm_ctl_special(int fd, int flags, ulong physical, ulong size, uint special);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int lockf(int fd, int function, long size);

            [DllImport(Lib, SetLastError = true)]
            internal static extern nuint confstr(int name, byte[] buffer, nuint length);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int close(int fd);
        }

        #endregion
    }
}
