using System;

namespace QFlat.Qnx
{
    /// <summary>
    /// A device at a 7-bit address on an I2C bus run by a QNX I2C driver (/dev/i2c<i>N</i>, libi2c-master), through
    /// devctl(DCMD_I2C_*). Each call is one transaction, ended with a stop.
    /// <para>Calls run on the calling thread and take the bus time: about 90 µs per byte at 100 kHz. On nanoCLR that
    /// stops every managed thread meanwhile. Calls on one device run one at a time.</para>
    /// </summary>
    public sealed class I2cDevice : IDisposable
    {
        #region Constructors

        private I2cDevice(string path, int address, int fd)
        {
            Path = path;
            Address = address;
            this.fd = fd;
        }

        #endregion

        #region Properties

        public string Path { get; }

        public int Address { get; }

        #endregion

        #region Methods

        /// <summary>Opens <paramref name="address"/> on /dev/i2c<paramref name="bus"/>.</summary>
        public static I2cDevice Open(int bus, int address) =>
            bus < 0 ? throw new ArgumentOutOfRangeException(nameof(bus)) : Open("/dev/i2c" + bus.ToString(), address);

        /// <summary>Opens <paramref name="address"/> on the I2C driver at <paramref name="path"/>. Nothing is sent.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="address"/> is outside 0-0x7F.</exception>
        /// <exception cref="QnxException">open failed (ENOENT: no such driver).</exception>
        public static I2cDevice Open(string path, int address)
        {
            if (path == null)
            {
                throw new ArgumentNullException(nameof(path));
            }

            if (address < 0 || address > 0x7F)
            {
                throw new ArgumentOutOfRangeException(nameof(address));
            }

            int result = NativeDevices.I2cOpen(path);
            return result < 0 ? throw new QnxException("open " + path, -result) : new I2cDevice(path, address, result);
        }

        public void Write(byte[] data) => Write(data, data == null ? 0 : data.Length);

        /// <summary>Sends the first <paramref name="count"/> bytes of <paramref name="data"/>.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="data"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is outside 1-4096 or the array.</exception>
        /// <exception cref="ObjectDisposedException">The device is closed.</exception>
        /// <exception cref="QnxException">The transaction failed (EIO: no acknowledge).</exception>
        public void Write(byte[] data, int count)
        {
            Check(data, count, nameof(data));
            Transfer(data, count, null, 0, "write");
        }

        public void Read(byte[] buffer) => Read(buffer, buffer == null ? 0 : buffer.Length);

        /// <summary>Receives <paramref name="count"/> bytes into <paramref name="buffer"/>.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="buffer"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is outside 1-4096 or the array.</exception>
        /// <exception cref="ObjectDisposedException">The device is closed.</exception>
        /// <exception cref="QnxException">The transaction failed (EIO: no acknowledge).</exception>
        public void Read(byte[] buffer, int count)
        {
            Check(buffer, count, nameof(buffer));
            Transfer(null, 0, buffer, count, "read");
        }

        public void WriteRead(byte[] write, byte[] read) =>
            WriteRead(write, write == null ? 0 : write.Length, read, read == null ? 0 : read.Length);

        /// <summary>
        /// Sends <paramref name="writeCount"/> bytes, then receives <paramref name="readCount"/> after a repeated start:
        /// the usual register read.
        /// </summary>
        /// <exception cref="ArgumentNullException">An array is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">A count is outside 1-4096 or its array.</exception>
        /// <exception cref="ObjectDisposedException">The device is closed.</exception>
        /// <exception cref="QnxException">The transaction failed (EIO: no acknowledge).</exception>
        public void WriteRead(byte[] write, int writeCount, byte[] read, int readCount)
        {
            Check(write, writeCount, nameof(write));
            Check(read, readCount, nameof(read));
            Transfer(write, writeCount, read, readCount, "write-read");
        }

        public void WriteByte(byte value)
        {
            byte[] data = new byte[] { value };
            Write(data, 1);
        }

        public byte ReadByte()
        {
            byte[] data = new byte[1];
            Read(data, 1);
            return data[0];
        }

        /// <summary>
        /// Sets the speed in Hz of this device's transactions (DCMD_I2C_SET_BUS_SPEED applies per open connection; other
        /// I2cDevices keep theirs). The driver may refuse it (EINVAL).
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="hertz"/> is not positive.</exception>
        /// <exception cref="ObjectDisposedException">The device is closed.</exception>
        /// <exception cref="QnxException">The driver refused the speed.</exception>
        public void SetBusSpeed(int hertz)
        {
            if (hertz <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(hertz));
            }

            lock (sync)
            {
                CheckOpen();
                int errno = NativeDevices.I2cSetBusSpeed(fd, hertz);
                if (errno != 0)
                {
                    throw new QnxException("DCMD_I2C_SET_BUS_SPEED", errno);
                }
            }
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                NativeDevices.I2cClose(fd);
            }
        }

        private static void Check(byte[] array, int count, string name)
        {
            if (array == null)
            {
                throw new ArgumentNullException(name);
            }

            if (count < 1 || count > array.Length || count > NativeDevices.MaxI2cLength)
            {
                throw new ArgumentOutOfRangeException(name);
            }
        }

        private void Transfer(byte[] write, int writeCount, byte[] read, int readCount, string operation)
        {
            lock (sync)
            {
                CheckOpen();
                int errno = NativeDevices.I2cTransfer(fd, Address, write, writeCount, read, readCount);
                if (errno != 0)
                {
                    throw new QnxException("I2C " + operation, errno);
                }
            }
        }

        private void CheckOpen()
        {
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(I2cDevice));
            }
        }

        #endregion

        #region Fields

        private readonly int fd;
        private readonly object sync = new object();
        private bool disposed;

        #endregion
    }
}
