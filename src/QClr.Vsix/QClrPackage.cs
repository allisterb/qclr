namespace QClr.Vsix
{
    using System;
    using System.Runtime.InteropServices;
    using System.Threading;
    using Microsoft.VisualStudio.Shell;
    using Task = System.Threading.Tasks.Task;

    /// <summary>
    /// QCLR's Visual Studio package (task 0015): the "Debug on QNX" command. The qclr-debug engine itself is registered
    /// by QClrDebugAdapter.pkgdef, with no code; this package loads only when the command is first used.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid(PackageGuidString)]
    [ProvideMenuResource("Menus.ctmenu", 3)]
    public sealed class QClrPackage : AsyncPackage
    {
        #region Methods
        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress) =>
            await DebugOnQnxCommand.InitializeAsync(this);
        #endregion

        #region Fields
        /// <summary>The package's GUID (QClrPackage.vsct's guidQClrPackage).</summary>
        public const string PackageGuidString = "08edf43f-092f-4825-a0b9-e7c3f5fa3a3f";
        #endregion
    }
}
