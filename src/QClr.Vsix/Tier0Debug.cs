namespace QClr.Vsix
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Xml.Linq;
    using EnvDTE;
    using EnvDTE80;
    using Microsoft.VisualStudio;
    using Microsoft.VisualStudio.Shell;
    using Microsoft.VisualStudio.Shell.Interop;
    using Microsoft.VisualStudio.Threading;
    using Newtonsoft.Json.Linq;
    using Task = System.Threading.Tasks.Task;
    using TaskScheduler = System.Threading.Tasks.TaskScheduler;

    /// <summary>
    /// F5 on a Tier 0 (netrt1.0) project (task 0019): builds it with <c>-t:QClrWriteNativeDebugOptions</c> (streamed to the
    /// QCLR Output pane), then starts VS's own MIEngine with the options that wrote: MIEngine runs qclr-gdb (in the .vsix's
    /// gdb\ folder), which runs the SDP's GDB against the target's qconn. When the session ends, the uploaded program is
    /// removed over SSH (<c>-t:QClrRemoveNativeDebugUpload</c>). The QClr launch profile's <c>target</c> and <c>args</c>
    /// apply. One launch at a time; closing VS stops the build or cleanup.
    /// </summary>
    internal static class Tier0Debug
    {
        #region Methods
        /// <summary>Hooks the end of debugging sessions, for the cleanup. Called once, on the UI thread.</summary>
        public static void Initialize(AsyncPackage package, DTE2 dte)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            debuggerEvents = dte.Events.DebuggerEvents;
            debuggerEvents.OnEnterDesignMode += reason =>
            {
                if (Interlocked.Exchange(ref session, null) is { } ended)
                    package.JoinableTaskFactory.RunAsync(() => RemoveUploadAsync(package, ended)).FileAndForget("qclr/tier0cleanup");
            };
        }

        /// <summary>Builds and launches <paramref name="project"/>; throws <see cref="InvalidOperationException"/> with the message to show.</summary>
        public static async Task LaunchAsync(AsyncPackage package, string project, string configuration, JObject? profile)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            // a second F5 while ILCompiler runs would build the same obj\ twice and lose the first upload
            if (Interlocked.Exchange(ref launching, 1) == 1)
            {
                (await PaneAsync(package)).Activate();
                return;
            }
            try
            {
                await LaunchOnceAsync(package, project, configuration, profile);
            }
            finally
            {
                Interlocked.Exchange(ref launching, 0);
            }
        }

        private static async Task LaunchOnceAsync(AsyncPackage package, string project, string configuration, JObject? profile)
        {
            // "Debug on QNX" runs in any mode: a second session would replace the first's cleanup
            if (Volatile.Read(ref session) is not null)
                throw new InvalidOperationException("A Tier 0 debugging session is running: stop it first.");
            if (!MiEngineRegistered())
                throw new InvalidOperationException("Debugging a Tier 0 program needs Visual Studio's native MI debugger (MIEngine), which installs with .NET or C++ debugging. Add one of those workloads.");
            var target = Tier0Launch.Name(profile?["target"] switch
            {
                null => null,
                JValue { Type: JTokenType.String or JTokenType.Null } value => (string?)value,
                _ => throw new InvalidOperationException("The launch profile's \"target\" must be a string.")
            }, "The launch profile's target");
            if (Tier0Launch.Name(configuration, "The configuration") is null) throw new InvalidOperationException("No configuration is selected.");
            var arguments = Tier0Launch.Arguments(profile?["args"] switch
            {
                null => Array.Empty<string>(),
                JArray array when array.All(a => a.Type == JTokenType.String) => array.Select(a => (string)a!),
                _ => throw new InvalidOperationException("The launch profile's \"args\" must be an array of strings.")
            });
            var pane = await PaneAsync(package);
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            pane.Clear();
            pane.Activate();

            var name = Path.GetFileNameWithoutExtension(project);
            var work = Path.Combine(Path.GetTempPath(), "qclr-vs");
            Directory.CreateDirectory(work);
            var argumentsFile = Path.Combine(work, $"tier0-args-{Guid.NewGuid():N}.txt");
            File.WriteAllText(argumentsFile, Tier0Launch.ArgumentsFileText(arguments), new UTF8Encoding(false));
            var relay = Path.Combine(Path.GetDirectoryName(typeof(Tier0Debug).Assembly.Location), "gdb", "qclr-gdb.exe");
            var build = new List<string>
            {
                "build", project, "-c", configuration, "-f", Tier0Launch.Framework, "-t:QClrWriteNativeDebugOptions", "-tl:off",
                "-nologo", "-v:m", "-p:QClrGdbRelay=" + Tier0Launch.MsBuildEscape(relay),
                "-p:QClrDebugArgumentsFile=" + Tier0Launch.MsBuildEscape(argumentsFile)
            };
            if (target is not null) build.Add("-p:QClrTarget=" + target);

            pane.OutputStringThreadSafe($"Building {name} for debugging on QNX ({configuration})\n");
            int exit;
            IReadOnlyList<string> output;
            try
            {
                (exit, output) = await RunAsync(build, Path.GetDirectoryName(project), pane, package.DisposalToken);
            }
            finally
            {
                File.Delete(argumentsFile);
            }
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var (options, remote, resolvedTarget, firstError) = Tier0Launch.ReadOutput(output);
            if (exit != 0 || options is null || remote is null || resolvedTarget is null || !File.Exists(options))
                throw new InvalidOperationException($"Building {name} for debugging failed" +
                                                    (firstError is null ? "" : $": {firstError}") + "\n\nThe QCLR pane in the Output window has the build's output.");

            var xml = File.ReadAllText(options);
            var exe = (string?)XDocument.Parse(xml).Root?.Attribute("ExePath") ?? throw new InvalidOperationException($"{options} has no ExePath.");
            // the target gdb-options resolved, so the cleanup goes where the upload went
            Interlocked.Exchange(ref session, new Session(project, configuration, resolvedTarget, remote));
            try
            {
                var debugger = await package.GetServiceAsync(typeof(SVsShellDebugger)) as IVsDebugger4
                    ?? throw new InvalidOperationException("Visual Studio's debugger service isn't available.");
                debugger.LaunchDebugTargets4(1, new[]
                {
                    new VsDebugTargetInfo4
                    {
                        dlo = (uint)DEBUG_LAUNCH_OPERATION.DLO_CreateProcess, bstrExe = exe, bstrOptions = xml,
                        guidLaunchDebugEngine = miEngine
                    }
                }, new VsDebugTargetProcessInfo[1]);
            }
            catch (Exception e) when (!ErrorHandler.IsCriticalException(e))
            {
                // no session to end: clean up now (the upload may not exist; removing it is harmless). VS has shown its own
                // dialog for a failed launch, so this one goes to the pane.
                if (Interlocked.Exchange(ref session, null) is { } failed)
                    package.JoinableTaskFactory.RunAsync(() => RemoveUploadAsync(package, failed)).FileAndForget("qclr/tier0cleanup");
                pane.OutputStringThreadSafe($"Starting the debugger failed: {e.Message}\n");
                if (e is InvalidOperationException) throw;
            }
        }

        // Removes a session's upload with the SDK's target (which knows qclr-run and the targets file)
        private static async Task RemoveUploadAsync(AsyncPackage package, Session s)
        {
            var pane = await PaneAsync(package);
            var clean = new List<string>
            {
                "msbuild", s.Project, "-p:Configuration=" + s.Configuration, "-p:TargetFramework=" + Tier0Launch.Framework,
                "-t:QClrRemoveNativeDebugUpload", "-tl:off", "-nologo", "-v:m", "-p:QClrDebugUpload=" + s.Remote, "-p:QClrTarget=" + s.Target
            };
            await RunAsync(clean, Path.GetDirectoryName(s.Project), pane, package.DisposalToken);
        }

        // dotnet with these arguments, off the UI thread, its output copied to the pane line by line; the exit code and the
        // lines. Cancelling kills its process tree (MSBuild's nodes too). OutputStringThreadSafe is the pane's one method
        // for any thread (VSTHRD010 can't tell).
#pragma warning disable VSTHRD010
        private static async System.Threading.Tasks.Task<(int Exit, IReadOnlyList<string> Lines)> RunAsync(IEnumerable<string> arguments, string folder,
                                                                                                    IVsOutputWindowPane pane, CancellationToken cancel)
        {
            await TaskScheduler.Default;
            var info = new ProcessStartInfo("dotnet", string.Join(" ", arguments.Select(Tier0Launch.WindowsArgument)))
            {
                WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            info.EnvironmentVariables["DOTNET_CLI_UI_LANGUAGE"] = "en";
            var lines = new List<string>();
            try
            {
                using var process = System.Diagnostics.Process.Start(info);
                using var _ = cancel.Register(() => KillTree(process.Id));
                async Task PumpAsync(StreamReader reader)
                {
                    while (await reader.ReadLineAsync() is { } line)
                    {
                        lock (lines) lines.Add(line);
                        pane.OutputStringThreadSafe(line + "\n");
                    }
                }
                await Task.WhenAll(PumpAsync(process.StandardOutput), PumpAsync(process.StandardError));
                process.WaitForExit();
                return (process.ExitCode, lines);
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                pane.OutputStringThreadSafe($"Couldn't start dotnet: {e.Message}\n");
                return (-1, lines);
            }
        }
#pragma warning restore VSTHRD010

        // Process.Kill on .NET Framework leaves MSBuild's worker nodes running
        private static void KillTree(int pid)
        {
            try
            {
                using var kill = System.Diagnostics.Process.Start(new ProcessStartInfo("taskkill", $"/T /F /PID {pid}")
                {
                    UseShellExecute = false, CreateNoWindow = true
                });
            }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private static async System.Threading.Tasks.Task<IVsOutputWindowPane> PaneAsync(AsyncPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var window = await package.GetServiceAsync(typeof(SVsOutputWindow)) as IVsOutputWindow
                ?? throw new InvalidOperationException("Visual Studio's Output window isn't available.");
            var guid = paneGuid;
            if (window.GetPane(ref guid, out var pane) != VSConstants.S_OK || pane is null)
            {
                window.CreatePane(ref guid, "QCLR", 1, 1);
                window.GetPane(ref guid, out pane);
            }
            return pane;
        }

        // AD7Metrics\Engine\{MIEngine} in VS's configuration hive (fact 1)
        private static bool MiEngineRegistered()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            using var root = VSRegistry.RegistryRoot(__VsLocalRegistryType.RegType_Configuration);
            using var key = root?.OpenSubKey(@"AD7Metrics\Engine\" + miEngine.ToString("B").ToUpperInvariant());
            return key != null;
        }
        #endregion

        #region Fields
        // MIEngine, "Native (MI-based)" (fact 1)
        private static readonly Guid miEngine = new Guid("EA6637C6-17DF-45B5-A183-0951C54243BC");

        // The QCLR Output pane
        private static readonly Guid paneGuid = new Guid("4B1B0E5D-6E0B-4D59-9C55-2F6B6C0E9A31");

        // The session waiting for its cleanup: set just before launching, taken when the session ends (or the launch fails)
        private static Session? session;

        // 1 while a launch builds
        private static int launching;

        // Held so the COM event source isn't collected
        private static DebuggerEvents? debuggerEvents;
        #endregion

        #region Child types
        private sealed class Session
        {
            #region Constructors
            public Session(string project, string configuration, string target, string remote) =>
                (Project, Configuration, Target, Remote) = (project, configuration, target, remote);
            #endregion

            #region Properties
            public string Project { get; }

            public string Configuration { get; }

            public string Target { get; }

            public string Remote { get; }
            #endregion
        }
        #endregion
    }
}
