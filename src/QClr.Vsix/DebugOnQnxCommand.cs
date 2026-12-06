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
    /// deploys and starts the app with dotnet run, as it does for VS Code.
    /// </summary>
    internal static class DebugOnQnxCommand
    {
        #region Methods
        public static async Task InitializeAsync(AsyncPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            if (await package.GetServiceAsync(typeof(IMenuCommandService)) is not OleMenuCommandService commands) return;
            commands.AddCommand(new OleMenuCommand(
                (sender, e) => package.JoinableTaskFactory.RunAsync(() => LaunchAsync(package)).FileAndForget("qclr/debugonqnx"),
                new CommandID(CommandSet, CommandId)));
        }

        private static async Task LaunchAsync(AsyncPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            try
            {
                var dte = await package.GetServiceAsync(typeof(DTE)) as DTE2 ?? throw new InvalidOperationException("Visual Studio's DTE isn't available.");
                var project = StartupProject(dte) ?? throw new InvalidOperationException(
                    "No startup project: set a QClr.Sdk project as the startup project.");
                if (!LaunchConfiguration.UsesQClrSdk(File.ReadAllText(project)))
                    throw new InvalidOperationException($"{Path.GetFileName(project)} doesn't use QClr.Sdk: Debug on QNX debugs QClr.Sdk projects.");
                dte.ExecuteCommand("File.SaveAll");
                var settings = Path.Combine(Path.GetDirectoryName(project), "Properties", "launchSettings.json");
                var json = LaunchConfiguration.For(project, dte.Solution.SolutionBuild.ActiveConfiguration?.Name ?? "Debug",
                                                   File.Exists(settings) ? File.ReadAllText(settings) : null);

                // DebugAdapterHost.Launch with the configuration in a file, as VSDebugAdapterHost's EngineLauncher does
                var file = Path.Combine(Path.GetTempPath(), "qclr-vs", Path.GetFileNameWithoutExtension(project) + ".launch.json");
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllText(file, json);
                object arguments = $"/LaunchJson:\"{file}\" /EngineGuid:\"{EngineGuid:D}\"";
                object? none = null;
                dte.Commands.Raise(HostCommandSet, HostLaunchCommandId, ref arguments, ref none);
            }
            catch (Exception e) when (!ErrorHandler.IsCriticalException(e))
            {
                VsShellUtilities.ShowMessageBox(package, e.Message, "Debug on QNX", OLEMSGICON.OLEMSGICON_WARNING,
                                                OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            }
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
        #endregion
    }
}
