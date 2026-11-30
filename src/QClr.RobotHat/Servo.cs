using System;

namespace QFlat.Devices
{
    /// <summary>
    /// A hobby servo on a Robot HAT PWM channel: 50 Hz, 500-2500 µs for -90° to +90°. Creating one sets its channel's
    /// timer to 50 Hz, for every channel on that timer.
    /// </summary>
    public sealed class Servo
    {
        #region Constructors

        /// <exception cref="ArgumentOutOfRangeException"><paramref name="channel"/> is outside 0-19.</exception>
        /// <exception cref="QFlat.Qnx.QnxException">The I2C write failed.</exception>
        public Servo(RobotHat hat, int channel)
        {
            this.hat = hat ?? throw new ArgumentNullException(nameof(hat));
            Channel = channel;
            hat.SetTimer(RobotHat.TimerOf(channel), Prescaler, Period);
        }

        #endregion

        #region Properties

        public int Channel { get; }

        /// <summary>The last pulse set, in µs (0: none, or released).</summary>
        public int PulseMicroseconds { get; private set; }

        #endregion

        #region Methods

        /// <summary>Moves to <paramref name="degrees"/>, clamped to -90..90.</summary>
        public void SetAngle(int degrees)
        {
            int angle = degrees < -90 ? -90 : degrees > 90 ? 90 : degrees;
            SetPulseMicroseconds(1500 + angle * 1000 / 90);
        }

        /// <summary>Sets the pulse width, clamped to 500-2500 µs.</summary>
        public void SetPulseMicroseconds(int microseconds)
        {
            int pulse = microseconds < MinPulse ? MinPulse : microseconds > MaxPulse ? MaxPulse : microseconds;
            hat.SetPulse(Channel, pulse * Period / FrameMicroseconds);
            PulseMicroseconds = pulse;
        }

        /// <summary>Stops the pulses, so the servo no longer holds its position.</summary>
        public void Release()
        {
            hat.SetPulse(Channel, 0);
            PulseMicroseconds = 0;
        }

        #endregion

        #region Fields

        public const int Prescaler = 352;          // 72 MHz / (352 × 4095) ≈ 49.95 Hz
        public const int Period = 4095;
        public const int FrameMicroseconds = 20000;
        public const int MinPulse = 500;
        public const int MaxPulse = 2500;

        private readonly RobotHat hat;

        #endregion
    }
}
