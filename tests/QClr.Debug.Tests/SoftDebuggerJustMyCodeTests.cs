namespace QClr.Debug.Tests;

using Xunit;

/// <summary>
/// <see cref="SoftDebugger.Folder"/> and <see cref="SoftDebugger.IsAppLocation"/>: Just My Code's rule that an assembly
/// outside the runtime's (CoreLib's) folder is the app's (task 0013). Paths are the QNX target's: '/'-separated and
/// case-sensitive.
/// </summary>
public sealed class SoftDebuggerJustMyCodeTests
{
    private const string RuntimeFolder = "/data/qclr/mono/lib";

    [Theory]
    [InlineData("/data/app/App.dll", "/data/app")]
    [InlineData("/data/qclr/mono/lib/System.Private.CoreLib.dll", "/data/qclr/mono/lib")]
    [InlineData("a/b.dll", "a")]
    public void Folder_SlashSeparatedPath_IsThePathBeforeTheLastSlash(string location, string expected) =>
        Assert.Equal(expected, SoftDebugger.Folder(location));

    [Fact]
    public void Folder_BareName_IsEmpty() => Assert.Equal("", SoftDebugger.Folder("App.dll"));

    [Fact]
    public void Folder_FileAtTheRoot_IsEmpty() => Assert.Equal("", SoftDebugger.Folder("/a.dll"));

    [Fact]
    public void Folder_EmptyLocation_IsEmpty() => Assert.Equal("", SoftDebugger.Folder(""));

    [Fact]
    public void Folder_TrailingSlash_DropsOnlyTheSlash() => Assert.Equal("/rt/lib", SoftDebugger.Folder("/rt/lib/"));

    // Current behaviour: only '/' separates, so a Windows path is one name with no folder
    [Fact]
    public void Folder_BackslashPath_IsNotSplit() => Assert.Equal("", SoftDebugger.Folder("C:\\a\\b.dll"));

    [Fact]
    public void IsAppLocation_AppFolderVersusRuntimeFolder_IsTrue() =>
        Assert.True(SoftDebugger.IsAppLocation("/data/app/App.dll", RuntimeFolder));

    [Theory]
    [InlineData("/data/qclr/mono/lib/System.Private.CoreLib.dll")]
    [InlineData("/data/qclr/mono/lib/System.Runtime.dll")]
    public void IsAppLocation_FileInTheRuntimeFolder_IsFalse(string location) =>
        Assert.False(SoftDebugger.IsAppLocation(location, RuntimeFolder));

    [Fact]
    public void IsAppLocation_CoreLibAgainstItsOwnFolder_IsFalse()
    {
        const string corlib = "/data/qclr/mono/lib/System.Private.CoreLib.dll";

        Assert.False(SoftDebugger.IsAppLocation(corlib, SoftDebugger.Folder(corlib)));
    }

    [Theory]
    [InlineData("/data/app/App.dll")]
    [InlineData("/data/qclr/mono/lib/System.Private.CoreLib.dll")]
    [InlineData("App.dll")]
    [InlineData("/a.dll")]
    [InlineData("")]
    public void IsAppLocation_RuntimeFolderUnknown_IsFalse(string location) =>
        Assert.False(SoftDebugger.IsAppLocation(location, null));

    [Fact]
    public void IsAppLocation_EmptyLocation_IsFalse() => Assert.False(SoftDebugger.IsAppLocation("", RuntimeFolder));

    [Fact]
    public void IsAppLocation_EmptyLocationWithRootRuntimeFolder_IsFalse() =>
        Assert.False(SoftDebugger.IsAppLocation("", ""));

    [Fact]
    public void IsAppLocation_BareName_IsTrue() => Assert.True(SoftDebugger.IsAppLocation("App.dll", RuntimeFolder));

    [Fact]
    public void IsAppLocation_FileAtTheRootVersusRuntimeFolder_IsTrue() =>
        Assert.True(SoftDebugger.IsAppLocation("/a.dll", RuntimeFolder));

    [Fact]
    public void IsAppLocation_FileAtTheRootWithRuntimeAtTheRoot_IsFalse() =>
        Assert.False(SoftDebugger.IsAppLocation("/a.dll", SoftDebugger.Folder("/System.Private.CoreLib.dll")));

    [Fact]
    public void IsAppLocation_SiblingFolderSharingTheRuntimePrefix_IsTrue() =>
        Assert.True(SoftDebugger.IsAppLocation("/rt/lib2/x.dll", "/rt/lib"));

    [Fact]
    public void IsAppLocation_SubfolderOfTheRuntimeFolder_IsTrue() =>
        Assert.True(SoftDebugger.IsAppLocation("/rt/lib/sub/x.dll", "/rt/lib"));

    [Fact]
    public void IsAppLocation_CaseDifference_IsTrue() => Assert.True(SoftDebugger.IsAppLocation("/RT/lib/x.dll", "/rt/lib"));

    // Current behaviour: a backslash path has folder "", which differs from a '/' runtime folder
    [Fact]
    public void IsAppLocation_BackslashPathVersusSlashRuntimeFolder_IsTrue() =>
        Assert.True(SoftDebugger.IsAppLocation("C:\\rt\\lib\\x.dll", "/rt/lib"));
}
