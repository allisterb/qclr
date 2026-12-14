// On-target checks for QClr.Qnx's Scheduling on Mono (task 0031), run by tools/qclr_sched_test.py.
// Prints one "PASS name: detail" or "FAIL name: detail" line per check (and INFO lines, recorded only) and exits 1 on
// any failure. Ends at the scheduling it started with (a sporadic start comes back as OTHER).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using QClr.Qnx;

var failures = 0;
void Check(string name, bool ok, string detail)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}: {detail}");
    failures += ok ? 0 : 1;
}

string Now() => $"policy {Scheduling.Policy}, priority {Scheduling.Priority}, current {Scheduling.CurrentPriority}";

int LastCpu()
{
    var snapshot = RealTimeDiagnostics.Capture();
    return snapshot.Threads.First(t => t.Id == snapshot.CallingThreadId).LastCpu;
}

var startPolicy = Scheduling.Policy;
var startPriority = Scheduling.Priority;
Check("read", startPriority is >= 1 and <= 255 && Enum.IsDefined(startPolicy), Now());

Scheduling.Set(QnxSchedulingPolicy.Fifo, 20);
Check("set_fifo", Scheduling.Policy == QnxSchedulingPolicy.Fifo && Scheduling.Priority == 20 && Scheduling.CurrentPriority == 20, Now());

// a managed thread created now: recorded (Mono applies Thread.Priority's mapping when it starts one)
var seen = new List<string>();
var thread = new Thread(() => seen.Add(Now()));
thread.Start();
thread.Join();
Console.WriteLine($"INFO managed_thread_after_fifo_20: {seen[0]}");

Scheduling.Set(QnxSchedulingPolicy.RoundRobin, 15);
Check("set_round_robin", Scheduling.Policy == QnxSchedulingPolicy.RoundRobin && Scheduling.Priority == 15, Now());

try
{
    Scheduling.Set(QnxSchedulingPolicy.Fifo, 300);
    Check("bad_priority_refused", false, "accepted 300");
}
catch (QnxException e)
{
    Check("bad_priority_refused", e.Errno == 22 && Scheduling.Priority == 15 && Scheduling.Policy == QnxSchedulingPolicy.RoundRobin,
        $"errno {e.Errno}; {Now()}");
}

try
{
    Scheduling.Set(QnxSchedulingPolicy.Sporadic, 20);
    Check("sporadic_needs_its_method", false, "accepted");
}
catch (ArgumentException e)
{
    Check("sporadic_needs_its_method", true, e.Message);
}

Scheduling.SetSporadic(20, 8, TimeSpan.FromMilliseconds(2), TimeSpan.FromMilliseconds(10));
Console.WriteLine($"INFO sporadic_at_set: {Now()}");
Check("sporadic", Scheduling.Policy == QnxSchedulingPolicy.Sporadic && Scheduling.Priority == 20, Now());
int error = NativeScheduling.Sporadic(out int low, out int replenishments, out long periodNs, out long budgetNs);
Check("sporadic_fields", error == 0 && low == 8 && replenishments == 4 && periodNs == 10_000_000 && budgetNs == 2_000_000,
    $"errno {error}, low {low}, max replenishments {replenishments}, period {periodNs} ns, budget {budgetNs} ns");
Thread.Sleep(30);
Check("sporadic_after_period", Scheduling.Policy == QnxSchedulingPolicy.Sporadic, Now());
Scheduling.Set(QnxSchedulingPolicy.RoundRobin, startPriority);

// pinned to one CPU, the thread is seen only there (each check after a sleep, so it has been rescheduled)
var cpus = Environment.ProcessorCount;
var onCpu = new List<int>();
foreach (var cpu in new[] { 0, cpus - 1 })
{
    Scheduling.Pin(1u << cpu);
    for (var i = 0; i < 5; i++)
    {
        Thread.Sleep(2);
        onCpu.Add(LastCpu() == cpu ? 1 : 0);
    }
}
Check("pin_cpu0", onCpu.All(v => v == 1), $"10 looks on CPU 0 then CPU {cpus - 1}: {string.Join("", onCpu)} (1 = on the pinned CPU)");
try
{
    Scheduling.Pin(0);
    Check("pin_empty_refused", false, "accepted an empty mask");
}
catch (QnxException e)
{
    Check("pin_empty_refused", e.Errno == 22, $"errno {e.Errno}");
}
Scheduling.Pin(uint.MaxValue);

var endPolicy = startPolicy == QnxSchedulingPolicy.Sporadic ? QnxSchedulingPolicy.Other : startPolicy;
Scheduling.Set(endPolicy, startPriority);
Check("restored", Scheduling.Policy == endPolicy && Scheduling.Priority == startPriority,
    Now() + (startPolicy == QnxSchedulingPolicy.Sporadic ? " (started sporadic: restored as OTHER)" : ""));

Console.WriteLine($"summary fail={failures}");
return failures == 0 ? 0 : 1;
