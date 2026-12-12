// PiCar-X servo demo: reads the battery, then moves the steering (P2), camera pan (P0) and camera tilt (P1) servos a
// little each way and back to centre, and releases them. Small angles, well inside the PiCar-X's limits (steering
// ±30°, pan ±90°, tilt -35..65°). Centre is the servo's own, without the PiCar-X calibration offsets.
// Stopping it mid-sweep (qclr-run's SIGTERM) skips the finally, since QNX Mono has no managed signal handling: the
// servos then hold their last angle until the next run, which centres them first, or a HAT reset.
using System;
using System.Threading;
using QClr.Devices;
using QClr.Qnx;

const int PanChannel = 0, TiltChannel = 1, SteeringChannel = 2;
const int StepMilliseconds = 600;

using var hat = RobotHat.Open();
int battery = hat.ReadBatteryMillivolts();
Console.WriteLine($"battery {battery / 1000.0:F2} V");
if (battery < 6500)
{
    Console.WriteLine("battery below 6.5 V: charge it first");
    return 1;
}

var steering = new Servo(hat, SteeringChannel);
var pan = new Servo(hat, PanChannel);
var tilt = new Servo(hat, TiltChannel);
Servo[] all = [steering, pan, tilt];
try
{
    foreach (var s in all) s.SetAngle(0);
    Thread.Sleep(StepMilliseconds);

    Sweep("steering", steering, 15);
    Sweep("camera pan", pan, 20);
    Sweep("camera tilt", tilt, 15);
}
finally
{
    // centred, then released, so nothing holds or strains when the program ends; each step on its own, so a failed
    // write neither skips the other servos nor hides the exception that got here
    bool centred = Each(all, s => s.SetAngle(0), "centre");
    Thread.Sleep(StepMilliseconds);
    bool released = Each(all, s => s.Release(), "release");
    Console.WriteLine(centred && released ? "servos centred and released" : "cleanup incomplete: reset the HAT (RST)");
}
return 0;

static bool Each(Servo[] servos, Action<Servo> step, string what)
{
    bool ok = true;
    foreach (var s in servos)
    {
        try { step(s); }
        catch (QnxException e)
        {
            Console.WriteLine($"couldn't {what} P{s.Channel}: {e.Message}");
            ok = false;
        }
    }
    return ok;
}

// centre, +degrees, centre, -degrees, centre
static void Sweep(string name, Servo servo, int degrees)
{
    foreach (int angle in new[] { degrees, 0, -degrees, 0 })
    {
        Console.WriteLine($"{name} {angle:+0;-0;0}°");
        servo.SetAngle(angle);
        Thread.Sleep(StepMilliseconds);
    }
}
