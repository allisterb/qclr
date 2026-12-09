namespace QClr.Vsix
{
    using System;
    using System.ComponentModel.Design;
    using System.IO;
    using System.Linq;
    using EnvDTE;
    using EnvDTE80;
    using Microsoft.VisualStudio;
    using Microsoft.VisualStudio.Shell;
    using Microsoft.VisualStudio.Shell.Interop;
    using Task = System.Threading.Tasks.Task;

    /// <summary>
    /// "Debug on QNX" (task 0015): writes the launch configuration for the startup project to a file and starts it with
    /// DebugAdapterHost.Launch under the qclr-debug engine that QClrDebugAdapter.pkgdef registers. The adapter then builds,
    /// deploys and starts the app with dotnet run, as it does for VS Code. Start Debugging (F5) does the same when the
    /// sole startup project uses QClr.Sdk and nothing is being debugged. A Tier 0 (netrt1.0) project goes to
    /// <see cref="Tier0Debug"/> instead.
    /// </summary>
    internal static class DebugOnQnxCommand
    {
        #region Methods
        public static async Task InitializeAsync(AsyncPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            if (await package.GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commands)
                commands.AddCommand(new OleMenuCommand(
                    (sender, e) => package.JoinableTaskFactory.RunAsync(() => LaunchAsync(package)).FileAndForget("qclr/debugonqnx"),
                    new CommandID(CommandSet, CommandId)));

            // F5: Start Debugging on a QClr.Sdk startup project runs Debug on QNX instead of VS's own launch
            if (await package.GetServiceAsync(typeof(DTE)) is DTE2 dte)
            {
                Tier0Debug.Initialize(package, dte);
                startEvents = dte.Events.CommandEvents[StartCommandSet, StartCommandId];
                startEvents.BeforeExecute += (string guid, int id, object customIn, object customOut, ref bool cancelDefault) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    if (cancelDefault || dte.Debugger.CurrentMode != dbgDebugMode.dbgDesignMode || SoleStartupProject(dte) is not { } project ||
                        !UsesQClrSdk(project)) return;
                    cancelDefault = true;
                    package.JoinableTaskFactory.RunAsync(() => LaunchAsync(package, project)).FileAndForget("qclr/f5");
                };
            }
        }

        private static async Task LaunchAsync(AsyncPackage package, string? startup = null)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            try
            {
                var dte = await package.GetServiceAsync(typeof(DTE)) as DTE2 ?? throw new InvalidOperationException("Visual Studio's DTE isn't available.");
                var project = startup ?? StartupProject(dte) ?? throw new InvalidOperationException(
                    "No startup project: set a QClr.Sdk project as the startup project.");
                if (!UsesQClrSdk(project))
                    throw new InvalidOperationException($"{Path.GetFileName(project)} doesn't use QClr.Sdk: Debug on QNX debugs QClr.Sdk projects.");
                dte.ExecuteCommand("File.SaveAll");
                var settings = Path.Combine(Path.GetDirectoryName(project), "Properties", "launchSettings.json");
                var settingsText = File.Exists(settings) ? File.ReadAllText(settings) : null;
                var configuration = dte.Solution.SolutionBuild.ActiveConfiguration?.Name ?? "Debug";
                // Tier 0: VS's MIEngine with the SDP's GDB (task 0019), not qclr-debug
                var profile = LaunchConfiguration.Profile(settingsText);
                switch (Tier0Launch.Classify(File.ReadAllText(project), (string?)profile?["framework"]))
                {
                    case Tier0Project.Yes:
                        await Tier0Debug.LaunchAsync(package, project, configuration, profile);
                        return;
                    case Tier0Project.NeedsFramework:
                        throw new InvalidOperationException($"{Path.GetFileName(project)} targets netrt1.0 among other frameworks: choose one with \"framework\" in its QClr launch profile (Properties\\launchSettings.json).");
                }
                var json = LaunchConfiguration.For(project, configuration, settingsText);

                // DebugAdapterHost.Launch with the configuration in a file, as VSDebugAdapterHost's EngineLauncher does
                var file = Path.Combine(Path.GetTempPath(), "qclr-vs", Path.GetFileNameWithoutExtension(project) + ".launch.json");
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllText(file, json);
                object arguments = $"/LaunchJson:\"{file}\" /EngineGuid:\"{EngineGuid:D}\"";
                object? none = null;
                dte.Commands.Raise(HostCommandSet, HostLaunchCommandId, ref arguments, ref none);
            }
            // closing VS mid-build cancels: no message box then
            catch (Exception e) when (!ErrorHandler.IsCriticalException(e) && !(e is OperationCanceledException && package.DisposalToken.IsCancellationRequested))
            {
                VsShellUtilities.ShowMessageBox(package, e.Message, "Debug on QNX", OLEMSGICON.OLEMSGICON_WARNING,
                                                OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            }
        }

        private static bool UsesQClrSdk(string project)
        {
            try
            {
                return LaunchConfiguration.UsesQClrSdk(File.ReadAllText(project));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        // The startup project's .csproj when there is exactly one (several startup projects keep VS's own F5)
        private static string? SoleStartupProject(DTE2 dte)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return dte.Solution?.SolutionBuild?.StartupProjects is Array { Length: 1 } names && names.GetValue(0) is string name &&
                   dte.Solution.Item(name)?.FullName is { Length: > 0 } startup ? startup : null;
        }

        // The startup project's .csproj (the first, with several), or the project selected in Solution Explorer
        private static string? StartupProject(DTE2 dte)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (dte.Solution?.SolutionBuild?.StartupProjects is Array names && names.Length > 0 && names.GetValue(0) is string name &&
                dte.Solution.Item(name)?.FullName is { Length: > 0 } startup)
                return startup;
            // a loop, not LINQ: DTE objects are read on the UI thread (VSTHRD010 can't see into a lambda)
            if (dte.ActiveSolutionProjects is Array selected)
                foreach (var item in selected)
                    if (item is Project p && p.FullName is { Length: > 0 } path) return path;
            return null;
        }
        #endregion

        #region Fields
        /// <summary>The qclr-debug engine QClrDebugAdapter.pkgdef registers.</summary>
        public static readonly Guid EngineGuid = new Guid("581843A5-46D0-45CB-BB46-9BEDC65B9372");

        /// <summary>QClrPackage.vsct's command set and command.</summary>
        public static readonly Guid CommandSet = new Guid("D6690335-A677-44F3-B40F-5F87DDAEFAF1");

        public const int CommandId = 0x0100;

        // The Debug Adapter Host's DebugAdapterHost.Launch command (VSDebugAdapterHost's EngineLauncher sample)
        private const string HostCommandSet = "{0ddba113-7ac1-4c6e-a2ef-dcac3f9e731e}";
        private const int HostLaunchCommandId = 0x0101;

        // Debug.Start (F5): guidVSStd97, cmdidStart (stdidcmd.h)
        private const string StartCommandSet = "{5EFC7975-14BC-11CF-9B2B-00AA00573819}";
        private const int StartCommandId = 295;

        // Held so the COM event source isn't collected (DTE drops handlers when its CommandEvents object goes)
        private static CommandEvents? startEvents;
        #endregion
    }
}
