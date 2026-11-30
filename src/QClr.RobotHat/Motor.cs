using System;
using QFlat.Qnx;

namespace QFlat.Devices
{
    /// <summary>
    /// A DC motor on the Robot HAT's driver: speed from a PWM channel (about 1.76 kHz), direction from a GPIO pin, high
    /// for reverse and low when stopped. On the PiCar-X the left motor is PWM 13 with BCM 23, the right PWM 12 with BCM
    /// 24. Creating one sets its channel's timer, turns the channel off, and makes the pin an output driven low.
    /// Thread-safe; use one Motor per channel, since each keeps its own Speed.
    /// </summary>
    public sealed class Motor
    {
        #region Constructors

        /// <param name="reversed">Swaps the direction, for a motor mounted the other way round.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="channel"/> is outside 0-19.</exception>
        /// <exception cref="QnxException">The I2C write or the GPIO call failed.</exception>
        public Motor(RobotHat hat, int channel, GpioPin direction, bool reversed)
        {
            this.hat = hat ?? throw new ArgumentNullException(nameof(hat));
            this.direction = direction ?? throw new ArgumentNullException(nameof(direction));
            Channel = channel;
            Reversed = reversed;
            hat.SetTimer(RobotHat.TimerOf(channel), Prescaler, Period);
            hat.SetPulse(channel, 0);
            direction.SetMode(GpioPinMode.Output, false);
        }

        #endregion

        #region Properties

        public int Channel { get; }

        public bool Reversed { get; }

        /// <summary>The last speed set, -100 to 100 percent.</summary>
        public int Speed { get; private set; }

        #endregion

        #region Methods

        /// <summary>
        /// Sets the speed in percent, clamped to -100..100 (negative: reverse; 0: off). The PWM is turned off before the
        /// direction pin changes under it (a reversal, or a stop from the pin-high direction).
        /// </summary>
        public void SetSpeed(int percent)
        {
            int speed = percent < -100 ? -100 : percent > 100 ? 100 : percent;
            bool high = speed != 0 && speed < 0 != Reversed;
            lock (sync)
            {
                // The pin is high only while running in reverse; never change it under a running PWM.
                bool wasHigh = Speed != 0 && Speed < 0 != Reversed;
                if (Speed != 0 && high != wasHigh)
                {
                    hat.SetPulse(Channel, 0);
                }

                direction.Write(high);
                hat.SetPulse(Channel, (speed < 0 ? -speed : speed) * Period / 100);
                Speed = speed;
            }
        }

        public void Stop() => SetSpeed(0);

        #endregion

        #region Fields

        public const int Prescaler = 10;
        public const int Period = 4095;

        private readonly RobotHat hat;
        private readonly GpioPin direction;
        private readonly object sync = new object();

        #endregion
    }
}
