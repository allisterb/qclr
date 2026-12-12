// SAFETY MODULE: the process boundary: main()'s arguments, stdout, exit and fail-fast, over libc and the native layer
// (native/qclr_rt.c).
// Preconditions: argv holds argc NUL-terminated strings for the process's life (set once at start-up); every write
// passes a span's own pointer and length.
// Tests: tools/qclr_tier0_test.py:hello, tools/qclr_tier0_test.py:hello-fail, tools/qclr_tier0_test.py:samples_arg
// Mitigations: Fail never returns and exits non-zero (a reason outside 1-255 becomes 255); Argument checks its index.
using System;
using System.Runtime.InteropServices;

namespace QClr.Rt
{
    /// <summary>
    /// The process: arguments, output, exit and fail-fast. Tier 0 has no exceptions: an unexpected state stops the
    /// process with a reason code (as its exit status) and a message on stderr, for a supervisor to act on.
    /// </summary>
    public static class Runtime
    {
        #region Properties

        /// <summary>Arguments, the program's name included (argv[0]).</summary>
        public static int ArgumentCount => argumentCount;

        #endregion

        #region Methods

        /// <summary>Argument <paramref name="index"/> as its bytes (no terminator).</summary>
        // SAFETY: arguments[index] is read only after the index is checked against argumentCount; argv's strings are
        // NUL-terminated and live for the process, so strlen and the span stay within one.
        public static unsafe ReadOnlySpan<byte> Argument(int index)
        {
            if ((uint)index >= (uint)argumentCount)
            {
                Internal.Runtime.CompilerHelpers.ThrowHelpers.ThrowArgumentOutOfRangeException();
            }

            byte* text = arguments[index];
            return new ReadOnlySpan<byte>(text, (int)Native.Strlen(text));
        }

        /// <summary>
        /// Stops the process now with <paramref name="reason"/> as its exit status (1-255; any other value exits 255).
        /// Never returns.
        /// </summary>
        // SAFETY: the fixed string's own pointer and length (a null message: a null pointer and length 0); qclr_rt_fail
        // reads at most that many characters and never returns.
        public static unsafe void Fail(int reason, string message)
        {
            fixed (char* text = message)
            {
                Native.Fail(reason, text, message == null ? 0 : message.Length);
            }
        }

        /// <summary>Ends the process with <paramref name="code"/>.</summary>
        public static void Exit(int code) => Native.Exit(code);

        /// <summary>Writes bytes to stdout, unbuffered.</summary>
        // SAFETY: write() gets the span's own pointer and length.
        public static unsafe void Write(ReadOnlySpan<byte> bytes)
        {
            fixed (byte* data = bytes)
            {
                Native.Write(1, data, (nuint)bytes.Length);
            }
        }

        /// <summary>Writes a string literal's characters to stdout (ASCII; others become '?').</summary>
        public static void Write(string text)
        {
            Span<byte> buffer = stackalloc byte[128];
            for (int start = 0; start < text.Length; start += buffer.Length)
            {
                int count = Math.Min(buffer.Length, text.Length - start);
                for (int i = 0; i < count; i++)
                {
                    char c = text[start + i];
                    buffer[i] = c < 128 ? (byte)c : (byte)'?';
                }

                Write(buffer.Slice(0, count));
            }
        }

        /// <summary>Writes a number in decimal to stdout.</summary>
        public static void Write(long value)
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
                Write("-");
            }

            Write(digits.Slice(at));
        }

        public static void WriteLine(string text)
        {
            Write(text);
            Write("\n");
        }

        #endregion

        #region Fields

        // Reason codes: the process's exit status on a fail-fast. 0-63 are left to programs.
        public const int ReasonIndexOutOfRange = 64;
        public const int ReasonNullReference = 65;
        public const int ReasonOverflow = 66;
        public const int ReasonDivideByZero = 67;
        public const int ReasonArgument = 68;
        public const int ReasonInvalidCast = 69;
        public const int ReasonInvalidOperation = 70;
        public const int ReasonAllocation = 71;
        public const int ReasonUnsupported = 72;
        public const int ReasonStartup = 73;
        public const int ReasonStackGuard = 74;

        /// <summary>A memory fault away from address 0: a bad pointer in unsafe code, or a stack overflow.</summary>
        public const int ReasonMemoryFault = 75;

        /// <summary>A periodic wait whose sleep the kernel refused (e.g. EPERM for a sub-tick tolerance without the ability).</summary>
        public const int ReasonTimer = 76;

        internal static int argumentCount;
        // SAFETY: main()'s argv, set once at start-up (StartupCodeHelpers) and never written again.
        internal static unsafe byte** arguments;

        #endregion
    }

    /// <summary>The native layer (native/qclr_rt.c) and libc, linked directly.</summary>
    // SAFETY: memmove, memset and write touch exactly the length given, which callers take from a span or a block
    // ILCompiler laid out; strlen needs a NUL-terminated string (argv's); _exit and qclr_rt_fail never return, and
    // qclr_rt_fail copies at most 255 bytes of the message into its own stack buffer; the static arena returns 16-byte
    // aligned blocks within its 256 KiB, or null; qclr_rt_modules reads the linker's __modules bounds. Write's loop
    // advances by what write() reports, so it never passes the end.
    internal static unsafe class Native
    {
        #region Methods

        [DllImport("libc", EntryPoint = "memmove")]
        private static extern void* LibcMemmove(void* destination, void* source, nuint length);

        [DllImport("libc", EntryPoint = "memset")]
        private static extern void* LibcMemset(void* destination, int value, nuint length);

        [DllImport("libc", EntryPoint = "strlen")]
        internal static extern nuint Strlen(byte* text);

        [DllImport("libc", EntryPoint = "write")]
        private static extern nint LibcWrite(int fd, void* data, nuint length);

        [DllImport("libc", EntryPoint = "_exit")]
        internal static extern void Exit(int code);

        [DllImport("libc", EntryPoint = "qclr_rt_fail")]
        internal static extern void Fail(int reason, char* message, int length);

        [Allocates]
        [DllImport("libc", EntryPoint = "qclr_rt_static_arena_allocate")]
        internal static extern byte* StaticArenaAllocate(nuint size);

        /// <summary>The ReadyToRun module headers (the __modules section) and their count.</summary>
        [DllImport("libc", EntryPoint = "qclr_rt_modules")]
        internal static extern void** Modules(int* count);

        internal static void Memmove(void* destination, void* source, nuint length) => LibcMemmove(destination, source, length);

        internal static void Memset(void* destination, int value, nuint length) => LibcMemset(destination, value, length);

        internal static void Write(int fd, void* data, nuint length)
        {
            while (length != 0)
            {
                nint written = LibcWrite(fd, data, length);
                if (written <= 0)
                {
                    return;
                }

                data = (byte*)data + written;
                length -= (nuint)written;
            }
        }

        #endregion
    }
}
