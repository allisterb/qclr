namespace QClr.Run.Tests;

using System.Linq;
using Xunit;

/// <summary>
/// Program.DeploySet: one file per deploy path. Every test has a duplicate or a refused name in its input, so a
/// DeploySet that returned its input unchanged would fail it.
/// </summary>
public sealed class DeploySetTests
{
    private static readonly string shaA = new('a', 64);

    private static readonly string shaB = new('b', 64);

    private static DeployFile File(string relative, string local, string sha256) => new(relative, local, 1, sha256);

    [Fact]
    public void SameFileListedThreeTimes_IsKeptOnce()
    {
        var app = File("App.pe", "C:/obj/App.pe", shaA);

        var set = Program.DeploySet([app, app, app]);

        Assert.Same(app, Assert.Single(set));
    }

    [Fact]
    public void IdenticalContentFromTwoFilesAtOnePath_KeepsTheFirst()
    {
        var first = File("App.pe", "C:/a/App.pe", shaA);
        var second = File("App.pe", "C:/b/App.pe", shaA);

        var set = Program.DeploySet([first, second]);

        Assert.Same(first, Assert.Single(set));
    }

    [Fact]
    public void SameNameInDifferentFolders_AreBothKept_AndDuplicatesStillCollapse()
    {
        var de = File("de/App.resources.dll", "C:/obj/de/App.resources.dll", shaA);
        var fr = File("fr/App.resources.dll", "C:/obj/fr/App.resources.dll", shaB);

        var set = Program.DeploySet([de, fr, de with { Local = "C:/again/de/App.resources.dll" }]);

        Assert.Equal([de, fr], set);
    }

    [Fact]
    public void KeepsFirstSeenOrder()
    {
        var b = File("b.pe", "C:/obj/b.pe", shaA);
        var a = File("a.pe", "C:/obj/a.pe", shaB);
        var c = File("c.pe", "C:/obj/c.pe", shaA);

        Assert.Equal([b, a, c], Program.DeploySet([b, a, b, c, a]));
    }

    [Fact]
    public void PathsDifferingOnlyInCase_AreDistinct()
    {
        var upper = File("App.pe", "C:/obj/App.pe", shaA);
        var lower = File("app.pe", "C:/obj/app.pe", shaB);

        Assert.Equal([upper, lower], Program.DeploySet([upper, lower, upper]));
    }

    [Fact]
    public void DifferentContentAtOnePath_IsRefusedNamingEveryFile()
    {
        var e = Assert.Throws<ToolException>(() => Program.DeploySet(
            [File("App.pe", "C:/a/App.pe", shaA), File("Lib.pe", "C:/obj/Lib.pe", shaA), File("App.pe", "C:/b/App.pe", shaB)]));

        Assert.Equal("the deploy set has different files at App.pe: C:/a/App.pe, C:/b/App.pe", e.Message);
    }

    [Fact]
    public void DifferentContentAtOnePath_IsRefusedEvenWithAnIdenticalThirdCopy()
    {
        var e = Assert.Throws<ToolException>(() => Program.DeploySet(
            [File("App.pe", "C:/a/App.pe", shaA), File("App.pe", "C:/a2/App.pe", shaA), File("App.pe", "C:/b/App.pe", shaB)]));

        Assert.Contains("C:/b/App.pe", e.Message);
    }

    [Theory]
    [InlineData("run.sh")]
    [InlineData("RUN.SH")]
    [InlineData("run.pid")]
    [InlineData("Run.Pid")]
    [InlineData(".qclr-manifest")]
    [InlineData(".QCLR-MANIFEST")]
    [InlineData(".qclr-root")]
    [InlineData(".Qclr-Root")]
    public void ReservedTopLevelName_IsRefused(string name)
    {
        var e = Assert.Throws<ToolException>(() => Program.DeploySet([File("App.pe", "C:/obj/App.pe", shaA), File(name, "C:/obj/x", shaB)]));

        Assert.Equal($"the deploy set has {name} (C:/obj/x), a name qclr-run keeps for its own file in the app folder", e.Message);
    }

    [Theory]
    [InlineData("scripts/run.sh")]
    [InlineData("data/.qclr-manifest")]
    [InlineData("x/run.pid")]
    [InlineData("run.sh.bak")]
    [InlineData("my.run.pid")]
    public void ReservedNameBelowTheTopLevelOrLonger_IsKept(string relative)
    {
        var app = File("App.pe", "C:/obj/App.pe", shaA);
        var other = File(relative, "C:/obj/x", shaB);

        Assert.Equal([app, other], Program.DeploySet([app, other, app]));
    }

    // A Tier 0 executable (task 0017), deployed at the top level under the app's name

    [Fact]
    public void Tier0Executable_ListedAgainWithTheSameContent_IsKeptOnceInFirstSeenOrder()
    {
        var data = File("data/table.bin", "C:/obj/table.bin", shaA);
        var exe = File("Loop", "C:/bin/qnx/x86_64/Loop", shaB);

        Assert.Equal([data, exe], Program.DeploySet([data, exe, exe with { Local = "C:/copy/Loop" }]));
    }

    [Fact]
    public void Tier0Executable_AndADifferentFileAtItsName_IsRefused()
    {
        var e = Assert.Throws<ToolException>(() => Program.DeploySet(
            [File("Loop", "C:/obj/Loop.txt", shaA), File("Loop", "C:/bin/qnx/x86_64/Loop", shaB)]));

        Assert.Equal("the deploy set has different files at Loop: C:/obj/Loop.txt, C:/bin/qnx/x86_64/Loop", e.Message);
    }

    [Fact]
    public void Tier0Executable_NamedLikeAReservedFile_IsRefused()
    {
        var e = Assert.Throws<ToolException>(() => Program.DeploySet([File("data.bin", "C:/obj/data.bin", shaA), File("run.sh", "C:/bin/qnx/x86_64/run.sh", shaB)]));

        Assert.Equal("the deploy set has run.sh (C:/bin/qnx/x86_64/run.sh), a name qclr-run keeps for its own file in the app folder", e.Message);
    }

    // The token folder of a nanoCLR debug run (task 0014)

    [Theory]
    [InlineData(".qclr-debug/token")]
    [InlineData(".qclr-debug/x")]
    [InlineData(".QCLR-Debug/x")]
    [InlineData(".qclr-debug/sub/x")]
    [InlineData(".qclr-debug")]
    [InlineData(".QCLR-DEBUG")]
    public void FileInTheDebugFolder_IsRefused(string name)
    {
        var e = Assert.Throws<ToolException>(() => Program.DeploySet([File("App.pe", "C:/obj/App.pe", shaA), File(name, "C:/obj/x", shaB)]));

        Assert.Equal($"the deploy set has {name} (C:/obj/x), a name qclr-run keeps for its own file in the app folder", e.Message);
    }

    [Theory]
    [InlineData(".qclr-debugx")]
    [InlineData(".qclr-debugx/token")]
    [InlineData(".qclr-debug.txt")]
    [InlineData("sub/.qclr-debug/token")]
    [InlineData("qclr-debug/token")]
    public void DebugFolderLookalike_IsKept(string relative)
    {
        var app = File("App.pe", "C:/obj/App.pe", shaA);
        var other = File(relative, "C:/obj/x", shaB);

        Assert.Equal([app, other], Program.DeploySet([app, other, app]));
    }

    [Fact]
    public void ReservedNameListedTwice_IsStillRefused() =>
        Assert.Throws<ToolException>(() => Program.DeploySet([File("run.sh", "C:/x", shaA), File("run.sh", "C:/x", shaA)]));

    [Fact]
    public void ResultHasOneEntryPerPath()
    {
        DeployFile[] input = [.. Enumerable.Range(0, 20).Select(i => File($"f{i % 5}.pe", $"C:/obj/{i}", shaA))];

        var set = Program.DeploySet(input);

        Assert.Equal(["f0.pe", "f1.pe", "f2.pe", "f3.pe", "f4.pe"], set.Select(f => f.Relative));
        Assert.Equal(["C:/obj/0", "C:/obj/1", "C:/obj/2", "C:/obj/3", "C:/obj/4"], set.Select(f => f.Local));
    }
}
