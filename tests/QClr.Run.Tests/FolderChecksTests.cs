namespace QClr.Run.Tests;

using Xunit;

/// <summary>
/// <c>ls -ldn</c> lines as QNX 8 prints them (measured on the QEMU guest, 2026-12-04): 8 fields, numeric owners, the
/// date as one field.
/// </summary>
public sealed class FolderChecksTests
{
    private const string Uid = "1000";

    private const string Root = "drwx------   2 1000 100 4096 2026-12-04 16:54 /data/var/tmp/qclr";

    private const string TmpSticky = "drwxrwxrwt  11 0 0 4096 2026-12-04 16:54 /data/var/tmp";

    private const string Var = "drwxr-xr-x   5 0 0 4096 2026-11-29 10:02 /data/var";

    private const string Data = "drwxr-xr-x   7 0 0 4096 2026-11-29 10:02 /data";

    private const string Slash = "drwxr-xr-x   2 0 0    0 2026-11-29 10:00 /";

    [Fact]
    public void Problem_SafeRootUnderStickyTmp_IsNull() =>
        Assert.Null(FolderChecks.Problem([Root, TmpSticky, Var, Data, Slash], Uid));

    [Fact]
    public void Problem_RootUserOwningEverything_IsNull() =>
        Assert.Null(FolderChecks.Problem(["drwx------ 2 0 0 4096 2026-12-04 16:54 /tmp/qclr", TmpSticky, Slash], "0"));

    [Fact]
    public void Problem_GnuStyleLineWithSplitDate_IsAlsoParsed() =>
        Assert.Null(FolderChecks.Problem(["drwx------ 2 1000 1000 4096 Dec  4 16:54 /home/u/qclr", "drwxr-x--- 30 1000 1000 4096 Dec  4 16:54 /home/u", Slash], Uid));

    [Fact]
    public void Problem_RootModeWithReadAndExecuteForOthers_IsNull() =>
        Assert.Null(FolderChecks.Problem(["drwxr-xr-x 2 1000 100 4096 2026-12-04 16:54 /tmp/qclr", Slash], Uid));

    [Fact]
    public void Problem_RootOwnedBySomeoneElse_IsRefused()
    {
        var problem = FolderChecks.Problem(["drwx------ 2 1001 100 4096 2026-12-04 16:54 /tmp/qclr", TmpSticky, Slash], Uid);

        Assert.Equal("it is owned by uid 1001, not 1000", problem);
    }

    [Fact]
    public void Problem_RootOwnedByRootWhenUserIsNot_IsRefused() =>
        Assert.Contains("owned by uid 0", FolderChecks.Problem(["drwx------ 2 0 0 4096 2026-12-04 16:54 /tmp/qclr", Slash], Uid));

    [Theory]
    [InlineData("drwxrwx---")]
    [InlineData("drwx-w----")]
    [InlineData("drwx---rwx")]
    [InlineData("drwx----w-")]
    [InlineData("drwxrwxrwt")]
    [InlineData("drwx---rwT")]
    public void Problem_GroupOrWorldWritableRoot_IsRefusedEvenWhenSticky(string mode)
    {
        var problem = FolderChecks.Problem([$"{mode} 2 1000 100 4096 2026-12-04 16:54 /tmp/qclr", Slash], Uid);

        Assert.Equal($"it is writable by group or others ({mode})", problem);
    }

    [Theory]
    [InlineData("drwxrwxrwt")]
    [InlineData("drwxrwxrwT")]
    [InlineData("drwxrwx--t")]
    [InlineData("drwxrwxr-t")]
    public void Problem_WritableButStickyParent_IsFine(string mode) =>
        Assert.Null(FolderChecks.Problem([Root, $"{mode} 11 0 0 4096 2026-12-04 16:54 /data/var/tmp", Slash], Uid));

    [Theory]
    [InlineData("drwxrwxrwx")]
    [InlineData("drwxrwxr-x")]
    [InlineData("drwxr-xrwx")]
    [InlineData("drwxr-x-w-")]
    public void Problem_WritableParentWithoutStickyBit_IsRefused(string mode)
    {
        var problem = FolderChecks.Problem([Root, $"{mode} 11 0 0 4096 2026-12-04 16:54 /data/var/tmp", Slash], Uid);

        Assert.Equal($"parent /data/var/tmp is writable by others and not sticky ({mode})", problem);
    }

    [Fact]
    public void Problem_WritableParentHigherUp_IsRefused()
    {
        var problem = FolderChecks.Problem([Root, TmpSticky, "drwxrwxrwx 5 0 0 4096 2026-11-29 10:02 /data/var", Data, Slash], Uid);

        Assert.Contains("parent /data/var", problem);
    }

    [Fact]
    public void Problem_ParentOwnedByTheUser_IsFine() =>
        Assert.Null(FolderChecks.Problem([Root, "drwxr-xr-x 3 1000 100 4096 2026-12-04 16:54 /home/u", Slash], Uid));

    [Fact]
    public void Problem_ParentOwnedByAnotherUser_IsRefused()
    {
        var problem = FolderChecks.Problem([Root, "drwxr-xr-x 3 1001 100 4096 2026-12-04 16:54 /home/other", Slash], Uid);

        Assert.Equal("parent /home/other is owned by uid 1001", problem);
    }

    [Theory]
    [InlineData("/data/var/tmp/x", 5)]
    [InlineData("/x", 2)]
    [InlineData("/", 1)]
    [InlineData("/data/var/tmp/qclr-1.0_x", 5)]
    public void PhysicalPathProblem_NamePathWithALineForEveryFolder_IsNull(string physical, int lines) =>
        Assert.Null(FolderChecks.PhysicalPathProblem(physical, lines));

    [Theory]
    [InlineData("/data/var/tmp/x", 4)]
    [InlineData("/data/var/tmp/x", 6)]
    [InlineData("/data/var/tmp/x", 0)]
    [InlineData("/x", 1)]
    [InlineData("/", 0)]
    public void PhysicalPathProblem_MissingOrExtraParentLines_IsRefused(string physical, int lines) =>
        Assert.Equal($"not every parent of {physical} could be listed", FolderChecks.PhysicalPathProblem(physical, lines));

    [Theory]
    [InlineData("/data/my dir/x", 4)]
    [InlineData("/data/my dir/x", 5)]
    [InlineData("/data/ünï/x", 4)]
    [InlineData("/data/$x", 3)]
    [InlineData("/data/-x", 3)]
    [InlineData("/data/../x", 4)]
    [InlineData("/data/", 2)]
    [InlineData("data/x", 3)]
    [InlineData("", 1)]
    public void PhysicalPathProblem_PathOutsideTheNameRules_IsRefused(string physical, int lines) =>
        Assert.Equal($"its physical path '{physical}' isn't an absolute path of [A-Za-z0-9._-] names", FolderChecks.PhysicalPathProblem(physical, lines));

    [Fact]
    public void Problem_NoLines_IsRefused() => Assert.Equal("no ls output", FolderChecks.Problem([], Uid));

    [Theory]
    [InlineData("")]
    [InlineData("total 4")]
    [InlineData("ls: /tmp/qclr: No such file or directory")]
    [InlineData("drwx------ 2 1000 100 4096 /tmp/qclr")]
    [InlineData("drwx--- 2 1000 100 4096 2026-12-04 16:54 /tmp/qclr")]
    public void Problem_MalformedLine_IsRefused(string line)
    {
        Assert.StartsWith("unexpected ls output", FolderChecks.Problem([line, Slash], Uid));
        Assert.StartsWith("unexpected ls output", FolderChecks.Problem([Root, line, Slash], Uid));
    }
}

/// <summary>
/// The remote layout's paths (task 0011, "Remote layout"). These members don't touch the session, so none is given:
/// a test that reached SSH would fail with a NullReferenceException rather than connect.
/// </summary>
public sealed class DeployerLayoutTests
{
    private static readonly Deployer deployer = new(null!, "/data/var/tmp/qclr", _ => { });

    [Fact]
    public void Folders_AreUnderThePhysicalRoot()
    {
        Assert.Equal("/data/var/tmp/qclr/runtimes", deployer.RuntimesFolder);
        Assert.Equal("/data/var/tmp/qclr/apps", deployer.AppsFolder);
        Assert.Equal("/data/var/tmp/qclr/deployed", deployer.DeployedFile);
        Assert.Equal(0, deployer.UploadedBytes);
    }

    [Theory]
    [InlineData("App-nanoclr")]
    [InlineData("My.App-mono")]
    public void AppFolder_IsUnderApps(string name) => Assert.Equal("/data/var/tmp/qclr/apps/" + name, deployer.AppFolder(name));

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("-rf")]
    [InlineData("a/b")]
    [InlineData("a b")]
    [InlineData("")]
    public void AppFolder_InvalidName_Throws(string name) => Assert.Throws<ToolException>(() => deployer.AppFolder(name));

    [Fact]
    public void ManifestName_IsTheHiddenManifest() => Assert.Equal(".qclr-manifest", Deployer.ManifestName);
}
