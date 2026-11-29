using System;
using System.Threading;
using QFlat.Qnx;

namespace QFlat.Devices
{
    /// <summary>
    /// A SunFounder Robot HAT V4: its MCU at I2C 0x14 drives 20 PWM channels on 7 timers (72 MHz clock) and an 8-channel,
    /// 12-bit, 3.3 V ADC. Written from the register protocol (task 0007); thread-safe, and register writes allocate
    /// nothing.
    /// </summary>
    public sealed class RobotHat : IDisposable
    {
        #region Constructors

        private RobotHat(I2cDevice device)
        {
            Device = device;
        }

        #endregion

        #region Properties

        public I2cDevice Device { get; }

        #endregion

        #region Methods

        /// <summary>Opens the HAT at 0x14 on /dev/i2c1, the Pi's header bus.</summary>
        public static RobotHat Open() => Open(1, DefaultAddress);

        /// <exception cref="QnxException">The I2C driver is missing (ENOENT). Nothing is sent, so a missing HAT shows
        /// up at the first call (EIO).</exception>
        public static RobotHat Open(int bus, int address) => new RobotHat(I2cDevice.Open(bus, address));

        public static RobotHat Open(string path, int address) => new RobotHat(I2cDevice.Open(path, address));

        /// <summary>The timer that clocks PWM <paramref name="channel"/>; channels on one timer share its frequency.</summary>
        public static int TimerOf(int channel)
        {
            CheckChannel(channel);
            return channel < 16 ? channel / 4 : channel < 18 ? 4 : channel - 13;
        }

        /// <summary>
        /// Sets a timer's prescaler (1-65536) and period (1-65535 counts): its frequency is 72 MHz / (prescaler × period).
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">An argument is out of range.</exception>
        /// <exception cref="QnxException">The I2C write failed (EIO: the HAT didn't answer).</exception>
        public void SetTimer(int timer, int prescaler, int period)
        {
            if (timer < 0 || timer >= TimerCount)
            {
                throw new ArgumentOutOfRangeException(nameof(timer));
            }

            if (prescaler < 1 || prescaler > 65536)
            {
                throw new ArgumentOutOfRangeException(nameof(prescaler));
            }

            if (period < 1 || period > 65535)
            {
                throw new ArgumentOutOfRangeException(nameof(period));
            }

            int bank = timer < 4 ? 0x40 + timer : 0x50 + timer - 4;
            lock (sync)
            {
                WriteRegister(bank, prescaler - 1);
                WriteRegister(bank + 4, period);
            }
        }

        /// <summary>Sets PWM <paramref name="channel"/>'s pulse width in timer counts (0: off; at the period: always on).</summary>
        /// <exception cref="ArgumentOutOfRangeException">An argument is out of range.</exception>
        /// <exception cref="QnxException">The I2C write failed.</exception>
        public void SetPulse(int channel, int counts)
        {
            CheckChannel(channel);
            if (counts < 0 || counts > 65535)
            {
                throw new ArgumentOutOfRangeException(nameof(counts));
            }

            lock (sync)
            {
                WriteRegister(0x20 + channel, counts);
            }
        }

        /// <summary>ADC <paramref name="channel"/> (A0-A7), 0-4095 for 0-3.3 V.</summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="channel"/> is outside 0-7.</exception>
        /// <exception cref="QnxException">An I2C transaction failed.</exception>
        public int ReadAdc(int channel)
        {
            if (channel < 0 || channel >= AdcChannelCount)
            {
                throw new ArgumentOutOfRangeException(nameof(channel));
            }

            lock (sync)
            {
                WriteRegister((7 - channel) | 0x10, 0);
                Device.Read(buffer, 2);
                return buffer[0] << 8 | buffer[1];
            }
        }

        public int ReadMillivolts(int channel) => ReadAdc(channel) * 3300 / 4095;

        /// <summary>The battery voltage: A4, after the HAT's divide-by-3.</summary>
        public int ReadBatteryMillivolts() => ReadMillivolts(BatteryChannel) * 3;

        /// <summary>
        /// Resets the HAT's MCU: GPIO <paramref name="pin"/> (BCM 5 on the HAT) low for 10 ms, then high for 10 ms, then
        /// an input with pull-up again. The MCU forgets its timer and channel settings.
        /// </summary>
        /// <exception cref="QnxException">The GPIO driver is missing or refused the pin.</exception>
        public static void ResetMcu(int pin = McuResetPin)
        {
            using (GpioPin reset = GpioPin.Open(pin, GpioPinMode.Output))
            {
                Thread.Sleep(10);
                reset.Write(true);
                Thread.Sleep(10);
                reset.SetMode(GpioPinMode.InputPullUp);
            }
        }

        public void Dispose() => Device.Dispose();

        private static void CheckChannel(int channel)
        {
            if (channel < 0 || channel >= PwmChannelCount)
            {
                throw new ArgumentOutOfRangeException(nameof(channel));
            }
        }

        // Register, then the 16-bit value high byte first. Callers hold sync.
        private void WriteRegister(int register, int value)
        {
            buffer[0] = (byte)register;
            buffer[1] = (byte)(value >> 8);
            buffer[2] = (byte)value;
            Device.Write(buffer, 3);
        }

        #endregion

        #region Fields

        public const int DefaultAddress = 0x14;
        public const int ClockHertz = 72000000;
        public const int PwmChannelCount = 20;
        public const int TimerCount = 7;
        public const int AdcChannelCount = 8;
        public const int BatteryChannel = 4;
        public const int McuResetPin = 5;

        private readonly byte[] buffer = new byte[3];
        private readonly object sync = new object();

        #endregion
    }
}
