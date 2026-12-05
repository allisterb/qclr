namespace QClr.Run.Tests;

using System.IO;
using System.Text;
using Xunit;

public sealed class ArgumentsTests : System.IDisposable
{
    private readonly TempFolder temp = new();

    public void Dispose() => temp.Dispose();

    private string ResponseFile(string text, bool bom = false)
    {
        var path = temp.Combine("qclr-run.rsp");
        File.WriteAllText(path, text, new UTF8Encoding(bom));
        return path;
    }

    [Fact]
    public void Parse_SplitsPositionalOptionsAndFlags()
    {
        var a = Arguments.Parse(["run", "--runtime", "nanoclr", "-v", "App.pe", "--app-name", "App"], "-v");

        Assert.Equal(["run", "App.pe"], a.Positional);
        Assert.Equal("nanoclr", a.Option("--runtime"));
        Assert.Equal("App", a.Option("--app-name"));
        Assert.True(a.Flag("-v"));
        Assert.Empty(a.Program);
    }

    [Fact]
    public void Parse_EverythingAfterDoubleDash_IsTheProgramsVerbatim()
    {
        var a = Arguments.Parse(["run", "--", "--env", "X=1", "-v", "@file", "--", "a b"], "-v");

        Assert.Equal(["run"], a.Positional);
        Assert.Equal(["--env", "X=1", "-v", "@file", "--", "a b"], a.Program);
        Assert.Null(a.Option("--env"));
        Assert.False(a.Flag("-v"));
    }

    [Fact]
    public void Parse_TrailingDoubleDash_GivesNoProgramArguments()
    {
        var a = Arguments.Parse(["run", "--"]);

        Assert.Equal(["run"], a.Positional);
        Assert.Empty(a.Program);
    }

    [Fact]
    public void Parse_RepeatedOption_KeepsEveryValueInOrder_AndOptionGivesTheLast()
    {
        var a = Arguments.Parse(["--env", "A=1", "--env", "B=2", "--env", "A=3"]);

        Assert.Equal(["A=1", "B=2", "A=3"], a.All("--env"));
        Assert.Equal("A=3", a.Option("--env"));
    }

    [Fact]
    public void All_MissingOption_IsEmpty() => Assert.Empty(Arguments.Parse([]).All("--env"));

    [Fact]
    public void Parse_OptionValueMayStartWithDash()
    {
        var a = Arguments.Parse(["--env", "-x", "--app-name", "--weird"]);

        Assert.Equal("-x", a.Option("--env"));
        Assert.Equal("--weird", a.Option("--app-name"));
    }

    [Fact]
    public void Parse_FlagNamesTakeNoValue()
    {
        var a = Arguments.Parse(["--default", "pi"], "--default");

        Assert.True(a.Flag("--default"));
        Assert.Equal(["pi"], a.Positional);
        Assert.False(a.Flag("-v"));
    }

    [Fact]
    public void Parse_OptionWithoutValue_Throws()
    {
        var e = Assert.Throws<ToolException>(() => Arguments.Parse(["run", "--target"]));

        Assert.Contains("--target needs a value", e.Message);
    }

    [Fact]
    public void Parse_OptionWhoseValueWouldBeTheDoubleDash_Throws() =>
        Assert.Throws<ToolException>(() => Arguments.Parse(["--target", "--", "x"]));

    [Theory]
    [InlineData("-x")]
    [InlineData("-v")]
    public void Parse_UnknownShortOption_Throws(string option)
    {
        var e = Assert.Throws<ToolException>(() => Arguments.Parse(["run", option]));

        Assert.Equal($"unknown option {option}", e.Message);
    }

    [Theory]
    [InlineData("-")]
    [InlineData("--x--")]
    public void Parse_LoneDashIsPositional_ButDoubleDashPrefixIsAnOption(string arg)
    {
        var a = Arguments.Parse([arg, "v"]);

        if (arg == "-") Assert.Equal(["-", "v"], a.Positional);
        else Assert.Equal("v", a.Option(arg));
    }

    [Fact]
    public void Only_AllowsKnownOptions_AndReturnsTheSameArguments()
    {
        var a = Arguments.Parse(["--target", "pi", "--env", "A=1"]);

        Assert.Same(a, a.Only("--target", "--env", "--arch"));
    }

    [Fact]
    public void Only_RefusesAnUnknownOption()
    {
        var a = Arguments.Parse(["--target", "pi", "--colour", "blue"]);

        var e = Assert.Throws<ToolException>(() => a.Only("--target"));

        Assert.Equal("unknown option --colour", e.Message);
    }

    [Fact]
    public void Only_IgnoresFlagsAndProgramArguments()
    {
        var a = Arguments.Parse(["-v", "--", "--colour", "blue"], "-v");

        Assert.Same(a, a.Only());
    }

    [Fact]
    public void Required_ReturnsTheValue() =>
        Assert.Equal("nanoclr", Arguments.Parse(["--runtime", "nanoclr"]).Required("--runtime"));

    [Fact]
    public void Required_Missing_ThrowsNamingTheOption()
    {
        var e = Assert.Throws<ToolException>(() => Arguments.Parse(["run"]).Required("--runtime"));

        Assert.Equal("option --runtime is required", e.Message);
    }

    [Fact]
    public void Parse_LeadingResponseFile_IsReadVerbatimOnePerLine()
    {
        var rsp = ResponseFile(string.Join("\r\n",
            "run",
            "--runtime",
            "nanoclr",
            "",
            "--env",
            "MSG=say \"hi\" \\ $HOME `id` 'q' a;b",
            "--env",
            "  padded  ",
            @"C:\Users\Ünïcødé user\obj\App.pe|App.pe",
            @"C:\path with space\de\App.resources.dll|de\App.resources.dll") + "\r\n");

        var a = Arguments.Parse(["@" + rsp, "--", "prog arg"]);

        Assert.Equal(["run", @"C:\Users\Ünïcødé user\obj\App.pe|App.pe", @"C:\path with space\de\App.resources.dll|de\App.resources.dll"], a.Positional);
        Assert.Equal("nanoclr", a.Option("--runtime"));
        Assert.Equal(["MSG=say \"hi\" \\ $HOME `id` 'q' a;b", "  padded  "], a.All("--env"));
        Assert.Equal(["prog arg"], a.Program);
    }

    [Fact]
    public void ReadResponseFile_SkipsEmptyLinesTrimsCrAndKeepsSpaces()
    {
        var rsp = ResponseFile("a\r\n\r\n\n b \r\n\tc\t\nlast");

        Assert.Equal(["a", " b ", "\tc\t", "last"], Arguments.ReadResponseFile(rsp));
    }

    [Fact]
    public void ReadResponseFile_Utf8Bom_IsNotPartOfTheFirstArgument()
    {
        var rsp = ResponseFile("run\n--runtime\nmono\n", bom: true);

        Assert.Equal(["run", "--runtime", "mono"], Arguments.ReadResponseFile(rsp));
    }

    [Fact]
    public void ReadResponseFile_Missing_Throws()
    {
        var e = Assert.Throws<ToolException>(() => Arguments.ReadResponseFile(temp.Combine("nope.rsp")));

        Assert.Contains("doesn't exist", e.Message);
    }

    [Fact]
    public void Parse_MissingLeadingResponseFile_Throws() =>
        Assert.Throws<ToolException>(() => Arguments.Parse(["@" + temp.Combine("nope.rsp")]));

    [Fact]
    public void Parse_ResponseFileNotFirst_IsAnOrdinaryArgument()
    {
        var a = Arguments.Parse(["run", "@not-a-file", "--", "@also-not"]);

        Assert.Equal(["run", "@not-a-file"], a.Positional);
        Assert.Equal(["@also-not"], a.Program);
    }

    [Fact]
    public void Parse_OnlyTheLeadingResponseFileIsExpanded()
    {
        var rsp = ResponseFile("--target\npi\n");

        var a = Arguments.Parse(["@" + rsp, "@" + rsp]);

        Assert.Equal("pi", a.Option("--target"));
        Assert.Equal(["@" + rsp], a.Positional);
    }

    [Fact]
    public void Parse_ResponseFileArgumentsComeBeforeTheCommandLinesOwn()
    {
        var rsp = ResponseFile("--env\nA=1\n");

        var a = Arguments.Parse(["@" + rsp, "--env", "B=2"]);

        Assert.Equal(["A=1", "B=2"], a.All("--env"));
    }

    [Fact]
    public void Parse_DoubleDashInsideTheResponseFile_AlsoStartsTheProgramArguments()
    {
        var rsp = ResponseFile("run\n--\nx\n");

        var a = Arguments.Parse(["@" + rsp, "y"]);

        Assert.Equal(["run"], a.Positional);
        Assert.Equal(["x", "y"], a.Program);
    }
}
