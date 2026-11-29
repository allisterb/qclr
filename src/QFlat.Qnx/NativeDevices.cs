using System.Runtime.CompilerServices;

namespace QFlat.Qnx
{
    /// <summary>
    /// The device natives (ext/nf-interpreter/src/QFlat.Qnx/QFlat_Qnx_QFlat_Qnx_NativeDevices.cpp): I2C over
    /// devctl(DCMD_I2C_*), GPIO over libgpio. They run inline on the calling thread. Descriptors are positive; errors
    /// are QNX errno values, negated where the result is otherwise a descriptor or a level. Callers validate arguments:
    /// on bad ones nanoCLR throws, Mono returns EINVAL. Modes are GpioPinMode values.
    /// </summary>
    internal static class NativeDevices
    {
        #region Fields

        internal const int MaxI2cLength = 4096;  // MAX_I2C_DATA_LEN

        #endregion

        #region Methods

        /// <summary>Descriptor, or -errno.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int I2cOpen(string path);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern void I2cClose(int fd);

        /// <summary>
        /// One transaction to a 7-bit address: a send (readLength 0), a receive (writeLength 0), or a send then a
        /// repeated-start receive. 0 or errno (EIO for a NACK).
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int I2cTransfer(int fd, int address, byte[] write, int writeLength, byte[] read,
                                               int readLength);

        /// <summary>0 or errno.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int I2cSetBusSpeed(int fd, int hertz);

        /// <summary>Descriptor, or -errno (ENOSYS without libgpio).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int GpioOpen(string path);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern void GpioClose(int fd);

        /// <summary>Sets direction and pull; an output is driven to level first. 0 or errno.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int GpioConfigure(int fd, int bank, int pin, int mode, int level);

        /// <summary>0 or 1, or -errno.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int GpioRead(int fd, int bank, int pin);

        /// <summary>0 or errno.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern int GpioWrite(int fd, int bank, int pin, int level);

        #endregion
    }
}
