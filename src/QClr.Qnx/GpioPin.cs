using System;

namespace QFlat.Qnx
{
    public enum GpioPinMode
    {
        Input = 0,
        InputPullUp = 1,
        InputPullDown = 2,
        Output = 3,
    }

    /// <summary>
    /// One GPIO pin of a QNX GPIO resource manager (io-gpio and its hardware module), through libgpio. On the Pi 4
    /// (gpio_hw_bcm2711) the pin is the BCM number in bank 0.
    /// <para>Calls are short messages to io-gpio on the calling thread. There are no edge events: libgpio delivers
    /// none, so poll. <see cref="Dispose"/> leaves the pin as it is.</para>
    /// </summary>
    public sealed class GpioPin : IDisposable
    {
        #region Constructors

        private GpioPin(int fd, int bank, int pin)
        {
            this.fd = fd;
            Bank = bank;
            Pin = pin;
        }

        #endregion

        #region Properties

        public int Bank { get; }

        public int Pin { get; }

        public GpioPinMode Mode { get; private set; }

        #endregion

        #region Methods

        /// <summary>Opens <paramref name="pin"/> of bank 0 on <see cref="DefaultPath"/>, and sets its mode (an output starts low).</summary>
        public static GpioPin Open(int pin, GpioPinMode mode) => Open(DefaultPath, 0, pin, mode);

        /// <summary>Opens a pin on the GPIO resource manager at <paramref name="path"/> and sets its mode (an output starts low).</summary>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bank"/>, <paramref name="pin"/> or <paramref name="mode"/> is invalid.</exception>
        /// <exception cref="QnxException">open failed (ENOENT: no such driver; ENOSYS: no libgpio), or the driver
        /// refused the pin or mode (EINVAL).</exception>
        public static GpioPin Open(string path, int bank, int pin, GpioPinMode mode)
        {
            if (path == null)
            {
                throw new ArgumentNullException(nameof(path));
            }

            if (bank < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bank));
            }

            if (pin < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(pin));
            }

            CheckMode(mode);
            int result = NativeDevices.GpioOpen(path);
            if (result < 0)
            {
                throw new QnxException("gpio_open " + path, -result);
            }

            GpioPin gpio = new GpioPin(result, bank, pin);
            try
            {
                gpio.SetMode(mode);
            }
            catch
            {
                gpio.Dispose();
                throw;
            }

            return gpio;
        }

        public void SetMode(GpioPinMode mode) => SetMode(mode, false);

        /// <summary>Sets direction and pull. An output is driven to <paramref name="high"/> before it is enabled.</summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is invalid.</exception>
        /// <exception cref="ObjectDisposedException">The pin is closed.</exception>
        /// <exception cref="QnxException">The driver refused it.</exception>
        public void SetMode(GpioPinMode mode, bool high)
        {
            CheckMode(mode);
            lock (sync)
            {
                CheckOpen();
                int errno = NativeDevices.GpioConfigure(fd, Bank, Pin, (int)mode, high ? 1 : 0);
                if (errno != 0)
                {
                    throw new QnxException("GPIO configure", errno);
                }

                Mode = mode;
            }
        }

        /// <summary>The pin's level, whatever its mode.</summary>
        /// <exception cref="ObjectDisposedException">The pin is closed.</exception>
        /// <exception cref="QnxException">gpio_get_level failed.</exception>
        public bool Read()
        {
            lock (sync)
            {
                CheckOpen();
                int result = NativeDevices.GpioRead(fd, Bank, Pin);
                return result < 0 ? throw new QnxException("gpio_get_level", -result) : result != 0;
            }
        }

        /// <summary>Drives the level; on a pin that isn't an output, the driver decides (it may refuse).</summary>
        /// <exception cref="ObjectDisposedException">The pin is closed.</exception>
        /// <exception cref="QnxException">gpio_set_level failed.</exception>
        public void Write(bool high)
        {
            lock (sync)
            {
                CheckOpen();
                int errno = NativeDevices.GpioWrite(fd, Bank, Pin, high ? 1 : 0);
                if (errno != 0)
                {
                    throw new QnxException("gpio_set_level", errno);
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
                NativeDevices.GpioClose(fd);
            }
        }

        private static void CheckMode(GpioPinMode mode)
        {
            if (mode < GpioPinMode.Input || mode > GpioPinMode.Output)
            {
                throw new ArgumentOutOfRangeException(nameof(mode));
            }
        }

        private void CheckOpen()
        {
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(GpioPin));
            }
        }

        #endregion

        #region Fields

        /// <summary>The Pi 4 BSP's io-gpio path.</summary>
        public const string DefaultPath = "/dev/io-gpio0";

        private readonly int fd;
        private readonly object sync = new object();
        private bool disposed;

        #endregion
    }
}
