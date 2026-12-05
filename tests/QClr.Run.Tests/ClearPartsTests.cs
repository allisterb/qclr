namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

/// <summary>
/// Deployer.ClearParts: the shell text that deletes leftover <c>.part</c> files and folders (task 0011, "Uploads"). Two
/// golden strings pin the text; the rest run it with a local POSIX sh in temp folders and check what it does.
/// </summary>
public sealed class ClearPartsTests
{
    // One lowercase hex digit per character of a Guid's "N" form, which is how the tool names its .part files
    private const string Hex8 = "[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]";

    private const string Hex32 = Hex8 + Hex8 + Hex8 + Hex8;

    private const string Trunc =
        "qclr_trunc() { for qclr_t in \"$1\"/* \"$1\"/.[!.]* \"$1\"/..?*; do [ -L \"$qclr_t\" ] && continue; " +
        "if [ -d \"$qclr_t\" ]; then (qclr_trunc \"$qclr_t\"); elif [ -f \"$qclr_t\" ]; then { true > \"$qclr_t\"; } 2>/dev/null; fi; done; }; ";

    private const string ClearStart =
        "qclr_clear() { for qclr_p in \"$1\"/.*." + Hex32 + ".part; do if [ -L \"$qclr_p\" ]; then rm -f \"$qclr_p\"; continue; fi; ";

    [Fact]
    public void ClearParts_FilesOnly_GoldenString()
    {
        var text = Deployer.ClearParts("'/tmp/qclr/apps/App-nanoclr'", folders: false);

        Assert.Equal(
            Trunc + ClearStart +
            "[ -f \"$qclr_p\" ] || continue; { true > \"$qclr_p\"; } 2>/dev/null; " +
            "rm -rf \"$qclr_p\"; done; " +
            "for qclr_s in \"$1\"/* \"$1\"/.[!.]* \"$1\"/..?*; do [ -d \"$qclr_s\" ] && [ ! -L \"$qclr_s\" ] && (qclr_clear \"$qclr_s\"); done; " +
            "}; qclr_clear '/tmp/qclr/apps/App-nanoclr'; true",
            text);
    }

    [Fact]
    public void ClearParts_WithFolders_GoldenString()
    {
        var text = Deployer.ClearParts("'/tmp/qclr/runtimes'", folders: true);

        Assert.Equal(
            Trunc + ClearStart +
            "if [ -d \"$qclr_p\" ]; then qclr_trunc \"$qclr_p\"; elif [ -f \"$qclr_p\" ]; then { true > \"$qclr_p\"; } 2>/dev/null; else continue; fi; " +
            "rm -rf \"$qclr_p\"; done; " +
            "}; qclr_clear '/tmp/qclr/runtimes'; true",
            text);
    }

    [Fact]
    public void ClearParts_GlobHasOneLowercaseHexClassPerGuidCharacter()
    {
        Assert.Matches("^[0-9a-f]{32}$", Guid.NewGuid().ToString("N"));
        Assert.Contains("\"$1\"/.*." + Hex32 + ".part;", Deployer.ClearParts("'/x'", folders: false));
        Assert.DoesNotContain(Hex32 + "[", Deployer.ClearParts("'/x'", folders: true));
    }

    [Fact]
    public void ClearParts_QuotedFolderIsPassedAsGiven() =>
        Assert.EndsWith("qclr_clear 'it'\\''s'; true", Deployer.ClearParts(RemoteShell.Quote("it's"), folders: false));

    // Behaviour checks

    private static string PartOf(string name) => $".{name}.{Guid.NewGuid():N}.part";

    private static readonly string partFolderName = PartOf("nanoclr-x86_64-0123456789ab");

    private static string Q(string local) => RemoteShell.Quote(LocalShell.ShellPath(local));

    private static void Clear(TempFolder temp, bool folders)
    {
        var (code, _, error) = LocalShell.Run(Deployer.ClearParts(Q(temp.Path), folders));
        Assert.True(code == 0, error);
    }

    private static string Read(TempFolder folder, params string[] parts) => File.ReadAllText(folder.Combine(parts));

    // A hard link makes truncation visible from outside: deleting the .part alone leaves the other name's data intact.
    // Git's ln makes an NTFS hard link without any privilege; skips if this sh only copies.
    private static void HardLink(string existing, string link)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var made = LocalShell.Run($"ln {Q(existing)} {Q(link)}");
        if (made.Code != 0) Assert.Skip($"this machine's sh can't make hard links: {made.Error.Trim()}");
        File.AppendAllText(existing, "!");
        if (!File.ReadAllText(link).EndsWith('!')) Assert.Skip("ln made a copy, not a hard link");
    }

    // A symlink to a folder: ln -s, or on Windows (where symlinks need a privilege) a junction, which Git's sh reports
    // as a symlink. Skips unless the sh sees a link.
    private static void FolderLink(string target, string link)
    {
        var made = LocalShell.Run($"ln -s {Q(target)} {Q(link)}", new Dictionary<string, string> { ["MSYS"] = "winsymlinks:nativestrict" });
        if (made.Code != 0 && OperatingSystem.IsWindows())
        {
            using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            })!;
            mklink.WaitForExit(10_000);
        }
        if (LocalShell.Run($"[ -L {Q(link)} ] && [ -d {Q(link)} ]").Code != 0) Assert.Skip("this machine can't make a folder link that sh sees as one");
    }

    [Fact]
    public void ClearParts_WhenRun_DeletesOnlyTheToolsOwnPartFiles()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var part = PartOf("App.pe");
        temp.File(part, "leftover upload");
        temp.File(".x.part", "the user's");
        temp.File(".App.pe.0123456789abcdef0123456789abcde.part", "31 characters");
        temp.File(".notes.ABCDEFGHIJKLMNOPQRSTUVWXYZ012345.part", "32 characters, not hex");
        temp.File(".App.pe.0123456789ABCDEF0123456789ABCDEF.part", "uppercase hex");
        temp.File($"App.pe.{Guid.NewGuid():N}.part", "no leading dot");
        temp.File("App.pe", "deployed");
        temp.File(Path.Combine(partFolderName, "lib", "x.so"), "runtime part");

        Clear(temp, folders: false);

        Assert.False(File.Exists(temp.Combine(part)));
        Assert.Equal("the user's", Read(temp, ".x.part"));
        Assert.Equal("31 characters", Read(temp, ".App.pe.0123456789abcdef0123456789abcde.part"));
        Assert.Equal("32 characters, not hex", Read(temp, ".notes.ABCDEFGHIJKLMNOPQRSTUVWXYZ012345.part"));
        Assert.Equal("uppercase hex", Read(temp, ".App.pe.0123456789ABCDEF0123456789ABCDEF.part"));
        Assert.Single(Directory.GetFiles(temp.Path, "App.pe.*.part"));
        Assert.Equal("deployed", Read(temp, "App.pe"));
        // files-only mode leaves a .part folder itself alone (it only looks inside it for .part files)
        Assert.Equal("runtime part", Read(temp, partFolderName, "lib", "x.so"));
    }

    [Fact]
    public void ClearParts_FilesOnly_ClearsToolPartsInSubfoldersAndKeepsUserNames()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var satellite = PartOf("App.resources.dll");
        var deep = PartOf("table.bin");
        var hidden = PartOf("settings.json");
        temp.File(Path.Combine("de", satellite), "leftover satellite");
        temp.File(Path.Combine("de", "App.resources.dll"), "satellite");
        temp.File(Path.Combine("de", ".x.part"), "the user's");
        temp.File(Path.Combine("de", ".notes.ABCDEFGHIJKLMNOPQRSTUVWXYZ012345.part"), "not hex");
        temp.File(Path.Combine("de", ".App.resources.dll.0123456789ABCDEF0123456789ABCDEF.part"), "uppercase hex");
        temp.File(Path.Combine("data", "a", "b", deep), "leftover deep");
        temp.File(Path.Combine("data", "a", "b", "table.bin"), "deep");
        temp.File(Path.Combine(".config", hidden), "leftover hidden");

        Clear(temp, folders: false);

        Assert.False(File.Exists(temp.Combine("de", satellite)));
        Assert.False(File.Exists(temp.Combine("data", "a", "b", deep)));
        Assert.False(File.Exists(temp.Combine(".config", hidden)));
        Assert.Equal("satellite", Read(temp, "de", "App.resources.dll"));
        Assert.Equal("the user's", Read(temp, "de", ".x.part"));
        Assert.Equal("not hex", Read(temp, "de", ".notes.ABCDEFGHIJKLMNOPQRSTUVWXYZ012345.part"));
        Assert.Equal("uppercase hex", Read(temp, "de", ".App.resources.dll.0123456789ABCDEF0123456789ABCDEF.part"));
        Assert.Equal("deep", Read(temp, "data", "a", "b", "table.bin"));
    }

    [Fact]
    public void ClearParts_FilesOnly_DoesNotEnterASymlinkedSubfolder()
    {
        LocalShell.RequireShell();
        using var outside = new TempFolder();
        using var temp = new TempFolder();
        var part = PartOf("App.pe");
        outside.File(part, "outside's own part-like file");
        outside.File(Path.Combine("sub", PartOf("x")), "deeper");
        var link = temp.Combine("linked");
        FolderLink(outside.Path, link);
        try
        {
            Clear(temp, folders: false);

            Assert.Equal("outside's own part-like file", Read(outside, part));
            Assert.Single(Directory.GetFiles(outside.Combine("sub")));
            Assert.Equal("deeper", File.ReadAllText(Directory.GetFiles(outside.Combine("sub"))[0]));
        }
        // removes the link itself, before either folder is deleted recursively
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void ClearParts_WithFolders_AlsoDeletesPartFolders()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var part = PartOf("App.pe");
        temp.File(Path.Combine(partFolderName, "lib", "x.so"), "runtime part");
        temp.File(Path.Combine(partFolderName, ".hidden"), "hidden");
        temp.File(part, "leftover upload");
        temp.File(Path.Combine("nanoclr-x86_64-0123456789ab", "lib", "x.so"), "finished runtime");

        Clear(temp, folders: true);

        Assert.False(Directory.Exists(temp.Combine(partFolderName)));
        Assert.False(File.Exists(temp.Combine(part)));
        Assert.Equal("finished runtime", Read(temp, "nanoclr-x86_64-0123456789ab", "lib", "x.so"));
    }

    [Fact]
    public void ClearParts_WithFolders_DoesNotDescendIntoFinishedRuntimes()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        var inner = PartOf("x.so");
        temp.File(Path.Combine("nanoclr-x86_64-0123456789ab", "lib", inner), "inside a finished runtime");

        Clear(temp, folders: true);

        Assert.Equal("inside a finished runtime", Read(temp, "nanoclr-x86_64-0123456789ab", "lib", inner));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearParts_WhenRunOnAFolderWithNoParts_ChangesNothing(bool folders)
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();
        temp.File("App.pe", "deployed");
        temp.File(Path.Combine("de", "App.resources.dll"), "satellite");

        Clear(temp, folders);

        Assert.Equal("deployed", Read(temp, "App.pe"));
        Assert.Equal("satellite", Read(temp, "de", "App.resources.dll"));
    }

    [Fact]
    public void ClearParts_WhenRunOnAMissingFolder_Succeeds()
    {
        LocalShell.RequireShell();
        using var temp = new TempFolder();

        var (code, _, error) = LocalShell.Run(Deployer.ClearParts(Q(temp.Combine("missing")), folders: false));

        Assert.True(code == 0, error);
    }

    // Review W2: a .part held open elsewhere (here, by a second hard link) must lose its data, not just its name

    [Fact]
    public void ClearParts_TruncatesATopLevelPartBeforeDeletingIt()
    {
        LocalShell.RequireShell();
        using var outside = new TempFolder();
        using var temp = new TempFolder();
        var victim = outside.File("held-open.bin", "uploaded bytes");
        var part = temp.Combine(PartOf("App.pe"));
        HardLink(victim, part);

        Clear(temp, folders: false);

        Assert.False(File.Exists(part));
        Assert.True(File.Exists(victim));
        Assert.Equal(0, new FileInfo(victim).Length);
    }

    [Fact]
    public void ClearParts_TruncatesASubfolderPartBeforeDeletingIt()
    {
        LocalShell.RequireShell();
        using var outside = new TempFolder();
        using var temp = new TempFolder();
        var victim = outside.File("held-open.bin", "uploaded bytes");
        var part = temp.Combine("de", PartOf("App.resources.dll"));
        HardLink(victim, part);

        Clear(temp, folders: false);

        Assert.False(File.Exists(part));
        Assert.True(File.Exists(victim));
        Assert.Equal(0, new FileInfo(victim).Length);
    }

    [Fact]
    public void ClearParts_WithFolders_TruncatesFilesInsideARuntimePartFolder()
    {
        LocalShell.RequireShell();
        using var outside = new TempFolder();
        using var temp = new TempFolder();
        var victim = outside.File("held-open.so", "runtime bytes");
        HardLink(victim, temp.Combine(partFolderName, "lib", "x.so"));
        temp.File(Path.Combine(partFolderName, Runner.NanoClrRunner), "runner");

        Clear(temp, folders: true);

        Assert.False(Directory.Exists(temp.Combine(partFolderName)));
        Assert.True(File.Exists(victim));
        Assert.Equal(0, new FileInfo(victim).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearParts_WhenRun_RemovesSymlinkedPartsWithoutFollowingThem(bool folders)
    {
        LocalShell.RequireShell();
        using var outside = new TempFolder();
        using var temp = new TempFolder();
        outside.File("victim.txt", "must survive");
        outside.File(Path.Combine("dir", "victim.txt"), "must survive too");
        var linkFile = PartOf("a");
        var linkFolder = PartOf("b");
        var (o, t) = (Q(outside.Path), Q(temp.Path));
        // a .part folder holding a link out, too: its contents are truncated, but links inside are skipped
        var made = LocalShell.Run(
            $"cd {t} && ln -s {o}/victim.txt {linkFile} && ln -s {o}/dir {linkFolder} && mkdir {partFolderName} && " +
            $"ln -s {o}/victim.txt {partFolderName}/inner && [ -L {linkFile} ] && [ -L {linkFolder} ] && [ -L {partFolderName}/inner ]",
            new Dictionary<string, string> { ["MSYS"] = "winsymlinks:nativestrict" });
        if (made.Code != 0) Assert.Skip($"this machine's sh can't make symlinks: {made.Error.Trim()}");

        var (code, _, error) = LocalShell.Run(Deployer.ClearParts(t, folders));

        Assert.True(code == 0, error);
        Assert.Equal("must survive", Read(outside, "victim.txt"));
        Assert.Equal("must survive too", Read(outside, "dir", "victim.txt"));
        var left = LocalShell.Run($"cd {t} && for f in .*.part; do [ -e \"$f\" ] || [ -L \"$f\" ] && echo \"$f\"; done; true").Output;
        Assert.DoesNotContain(linkFile, left);
        Assert.DoesNotContain(linkFolder, left);
        Assert.Equal(folders, !left.Contains(partFolderName));
    }
}
