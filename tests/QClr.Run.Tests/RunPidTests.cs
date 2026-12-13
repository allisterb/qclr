namespace QClr.Run.Tests;

using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// <c>run.pid</c> files (task 0011, "Leftover runs"): <see cref="AppRun.Parse"/>, and reading the run.pid of deployed
/// folders outside the root with <see cref="Deployer.ReadRunsCommand"/> and <see cref="Deployer.ParseRuns"/>.
/// </summary>
public sealed class RunPidTests
{
    private const string Runtimes = "/tmp/qclr/runtimes";

    private const string App = "/tmp/qclr/apps/App-nanoclr";

    private const string Exe = Runtimes + "/nanoclr-x86_64-0123456789ab/nanoFramework.nanoCLR.test";

    private static string RunPid(string app, string pid = "4242", string exe = Exe) => $"{pid}\n{exe}\n{app}\n";

    // AppRun.Parse

    [Fact]
    public void Parse_ThreeLineFile_IsTheRun() =>
        Assert.Equal(new AppRun("4242", Exe, App), AppRun.Parse(RunPid(App), App, Runtimes));

    [Fact]
    public void Parse_WithoutTrailingNewline_IsTheRun() =>
        Assert.Equal(new AppRun("4242", Exe, App), AppRun.Parse($"4242\n{Exe}\n{App}", App, Runtimes));

    [Fact]
    public void Parse_CrLfAndSurroundingSpaces_AreTrimmed() =>
        Assert.Equal(new AppRun("4242", Exe, App), AppRun.Parse($" 4242 \r\n{Exe}\r\n{App}\t\r\n", App, Runtimes));

    [Fact]
    public void Parse_ExtraLines_AreIgnored() =>
        Assert.Equal(new AppRun("4242", Exe, App), AppRun.Parse(RunPid(App) + "extra\n@@ /other\n", App, Runtimes));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("4242")]
    [InlineData("4242\n" + Exe)]
    [InlineData("4242\n" + Exe + "\n")]
    public void Parse_EmptyOrTooFewLines_IsNull(string? text) => Assert.Null(AppRun.Parse(text, App, Runtimes));

    [Theory]
    [InlineData("/tmp/qclr/apps/Other-nanoclr")]
    [InlineData(App + "2")]
    [InlineData(App + "/")]
    [InlineData("/tmp/qclr/apps")]
    [InlineData("")]
    public void Parse_WrongApp_IsNull(string recordedApp) => Assert.Null(AppRun.Parse(RunPid(recordedApp), App, Runtimes));

    [Theory]
    [InlineData("/proc/boot/sleep")]
    [InlineData(Runtimes)]
    [InlineData(Runtimes + "2/nanoclr/x")]
    [InlineData(Runtimes + "/../../../proc/boot/sleep")]
    [InlineData(Runtimes + "/nanoclr//x")]
    [InlineData(Runtimes + "/nanoclr/x/")]
    [InlineData(Runtimes + "/nano clr/x")]
    [InlineData("tmp/qclr/runtimes/nanoclr/x")]
    [InlineData("")]
    public void Parse_ExeOutsideTheRuntimesFolderOrNotAPath_IsNull(string exe) =>
        Assert.Null(AppRun.Parse(RunPid(App, exe: exe), App, Runtimes));

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("42a")]
    [InlineData("4 2")]
    [InlineData("+42")]
    [InlineData("٤٢")]
    [InlineData("$$")]
    public void Parse_NonDigitPid_IsNull(string pid) => Assert.Null(AppRun.Parse(RunPid(App, pid), App, Runtimes));

    [Fact]
    public void Parse_TheFormatAppRunWrites_RoundTrips()
    {
        var run = new AppRun("17", Exe, App);

        Assert.Equal(run, AppRun.Parse($"{run.Pid}\n{run.Exe}\n{run.App}\n", run.App, Runtimes));
    }

    // The optional fourth line, "boot=<BootId>", for a user without /proc access

    // the run.pid format, written out independently of AppRun.Format
    private static string Written(AppRun run) =>
        $"{run.Pid}\n{run.Exe}\n{run.App}\n{(run.Boot.Length > 0 ? $"boot={run.Boot}\n" : "")}";

    [Fact]
    public void Boot_IsEmptyByDefault() => Assert.Equal("", new AppRun("4242", Exe, App).Boot);

    [Fact]
    public void Parse_BootLine_IsTheBoot() =>
        Assert.Equal(new AppRun("4242", Exe, App, "1765600000.123"), AppRun.Parse(RunPid(App) + "boot=1765600000.123\n", App, Runtimes));

    [Fact]
    public void Parse_BootLineWithoutTrailingNewline_IsTheBoot() =>
        Assert.Equal("1765600000.123", AppRun.Parse(RunPid(App) + "boot=1765600000.123", App, Runtimes)?.Boot);

    [Fact]
    public void Parse_BootLineWithCrLfAndSpaces_IsTrimmed() =>
        Assert.Equal("1765600000.123", AppRun.Parse($"4242\r\n{Exe}\r\n{App}\r\n boot=1765600000.123 \r\n", App, Runtimes)?.Boot);

    [Theory]
    [InlineData("extra\n")]
    [InlineData("Boot=1765600000.123\n")]
    [InlineData("boot 1765600000.123\n")]
    [InlineData("\nboot=1765600000.123\n")]
    [InlineData("x\nboot=1765600000.123\n")]
    [InlineData("boot=\n")]
    public void Parse_NoBootOnTheFourthLine_IsTheRunWithoutABoot(string rest) =>
        Assert.Equal(new AppRun("4242", Exe, App), AppRun.Parse(RunPid(App) + rest, App, Runtimes));

    [Fact]
    public void Parse_BootLineButNotTheRun_IsNull() =>
        Assert.Null(AppRun.Parse(RunPid("/tmp/qclr/apps/Other-nanoclr") + "boot=1765600000.123\n", App, Runtimes));

    [Theory]
    [InlineData("")]
    [InlineData("1765600000.123")]
    public void Parse_TheFormatAppRunWrites_RoundTripsTheBoot(string boot)
    {
        var run = new AppRun("17", Exe, App, boot);

        Assert.Equal(Written(run), run.Format());
        Assert.Equal(run, AppRun.Parse(run.Format(), run.App, Runtimes));
    }

    [Fact]
    public void ParseRuns_BootLine_IsKept()
    {
        var output = $"@@ /data/a\n{RunPid("/data/a", "1")}boot=1765600000.123\n\n@@ /data/b\n{RunPid("/data/b", "2")}\n";

        Assert.Equal([new AppRun("1", Exe, "/data/a", "1765600000.123"), new AppRun("2", Exe, "/data/b")], Deployer.ParseRuns(output, Runtimes));
    }

    // A Tier 0 program (task 0017) runs its own executable, directly in the app folder

    private const string NativeApp = "/tmp/qclr/apps/Loop-native";

    [Theory]
    [InlineData("Loop")]
    [InlineData("Other.Name")]
    [InlineData("a")]
    public void Parse_ExecutableDirectlyInTheAppFolder_IsTheRun(string name) =>
        Assert.Equal(new AppRun("4242", NativeApp + "/" + name, NativeApp), AppRun.Parse(RunPid(NativeApp, exe: NativeApp + "/" + name), NativeApp, Runtimes));

    [Theory]
    [InlineData(NativeApp + "/bin/Loop")]
    [InlineData(NativeApp + "/native/Loop")]
    [InlineData(NativeApp + "/a/b/Loop")]
    public void Parse_ExecutableInASubfolderOfTheApp_IsNull(string exe) =>
        Assert.Null(AppRun.Parse(RunPid(NativeApp, exe: exe), NativeApp, Runtimes));

    [Theory]
    [InlineData("/tmp/qclr/apps/Other-native/Loop")]
    [InlineData(NativeApp + "2/Loop")]
    [InlineData("/tmp/qclr/apps/Loop")]
    [InlineData("/tmp/qclr/Loop-native/Loop")]
    public void Parse_ExecutableInAnotherFolder_IsNull(string exe) =>
        Assert.Null(AppRun.Parse(RunPid(NativeApp, exe: exe), NativeApp, Runtimes));

    [Fact]
    public void Parse_ExecutableInAnotherAppsFolder_IsNullEvenWhenThatAppIsRecordedToo() =>
        Assert.Null(AppRun.Parse(RunPid("/tmp/qclr/apps/Other-native", exe: "/tmp/qclr/apps/Other-native/Loop"), NativeApp, Runtimes));

    [Theory]
    [InlineData(NativeApp + "/")]
    [InlineData(NativeApp)]
    [InlineData(NativeApp + "//Loop")]
    [InlineData(NativeApp + "/..")]
    [InlineData(NativeApp + "/.")]
    [InlineData(NativeApp + "/-x")]
    [InlineData(NativeApp + "/a b")]
    public void Parse_EmptyOrNonNameExecutable_IsNull(string exe) =>
        Assert.Null(AppRun.Parse(RunPid(NativeApp, exe: exe), NativeApp, Runtimes));

    [Fact]
    public void Parse_ExecutableInTheAppFolder_StillNeedsTheAppLine() =>
        Assert.Null(AppRun.Parse(RunPid("/tmp/qclr/apps/Other-native", exe: NativeApp + "/Loop"), NativeApp, Runtimes));

    [Fact]
    public void ParseRuns_ATier0Run_IsRead()
    {
        var output = $"@@ {NativeApp}\n{RunPid(NativeApp, "7", NativeApp + "/Loop")}\n@@ /data/b\n{RunPid("/data/b", "8", "/data/b/sub/Loop")}\n";

        Assert.Equal([new AppRun("7", NativeApp + "/Loop", NativeApp)], Deployer.ParseRuns(output, Runtimes));
    }

    // Deployer.ReadRunsCommand

    [Fact]
    public void ReadRunsCommand_GoldenString()
    {
        var command = Deployer.ReadRunsCommand(["/data/picar", "/data/it's here"]);

        Assert.Equal(
            "for d in '/data/picar' '/data/it'\\''s here'; do [ -d \"$d\" ] && [ ! -L \"$d\" ] && [ -O \"$d\" ] && " +
            "[ -f \"$d/run.pid\" ] && [ ! -L \"$d/run.pid\" ] && { echo '@@'\" $d\"; head -c 4096 \"$d/run.pid\"; echo; }; done; true",
            command);
    }

    [Fact]
    public void ReadRunsCommand_GivenMarker_IsQuotedIntoTheHeaderEcho()
    {
        var command = Deployer.ReadRunsCommand(["/data/a"], "@@0123456789abcdef0123456789abcdef");

        Assert.Contains("{ echo '@@0123456789abcdef0123456789abcdef'\" $d\"; head -c 4096", command);
    }

    [Fact]
    public void ReadRunsCommand_DefaultMarker_IsTheSameAsPassingAtAt() =>
        Assert.Equal(Deployer.ReadRunsCommand(["/data/a", "/data/b"], "@@"), Deployer.ReadRunsCommand(["/data/a", "/data/b"]));

    [Fact]
    public void ParseRuns_DefaultMarker_IsTheSameAsPassingAtAt()
    {
        var output = $"@@ /data/a\n{RunPid("/data/a", "1")}\n@@ /data/b\n{RunPid("/data/b", "2")}\n";

        Assert.Equal(Deployer.ParseRuns(output, Runtimes, "@@"), Deployer.ParseRuns(output, Runtimes));
        Assert.Equal(2, Deployer.ParseRuns(output, Runtimes).Count);
    }

    // A crafted run.pid in a deployed folder must not add a run for another folder: with a random marker, header-like
    // lines in a file's content are content

    private static readonly string randomMarker = "@@" + System.Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData("@@ /data/b")]
    [InlineData("@@0123456789abcdef0123456789abcdef /data/b")]
    [InlineData("@@x /data/b")]
    public void ParseRuns_RandomMarker_HeaderLikeContentIsNotAHeader(string fakeHeader)
    {
        // /data/a's run.pid: not a valid run of /data/a, but a fake header and a valid-looking run of /data/b
        var output = $"{randomMarker} /data/a\n{fakeHeader}\n{RunPid("/data/b", "66")}\n";

        Assert.Empty(Deployer.ParseRuns(output, Runtimes, randomMarker));
    }

    [Fact]
    public void ParseRuns_RandomMarker_KeepsTheRealRunAndIgnoresAFakeHeaderAfterIt()
    {
        var output = $"{randomMarker} /data/a\n{RunPid("/data/a", "1")}@@ /data/b\n{RunPid("/data/b", "66")}\n";

        Assert.Equal([new AppRun("1", Exe, "/data/a")], Deployer.ParseRuns(output, Runtimes, randomMarker));
    }

    [Fact]
    public void ParseRuns_RandomMarker_ReadsEveryRealBlock()
    {
        var output = $"{randomMarker} /data/a\n{RunPid("/data/a", "1")}\n{randomMarker} /data/b\n{RunPid("/data/b", "2")}\n";

        Assert.Equal([new AppRun("1", Exe, "/data/a"), new AppRun("2", Exe, "/data/b")], Deployer.ParseRuns(output, Runtimes, randomMarker));
    }

    [Fact]
    public void ParseRuns_RandomMarker_DefaultHeadersAreContent() =>
        Assert.Empty(Deployer.ParseRuns($"@@ /data/a\n{RunPid("/data/a", "1")}\n", Runtimes, randomMarker));

    [Fact]
    public void ParseRuns_DefaultMarker_StillTreatsAnAtAtLineAsAHeader()
    {
        // what a random marker prevents: with the default, /data/a's content opens a block for /data/b
        var output = $"@@ /data/a\n@@ /data/b\n{RunPid("/data/b", "66")}\n";

        Assert.Equal([new AppRun("66", Exe, "/data/b")], Deployer.ParseRuns(output, Runtimes));
    }

    [Fact]
    public void ReadRunsCommandThenParseRuns_RandomMarker_AFakeHeaderInARunPidAddsNoRun()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var a = OwnedFolder(temp, "a", null);
        var b = OwnedFolder(temp, "b", null);
        var (aPath, bPath) = (LocalShell.ShellPath(a), LocalShell.ShellPath(b));
        // /a's run.pid fakes a block for /b, both with the default header and with another random-looking marker
        File.WriteAllText(Path.Combine(a, "run.pid"),
                          $"@@ {bPath}\n{RunPid(bPath, "66")}@@{System.Guid.NewGuid():N} {bPath}\n{RunPid(bPath, "77")}");

        var output = LocalShell.Run(Deployer.ReadRunsCommand([aPath, bPath], randomMarker)).Output;

        Assert.StartsWith($"{randomMarker} {aPath}\n@@ {bPath}\n", output);
        Assert.Empty(Deployer.ParseRuns(output, Runtimes, randomMarker));
    }

    [Fact]
    public void ReadRunsCommandThenParseRuns_RandomMarker_FindsTheRealRun()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var a = OwnedFolder(temp, "a", null);
        var aPath = LocalShell.ShellPath(a);
        File.WriteAllText(Path.Combine(a, "run.pid"), RunPid(aPath, "5"));

        var output = LocalShell.Run(Deployer.ReadRunsCommand([aPath], randomMarker)).Output;

        Assert.Equal([new AppRun("5", Exe, aPath)], Deployer.ParseRuns(output, Runtimes, randomMarker));
    }

    [Theory]
    [InlineData("@@ with space")]
    [InlineData("@@it's")]
    [InlineData("@@\"$HOME`id`\\")]
    public void ReadRunsCommandThenParseRuns_HostileMarker_RoundTrips(string marker)
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var a = OwnedFolder(temp, "a", null);
        var aPath = LocalShell.ShellPath(a);
        File.WriteAllText(Path.Combine(a, "run.pid"), RunPid(aPath, "5"));

        var (code, output, error) = LocalShell.Run(Deployer.ReadRunsCommand([aPath], marker));

        Assert.True(code == 0, error);
        Assert.StartsWith($"{marker} {aPath}\n", output);
        Assert.Equal([new AppRun("5", Exe, aPath)], Deployer.ParseRuns(output, Runtimes, marker));
    }

    private static string ReadRuns(params string[] folders)
    {
        var (code, output, error) = LocalShell.Run(Deployer.ReadRunsCommand(folders.Select(LocalShell.ShellPath)));
        Assert.True(code == 0, error);
        return output;
    }

    // A folder the test owns; skips if this sh can't tell (Git's sh decides -O from the Windows owner)
    private static string OwnedFolder(TempFolder temp, string name, string? runPid)
    {
        var folder = temp.Combine(name);
        Directory.CreateDirectory(folder);
        if (runPid is not null) File.WriteAllText(Path.Combine(folder, "run.pid"), runPid);
        if (LocalShell.Run($"[ -O {LocalShell.Quoted(folder)} ]").Code != 0) Assert.Skip("this machine's sh doesn't report the test's own folder as owned (-O)");
        return folder;
    }

    [Fact]
    public void ReadRunsCommand_WhenRun_PrintsAnOwnedFoldersRunPid()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var folder = OwnedFolder(temp, "app", null);
        var content = RunPid(LocalShell.ShellPath(folder));
        File.WriteAllText(Path.Combine(folder, "run.pid"), content);

        var output = ReadRuns(folder);

        Assert.Equal($"@@ {LocalShell.ShellPath(folder)}\n{content}\n", output);
    }

    [Fact]
    public void ReadRunsCommand_WhenRun_SkipsMissingFoldersAndFoldersWithoutARunPid()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var empty = OwnedFolder(temp, "empty", null);
        var pidFolder = OwnedFolder(temp, "pid-is-a-folder", null);
        Directory.CreateDirectory(Path.Combine(pidFolder, "run.pid"));
        var file = temp.File("not-a-folder", "x");

        Assert.Equal("", ReadRuns(temp.Combine("missing"), empty, pidFolder, file));
    }

    [Fact]
    public void ReadRunsCommand_WhenRun_NoFolders_PrintsNothing()
    {
        LocalShell.RequireShell();

        Assert.Equal("", ReadRuns());
    }

    [Fact]
    public void ReadRunsCommand_WhenRun_DoesNotFollowASymlinkedFolder()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var real = OwnedFolder(temp, "real", RunPid("/whatever"));
        var link = temp.Combine("linked");
        LocalShell.FolderLink(real, link);
        try
        {
            // only the symlink test can exclude it: through the link it is an owned folder with a regular run.pid
            Assert.Equal(0, LocalShell.Run($"q={LocalShell.Quoted(link)}; [ -d \"$q\" ] && [ -O \"$q\" ] && [ -f \"$q/run.pid\" ]").Code);
            Assert.Equal("", ReadRuns(link));
            Assert.StartsWith("@@ ", ReadRuns(real));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void ReadRunsCommand_WhenRun_DoesNotReadASymlinkedRunPid()
    {
        LocalShell.RequireShell();
        using var outside = new TempFolder();
        using var temp = new TempFolder();
        var secret = outside.File("secret.txt", "4242\nnot yours\n");
        var folder = OwnedFolder(temp, "app", null);
        var made = LocalShell.Run($"ln -s {LocalShell.Quoted(secret)} {LocalShell.Quoted(Path.Combine(folder, "run.pid"))} && [ -L {LocalShell.Quoted(Path.Combine(folder, "run.pid"))} ]",
                                  new System.Collections.Generic.Dictionary<string, string> { ["MSYS"] = "winsymlinks:nativestrict" });
        if (made.Code != 0) Assert.Skip($"this machine's sh can't make file symlinks: {made.Error.Trim()}");

        Assert.Equal("", ReadRuns(folder));
    }

    [Fact]
    public void ReadRunsCommand_WhenRun_ReadsAtMost4096Bytes()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var folder = OwnedFolder(temp, "app", null);
        var content = RunPid(LocalShell.ShellPath(folder)) + new string('x', 5000);
        File.WriteAllText(Path.Combine(folder, "run.pid"), content);

        var output = ReadRuns(folder);

        var header = $"@@ {LocalShell.ShellPath(folder)}\n";
        Assert.Equal(header + content[..4096] + "\n", output);
    }

    [Fact]
    public void ReadRunsCommandThenParseRuns_FindsOnlyTheValidRunsOfReadableFolders()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var good = OwnedFolder(temp, "good", null);
        var good2 = OwnedFolder(temp, "good2", null);
        var lying = OwnedFolder(temp, "lying", null);
        File.WriteAllText(Path.Combine(good, "run.pid"), RunPid(LocalShell.ShellPath(good), "11"));
        File.WriteAllText(Path.Combine(good2, "run.pid"), RunPid(LocalShell.ShellPath(good2), "22").Replace("\n", "\r\n"));
        File.WriteAllText(Path.Combine(lying, "run.pid"), RunPid(LocalShell.ShellPath(good), "33"));

        var runs = Deployer.ParseRuns(ReadRuns(good, temp.Combine("missing"), lying, good2), Runtimes);

        Assert.Equal([new AppRun("11", Exe, LocalShell.ShellPath(good)), new AppRun("22", Exe, LocalShell.ShellPath(good2))], runs);
    }

    // Deployer.ParseRuns

    [Fact]
    public void ParseRuns_Empty_IsEmpty()
    {
        Assert.Empty(Deployer.ParseRuns("", Runtimes));
        Assert.Empty(Deployer.ParseRuns("\n\n", Runtimes));
    }

    [Fact]
    public void ParseRuns_SeveralBlocks_GiveOneRunEach()
    {
        var output = $"@@ /data/a\n{RunPid("/data/a", "1")}\n@@ /data/b\n{RunPid("/data/b", "2")}\n";

        Assert.Equal([new AppRun("1", Exe, "/data/a"), new AppRun("2", Exe, "/data/b")], Deployer.ParseRuns(output, Runtimes));
    }

    [Fact]
    public void ParseRuns_BlockNamingAnotherFolder_IsDropped()
    {
        var output = $"@@ /data/a\n{RunPid("/data/elsewhere", "1")}\n@@ /data/b\n{RunPid("/data/b", "2")}\n";

        Assert.Equal([new AppRun("2", Exe, "/data/b")], Deployer.ParseRuns(output, Runtimes));
    }

    [Fact]
    public void ParseRuns_BlockWithAnExeOutsideTheRuntimes_IsDropped()
    {
        var output = $"@@ /data/a\n{RunPid("/data/a", "1", "/proc/boot/sleep")}\n";

        Assert.Empty(Deployer.ParseRuns(output, Runtimes));
    }

    [Fact]
    public void ParseRuns_CrLf_IsHandled()
    {
        var output = $"@@ /data/a\r\n1\r\n{Exe}\r\n/data/a\r\n\r\n";

        Assert.Equal([new AppRun("1", Exe, "/data/a")], Deployer.ParseRuns(output, Runtimes));
    }

    [Fact]
    public void ParseRuns_LastBlockWithoutTrailingNewline_IsRead()
    {
        var output = $"@@ /data/a\n1\n{Exe}\n/data/a";

        Assert.Equal([new AppRun("1", Exe, "/data/a")], Deployer.ParseRuns(output, Runtimes));
    }

    [Fact]
    public void ParseRuns_HeaderWithNoContent_IsDroppedAndTheNextBlockRead()
    {
        var output = $"@@ /data/a\n\n@@ /data/b\n{RunPid("/data/b", "2")}\n";

        Assert.Equal([new AppRun("2", Exe, "/data/b")], Deployer.ParseRuns(output, Runtimes));
    }

    [Fact]
    public void ParseRuns_TrailingHeaderWithNoContent_IsDropped() =>
        Assert.Equal([new AppRun("1", Exe, "/data/a")], Deployer.ParseRuns($"@@ /data/a\n{RunPid("/data/a", "1")}\n@@ /data/b\n", Runtimes));

    [Fact]
    public void ParseRuns_TextBeforeTheFirstHeader_IsIgnored()
    {
        var output = $"{RunPid("/data/a", "9")}@@ /data/a\n{RunPid("/data/a", "1")}\n";

        Assert.Equal([new AppRun("1", Exe, "/data/a")], Deployer.ParseRuns(output, Runtimes));
    }

    [Fact]
    public void ParseRuns_HeaderNeedsTheSpace()
    {
        var output = $"@@/data/a\n{RunPid("/data/a", "1")}\n";

        Assert.Empty(Deployer.ParseRuns(output, Runtimes));
    }
}
