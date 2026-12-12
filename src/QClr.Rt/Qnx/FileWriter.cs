// SAFETY MODULE: writing files without unsafe code: a handle (slot and generation) into a static descriptor table, so
// copies of the struct can't write to a descriptor the process has reused (task 0022).
// Preconditions: paths are checked against PathMax before being copied into the PathMax-byte stackalloc; the slot comes
// from handle & (Slots - 1), so the fixed buffers are never indexed out of range.
// Tests: tests/uvc/UvcChecks:file_create, tests/uvc/UvcChecks:file_reuse_stale_copy, tests/uvc/UvcChecks:file_path_max,
// tests/uvc/UvcChecks:file_slots_full
// Mitigations: a stale or forged handle gets EBADF; a slot whose generation would wrap is retired.
using System;

namespace QClr.Rt.Qnx
{
    /// <summary>
    /// A file opened for writing (created, or truncated, with mode 0644), so programs write files without unsafe code
    /// (task 0022). A handle into a small static table (a slot and a generation), so copies agree: after any copy's
    /// <see cref="Dispose"/> the others get EBADF instead of writing to a descriptor the process has reused. Results
    /// are errno values, 0 on success. Single-threaded, as Tier 0 is.
    /// </summary>
    public struct FileWriter : IDisposable
    {
        #region Properties

        public readonly bool IsOpen => Slot(handle) >= 0;

        #endregion

        #region Methods

        /// <summary>
        /// Creates or truncates <paramref name="path"/> (ASCII). ENAMETOOLONG from <see cref="PathMax"/> characters on,
        /// EINVAL for a NUL or non-ASCII character, EMFILE when all <see cref="Slots"/> writers are open, else creat()'s
        /// errno.
        /// </summary>
        // SAFETY: path is shorter than PathMax (checked), and CopyCString writes it and its terminator within the
        // PathMax-byte stackalloc.
        [Allocates]
        public static unsafe int Create(string path, out FileWriter writer)
        {
            writer = default;
            if (path == null)
            {
                return Libc.EINVAL;
            }

            if (path.Length >= PathMax)
            {
                return ENAMETOOLONG;
            }

            byte* name = stackalloc byte[PathMax];
            return Libc.CopyCString(path, name, PathMax) ? Open(name, out writer) : Libc.EINVAL;
        }

        /// <summary>As <see cref="Create(string, out FileWriter)"/>, for a path's bytes (a program argument, say).</summary>
        // SAFETY: path.Length < PathMax (checked), so the copy (indexes below path.Length) and the terminator at
        // path.Length stay within the PathMax-byte stackalloc.
        [Allocates]
        public static unsafe int Create(ReadOnlySpan<byte> path, out FileWriter writer)
        {
            writer = default;
            if (path.Length >= PathMax)
            {
                return ENAMETOOLONG;
            }

            byte* name = stackalloc byte[PathMax];
            for (int i = 0; i < path.Length; i++)
            {
                if (path[i] == 0 || path[i] > 0x7F)
                {
                    return Libc.EINVAL;
                }

                name[i] = path[i];
            }

            name[path.Length] = 0;
            return Open(name, out writer);
        }

        /// <summary>Writes all of <paramref name="data"/>, looping over short writes and EINTR.</summary>
        // SAFETY: write() gets the fixed span's pointer at done < data.Length with the bytes left; the slot comes from a
        // live handle (Slot), so table.Fds[slot] is in range.
        public readonly unsafe int Write(ReadOnlySpan<byte> data)
        {
            int slot = Slot(handle);
            if (slot < 0)
            {
                return EBADF;
            }

            fixed (byte* start = data)
            {
                int done = 0;
                while (done < data.Length)
                {
                    nint written = Libc.Write(table.Fds[slot] - 1, start + done, (nuint)(data.Length - done));
                    if (written < 0)
                    {
                        int error = Libc.Errno();
                        if (error != EINTR)
                        {
                            return error;
                        }
                    }
                    else if (written == 0)
                    {
                        return Libc.EIO;
                    }
                    else
                    {
                        done += (int)written;
                    }
                }
            }

            return 0;
        }

        /// <summary>Writes a string literal's characters (ASCII; others become '?'), as <see cref="Runtime.Write(string)"/>.</summary>
        public readonly int Write(string text)
        {
            if (text == null)
            {
                return Libc.EINVAL;
            }

            Span<byte> buffer = stackalloc byte[128];
            for (int start = 0; start < text.Length; start += buffer.Length)
            {
                int count = Math.Min(buffer.Length, text.Length - start);
                for (int i = 0; i < count; i++)
                {
                    char c = text[start + i];
                    buffer[i] = c < 128 ? (byte)c : (byte)'?';
                }

                int error = Write(buffer.Slice(0, count));
                if (error != 0)
                {
                    return error;
                }
            }

            return 0;
        }

        /// <summary>Writes <paramref name="value"/> in decimal (a '-' for negatives), with no string operations.</summary>
        public readonly int WriteDecimal(long value)
        {
            Span<byte> digits = stackalloc byte[20];
            int at = digits.Length;
            ulong magnitude = value < 0 ? (ulong)(-(value + 1)) + 1 : (ulong)value;
            do
            {
                digits[--at] = (byte)('0' + (int)(magnitude % 10));
                magnitude /= 10;
            }
            while (magnitude != 0);

            if (value < 0)
            {
                digits[--at] = (byte)'-';
            }

            return Write(digits.Slice(at));
        }

        /// <summary>Closes the file: close()'s errno, or EBADF if this or another copy already did.</summary>
        // SAFETY: the slot comes from a live handle (Slot: masked to the table's size), so the fixed buffers are indexed
        // in range.
        [Allocates]
        public unsafe int Close()
        {
            int slot = Slot(handle);
            handle = 0;
            if (slot < 0)
            {
                return EBADF;
            }

            int fd = table.Fds[slot] - 1;
            table.Fds[slot] = 0;
            table.Generations[slot]++;
            return Libc.Close(fd) == 0 ? 0 : Libc.Errno();
        }

        [Allocates]
        public void Dispose() => Close();

        // SAFETY: name is a NUL-terminated path in the caller's PathMax buffer; the table is indexed below Slots.
        private static unsafe int Open(byte* name, out FileWriter writer)
        {
            writer = default;
            int slot = -1;
            for (int i = 0; i < Slots; i++)
            {
                if (table.Fds[i] == 0 && table.Generations[i] < MaxGeneration - 1)
                {
                    slot = i;
                    break;
                }
            }

            if (slot < 0)
            {
                return EMFILE;
            }

            int fd = Libc.Create(name, Libc.FileMode644);
            if (fd < 0)
            {
                return Libc.Errno();
            }

            table.Fds[slot] = fd + 1;
            writer = new FileWriter { handle = (table.Generations[slot] + 1) << SlotBits | slot };
            return 0;
        }

        // the slot of a live handle, or -1 (a stale copy, the default value, or a forged number)
        // SAFETY: slot is masked to Slots - 1, so the fixed buffers are indexed in range.
        private static unsafe int Slot(int handle)
        {
            int slot = handle & (Slots - 1);
            int generation = (handle >> SlotBits) - 1;
            return handle > 0 && table.Fds[slot] != 0 && table.Generations[slot] == generation ? slot : -1;
        }

        #endregion

        #region Fields

        /// <summary>Path bytes, the terminator included (QNX's PATH_MAX).</summary>
        public const int PathMax = 1024;

        /// <summary>Writers open at once.</summary>
        public const int Slots = 1 << SlotBits;

        public const int EINTR = 4;
        public const int EBADF = 9;
        public const int EMFILE = 24;
        public const int ENAMETOOLONG = 78;

        private const int SlotBits = 3;

        // a slot whose generation would wrap past the int's sign is retired, never reused
        private const int MaxGeneration = int.MaxValue >> SlotBits;

        // zero-initialized (.bss, no static constructor): all slots free
        private static Table table;

        private int handle;

        #endregion

        #region Child types

        // Fds holds descriptor + 1 (0: free); a handle carries generation + 1, so it's never 0 (the default is closed)
        // SAFETY: two fixed int buffers of Slots elements, indexed only with masked or loop-bounded slots.
        private unsafe struct Table
        {
            public fixed int Fds[Slots];
            public fixed int Generations[Slots];
        }

        #endregion
    }
}
