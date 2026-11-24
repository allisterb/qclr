// In-process xunit v2 runner for dotnet/runtime's library tests on Mono on QNX.
// Usage: LibTestRunner <tests.dll> [-notrait name=value ...] [-class Type ...] [-method Type.Method ...]
//        LibTestRunner --references <libdir> <assembly> ...   (prints the <libdir> assemblies they need)
// Prints one [START] line per test (so a hang names its test), [FAIL]/[SKIP] details and a final [SUMMARY] line;
// exit code 0 when no test failed, 1 when one did, 2 on a usage or discovery error.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using Xunit.Abstractions;
using Xunit.Runners;

// The runner's own lines go out as UTF-8 whatever console (or none) it inherits: on Windows Console.Out takes the
// console's code page, so xunit's "··· truncation mark and non-ASCII arguments in a reference run's test names vary
// from run to run. A private writer, not Console.SetOut: System.Console's tests replace and dispose Console.Out (its
// default writer is leaveOpen, so survives that). The 64K buffer sends each line, [FAIL] blocks included, as one write,
// so a test's own console output cannot land inside it. Assumes stdout is a byte stream (Windows and Unix consoles;
// not the Android System.Console's logcat stream).
var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 1 << 16) { AutoFlush = true };

if (args is ["--references", var libDir, .. var roots])
    return References(libDir, roots);
if (args.Length == 0 || !File.Exists(args[0]))
    return Usage("missing test assembly");

var noTraits = new List<(string Name, string Value)>();
var classes = new HashSet<string>(StringComparer.Ordinal);
var methods = new HashSet<string>(StringComparer.Ordinal);
for (var i = 1; i < args.Length; i++)
{
    if (i + 1 >= args.Length)
        return Usage($"{args[i]} needs a value");
    var value = args[++i];
    switch (args[i - 1])
    {
        case "-notrait" when value.IndexOf('=') is > 0 and var eq:
            noTraits.Add((value[..eq], value[(eq + 1)..]));
            break;
        case "-class":
            classes.Add(value);
            break;
        case "-method":
            methods.Add(value);
            break;
        default:
            return Usage($"unknown option {args[i - 1]} {value}");
    }
}

bool Included(ITestCase tc) =>
    !noTraits.Any(t => tc.Traits.TryGetValue(t.Name, out var values) && values.Contains(t.Value, StringComparer.OrdinalIgnoreCase))
    && (classes.Count == 0 || classes.Contains(tc.TestMethod.TestClass.Class.Name))
    && (methods.Count == 0 || methods.Contains($"{tc.TestMethod.TestClass.Class.Name}.{tc.TestMethod.Method.Name}"));

var done = new ManualResetEventSlim();
var errors = new ConcurrentBag<string>();
ExecutionCompleteInfo? summary = null;
var output = new object();
void Print(string text) { lock (output) stdout.WriteLine(text); }

// Without app domains xunit loads the test assembly (and its references) by name, which the runner's deps.json does
// not list: resolve those from the test assembly's folder.
var testDir = Path.GetDirectoryName(Path.GetFullPath(args[0]))!;
AssemblyLoadContext.Default.Resolving += (context, name) =>
    File.Exists(Path.Combine(testDir, name.Name + ".dll")) ? context.LoadFromAssemblyPath(Path.Combine(testDir, name.Name + ".dll")) : null;

// What the platform checks (TestPlatforms, PlatformDetection) will see.
var oses = new[] { "LINUX", "ANDROID", "FREEBSD", "OSX", "WINDOWS", "QNX" }
    .Where(os => RuntimeInformation.IsOSPlatform(OSPlatform.Create(os)));
Print($"[PLATFORM] {RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}; " +
      $"rid={RuntimeInformation.RuntimeIdentifier}; IsOSPlatform: {string.Join(",", oses)}");

using var runner = AssemblyRunner.WithoutAppDomain(Path.GetFullPath(args[0]));
runner.TestCaseFilter = Included;
runner.OnDiscoveryComplete = info => Print($"[DISCOVERED] {info.TestCasesDiscovered} test cases, running {info.TestCasesToRun}");
runner.OnTestStarting = info => Print($"[START] {info.TestDisplayName}");
runner.OnTestFailed = info => Print($"[FAIL] {info.TestDisplayName}\n  {info.ExceptionType}: {info.ExceptionMessage}\n{info.ExceptionStackTrace}");
runner.OnTestSkipped = info => Print($"[SKIP] {info.TestDisplayName}: {info.SkipReason}");
runner.OnErrorMessage = info =>
{
    errors.Add(info.ExceptionType);
    Print($"[ERROR] {info.MesssageType}: {info.ExceptionType}: {info.ExceptionMessage}\n{info.ExceptionStackTrace}");
};
runner.OnExecutionComplete = info => { summary = info; done.Set(); };

// Sequential, as runtime's own runs on small devices: one test at a time keeps a hang attributable to its [START].
runner.Start(new AssemblyRunnerStartOptions { Parallel = false, PreEnumerateTheories = false });
done.Wait();
while (runner.Status != AssemblyRunnerStatus.Idle)  // Dispose throws while the runner is still finishing
    Thread.Sleep(50);

var s = summary!;
Print($"[SUMMARY] total={s.TotalTests} failed={s.TestsFailed} skipped={s.TestsSkipped} errors={errors.Count} time={s.ExecutionTime:F1}s");
return s.TestsFailed > 0 || !errors.IsEmpty ? 1 : 0;

// Prints the names of the <libDir> assemblies the <roots> reference, directly or through each other, one per line, so
// the caller can stage only those on a small target.
static int References(string libDir, string[] roots)
{
    var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
    var pending = new Queue<string>(roots);
    while (pending.TryDequeue(out var path))
    {
        using var pe = new PEReader(File.OpenRead(path));
        if (!pe.HasMetadata)
            continue;
        var md = pe.GetMetadataReader();
        foreach (var name in md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name)))
        {
            var lib = Path.Combine(libDir, name + ".dll");
            if (File.Exists(lib) && found.Add(name))
                pending.Enqueue(lib);
        }
    }
    foreach (var name in found)
        Console.WriteLine(name);
    return 0;
}

static int Usage(string message)
{
    Console.Error.WriteLine($"LibTestRunner: {message}\nusage: LibTestRunner <tests.dll> [-notrait name=value ...] [-class Type ...] [-method Type.Method ...]\n" +
                            "       LibTestRunner --references <libdir> <assembly> ...");
    return 2;
}
