namespace QClr.Run.Tests;

using System.Linq;
using Xunit;

public sealed class ManifestTests
{
    private static readonly string hashA = new('a', 64);

    private static readonly string hashB = new('b', 64);

    private static readonly string hashC = new('c', 64);

    private static DeployFile File(string relative, string sha256, long size = 10, string? local = null) =>
        new(relative, local ?? "C:/local/" + relative, size, sha256);

    [Fact]
    public void Format_WritesSortedShaSizePathLines()
    {
        var text = Manifest.Format([File("b.pe", hashB, 2), File("A.pe", hashA, 1), File("de/x.dll", hashC, 3)]);

        Assert.Equal($"{hashA} 1 A.pe\n{hashB} 2 b.pe\n{hashC} 3 de/x.dll\n", text);
    }

    [Fact]
    public void Format_NoFiles_IsEmpty() => Assert.Equal("", Manifest.Format([]));

    [Fact]
    public void FormatThenParse_RoundTrips()
    {
        DeployFile[] files = [File("App.pe", hashA, 1234), File("mscorlib.pe", hashB, 0), File("de/App.resources.dll", hashC, 99)];

        var parsed = Manifest.Parse(Manifest.Format(files));

        Assert.Equal(files.Length, parsed.Count);
        foreach (var f in files) Assert.Equal((f.Sha256, f.Size), parsed[f.Relative]);
    }

    [Fact]
    public void Parse_AcceptsCrLf() =>
        Assert.Equal((hashA, 5L), Manifest.Parse($"{hashA} 5 App.pe\r\n")["App.pe"]);

    [Theory]
    [InlineData("")]
    [InlineData("\n\n")]
    [InlineData("garbage")]
    [InlineData("aaaa 5 App.pe")]
    [InlineData("{A} five App.pe")]
    [InlineData("{A} 5")]
    [InlineData("{A} 5 ../App.pe")]
    [InlineData("{A} 5 /abs/App.pe")]
    [InlineData("{A} 5 -rf")]
    [InlineData("{A} 5 a b.pe")]
    [InlineData("{A}{A} 5 App.pe")]
    public void Parse_MalformedLines_AreIgnored(string line) =>
        Assert.Empty(Manifest.Parse(line.Replace("{A}", hashA)));

    [Fact]
    public void Parse_KeepsGoodLinesAroundMalformedOnes()
    {
        var parsed = Manifest.Parse($"junk\n{hashA} 1 App.pe\n{hashB} x Lib.pe\n{hashC} 3 Lib2.pe\n");

        Assert.Equal(["App.pe", "Lib2.pe"], parsed.Keys.Order());
    }

    [Fact]
    public void Parse_DuplicatePath_LastLineWins() =>
        Assert.Equal((hashB, 2L), Manifest.Parse($"{hashA} 1 App.pe\n{hashB} 2 App.pe\n")["App.pe"]);

    [Fact]
    public void Diff_Unchanged_UploadsAndDeletesNothing()
    {
        DeployFile[] files = [File("App.pe", hashA), File("de/x.dll", hashB)];

        var (upload, delete) = Manifest.Diff(files, Manifest.Format(files));

        Assert.Empty(upload);
        Assert.Empty(delete);
    }

    [Fact]
    public void Diff_UnchangedButDifferentLocalPath_UploadsNothing()
    {
        var remote = Manifest.Format([File("App.pe", hashA, local: "C:/one/App.pe")]);

        Assert.Empty(Manifest.Diff([File("App.pe", hashA, local: "D:/two/App.pe")], remote).Upload);
    }

    [Fact]
    public void Diff_ChangedHash_UploadsThatFile()
    {
        var remote = Manifest.Format([File("App.pe", hashA), File("Lib.pe", hashB)]);

        var (upload, delete) = Manifest.Diff([File("App.pe", hashC), File("Lib.pe", hashB)], remote);

        Assert.Equal(["App.pe"], upload.Select(f => f.Relative));
        Assert.Empty(delete);
    }

    [Fact]
    public void Diff_ChangedSizeOnly_UploadsThatFile()
    {
        var remote = Manifest.Format([File("App.pe", hashA, 10)]);

        Assert.Equal(["App.pe"], Manifest.Diff([File("App.pe", hashA, 11)], remote).Upload.Select(f => f.Relative));
    }

    [Fact]
    public void Diff_AddedFile_IsUploaded()
    {
        var remote = Manifest.Format([File("App.pe", hashA)]);

        var (upload, delete) = Manifest.Diff([File("App.pe", hashA), File("de/New.dll", hashB)], remote);

        Assert.Equal(["de/New.dll"], upload.Select(f => f.Relative));
        Assert.Empty(delete);
    }

    [Fact]
    public void Diff_RemovedFiles_AreDeletedInOrdinalOrder()
    {
        var remote = Manifest.Format([File("App.pe", hashA), File("b.pe", hashB), File("Z.pe", hashC), File("de/x.dll", hashC)]);

        var (upload, delete) = Manifest.Diff([File("App.pe", hashA)], remote);

        Assert.Empty(upload);
        Assert.Equal(["Z.pe", "b.pe", "de/x.dll"], delete);
    }

    [Fact]
    public void Diff_PathsAreCaseSensitive()
    {
        var remote = Manifest.Format([File("app.pe", hashA)]);

        var (upload, delete) = Manifest.Diff([File("App.pe", hashA)], remote);

        Assert.Equal(["App.pe"], upload.Select(f => f.Relative));
        Assert.Equal(["app.pe"], delete);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a manifest")]
    public void Diff_NoUsableRemoteManifest_UploadsEverythingDeletesNothing(string? remote)
    {
        DeployFile[] files = [File("App.pe", hashA), File("mscorlib.pe", hashB)];

        var (upload, delete) = Manifest.Diff(files, remote);

        Assert.Equal(files, upload);
        Assert.Empty(delete);
    }

    [Fact]
    public void Diff_KeepsTheLocalOrderOfUploads()
    {
        DeployFile[] files = [File("z.pe", hashA), File("a.pe", hashB), File("m.pe", hashC)];

        Assert.Equal(["z.pe", "a.pe", "m.pe"], Manifest.Diff(files, null).Upload.Select(f => f.Relative));
    }

    [Fact]
    public void RuntimeHash_IsTwelveLowercaseHexDigits()
    {
        var hash = Manifest.RuntimeHash([File("nanoFramework.nanoCLR.test", hashA), File("lib/nanoFramework.nanoCLR.so", hashB)]);

        Assert.Matches("^[0-9a-f]{12}$", hash);
    }

    [Fact]
    public void RuntimeHash_IsStableAndIndependentOfOrderAndLocalPaths()
    {
        var one = Manifest.RuntimeHash([File("a", hashA, local: "C:/x/a"), File("lib/b", hashB, local: "C:/x/b")]);
        var two = Manifest.RuntimeHash([File("lib/b", hashB, local: "D:/y/b"), File("a", hashA, local: "D:/y/a")]);

        Assert.Equal(one, two);
    }

    [Fact]
    public void RuntimeHash_IsSha256OfTheFormattedManifest()
    {
        DeployFile[] files = [File("a", hashA, 1)];
        var expected = System.Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{hashA} 1 a\n")))[..12];

        Assert.Equal(expected, Manifest.RuntimeHash(files));
    }

    [Fact]
    public void RuntimeHash_ChangesWithContent()
    {
        var before = Manifest.RuntimeHash([File("a", hashA), File("b", hashB)]);

        Assert.NotEqual(before, Manifest.RuntimeHash([File("a", hashA), File("b", hashC)]));
        Assert.NotEqual(before, Manifest.RuntimeHash([File("a", hashA), File("b", hashB, size: 11)]));
    }

    [Fact]
    public void RuntimeHash_ChangesWithPath()
    {
        var before = Manifest.RuntimeHash([File("a", hashA), File("b", hashB)]);

        Assert.NotEqual(before, Manifest.RuntimeHash([File("a", hashA), File("lib/b", hashB)]));
        Assert.NotEqual(before, Manifest.RuntimeHash([File("a", hashA)]));
    }
}
