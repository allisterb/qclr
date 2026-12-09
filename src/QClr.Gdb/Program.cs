namespace QClr.Gdb;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

/// <summary>
/// qclr-gdb: <c>qclr-gdb --gdb PATH [--qnx-host DIR] [--qnx-target DIR] [GDB ARGS…]</c>. Starts GDB with the other
/// arguments (MIEngine's <c>--interpreter=mi</c> and the options' own, such as <c>-nx</c>) in a process group of its
/// own on this console, with <c>QNX_HOST</c> and <c>QNX_TARGET</c> set for it alone, and relays MI through
/// <see cref="MiRelay"/> (task 0019). Lines are relayed byte for byte (Latin-1, split on LF only), so no encoding is
/// assumed. GDB is in a job that dies with the relay, so it can't outlive a relay MIEngine kills. Exits with GDB's
/// exit code; 125 for its own errors.
/// </summary>
public static partial class Program
{
    #region Methods
    public static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Fail("Windows only (it interrupts GDB with a console Ctrl+Break)");
        }

        string? gdb = null, qnxHost = null, qnxTarget = null;
        var gdbArgs = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--gdb" or "--qnx-host" or "--qnx-target")
            {
                if (i + 1 >= args.Length)
                {
                    return Fail($"{args[i]} needs a value");
                }

                var value = args[++i];
                _ = args[i - 1] switch { "--gdb" => gdb = value, "--qnx-host" => qnxHost = value, _ => qnxTarget = value };
            }
            else
            {
                gdbArgs.Add(args[i]);
            }
        }

        if (gdb is null || !File.Exists(gdb))
        {
            return Fail($"no GDB at '{gdb}': pass --gdb <path to nto<arch>-gdb.exe>");
        }

        // QNX_HOST at least: the SDP's GDB refuses to start without it (and wants QNX_TARGET for the target's libraries)
        if ((qnxHost ?? Environment.GetEnvironmentVariable("QNX_HOST")) is null or "")
        {
            return Fail("GDB needs QNX_HOST and QNX_TARGET: pass --qnx-host <SDP>\\host\\win64\\x86_64 and --qnx-target <SDP>\\target\\qnx");
        }

        var start = new ProcessStartInfo(gdb)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            // its own group, so a console Ctrl+Break reaches GDB and not this relay
            CreateNewProcessGroup = true,
            StandardOutputEncoding = Encoding.Latin1,
            StandardErrorEncoding = Encoding.Latin1,
            StandardInputEncoding = Encoding.Latin1,
        };
        foreach (var a in gdbArgs) start.ArgumentList.Add(a);
        if (qnxHost is not null) start.Environment["QNX_HOST"] = qnxHost;
        if (qnxTarget is not null) start.Environment["QNX_TARGET"] = qnxTarget;

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new Win32Exception("no process");
        }
        catch (Win32Exception e)
        {
            return Fail($"can't start GDB '{gdb}': {e.Message}");
        }

        using (process)
        {
            // GDB dies with this relay (its job handle closes with the process); pdebug then ends the program
            var job = KillOnCloseJob();
            if (job == IntPtr.Zero || !AssignProcessToJobObject(job, process.Handle))
            {
                Console.Error.WriteLine($"qclr-gdb : warning : GDB isn't tied to the relay's lifetime (Win32 error {Marshal.GetLastPInvokeError()})");
            }

            return await Relay(process);
        }
    }

    private static async Task<int> Relay(Process process)
    {
        // GDB takes a break from 50 ms after it reports *running (measured); 100 to be safe
        var relay = new MiRelay(settleMs: 100);
        var output = new StreamWriter(Console.OpenStandardOutput(), Encoding.Latin1) { AutoFlush = true, NewLine = "\n" };
        var errorOutput = new StreamWriter(Console.OpenStandardError(), Encoding.Latin1) { AutoFlush = true, NewLine = "\n" };
        var outputGate = new object();
        bool Interrupt() => GenerateConsoleCtrlEvent(CtrlBreakEvent, (uint)process.Id);

        var fromGdb = Task.Run(async () =>
        {
            while (await ReadLine(process.StandardOutput) is { } line)
            {
                if (relay.FromGdb(line) is { } forwarded)
                {
                    lock (outputGate) output.WriteLine(forwarded);
                }
            }
        });
        var errors = Task.Run(async () =>
        {
            while (await ReadLine(process.StandardError) is { } line) errorOutput.WriteLine(line);
        });
        var toGdb = Task.Run(async () =>
        {
            using var input = new StreamReader(Console.OpenStandardInput(), Encoding.Latin1);
            while (await ReadLine(input) is { } line)
            {
                InputAction action;
                // the decision, the break and the answer under the output lock, so the ^done precedes the *stopped
                lock (outputGate)
                {
                    action = relay.FromDebugger(line, Interrupt);
                    if (action.Answer is { } answer) output.WriteLine(answer);
                }
                if (action.ToGdb is { } command)
                {
                    try
                    {
                        await process.StandardInput.WriteAsync(command + "\n");
                        await process.StandardInput.FlushAsync();
                    }
                    catch (IOException)
                    {
                        break; // GDB has gone
                    }
                }
            }
            // MIEngine closed our stdin: GDB's goes too
            try { process.StandardInput.Close(); }
            catch (IOException) { }
        });

        // Ends when GDB ends; if MIEngine closes our input first, GDB gets 5 s to exit by itself
        var finished = await Task.WhenAny(process.WaitForExitAsync(), toGdb);
        if (finished == toGdb && !process.WaitForExit(5000))
        {
            process.Kill(entireProcessTree: true);
        }
        await process.WaitForExitAsync();
        await Task.WhenAll(fromGdb, errors).WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
        return process.ExitCode;
    }

    /// <summary>
    /// The next line of <paramref name="reader"/> without its LF (and one CR before it), or null at the end. Unlike
    /// <see cref="TextReader.ReadLineAsync()"/>, a lone CR doesn't end a line, so MI commands are never split.
    /// </summary>
    public static async Task<string?> ReadLine(TextReader reader)
    {
        var line = new StringBuilder();
        var buffer = new char[1];
        while (await reader.ReadAsync(buffer, 0, 1) == 1)
        {
            if (buffer[0] == '\n')
            {
                if (line.Length > 0 && line[^1] == '\r') line.Length--;
                return line.ToString();
            }
            line.Append(buffer[0]);
        }
        return line.Length > 0 ? line.ToString() : null;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine("qclr-gdb : error : " + message);
        return ToolError;
    }

    // A job whose processes are killed when its last handle closes (this process's, which is never closed explicitly)
    private static unsafe IntPtr KillOnCloseJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new JobObjectExtendedLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose };
        return SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, &info, (uint)sizeof(JobObjectExtendedLimitInformation))
            ? job : IntPtr.Zero;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr CreateJobObjectW(IntPtr attributes, IntPtr name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetInformationJobObject(IntPtr job, int infoClass, void* info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    #endregion

    #region Fields
    private const int ToolError = 125;

    private const uint CtrlBreakEvent = 1;

    private const int JobObjectExtendedLimitInformationClass = 9;

    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    #endregion

    #region Child types
    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION (x64 layout through the natural alignment of its fields)
    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
    #endregion
}
