// I2C, GPIO and Robot HAT checks for task 0007, run on nanoCLR and on Mono by tools/nf_qnx_dev_test.py. Prints:
//   [DEV] check name=<name> pass=<0|1> <details>
//   [DEV] measure name=<name> n=<n> median_us=<x> p99_us=<x> max_us=<x>
//   [DEV] summary pass=<n> fail=<n>
// Against tools/qnx-i2c/fake_i2c.c at /dev/qflat-i2c-fake: I2cDevice and the Robot HAT driver. With a GPIO driver at
// /dev/io-gpio0 (the Pi): GpioPin on the ACT LED (GPIO 42, an output) and GPIO 18 (a free input), and a Motor whose
// direction pin is the LED. With /dev/i2c1: the real bus, read-only (a NACK at 0x14, or the fitted HAT's ADC).

using System;
using System.Diagnostics;
using System.Threading;
using QFlat.Devices;
using QFlat.Qnx;

namespace QFlatDevTest
{
    public static class Program
    {
        private const string FakePath = "/dev/qflat-i2c-fake";
        private const string BusPath = "/dev/i2c1";
        private const int Hat = 0x14;
        private const int LedPin = 42;
        private const int InputPin = 18;
        private const int Rounds = 1000;
        private const int Threads = 4;
        private const int ThreadRounds = 100;

        // Fake HAT test hooks: 0x70 + n sets ADC channel n; 0x7E reads the 3-byte write count.
        private const int SetAdc = 0x70;
        private const int WriteCount = 0x7E;

        private const int ENOENT = 2;
        private const int EIO = 5;
        private const int EINVAL = 22;
        private const int ENOSYS = 89;

        private static long _start;
        private static readonly object _reportLock = new object();
        private static int _pass;
        private static int _fail;
        private static int[] _threadGood;

        private delegate void Body();

        public static void Main()
        {
            _start = IpcDiagnostics.NowNanoseconds;
            Print("[DEV] start");
            try
            {
                CheckI2c();
                CheckHat();
                CheckGpio();
                CheckBus();
            }
            catch (Exception e)
            {
                QnxException qnx = e as QnxException;
                Report("uncaught", false, e.GetType().Name + " " + e.Message
                    + (qnx == null ? "" : " errno=" + qnx.Errno.ToString()));
            }

            Print("[DEV] summary pass=" + _pass.ToString() + " fail=" + _fail.ToString());
        }

        private static void CheckI2c()
        {
            Report("i2c_open_missing", ErrnoOf(() => I2cDevice.Open("/dev/qflat-no-such-i2c", Hat)) == ENOENT, "");
            string message = MessageOf(() => I2cDevice.Open(9, Hat));
            Report("i2c_open_bus_number", ErrnoOf(() => I2cDevice.Open(9, Hat)) == ENOENT
                && message.IndexOf("/dev/i2c9") >= 0, "message=" + message);
            Expect("i2c_args_path_null", Throws(() => I2cDevice.Open(null, Hat)), "ArgumentNullException");
            Expect("i2c_args_bus_negative", Throws(() => I2cDevice.Open(-1, Hat)), "ArgumentOutOfRangeException");
            Expect("i2c_args_address_negative", Throws(() => I2cDevice.Open(FakePath, -1)), "ArgumentOutOfRangeException");
            Expect("i2c_args_address_high", Throws(() => I2cDevice.Open(FakePath, 0x80)), "ArgumentOutOfRangeException");

            using (I2cDevice device = I2cDevice.Open(FakePath, Hat))
            {
                Report("i2c_open", device.Path == FakePath && device.Address == Hat, "path=" + device.Path);
                Expect("i2c_args_write_null", Throws(() => device.Write(null)), "ArgumentNullException");
                Expect("i2c_args_count_zero", Throws(() => device.Write(new byte[3], 0)), "ArgumentOutOfRangeException");
                Expect("i2c_args_count_over", Throws(() => device.Write(new byte[3], 4)), "ArgumentOutOfRangeException");
                Expect("i2c_args_count_max", Throws(() => device.Write(new byte[4097])), "ArgumentOutOfRangeException");
                Expect("i2c_args_read_empty", Throws(() => device.Read(new byte[0])), "ArgumentOutOfRangeException");
                Expect("i2c_args_writeread_null", Throws(() => device.WriteRead(new byte[1], null)), "ArgumentNullException");
                Expect("i2c_args_writeread_count", Throws(() => device.WriteRead(new byte[1], 1, new byte[2], 3)),
                    "ArgumentOutOfRangeException");

                device.Write(new byte[] { 0x20, 0x12, 0x34 });
                byte[] back = new byte[2];
                device.WriteRead(new byte[] { 0x20 }, back);
                Report("i2c_write_readback", back[0] == 0x12 && back[1] == 0x34, Hex(back));

                // Only count bytes go out: the fake stores a register only for a 3-byte send.
                device.Write(new byte[] { 0x24, 0x11, 0x11 });
                int writes = ReadRegister(device, WriteCount);
                device.Write(new byte[] { 0x24, 0xAB, 0xCD, 0xEF }, 3);
                Report("i2c_write_count", ReadRegister(device, 0x24) == 0xABCD
                    && ReadRegister(device, WriteCount) == (writes + 1 & 0xFFFF),
                    "reg=" + ReadRegister(device, 0x24).ToString());

                // Counts below the arrays: one register byte out, two bytes in; the rest of the buffer is untouched (a
                // 4-byte receive would come back zero-filled from the fake).
                byte[] partial = new byte[] { 0xEE, 0xEE, 0xEE, 0xEE };
                device.WriteRead(new byte[] { 0x24, 0x7F, 0x7E }, 1, partial, 2);
                Report("i2c_writeread_counts", partial[0] == 0xAB && partial[1] == 0xCD && partial[2] == 0xEE
                    && partial[3] == 0xEE, Hex(partial));

                device.Write(new byte[] { SetAdc + 3, 0x01, 0x23 });
                device.Write(new byte[] { 0x14, 0, 0 });  // channel 3
                byte[] one = new byte[] { 0xEE, 0xEE, 0xEE, 0xEE };
                device.Read(one, 1);
                byte next = device.ReadByte();
                Report("i2c_read_count", one[0] == 0x01 && one[1] == 0xEE && one[2] == 0xEE && one[3] == 0xEE
                    && next == 0x23, Hex(one) + " next=" + next.ToString());

                // An ADC request queues two bytes; one-byte reads take them in turn, as the real HAT's protocol allows.
                device.Write(new byte[] { SetAdc + 4, 0x0A, 0xBC });
                device.Write(new byte[] { 0x13, 0, 0 });
                byte high = device.ReadByte();
                byte low = device.ReadByte();
                Report("i2c_read_sequence", high == 0x0A && low == 0xBC, "high=" + high.ToString() + " low=" + low.ToString());

                int before = ReadRegister(device, 0x7F);
                Expect("i2c_large", Throws(() => device.Write(new byte[4096])), "none");
                Report("i2c_large_counted", ReadRegister(device, 0x7F) == before + 2, "");

                // 4096 bytes each way: the fake answers register 0x24 and zero-fills the rest.
                byte[] largeWrite = new byte[4096];
                largeWrite[0] = 0x24;
                byte[] largeRead = Filled(4096, 0xEE);
                string thrown = Throws(() => device.WriteRead(largeWrite, largeRead));
                Report("i2c_large_writeread", thrown == "none" && largeRead[0] == 0xAB && largeRead[1] == 0xCD
                    && AllEqual(largeRead, 2, 0), "threw=" + thrown + " first=" + largeRead[0].ToString());

                device.Write(new byte[] { SetAdc + 5, 0x0B, 0xCD });
                device.Write(new byte[] { 0x12, 0, 0 });  // channel 5
                largeRead = Filled(4096, 0xEE);
                thrown = Throws(() => device.Read(largeRead));
                Report("i2c_large_read", thrown == "none" && largeRead[0] == 0x0B && largeRead[1] == 0xCD
                    && AllEqual(largeRead, 2, 0), "threw=" + thrown + " first=" + largeRead[0].ToString());

                Expect("i2c_bus_speed", Throws(() => device.SetBusSpeed(400000)), "none");
                Report("i2c_bus_speed_refused", ErrnoOf(() => device.SetBusSpeed(12345)) == EINVAL, "");
                Expect("i2c_bus_speed_zero", Throws(() => device.SetBusSpeed(0)), "ArgumentOutOfRangeException");

                CheckThreads(device);

                byte[] write = new byte[] { 0x21, 0, 0 };
                long[] times = new long[Rounds];
                for (int i = 0; i < Rounds; i++)
                {
                    write[2] = (byte)i;
                    long t = IpcDiagnostics.NowNanoseconds;
                    device.Write(write);
                    times[i] = IpcDiagnostics.NowNanoseconds - t;
                }

                Measure("i2c_fake_write3", times);
            }

            using (I2cDevice absent = I2cDevice.Open(FakePath, 0x15))
            {
                Report("i2c_nack", ErrnoOf(() => absent.Write(new byte[] { 1 })) == EIO, "");
                Report("i2c_nack_read", ErrnoOf(() => absent.ReadByte()) == EIO, "");
            }

            I2cDevice closed = I2cDevice.Open(FakePath, Hat);
            closed.Dispose();
            Expect("i2c_dispose_twice", Throws(() => closed.Dispose()), "none");
            Expect("i2c_disposed", Throws(() => closed.Write(new byte[] { 1 })), "ObjectDisposedException");
            string calls = Throws(() => closed.ReadByte()) + "," + Throws(() => closed.Read(new byte[2], 1)) + ","
                + Throws(() => closed.WriteRead(new byte[1], new byte[2])) + "," + Throws(() => closed.SetBusSpeed(100000));
            Report("i2c_disposed_calls", calls == "ObjectDisposedException,ObjectDisposedException,"
                + "ObjectDisposedException,ObjectDisposedException", "threw=" + calls);
        }

        // Threads share one device: each writes and reads back its own register.
        private static void CheckThreads(I2cDevice device)
        {
            _threadGood = new int[Threads];
            Thread[] threads = new Thread[Threads];
            for (int t = 0; t < Threads; t++)
            {
                int index = t;
                threads[t] = new Thread(() =>
                {
                    byte[] write = new byte[3];
                    byte[] read = new byte[2];
                    byte[] register = new byte[] { (byte)(0x60 + index) };
                    for (int i = 0; i < ThreadRounds; i++)
                    {
                        write[0] = register[0];
                        write[1] = (byte)index;
                        write[2] = (byte)i;
                        device.Write(write);
                        device.WriteRead(register, read);
                        if (read[0] == index && read[1] == i)
                        {
                            _threadGood[index]++;
                        }
                    }
                });
            }

            for (int t = 0; t < Threads; t++)
            {
                threads[t].Start();
            }

            bool joined = true;
            for (int t = 0; t < Threads; t++)
            {
                joined &= threads[t].Join(30000);
            }

            int good = 0;
            for (int t = 0; t < Threads; t++)
            {
                good += _threadGood[t];
            }

            Report("i2c_threads", joined && good == Threads * ThreadRounds, "good=" + good.ToString());
        }

        private static void CheckHat()
        {
            Report("hat_timer_of", RobotHat.TimerOf(0) == 0 && RobotHat.TimerOf(3) == 0 && RobotHat.TimerOf(4) == 1
                && RobotHat.TimerOf(15) == 3 && RobotHat.TimerOf(16) == 4 && RobotHat.TimerOf(17) == 4
                && RobotHat.TimerOf(18) == 5 && RobotHat.TimerOf(19) == 6, "");

            using (RobotHat hat = RobotHat.Open(FakePath, Hat))
            using (I2cDevice probe = I2cDevice.Open(FakePath, Hat))
            {
                Expect("hat_args_channel", Throws(() => hat.SetPulse(20, 0)), "ArgumentOutOfRangeException");
                Expect("hat_args_counts", Throws(() => hat.SetPulse(0, 65536)), "ArgumentOutOfRangeException");
                Expect("hat_args_timer", Throws(() => hat.SetTimer(7, 1, 1)), "ArgumentOutOfRangeException");
                Expect("hat_args_prescaler", Throws(() => hat.SetTimer(0, 0, 1)), "ArgumentOutOfRangeException");
                Expect("hat_args_period", Throws(() => hat.SetTimer(0, 1, 65536)), "ArgumentOutOfRangeException");
                Expect("hat_args_adc", Throws(() => hat.ReadAdc(8)), "ArgumentOutOfRangeException");
                Expect("hat_args_servo", Throws(() => new Servo(hat, -1)), "ArgumentOutOfRangeException");

                hat.SetTimer(0, 352, 4095);
                hat.SetTimer(4, 10, 4095);
                hat.SetTimer(6, 65536, 1);
                Report("hat_timer", ReadRegister(probe, 0x40) == 351 && ReadRegister(probe, 0x44) == 4095
                    && ReadRegister(probe, 0x50) == 9 && ReadRegister(probe, 0x54) == 4095
                    && ReadRegister(probe, 0x52) == 65535 && ReadRegister(probe, 0x56) == 1,
                    "psc0=" + ReadRegister(probe, 0x40).ToString() + " psc4=" + ReadRegister(probe, 0x50).ToString());

                hat.SetPulse(19, 1234);
                Report("hat_pulse_19", ReadRegister(probe, 0x33) == 1234, "");

                Servo steering = new Servo(hat, 2);
                int[] angles = { -90, 0, 90, 120, -120, 45 };
                int[] counts = { 102, 307, 511, 511, 102, 409 };
                string got = "";
                bool good = true;
                for (int i = 0; i < angles.Length; i++)
                {
                    steering.SetAngle(angles[i]);
                    int value = ReadRegister(probe, 0x22);
                    got += value.ToString() + ",";
                    good &= value == counts[i];
                }

                Report("hat_servo", good && steering.PulseMicroseconds == 2000, "counts=" + got);
                int writes = ReadRegister(probe, WriteCount);
                steering.SetAngle(-10);
                Report("hat_servo_one_write", ReadRegister(probe, WriteCount) == writes + 1, "");
                steering.Release();
                Report("hat_servo_release", ReadRegister(probe, 0x22) == 0 && steering.PulseMicroseconds == 0, "");

                // Pulses clamp to 500-2500 µs; counts = µs × 4095 / 20000.
                int[] pulses = { 100, 3000, 1000 };
                int[] pulseCounts = { 102, 511, 204 };
                int[] pulseKept = { 500, 2500, 1000 };
                got = "";
                good = true;
                for (int i = 0; i < pulses.Length; i++)
                {
                    steering.SetPulseMicroseconds(pulses[i]);
                    int value = ReadRegister(probe, 0x22);
                    got += value.ToString() + "/" + steering.PulseMicroseconds.ToString() + ",";
                    good &= value == pulseCounts[i] && steering.PulseMicroseconds == pulseKept[i];
                }

                Report("hat_servo_pulse_clamp", good, "counts/us=" + got);

                // Servos on channels 16, 18 and 19 set timers 4, 5 and 6 (registers 0x50-0x52, 0x54-0x56) to 50 Hz.
                Servo high16 = new Servo(hat, 16);
                Servo high18 = new Servo(hat, 18);
                Servo high19 = new Servo(hat, 19);
                high16.SetAngle(0);
                high18.SetAngle(90);
                high19.SetAngle(-90);
                Report("hat_servo_timer_high", ReadRegister(probe, 0x50) == 351 && ReadRegister(probe, 0x54) == 4095
                    && ReadRegister(probe, 0x51) == 351 && ReadRegister(probe, 0x55) == 4095
                    && ReadRegister(probe, 0x52) == 351 && ReadRegister(probe, 0x56) == 4095
                    && ReadRegister(probe, 0x30) == 307 && ReadRegister(probe, 0x32) == 511
                    && ReadRegister(probe, 0x33) == 102,
                    "psc4=" + ReadRegister(probe, 0x50).ToString() + " psc6=" + ReadRegister(probe, 0x52).ToString()
                    + " per6=" + ReadRegister(probe, 0x56).ToString());

                string adc = "";
                good = true;
                for (int channel = 0; channel < RobotHat.AdcChannelCount; channel++)
                {
                    int value = 100 + channel * 500;
                    probe.Write(new byte[] { (byte)(SetAdc + channel), (byte)(value >> 8), (byte)value });
                    int read = hat.ReadAdc(channel);
                    adc += read.ToString() + ",";
                    good &= read == value;
                }

                Report("hat_adc", good, "values=" + adc);
                probe.Write(new byte[] { SetAdc + 4, 0x08, 0x00 });  // 2048: 1650 mV at the pin, 4950 mV battery
                int battery = hat.ReadBatteryMillivolts();
                Report("hat_battery", battery == 4950, "mv=" + battery.ToString());

                // The ends of the 12-bit range: 0 and 3.3 V.
                probe.Write(new byte[] { SetAdc, 0, 0 });
                int zero = hat.ReadMillivolts(0);
                probe.Write(new byte[] { SetAdc, 0x0F, 0xFF });
                int full = hat.ReadMillivolts(0);
                Report("hat_millivolts", zero == 0 && full == 3300, "zero=" + zero.ToString() + " full=" + full.ToString());

                CheckHatThreads(hat, probe);

                long[] times = new long[Rounds];
                for (int i = 0; i < Rounds; i++)
                {
                    long t = IpcDiagnostics.NowNanoseconds;
                    steering.SetAngle(i % 61 - 30);
                    times[i] = IpcDiagnostics.NowNanoseconds - t;
                }

                Measure("hat_fake_servo", times);
            }

            RobotHat gone = RobotHat.Open(FakePath, Hat);
            gone.Dispose();
            string calls = Throws(() => gone.SetPulse(0, 0)) + "," + Throws(() => gone.ReadAdc(0)) + ","
                + Throws(() => gone.SetTimer(0, 1, 1)) + "," + Throws(() => gone.Dispose());
            Report("hat_disposed", calls == "ObjectDisposedException,ObjectDisposedException,ObjectDisposedException,none",
                "threw=" + calls);
        }

        // Threads share one RobotHat: each moves its own servo (channels 8-11) and reads its own ADC channel in turn.
        private static void CheckHatThreads(RobotHat hat, I2cDevice probe)
        {
            Servo[] servos = new Servo[Threads];
            for (int t = 0; t < Threads; t++)
            {
                servos[t] = new Servo(hat, 8 + t);
                probe.Write(new byte[] { (byte)(SetAdc + t), (byte)((1000 + 111 * t) >> 8), (byte)(1000 + 111 * t) });
            }

            int writes = ReadRegister(probe, WriteCount);
            _threadGood = new int[Threads];
            Thread[] threads = new Thread[Threads];
            for (int t = 0; t < Threads; t++)
            {
                int index = t;
                threads[t] = new Thread(() =>
                {
                    for (int i = 0; i < ThreadRounds; i++)
                    {
                        servos[index].SetPulseMicroseconds(1000 + 100 * index + i);
                        if (hat.ReadAdc(index) == 1000 + 111 * index)
                        {
                            _threadGood[index]++;
                        }
                    }
                });
            }

            for (int t = 0; t < Threads; t++)
            {
                threads[t].Start();
            }

            bool joined = true;
            for (int t = 0; t < Threads; t++)
            {
                joined &= threads[t].Join(30000);
            }

            int good = 0;
            bool registers = true;
            for (int t = 0; t < Threads; t++)
            {
                good += _threadGood[t];
                int last = 1000 + 100 * t + ThreadRounds - 1;
                registers &= ReadRegister(probe, 0x28 + t) == last * 4095 / 20000 && servos[t].PulseMicroseconds == last;
            }

            // One 3-byte write per servo update and per ADC request.
            int sent = ReadRegister(probe, WriteCount) - writes & 0xFFFF;
            Report("hat_threads", joined && good == Threads * ThreadRounds && registers && sent == Threads * ThreadRounds * 2,
                "good=" + good.ToString() + " registers=" + registers.ToString() + " writes=" + sent.ToString());
        }

        private static void CheckGpio()
        {
            int errno = ErrnoOf(() => GpioPin.Open(LedPin, GpioPinMode.Output).Dispose());
            if (errno == ENOENT || errno == ENOSYS)
            {
                Report("gpio_absent", true, "errno=" + errno.ToString());
                return;
            }

            Report("gpio_open_missing", ErrnoOf(() => GpioPin.Open("/dev/qflat-no-gpio", 0, LedPin, GpioPinMode.Input))
                == ENOENT, "");
            Expect("gpio_args_path", Throws(() => GpioPin.Open(null, 0, 1, GpioPinMode.Input)), "ArgumentNullException");
            Expect("gpio_args_pin", Throws(() => GpioPin.Open(-1, GpioPinMode.Input)), "ArgumentOutOfRangeException");
            Expect("gpio_args_bank", Throws(() => GpioPin.Open(GpioPin.DefaultPath, -1, 1, GpioPinMode.Input)),
                "ArgumentOutOfRangeException");
            Expect("gpio_args_mode", Throws(() => GpioPin.Open(InputPin, (GpioPinMode)7)), "ArgumentOutOfRangeException");
            Report("gpio_bad_pin", ErrnoOf(() => GpioPin.Open(58, GpioPinMode.Input)) == EINVAL, "");

            // The ACT LED is on (high) at boot; it ends on again.
            using (GpioPin led = GpioPin.Open(LedPin, GpioPinMode.Output))
            {
                bool low = led.Read();
                led.Write(true);
                bool high = led.Read();
                led.Write(false);
                bool low2 = led.Read();
                led.SetMode(GpioPinMode.Output, true);
                bool high2 = led.Read();
                Report("gpio_led", !low && high && !low2 && high2 && led.Mode == GpioPinMode.Output,
                    "levels=" + low.ToString() + "," + high.ToString() + "," + low2.ToString() + "," + high2.ToString());

                long[] writes = new long[Rounds];
                long[] reads = new long[Rounds];
                for (int i = 0; i < Rounds; i++)
                {
                    long t = IpcDiagnostics.NowNanoseconds;
                    led.Write((i & 1) == 0);
                    writes[i] = IpcDiagnostics.NowNanoseconds - t;
                    t = IpcDiagnostics.NowNanoseconds;
                    led.Read();
                    reads[i] = IpcDiagnostics.NowNanoseconds - t;
                }

                led.Write(true);
                Measure("gpio_write", writes);
                Measure("gpio_read", reads);
            }

            // GPIO 18 is a pulled-down input at boot that the Robot HAT doesn't route (22, its echo pin, would be driven);
            // only its pull changes, and it ends as it started.
            using (GpioPin input = GpioPin.Open(InputPin, GpioPinMode.InputPullUp))
            {
                Thread.Sleep(1);
                bool up = input.Read();
                input.SetMode(GpioPinMode.InputPullDown);
                Thread.Sleep(1);
                bool down = input.Read();
                Report("gpio_pull", up && !down && input.Mode == GpioPinMode.InputPullDown,
                    "up=" + up.ToString() + " down=" + down.ToString());

                string thrown = Throws(() => input.SetMode((GpioPinMode)7));
                Report("gpio_mode_unchanged", thrown == "ArgumentOutOfRangeException"
                    && input.Mode == GpioPinMode.InputPullDown && !input.Read(), "threw=" + thrown);
            }

            GpioPin closed = GpioPin.Open(InputPin, GpioPinMode.InputPullDown);
            closed.Dispose();
            Expect("gpio_dispose_twice", Throws(() => closed.Dispose()), "none");
            Expect("gpio_disposed", Throws(() => closed.Read()), "ObjectDisposedException");
            Expect("gpio_disposed_set_mode", Throws(() => closed.SetMode(GpioPinMode.InputPullDown)),
                "ObjectDisposedException");

            // A motor on the fake HAT, with the LED as its direction pin: high is reverse.
            using (RobotHat hat = RobotHat.Open(FakePath, Hat))
            using (I2cDevice probe = I2cDevice.Open(FakePath, Hat))
            using (GpioPin direction = GpioPin.Open(LedPin, GpioPinMode.Output))
            {
                Motor motor = new Motor(hat, 13, direction, false);
                motor.SetSpeed(50);
                bool forward = !direction.Read() && ReadRegister(probe, 0x2D) == 2047;
                motor.SetSpeed(-150);
                bool reverse = direction.Read() && ReadRegister(probe, 0x2D) == 4095 && motor.Speed == -100;
                Motor flipped = new Motor(hat, 13, direction, true);
                flipped.SetSpeed(25);
                bool reversed = direction.Read() && ReadRegister(probe, 0x2D) == 1023;
                flipped.Stop();
                bool stopped = ReadRegister(probe, 0x2D) == 0 && ReadRegister(probe, 0x43) == 9
                    && ReadRegister(probe, 0x47) == 4095;
                Report("hat_motor", forward && reverse && reversed && stopped, "forward=" + forward.ToString()
                    + " reverse=" + reverse.ToString() + " reversed=" + reversed.ToString() + " stopped=" + stopped.ToString());

                // A new motor drives its pin low; +150 clamps to full forward.
                Motor plain = new Motor(hat, 13, direction, false);
                bool built = !direction.Read() && direction.Mode == GpioPinMode.Output;
                plain.SetSpeed(150);
                Report("hat_motor_clamp", built && !direction.Read() && ReadRegister(probe, 0x2D) == 4095
                    && plain.Speed == 100, "built=" + built.ToString() + " counts=" + ReadRegister(probe, 0x2D).ToString());

                // Stop: off, and the direction pin low (idle) on both a plain and a reversed motor.
                plain.SetSpeed(-40);
                plain.Stop();
                bool stopLow = !direction.Read();
                flipped.SetSpeed(-40);
                flipped.Stop();
                bool flippedLow = !direction.Read();
                Report("hat_motor_stop", stopLow && flippedLow && ReadRegister(probe, 0x2D) == 0 && plain.Speed == 0
                    && flipped.Speed == 0, "low=" + stopLow.ToString() + " reversed_low=" + flippedLow.ToString());

                // PWM writes per change: the pulse goes to 0 first whenever the direction pin changes under it.
                int[] speeds = { 30, 60, -60, 0, 0 };
                int[] cost = { 1, 1, 2, 2, 1 };
                string costs = "";
                bool cheap = true;
                for (int i = 0; i < speeds.Length; i++)
                {
                    int before = ReadRegister(probe, WriteCount);
                    plain.SetSpeed(speeds[i]);
                    int spent = ReadRegister(probe, WriteCount) - before;
                    costs += spent.ToString() + ",";
                    cheap &= spent == cost[i];
                }

                Report("hat_motor_writes", cheap && !direction.Read() && ReadRegister(probe, 0x2D) == 0, "writes=" + costs);
                direction.Write(true);
            }
        }

        // The real bus, read-only: no HAT gives a NACK; a fitted HAT gives its ADC readings.
        private static void CheckBus()
        {
            int errno = ErrnoOf(() => I2cDevice.Open(BusPath, Hat).Dispose());
            if (errno == ENOENT)
            {
                Report("bus_absent", true, "");
                return;
            }

            // Opening sends nothing, so this is safe with or without the HAT.
            using (RobotHat byNumber = RobotHat.Open())
            {
                Report("bus_open_default", byNumber.Device.Path == BusPath
                    && byNumber.Device.Address == RobotHat.DefaultAddress, "path=" + byNumber.Device.Path);
            }

            using (RobotHat hat = RobotHat.Open(BusPath, Hat))
            {
                errno = ErrnoOf(() => hat.ReadAdc(0));
                if (errno == EIO)
                {
                    long[] times = new long[100];
                    for (int i = 0; i < times.Length; i++)
                    {
                        long t = IpcDiagnostics.NowNanoseconds;
                        ErrnoOf(() => hat.Device.Write(new byte[] { 0x20, 0, 0 }));
                        times[i] = IpcDiagnostics.NowNanoseconds - t;
                    }

                    Report("bus_nack", true, "no HAT at 0x14");
                    Measure("bus_nack_write3", times);
                    return;
                }

                string values = "";
                for (int channel = 0; channel < 5; channel++)
                {
                    values += hat.ReadAdc(channel).ToString() + ",";
                }

                int battery = hat.ReadBatteryMillivolts();
                Report("hat_real_adc", errno == -1 && battery > 0, "adc=" + values + " battery_mv=" + battery.ToString());
            }
        }

        private static int ReadRegister(I2cDevice device, int register)
        {
            byte[] value = new byte[2];
            device.WriteRead(new byte[] { (byte)register }, value);
            return value[0] << 8 | value[1];
        }

        private static string Hex(byte[] bytes)
        {
            string text = "";
            for (int i = 0; i < bytes.Length; i++)
            {
                text += bytes[i].ToString("X2");
            }

            return text;
        }

        private static byte[] Filled(int length, byte value)
        {
            byte[] bytes = new byte[length];
            for (int i = 0; i < length; i++)
            {
                bytes[i] = value;
            }

            return bytes;
        }

        private static bool AllEqual(byte[] bytes, int start, byte value)
        {
            for (int i = start; i < bytes.Length; i++)
            {
                if (bytes[i] != value)
                {
                    return false;
                }
            }

            return true;
        }

        // The exception's message; "" for no exception.
        private static string MessageOf(Body body)
        {
            try
            {
                body();
                return "";
            }
            catch (Exception e)
            {
                return e.Message;
            }
        }

        private static string Throws(Body body)
        {
            try
            {
                body();
                return "none";
            }
            catch (Exception e)
            {
                return e.GetType().Name;
            }
        }

        // The QnxException's errno; -1 for no exception, -2 for another exception.
        private static int ErrnoOf(Body body)
        {
            try
            {
                body();
                return -1;
            }
            catch (QnxException e)
            {
                return e.Errno;
            }
            catch (Exception)
            {
                return -2;
            }
        }

        private static void Expect(string name, string thrown, string expected) =>
            Report(name, thrown == expected, "threw=" + thrown + " expected=" + expected);

        private static void Measure(string name, long[] ns)
        {
            Sort(ns);
            Print("[DEV] measure name=" + name + " n=" + ns.Length.ToString() + " median_us=" + Us(ns[ns.Length / 2])
                + " p99_us=" + Us(ns[ns.Length * 99 / 100]) + " max_us=" + Us(ns[ns.Length - 1]));
        }

        private static string Us(long ns) => (ns / 1000).ToString() + "." + (ns % 1000 / 100).ToString();

        private static void Sort(long[] a)
        {
            for (int gap = a.Length / 2; gap > 0; gap /= 2)
            {
                for (int i = gap; i < a.Length; i++)
                {
                    long v = a[i];
                    int j = i;
                    for (; j >= gap && a[j - gap] > v; j -= gap)
                    {
                        a[j] = a[j - gap];
                    }

                    a[j] = v;
                }
            }
        }

        // Debug.WriteLine prints nothing on Mono without a debugger.
        private static void Print(string line)
        {
#if QFLAT_MONO
            Console.WriteLine(line);
#else
            Debug.WriteLine(line);
#endif
        }

        private static void Report(string name, bool pass, string details)
        {
            lock (_reportLock)
            {
                if (pass)
                {
                    _pass++;
                }
                else
                {
                    _fail++;
                }
            }

            Print("[DEV] check name=" + name + " pass=" + (pass ? "1" : "0") + " " + details + " at_ms="
                + ((IpcDiagnostics.NowNanoseconds - _start) / 1000000).ToString());
        }
    }
}
