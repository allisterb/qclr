# QClr.PiHw.RobotHat

A C# driver for SunFounder's Robot HAT V4, the board on the PiCar-X, for programs on
[QCLR](https://github.com/allisterb/qclr)'s Mono runtime (`net10.0` projects on `QClr.Sdk`) on a Raspberry Pi running
QNX 8. Written from the HAT's register protocol, over [QClr.Qnx](https://www.nuget.org/packages/QClr.Qnx)'s I2C and
GPIO.

- `RobotHat`: the HAT's MCU at I2C 0x14 on `/dev/i2c1`. It has 20 PWM channels on 7 timers (`SetTimer`, `SetPulse`),
  an 8-channel 12-bit ADC (`ReadAdc`, `ReadMillivolts`, `ReadBatteryMillivolts`), and `ResetMcu`.
- `Servo`: a hobby servo on a PWM channel (`SetAngle`, `SetPulseMicroseconds`, `Release`).
- `Motor`: a DC motor on the HAT's driver, with speed on a PWM channel and direction on a `GpioPin` from QClr.Qnx
  (`SetSpeed`, `Stop`). On the PiCar-X the left motor is PWM 13 with BCM 23, the right PWM 12 with BCM 24.

```csharp
using QClr.Devices;

using var hat = RobotHat.Open();
System.Console.WriteLine($"battery {hat.ReadBatteryMillivolts()} mV");
var pan = new Servo(hat, 0);
pan.SetAngle(30);
```

The calls are thread-safe, and register writes allocate nothing. QNX's I2C driver for the Pi must be running so that
`/dev/i2c1` exists (for example `i2c-bcm2711 -p0xfe804000 --u1`), and the program needs access to it, and to GPIO for
`Motor` and `ResetMcu` (usually root). MIT licence.
