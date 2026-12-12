// SAFETY MODULE: a sealed POSIX shared-memory object this process creates, mapped once and never unmapped, as a
// bounds-checked Span and checked 32-bit accessors (task 0023).
// Preconditions: the mapping is exactly Size bytes of an object sealed against resizing (Create fails otherwise); the
// name buffer is NameMax + 1 bytes and the name is checked against NameMax.
// Tests: tests/vision/VisionChecks:shm_create, tests/vision/VisionChecks:shm_creator_resize_refused,
// tests/vision/VisionChecks:shm_name_max, tests/vision/VisionChecks:shm_copy_agrees
// Mitigations: sealing stops another process shrinking the object under the mapping (a SIGBUS otherwise); an offset
// outside the mapping or misaligned fails fast (ReasonArgument).
using System;
using System.Runtime.InteropServices;
using Internal.Runtime.CompilerHelpers;

namespace QClr.Rt.Qnx
{
    /// <summary>
    /// A named POSIX shared-memory object this process creates (task 0023), mapped read-write and sealed so no process
    /// can resize it, the creator included (<see cref="Create"/> fails if it can't be sealed). The mapping is never
    /// unmapped, so <see cref="Bytes"/> stays valid for the process's life and copies of the struct agree. Other
    /// processes open it read-only by name (<c>/dev/shmem/&lt;name&gt;</c>). Results are errno values, 0 on success.
    /// </summary>
    // SAFETY: the pointer comes from a successful mmap of exactly Size bytes of an object sealed against resizing
    // (checked to hold at least Size bytes once sealed), so no process can shrink it under us; it is never unmapped.
    // Bytes spans exactly that range, and the 32-bit accessors check offset and alignment against Size before touching
    // it. Nearly every member uses the pointer, so the whole type is the unsafe module.
    public unsafe struct SharedMemory
    {
        #region Properties

        /// <summary>Whether this came from a successful <see cref="Create"/>.</summary>
        public readonly bool IsOpen => pointer != null;

        /// <summary>Bytes mapped (0 for the default value).</summary>
        public readonly int Size => size;

        /// <summary>The whole mapping (empty for the default value).</summary>
        public readonly Span<byte> Bytes => new Span<byte>(pointer, size);

        #endregion

        #region Methods

        /// <summary>
        /// Creates <paramref name="name"/> (a leading '/', then printable ASCII, at most <see cref="NameMax"/>
        /// characters) with <paramref name="size"/> zeroed bytes, mode 0644: removes any stale object of that name,
        /// creates it exclusively, sizes it, seals it against resizing and maps it.
        /// EINVAL for a bad name or size, ENAMETOOLONG past <see cref="NameMax"/>, else the failing call's errno (nothing
        /// is left behind).
        /// </summary>
        [Allocates]
        public static int Create(string name, int size, out SharedMemory memory)
        {
            memory = default;
            if (size <= 0)
            {
                return Libc.EINVAL;
            }

            byte* text = stackalloc byte[NameMax + 1];
            int error = CopyName(name, text);
            if (error != 0)
            {
                return error;
            }

            ShmUnlink(text);
            int fd = ShmOpen(text, Libc.OpenReadWrite | OpenCreate | OpenExclusive, Libc.FileMode644);
            if (fd < 0)
            {
                return Libc.Errno();
            }

            if (FTruncate(fd, size) != 0 || ShmCtl(fd, ShmctlSeal, 0, 0) != 0)
            {
                return Abandon(fd, text);
            }

            // Sealed now, but a process with our uid could have shrunk it between ftruncate and the seal: a mapping past
            // the object's end would SIGBUS. Check what was sealed holds the mapping (only a smaller object is a danger,
            // and the reported size may be rounded up).
            long sealedSize = FdSize(fd);
            if (sealedSize < size)
            {
                Libc.Close(fd);
                ShmUnlink(text);
                return sealedSize < 0 ? (int)-sealedSize : Libc.EIO;
            }

            void* mapped = Libc.Map(null, (nuint)size, Libc.ProtRead | Libc.ProtWrite, Libc.MapShared, fd, 0);
            if ((nint)mapped == Libc.MapFailed)
            {
                return Abandon(fd, text);
            }

            Libc.Close(fd);
            memory = new SharedMemory { pointer = (byte*)mapped, size = size };
            return 0;
        }

        /// <summary>Removes <paramref name="name"/> (mappings stay valid). Errno; ENOENT if there's none.</summary>
        [Allocates]
        public static int Unlink(string name)
        {
            byte* text = stackalloc byte[NameMax + 1];
            int error = CopyName(name, text);
            if (error != 0)
            {
                return error;
            }

            return ShmUnlink(text) == 0 ? 0 : Libc.Errno();
        }

        /// <summary>
        /// One aligned 32-bit store at <paramref name="offset"/>, never split, merged or moved by the compiler. Fails
        /// fast on an offset outside the mapping or not a multiple of 4. No barrier: see <see cref="Barrier"/>.
        /// </summary>
        public readonly void WriteUInt32(int offset, uint value) => Libc.Write32(Word(offset), value);

        /// <summary>One aligned 32-bit load at <paramref name="offset"/>; checked as <see cref="WriteUInt32"/>.</summary>
        public readonly uint ReadUInt32(int offset) => Libc.Read32(Word(offset));

        /// <summary>A full memory barrier: every access before it is visible to other processes before any after it.</summary>
        public static void Barrier() => Libc.MemoryBarrier();

        private readonly uint* Word(int offset)
        {
            if (offset < 0 || offset > size - 4 || (offset & 3) != 0)
            {
                ThrowHelpers.ThrowArgumentOutOfRangeException();
            }

            return (uint*)(pointer + offset);
        }

        private static int CopyName(string name, byte* text)
        {
            if (name == null || name.Length < 2 || name[0] != '/')
            {
                return Libc.EINVAL;
            }

            if (name.Length > NameMax)
            {
                return ENAMETOOLONG;
            }

            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c < ' ' || c > '~')
                {
                    return Libc.EINVAL;
                }

                text[i] = (byte)c;
            }

            text[name.Length] = 0;
            return 0;
        }

        // the errno of the call that just failed, after closing and removing the half-made object
        private static int Abandon(int fd, byte* name)
        {
            int error = Libc.Errno();
            Libc.Close(fd);
            ShmUnlink(name);
            return error;
        }

        [Allocates]
        [DllImport("libc", EntryPoint = "shm_open")]
        private static extern int ShmOpen(byte* name, int flags, int mode);

        [Allocates]
        [DllImport("libc", EntryPoint = "shm_unlink")]
        private static extern int ShmUnlink(byte* name);

        [Allocates]
        [DllImport("libc", EntryPoint = "shm_ctl")]
        private static extern int ShmCtl(int fd, int flags, ulong physical, ulong size);

        // fstat's st_size, or -errno (native/qclr_rt.c, which keeps struct stat's layout the SDP's)
        [DllImport("libc", EntryPoint = "qclr_rt_fd_size")]
        private static extern long FdSize(int fd);

        // on a shared-memory object, ftruncate is what allocates its memory
        [Allocates]
        [DllImport("libc", EntryPoint = "ftruncate")]
        private static extern int FTruncate(int fd, long length);

        #endregion

        #region Fields

        /// <summary>Name characters, the leading '/' included.</summary>
        public const int NameMax = 127;

        public const int ENAMETOOLONG = 78;

        private const int OpenCreate = 0x100;
        private const int OpenExclusive = 0x400;
        private const int ShmctlSeal = 4;

        private byte* pointer;
        private int size;

        #endregion
    }
}
