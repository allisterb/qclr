namespace QClr.Run.Tests;

using System.Collections.Generic;
using System.IO;
using Xunit;

public sealed class RemoteShellTests
{
    [Theory]
    [InlineData("plain", "'plain'")]
    [InlineData("", "''")]
    [InlineData("it's", @"'it'\''s'")]
    [InlineData("''", @"''\'''\'''")]
    [InlineData("say \"hi\"", "'say \"hi\"'")]
    [InlineData("$HOME ${PATH} $(id)", "'$HOME ${PATH} $(id)'")]
    [InlineData("`id`", "'`id`'")]
    [InlineData(@"back\slash\", @"'back\slash\'")]
    [InlineData("a b  c", "'a b  c'")]
    [InlineData("line1\nline2", "'line1\nline2'")]
    [InlineData("; rm -rf / &", "'; rm -rf / &'")]
    [InlineData("/data/libc++/x", "'/data/libc++/x'")]
    [InlineData("ünïcødé", "'ünïcødé'")]
    public void Quote_WrapsInSingleQuotes_WritingQuoteAsCloseEscapeOpen(string value, string expected) =>
        Assert.Equal(expected, RemoteShell.Quote(value));

    [Theory]
    [InlineData("\0")]
    [InlineData("a\0b")]
    public void Quote_WhenValueContainsNul_ThrowsQclr1043(string value)
    {
        var e = Assert.Throws<ToolException>(() => RemoteShell.Quote(value));
        Assert.Equal("QCLR1043", e.Code);
    }

    [Theory]
    [InlineData("it's")]
    [InlineData("say \"hi\"")]
    [InlineData("$HOME ${PATH} $(echo pwned)")]
    [InlineData("`echo pwned`")]
    [InlineData(@"back\slash\")]
    [InlineData("a b  c")]
    [InlineData("line1\nline2")]
    [InlineData("'\"'\"\\$`")]
    [InlineData("")]
    [InlineData("libc++.so.1")]
    [InlineData("/data/libc++/x")]
    [InlineData("+x")]
    public void Quote_WhenRunByPosixSh_ArrivesUnchanged(string value)
    {
        LocalShell.RequireShell();

        var (code, output, error) = LocalShell.Run($"printf '%s' {RemoteShell.Quote(value)}");

        Assert.True(code == 0, error);
        Assert.Equal(value, output);
    }

    [Fact]
    public void QuoteAll_QuotesEachValueAndJoinsWithSpaces() =>
        Assert.Equal(@"'a' 'b c' 'd'\''e' ''", RemoteShell.QuoteAll(["a", "b c", "d'e", ""]));

    [Theory]
    [InlineData("App", true)]
    [InlineData("App.pe", true)]
    [InlineData("my_app-1.2", true)]
    [InlineData(".hidden", true)]
    [InlineData("a..b", true)]
    [InlineData("...", true)]
    [InlineData("libc++.so.1", true)]
    [InlineData("a+b", true)]
    [InlineData("+x", true)]
    [InlineData("+", true)]
    [InlineData("-+x", false)]
    [InlineData("a+ b", false)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("-rf", false)]
    [InlineData("-", false)]
    [InlineData("a b", false)]
    [InlineData("a/b", false)]
    [InlineData("a'b", false)]
    [InlineData("a$b", false)]
    [InlineData("ünï", false)]
    [InlineData("a\nb", false)]
    [InlineData("a\n", false)]
    [InlineData("App.pe\r\n", false)]
    [InlineData("\n", false)]
    [InlineData("a\\b", false)]
    public void IsName_AcceptsOnlyPortableNames(string name, bool expected) =>
        Assert.Equal(expected, RemoteShell.IsName(name));

    [Theory]
    [InlineData("/", true)]
    [InlineData("/tmp", true)]
    [InlineData("/tmp/qclr", true)]
    [InlineData("/data/var/tmp/qclr-1.0_x", true)]
    [InlineData("/data/libc++/x", true)]
    [InlineData("/data/qclr-ort/lib/libc++.so.1", true)]
    [InlineData("/+", true)]
    [InlineData("/data/libc++/../x", false)]
    [InlineData("", false)]
    [InlineData("tmp/qclr", false)]
    [InlineData("/tmp/", false)]
    [InlineData("//tmp", false)]
    [InlineData("/tmp//qclr", false)]
    [InlineData("/tmp/../etc", false)]
    [InlineData("/tmp/./qclr", false)]
    [InlineData("/..", false)]
    [InlineData("/tmp/-rf", false)]
    [InlineData("/tmp/a b", false)]
    [InlineData("/tmp/$x", false)]
    [InlineData("/tmp/'x'", false)]
    [InlineData("/tmp/x\n", false)]
    [InlineData("/tmp\n/x", false)]
    [InlineData("/\n", false)]
    public void IsAbsolutePath_AcceptsOnlyAbsolutePathsOfNames(string path, bool expected) =>
        Assert.Equal(expected, RemoteShell.IsAbsolutePath(path));

    [Theory]
    [InlineData("App.pe", true)]
    [InlineData("de/App.resources.dll", true)]
    [InlineData("runtimes/unix/lib/net10.0/x.dll", true)]
    [InlineData("content/.config", true)]
    [InlineData("native/libc++.so.1", true)]
    [InlineData("a+b/+x", true)]
    [InlineData("native/-libc++.so", false)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("./App.pe", false)]
    [InlineData("../App.pe", false)]
    [InlineData("de/../../etc", false)]
    [InlineData("de/./x", false)]
    [InlineData("-rf", false)]
    [InlineData("de/-x.dll", false)]
    [InlineData("/abs/App.pe", false)]
    [InlineData("de//x", false)]
    [InlineData("de/", false)]
    [InlineData("de\\x.dll", false)]
    [InlineData("a b/x", false)]
    [InlineData("x.pe\n", false)]
    [InlineData("de\n/x.dll", false)]
    public void IsRelativePath_ValidatesEverySegment(string path, bool expected) =>
        Assert.Equal(expected, RemoteShell.IsRelativePath(path));

    [Fact]
    public void Name_WhenValid_ReturnsIt() => Assert.Equal("App", RemoteShell.Name("App", "app"));

    [Fact]
    public void Name_WhenInvalid_ThrowsNamingWhatAndValue()
    {
        var e = Assert.Throws<ToolException>(() => RemoteShell.Name("-x", "--app-name"));
        Assert.Equal($"--app-name '-x' must be {RemoteShell.NameCharacters}, not '.', '..' or starting with '-'", e.Message);
    }

    [Fact]
    public void NameCharacters_IncludesPlus() => Assert.Equal("[A-Za-z0-9._+-]", RemoteShell.NameCharacters);

    [Fact]
    public void Name_PlusInTheName_IsAccepted() => Assert.Equal("libc++.so.1", RemoteShell.Name("libc++.so.1", "name"));

    [Fact]
    public void AbsolutePath_WhenRelative_Throws()
    {
        var e = Assert.Throws<ToolException>(() => RemoteShell.AbsolutePath("tmp/qclr", "root"));
        Assert.Equal($"root 'tmp/qclr' must be an absolute path of {RemoteShell.NameCharacters} names", e.Message);
    }

    [Fact]
    public void RelativePath_WhenRefused_NamesTheRule()
    {
        var e = Assert.Throws<ToolException>(() => RemoteShell.RelativePath("../x", "deploy path"));
        Assert.Equal($"deploy path '../x' must be a relative path of {RemoteShell.NameCharacters} names", e.Message);
    }

    [Fact]
    public void PathsWithPlus_AreAccepted()
    {
        Assert.Equal("/data/libc++/x", RemoteShell.AbsolutePath("/data/libc++/x", "root"));
        Assert.Equal("native/libc++.so.1", RemoteShell.RelativePath("native/libc++.so.1", "deploy path"));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/../b")]
    [InlineData("-x")]
    [InlineData("a/.")]
    [InlineData("x.pe\n")]
    public void RelativePath_WhenSegmentRefused_Throws(string path) =>
        Assert.Throws<ToolException>(() => RemoteShell.RelativePath(path, "deploy path"));

    [Theory]
    [InlineData("NANOCLR_HEAP_SIZE=4M", "NANOCLR_HEAP_SIZE", "4M")]
    [InlineData("_X=", "_X", "")]
    [InlineData("A1=b=c", "A1", "b=c")]
    [InlineData("MSG=it's \"q\" $x `y` \\z a;b ü", "MSG", "it's \"q\" $x `y` \\z a;b ü")]
    [InlineData("DOTNET_DiagnosticPorts=127.0.0.1:47011,connect", "DOTNET_DiagnosticPorts", "127.0.0.1:47011,connect")]
    [InlineData("lower=x", "lower", "x")]
    [InlineData("_a1=", "_a1", "")]
    public void EnvironmentVariable_SplitsAtFirstEquals(string assignment, string name, string value) =>
        Assert.Equal(new KeyValuePair<string, string>(name, value), RemoteShell.EnvironmentVariable(assignment));

    [Theory]
    [InlineData("1ABC=x")]
    [InlineData("1abc=x")]
    [InlineData("A-B=x")]
    [InlineData("a.b=x")]
    [InlineData("a;b=x")]
    [InlineData("A B=x")]
    [InlineData("=x")]
    [InlineData("A$=x")]
    [InlineData("ÄB=x")]
    [InlineData("A\n=x")]
    [InlineData("A\r\n=x")]
    public void EnvironmentVariable_WhenNameInvalid_ThrowsQclr1043(string assignment)
    {
        var e = Assert.Throws<ToolException>(() => RemoteShell.EnvironmentVariable(assignment));
        Assert.Equal("QCLR1043", e.Code);
        Assert.Contains("name", e.Message);
    }

    [Fact]
    public void EnvironmentVariable_WhenNoEquals_ThrowsQclr1043()
    {
        var e = Assert.Throws<ToolException>(() => RemoteShell.EnvironmentVariable("NAME"));
        Assert.Equal("QCLR1043", e.Code);
        Assert.Contains("'=value'", e.Message);
    }

    [Theory]
    [InlineData("A=x\ny")]
    [InlineData("A=x\r\ny")]
    [InlineData("A=x\r")]
    [InlineData("A=\0")]
    public void EnvironmentVariable_WhenValueHasNulOrNewline_ThrowsQclr1043(string assignment)
    {
        var e = Assert.Throws<ToolException>(() => RemoteShell.EnvironmentVariable(assignment));
        Assert.Equal("QCLR1043", e.Code);
    }

    [Theory]
    [InlineData("/tmp/qclr", new[] { "apps" }, "/tmp/qclr/apps")]
    [InlineData("/tmp/qclr/", new[] { "apps" }, "/tmp/qclr/apps")]
    [InlineData("/tmp/qclr", new[] { "apps", "App-nanoclr", "run.pid" }, "/tmp/qclr/apps/App-nanoclr/run.pid")]
    [InlineData("/tmp/qclr", new[] { "/apps/" }, "/tmp/qclr/apps")]
    [InlineData("/", new[] { "tmp" }, "/tmp")]
    [InlineData("/tmp/qclr", new string[0], "/tmp/qclr")]
    [InlineData("/tmp/qclr", new[] { "de/App.resources.dll" }, "/tmp/qclr/de/App.resources.dll")]
    public void Join_JoinsWithSingleSlashes(string root, string[] parts, string expected) =>
        Assert.Equal(expected, RemoteShell.Join(root, parts));
}

public sealed class DeployFileTests
{
    [Fact]
    public void Of_ReadsSizeAndLowercaseSha256()
    {
        using var temp = new TempFolder();
        var local = temp.File("App.pe", "abc");

        var file = DeployFile.Of(local, "App.pe");

        Assert.Equal(new DeployFile("App.pe", local, 3, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"), file);
    }

    [Fact]
    public void Of_KeepsAValidSubfolderPath()
    {
        using var temp = new TempFolder();
        var local = temp.File("x.dll", "");

        var file = DeployFile.Of(local, "de/App.resources.dll");

        Assert.Equal("de/App.resources.dll", file.Relative);
        Assert.Equal(0, file.Size);
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", file.Sha256);
    }

    [Theory]
    [InlineData("../App.pe")]
    [InlineData("./App.pe")]
    [InlineData("de/../../x")]
    [InlineData("-rf")]
    [InlineData("de/-x")]
    [InlineData("/abs/App.pe")]
    [InlineData("a b.pe")]
    [InlineData("x.pe\n")]
    [InlineData("")]
    public void Of_WhenRelativePathRefused_ThrowsBeforeReadingTheFile(string relative)
    {
        var e = Assert.Throws<ToolException>(() => DeployFile.Of(Path.Combine(Path.GetTempPath(), "qclr-no-such-file"), relative));
        Assert.Contains("deploy path", e.Message);
    }

    [Fact]
    public void Of_WhenLocalFileMissing_ThrowsIo() =>
        Assert.ThrowsAny<IOException>(() => DeployFile.Of(Path.Combine(Path.GetTempPath(), "qclr-no-such-file-" + System.Guid.NewGuid()), "App.pe"));
}
