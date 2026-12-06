namespace QClr.Vsix
{
    using System;
    using System.Runtime.InteropServices;
    using System.Threading;
    using Microsoft.VisualStudio.Shell;
    using Task = System.Threading.Tasks.Task;

    /// <summary>
    /// QCLR's Visual Studio package (task 0015): the "Debug on QNX" command and F5 on QClr.Sdk projects. The qclr-debug
    /// engine itself is registered by QClrDebugAdapter.pkgdef, with no code.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid(PackageGuidString)]
    [ProvideMenuResource("Menus.ctmenu", 5)]
    // loads in the background when the solution has a QClr.Sdk project (Sdk.targets' QClr capability), so F5 is ready
    [ProvideUIContextRule(QClrProjectContextString, "QClr project", "QClr", new[] { "QClr" }, new[] { "SolutionHasProjectCapability:QClr" })]
    [ProvideAutoLoad(QClrProjectContextString, PackageAutoLoadFlags.BackgroundLoad)]
    public sealed class QClrPackage : AsyncPackage
    {
        #region Methods
        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress) =>
            await DebugOnQnxCommand.InitializeAsync(this);
        #endregion

        #region Fields
        /// <summary>The package's GUID (QClrPackage.vsct's guidQClrPackage).</summary>
        public const string PackageGuidString = "08edf43f-092f-4825-a0b9-e7c3f5fa3a3f";

        /// <summary>The UI context active while the solution has a QClr.Sdk project.</summary>
        public const string QClrProjectContextString = "67f919a5-e0e8-4265-a986-8006ca6247d0";
        #endregion
    }
}
