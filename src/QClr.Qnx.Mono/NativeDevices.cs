// SAFETY MODULE: I2C (devctl DCMD_I2C_*) and GPIO (libgpio.so.1) for the Mono tier.
// Preconditions: i2c_send_t/i2c_sendrecv_t layouts and DCMD values match QNX 8 (pinned by tools/qnx-i2c/fake_i2c.c's
// static asserts); I2C lengths are checked against MaxI2cLength and the caller's arrays before the message is built.
// Tests: tools/nf_qnx_dev_test.py:i2c_write_readback, tools/nf_qnx_dev_test.py:i2c_large,
// tools/nf_qnx_dev_test.py:i2c_writeread_counts, tools/nf_qnx_dev_test.py:hat_servo
// Mitigations: invalid arguments return EINVAL before any native call; devctl and libgpio calls retry EINTR a bounded
// number of times.
using System;
using System.Runtime.InteropServices;

namespace QClr.Qnx
{
    /// <summary>
    /// Mono's device natives: the internal surface of src/QClr.Qnx/NativeDevices.cs over libc (open, devctl) and
    /// libgpio.so.1. Struct layouts and DCMD values are pinned by tools/qnx-i2c/fake_i2c.c's static asserts.
    /// </summary>
    // SAFETY: the I2C message is header + max(write, read) bytes (stackalloc up to 256, else an array), pinned for the
    // devctl, which reads and writes only that length; the header fields written (at most 20 bytes) fit, and the data is
    // copied in and out with span bounds checks. The bus speed is a local uint passed with its size.
    internal static class NativeDevices
    {
        #region Fields

        internal const int MaxI2cLength = 4096;  // MAX_I2C_DATA_LEN

        // GpioPinMode values.
        private const int ModeInput = 0;
        private const int ModeInputPullUp = 1;
        private const int ModeInputPullDown = 2;
        private const int ModeOutput = 3;

        private const int OpDir = 0;
        private const int OpLevel = 1;
        private const int OpPull = 2;
        private const int MaxTries = 8;

        private const int EINTR = 4;
        private const int EIO = 5;
        private const int EINVAL = 22;
        private const int ENOSYS = 89;

        private const int O_RDWR = 2;
        private const int O_CLOEXEC = 0x2000;

        // <hw/i2c.h>: i2c_send_t and i2c_recv_t are 16 bytes, i2c_sendrecv_t 20.
        private const int DCMD_I2C_SET_BUS_SPEED = unchecked((int)0x80040502);
        private const int DCMD_I2C_SEND = unchecked((int)0x80100505);
        private const int DCMD_I2C_RECV = unchecked((int)0xC0100506);
        private const int DCMD_I2C_SENDRECV = unchecked((int)0xC0140507);
        private const uint I2C_ADDRFMT_7BIT = 2;

        // <hw/gpio_common.h>.
        private const int GPIO_DIR_IN = 0;
        private const int GPIO_DIR_OUT = 1;
        private const int GPIO_LEVEL_LOW = 0;
        private const int GPIO_LEVEL_HIGH = 1;
        private const int GPIO_PULL_NONE = 0;
        private const int GPIO_PULL_UP = 1;
        private const int GPIO_PULL_DOWN = 2;

        #endregion

        #region Methods

        internal static int I2cOpen(string path) => Open(path);

        internal static void I2cClose(int fd) => Libc.close(fd);

        // SAFETY: the message is header + max(write, read) bytes, pinned for devctl, which touches only that length; the
        // header fields written (16 or 20 bytes) fit, and data is copied in and out with span bounds checks.
        internal static unsafe int I2cTransfer(int fd, int address, byte[] write, int writeLength, byte[] read, int readLength)
        {
            if (address < 0 || address > 0x7F || writeLength < 0 || readLength < 0 ||
                writeLength > MaxI2cLength || readLength > MaxI2cLength || (writeLength == 0 && readLength == 0) ||
                (writeLength > 0 && (write == null || write.Length < writeLength)) ||
                (readLength > 0 && (read == null || read.Length < readLength)))
            {
                return EINVAL;
            }

            bool both = writeLength > 0 && readLength > 0;
            int header = both ? 20 : 16;
            int length = header + Math.Max(writeLength, readLength);
            Span<byte> message = length <= 256 ? stackalloc byte[length] : new byte[length];
            message.Clear();
            fixed (byte* m = message)
            {
                // slave.addr, slave.fmt, then (send_len, recv_len, stop) or (len, stop).
                uint* fields = (uint*)m;
                fields[0] = (uint)address;
                fields[1] = I2C_ADDRFMT_7BIT;
                if (both)
                {
                    fields[2] = (uint)writeLength;
                    fields[3] = (uint)readLength;
                    fields[4] = 1;
                }
                else
                {
                    fields[2] = (uint)(writeLength > 0 ? writeLength : readLength);
                    fields[3] = 1;
                }

                if (writeLength > 0)
                {
                    write.AsSpan(0, writeLength).CopyTo(message.Slice(header));
                }

                int command = both ? DCMD_I2C_SENDRECV : writeLength > 0 ? DCMD_I2C_SEND : DCMD_I2C_RECV;
                int error = Devctl(fd, command, m, (nuint)length);
                if (error == 0 && readLength > 0)
                {
                    message.Slice(header, readLength).CopyTo(read);
                }

                return error;
            }
        }

        // SAFETY: devctl reads one uint from the local, with its size.
        internal static unsafe int I2cSetBusSpeed(int fd, int hertz)
        {
            uint speed = (uint)hertz;
            return Devctl(fd, DCMD_I2C_SET_BUS_SPEED, &speed, sizeof(uint));
        }

        internal static int GpioOpen(string path)
        {
            if (path == null)
            {
                return -EINVAL;
            }

            try
            {
                int fd = Libgpio.gpio_open(path);
                return fd < 0 ? -Errno() : fd;
            }
            catch (DllNotFoundException)
            {
                return -ENOSYS;
            }
            catch (EntryPointNotFoundException)
            {
                return -ENOSYS;
            }
        }

        internal static void GpioClose(int fd) => Libgpio.gpio_close(fd);

        internal static int GpioConfigure(int fd, int bank, int pin, int mode, int level)
        {
            if (bank < 0 || pin < 0)
            {
                return EINVAL;
            }

            GpioHeader header = new GpioHeader((uint)bank, (uint)pin);
            int value = level != 0 ? GPIO_LEVEL_HIGH : GPIO_LEVEL_LOW;
            if (mode == ModeOutput)
            {
                // Latch the level first where the module allows it, so the pin doesn't glitch when it turns output.
                GpioSet(OpLevel, fd, header, value);
                int error = GpioSet(OpDir, fd, header, GPIO_DIR_OUT);
                return error != 0 ? error : GpioSet(OpLevel, fd, header, value);
            }

            if (mode == ModeInput || mode == ModeInputPullUp || mode == ModeInputPullDown)
            {
                int pull = mode == ModeInputPullUp ? GPIO_PULL_UP : mode == ModeInputPullDown ? GPIO_PULL_DOWN : GPIO_PULL_NONE;
                int error = GpioSet(OpPull, fd, header, pull);
                return error != 0 ? error : GpioSet(OpDir, fd, header, GPIO_DIR_IN);
            }

            return EINVAL;
        }

        internal static int GpioRead(int fd, int bank, int pin)
        {
            if (bank < 0 || pin < 0)
            {
                return -EINVAL;
            }

            GpioHeader header = new GpioHeader((uint)bank, (uint)pin);
            for (int tries = 1; ; tries++)
            {
                int level = Libgpio.gpio_get_level(fd, header);
                if (level != -1)
                {
                    return level == GPIO_LEVEL_HIGH ? 1 : level;
                }

                int error = Check(-1);
                if (error != EINTR || tries == MaxTries)
                {
                    return -error;
                }
            }
        }

        internal static int GpioWrite(int fd, int bank, int pin, int level) =>
            bank < 0 || pin < 0
                ? EINVAL
                : GpioSet(OpLevel, fd, new GpioHeader((uint)bank, (uint)pin), level != 0 ? GPIO_LEVEL_HIGH : GPIO_LEVEL_LOW);

        // devctl, retried on EINTR: a signal (a Boehm GC stop) can interrupt the send before the driver has the
        // request; libi2c-master keeps a received request until it replies, so a retry can't repeat a transaction.
        // SAFETY: passes the caller's buffer and its length through to devctl unchanged.
        private static unsafe int Devctl(int fd, int command, void* data, nuint length)
        {
            for (int tries = 1; ; tries++)
            {
                int error = Libc.devctl(fd, command, data, length, null);
                if (error != EINTR || tries == MaxTries)
                {
                    return error;
                }
            }
        }

        // A libgpio setter (OpDir, OpLevel, OpPull): 0 or errno, retried on EINTR (the setters are idempotent).
        private static int GpioSet(int op, int fd, GpioHeader header, int value)
        {
            for (int tries = 1; ; tries++)
            {
                int error = Check(op == OpDir ? Libgpio.gpio_set_dir(fd, header, value)
                                  : op == OpLevel ? Libgpio.gpio_set_level(fd, header, value)
                                  : Libgpio.gpio_set_pull(fd, header, value));
                if (error != EINTR || tries == MaxTries)
                {
                    return error;
                }
            }
        }

        private static int Open(string path)
        {
            if (path == null)
            {
                return -EINVAL;
            }

            for (int tries = 1; ; tries++)
            {
                int fd = Libc.open(path, O_RDWR | O_CLOEXEC);
                int error = fd < 0 ? Errno() : 0;
                if (error != EINTR || tries == MaxTries)
                {
                    return fd < 0 ? -error : fd;
                }
            }
        }

        /// <summary>0, or the errno of a libgpio call that returned -1.</summary>
        private static int Check(int result)
        {
            if (result != -1)
            {
                return 0;
            }

            int errno = Errno();
            return errno != 0 ? errno : EIO;
        }

        private static int Errno() => Marshal.GetLastPInvokeError();

        #endregion

        #region Child types

        /// <summary>gpio_header_t, passed by value.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private readonly struct GpioHeader
        {
            public GpioHeader(uint bank, uint pin)
            {
                Bank = bank;
                Pin = pin;
            }

            public uint Bank { get; }

            public uint Pin { get; }
        }

        // SAFETY: open and close take a NUL-terminated UTF-8 copy and a descriptor; devctl reads and writes only bytes
        // bytes at data (info may be null), and keeps no pointer.
        private static unsafe class Libc
        {
            private const string Lib = "libc";

            [DllImport(Lib, SetLastError = true)]
            internal static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int close(int fd);

            /// <summary>Returns EOK or an errno, not -1.</summary>
            [DllImport(Lib)]
            internal static extern int devctl(int fd, int dcmd, void* data, nuint bytes, int* info);
        }

        // SAFETY: libgpio takes a descriptor and a gpio_header_t (two uint32s) by value; no pointers but the path's
        // marshalled copy.
        private static class Libgpio
        {
            private const string Lib = "libgpio.so.1";

            [DllImport(Lib, SetLastError = true)]
            internal static extern int gpio_open([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int gpio_close(int fd);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int gpio_set_dir(int fd, GpioHeader header, int dir);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int gpio_get_level(int fd, GpioHeader header);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int gpio_set_level(int fd, GpioHeader header, int level);

            [DllImport(Lib, SetLastError = true)]
            internal static extern int gpio_set_pull(int fd, GpioHeader header, int pull);
        }

        #endregion
    }
}
