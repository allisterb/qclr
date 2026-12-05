namespace QClr.Run.Tests;

using System.Collections.Generic;
using Xunit;

/// <summary>The <c>deployed</c> file and the choice of runtime folders to prune (task 0011, "Remote layout" and "Space").</summary>
public sealed class DeployedTests
{
    private const string NanoA = "nanoclr-x86_64-aaaaaaaaaaaa";

    private const string NanoB = "nanoclr-x86_64-bbbbbbbbbbbb";

    private const string NanoC = "nanoclr-x86_64-cccccccccccc";

    private const string NanoArm = "nanoclr-aarch64-dddddddddddd";

    private const string MonoA = "mono-x86_64-eeeeeeeeeeee";

    private const string AppFolder = "/tmp/qclr/apps/App-nanoclr";

    private const string DeployDir = "/data/picar";

    private static readonly string[] allRuntimes = [NanoA, NanoB, NanoC, NanoArm, MonoA];

    private static IReadOnlySet<string> Existing(params string[] folders) => new HashSet<string>(folders);

    [Fact]
    public void ParseDeployed_ReadsRuntimeAndFolderPerLine() =>
        Assert.Equal([(NanoA, AppFolder), (MonoA, DeployDir)], Deployer.ParseDeployed($"{NanoA} {AppFolder}\n{MonoA} {DeployDir}\n"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\n\n")]
    [InlineData("   \n\t\n")]
    public void ParseDeployed_NothingUsable_IsEmpty(string? text) => Assert.Empty(Deployer.ParseDeployed(text));

    [Fact]
    public void ParseDeployed_IgnoresBlankAndOneFieldLines()
    {
        var parsed = Deployer.ParseDeployed($"\n{NanoA}\n  \n{NanoB} {AppFolder}\n /only-folder\nlast-without-newline\n");

        Assert.Equal([(NanoB, AppFolder)], parsed);
    }

    [Fact]
    public void ParseDeployed_TrimsCrAndSurroundingSpaces() =>
        Assert.Equal([(NanoA, AppFolder), (NanoB, DeployDir)], Deployer.ParseDeployed($"{NanoA} {AppFolder}\r\n  {NanoB} {DeployDir}  \r\n"));

    [Fact]
    public void ParseDeployed_LastLineWithoutNewline_IsRead() =>
        Assert.Equal([(NanoA, AppFolder)], Deployer.ParseDeployed($"{NanoA} {AppFolder}"));

    [Fact]
    public void FormatDeployed_Empty_AddsOneLine() =>
        Assert.Equal($"{NanoA} {AppFolder}\n", Deployer.FormatDeployed([], NanoA, AppFolder));

    [Fact]
    public void FormatDeployed_NewFolder_IsAddedAndOthersKept() =>
        Assert.Equal($"{MonoA} {DeployDir}\n{NanoA} {AppFolder}\n", Deployer.FormatDeployed([(MonoA, DeployDir)], NanoA, AppFolder));

    [Fact]
    public void FormatDeployed_RedeployedFolder_ReplacesItsLineAndKeepsTheOthers()
    {
        var text = Deployer.FormatDeployed([(NanoA, AppFolder), (MonoA, DeployDir), (NanoC, "/data/other")], NanoB, AppFolder);

        Assert.Equal($"{MonoA} {DeployDir}\n{NanoC} /data/other\n{NanoB} {AppFolder}\n", text);
    }

    [Fact]
    public void FormatDeployed_DuplicateLinesForTheFolder_BecomeOne()
    {
        var text = Deployer.FormatDeployed([(NanoA, AppFolder), (NanoC, AppFolder)], NanoB, AppFolder);

        Assert.Equal($"{NanoB} {AppFolder}\n", text);
    }

    [Fact]
    public void FormatDeployed_FolderComparisonIsExact()
    {
        var text = Deployer.FormatDeployed([(NanoA, AppFolder + "2")], NanoB, AppFolder);

        Assert.Equal($"{NanoA} {AppFolder}2\n{NanoB} {AppFolder}\n", text);
    }

    [Fact]
    public void FormatDeployedThenParse_RoundTrips()
    {
        var deployed = Deployer.ParseDeployed(Deployer.FormatDeployed([(MonoA, DeployDir)], NanoA, AppFolder));

        Assert.Equal([(MonoA, DeployDir), (NanoA, AppFolder)], deployed);
    }

    [Fact]
    public void PruneCandidates_UnreferencedRuntimesOfThePrefix_AreDeleted()
    {
        var deleted = Deployer.PruneCandidates(allRuntimes, [], Existing(), [], keep: null, prefix: "nanoclr-x86_64-", replacing: null);

        Assert.Equal([NanoA, NanoB, NanoC], deleted);
    }

    [Fact]
    public void PruneCandidates_KeepIsKept()
    {
        var deleted = Deployer.PruneCandidates(allRuntimes, [], Existing(), [], keep: NanoB, prefix: "nanoclr-x86_64-", replacing: null);

        Assert.Equal([NanoA, NanoC], deleted);
    }

    [Fact]
    public void PruneCandidates_OtherKindsAndArchitectures_AreUntouched()
    {
        var deleted = Deployer.PruneCandidates(allRuntimes, [], Existing(), [], keep: null, prefix: "nanoclr-x86_64-", replacing: null);

        Assert.DoesNotContain(NanoArm, deleted);
        Assert.DoesNotContain(MonoA, deleted);
        Assert.Equal([MonoA], Deployer.PruneCandidates(allRuntimes, [], Existing(), [], keep: null, prefix: "mono-x86_64-", replacing: null));
    }

    [Fact]
    public void PruneCandidates_EmptyPrefix_ConsidersEveryRuntime() =>
        Assert.Equal(allRuntimes, Deployer.PruneCandidates(allRuntimes, [], Existing(), [], keep: null, prefix: "", replacing: null));

    [Fact]
    public void PruneCandidates_RuntimeOfAnExistingDeployFolder_IsProtected()
    {
        var deleted = Deployer.PruneCandidates(allRuntimes, [(NanoA, DeployDir), (MonoA, AppFolder)], Existing(DeployDir, AppFolder), [],
                                               keep: null, prefix: "", replacing: null);

        Assert.Equal([NanoB, NanoC, NanoArm], deleted);
    }

    [Fact]
    public void PruneCandidates_DeletedDeployFolder_NoLongerProtectsItsRuntime()
    {
        var deleted = Deployer.PruneCandidates(allRuntimes, [(NanoA, DeployDir), (NanoB, AppFolder)], Existing(AppFolder), [],
                                               keep: null, prefix: "nanoclr-x86_64-", replacing: null);

        Assert.Equal([NanoA, NanoC], deleted);
    }

    [Fact]
    public void PruneCandidates_Replacing_LetsARedeployDropItsOwnOldRuntime()
    {
        // AppFolder used NanoA and is being redeployed with NanoB; DeployDir still uses NanoC
        var deployed = new[] { (NanoA, AppFolder), (NanoC, DeployDir) };

        var deleted = Deployer.PruneCandidates(allRuntimes, deployed, Existing(AppFolder, DeployDir), [], keep: NanoB, prefix: "nanoclr-x86_64-", replacing: AppFolder);

        Assert.Equal([NanoA], deleted);
    }

    [Fact]
    public void PruneCandidates_WithoutReplacing_TheOldLineStillProtects()
    {
        var deleted = Deployer.PruneCandidates(allRuntimes, [(NanoA, AppFolder)], Existing(AppFolder), [], keep: NanoB, prefix: "nanoclr-x86_64-", replacing: null);

        Assert.Equal([NanoC], deleted);
    }

    [Fact]
    public void PruneCandidates_Replacing_OnlyIgnoresThatFoldersLine()
    {
        // another folder still on NanoA keeps it, even though the replaced folder's line no longer counts
        var deployed = new[] { (NanoA, AppFolder), (NanoA, DeployDir) };

        var deleted = Deployer.PruneCandidates(allRuntimes, deployed, Existing(AppFolder, DeployDir), [], keep: NanoB, prefix: "nanoclr-x86_64-", replacing: AppFolder);

        Assert.Equal([NanoC], deleted);
    }

    [Fact]
    public void PruneCandidates_LiveRun_ProtectsItsRuntime()
    {
        var deleted = Deployer.PruneCandidates(allRuntimes, [], Existing(), [NanoA, MonoA], keep: null, prefix: "", replacing: null);

        Assert.Equal([NanoB, NanoC, NanoArm], deleted);
    }

    [Fact]
    public void PruneCandidates_LiveRun_ProtectsEvenTheReplacedFoldersRuntime()
    {
        // a run of the old deploy is still going: its runtime must stay until it ends
        var deleted = Deployer.PruneCandidates(allRuntimes, [(NanoA, AppFolder)], Existing(AppFolder), [NanoA], keep: NanoB, prefix: "nanoclr-x86_64-", replacing: AppFolder);

        Assert.Equal([NanoC], deleted);
    }

    [Fact]
    public void PruneCandidates_NoRuntimes_IsEmpty() =>
        Assert.Empty(Deployer.PruneCandidates([], [(NanoA, AppFolder)], Existing(AppFolder), [NanoB], keep: null, prefix: "", replacing: null));

    [Fact]
    public void PruneCandidates_KeepsTheListingOrder() =>
        Assert.Equal([NanoC, NanoA], Deployer.PruneCandidates([NanoC, NanoA], [], Existing(), [], keep: null, prefix: "", replacing: null));
}
