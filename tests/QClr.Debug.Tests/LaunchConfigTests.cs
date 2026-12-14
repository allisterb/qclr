namespace QClr.Debug.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

/// <summary><see cref="LaunchConfig"/>: a launch request's arguments and the <c>dotnet run</c> they make (task 0013, "Launch configuration").</summary>
public sealed class LaunchConfigTests : IDisposable
{
    private readonly TempProject temp = new();

    public void Dispose() => temp.Dispose();

    // The launch arguments: project plus the given JSON members
    private JsonObject Arguments(string members = "") =>
        JsonNode.Parse($$"""{"project":{{JsonValue.Create(temp.Project).ToJsonString()}}{{(members.Length > 0 ? "," + members : "")}}}""")!.AsObject();

    private LaunchConfig Parse(string members = "") => LaunchConfig.Parse(Arguments(members));

    private static ArgumentException Rejected(JsonObject? arguments) => Assert.Throws<ArgumentException>(() => LaunchConfig.Parse(arguments));

    [Fact]
    public void Parse_ProjectOnly_TakesTheDefaults()
    {
        var config = Parse();

        Assert.Equal(temp.Project, config.Project);
        Assert.Null(config.Target);
        Assert.Null(config.Framework);
        Assert.Equal("Debug", config.Configuration);
        Assert.Empty(config.Args);
        Assert.False(config.NoBuild);
        Assert.Equal("App", config.AssemblyName);
    }

    [Fact]
    public void Parse_AssemblyNameDefault_IsTheProjectFileNameWithoutExtension()
    {
        using var other = new TempProject("My.Robot.App.csproj");

        var config = LaunchConfig.Parse(new JsonObject { ["project"] = other.Project });

        Assert.Equal("My.Robot.App", config.AssemblyName);
    }

    [Fact]
    public void Parse_EveryField_IsTaken()
    {
        var config = Parse("""
            "target":"pi4","framework":"net10.0","configuration":"Release","args":["a","b c"],"noBuild":true,"assemblyName":"Robot"
            """);

        Assert.Equal("pi4", config.Target);
        Assert.Equal("net10.0", config.Framework);
        Assert.Equal("Release", config.Configuration);
        Assert.Equal(["a", "b c"], config.Args);
        Assert.True(config.NoBuild);
        Assert.Equal("Robot", config.AssemblyName);
    }

    [Fact]
    public void Parse_ProjectWithDotSegments_IsMadeFull()
    {
        var dotted = Path.Combine(temp.Folder, "sub", "..", "App.csproj");
        Directory.CreateDirectory(Path.Combine(temp.Folder, "sub"));

        Assert.Equal(temp.Project, LaunchConfig.Parse(new JsonObject { ["project"] = dotted }).Project);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"project":""}""")]
    [InlineData("""{"project":null}""")]
    public void Parse_NoProject_IsRejectedAskingForIt(string? json)
    {
        var e = Rejected(json is null ? null : JsonNode.Parse(json)!.AsObject());

        Assert.Equal("the launch configuration needs \"project\": the app's .csproj", e.Message);
    }

    [Theory]
    [InlineData("App.csproj")]
    [InlineData("src/App.csproj")]
    [InlineData("${workspaceFolder}/App.csproj")]
    public void Parse_RelativeProject_IsRejected(string project)
    {
        var e = Rejected(new JsonObject { ["project"] = project });

        Assert.StartsWith("\"project\" must be an absolute path", e.Message);
        Assert.EndsWith(project, e.Message);
    }

    [Fact]
    public void Parse_MissingProjectFile_IsRejected()
    {
        var missing = Path.Combine(temp.Folder, "Missing.csproj");

        var e = Rejected(new JsonObject { ["project"] = missing });

        Assert.Equal($"\"project\" {missing} doesn't exist", e.Message);
    }

    [Fact]
    public void Parse_ProjectThatIsAFolder_IsRejected() =>
        Assert.Contains("doesn't exist", Rejected(new JsonObject { ["project"] = temp.Folder }).Message);

    [Theory]
    [InlineData("target", "pi 4")]
    [InlineData("target", "pi;x")]
    [InlineData("target", "a=b")]
    [InlineData("target", "\"pi\"")]
    [InlineData("target", "pi/4")]
    [InlineData("framework", "net10.0;netnano1.0")]
    [InlineData("framework", "net 10")]
    [InlineData("configuration", "Debug Release")]
    [InlineData("configuration", "Debug;X=1")]
    [InlineData("configuration", "'Debug'")]
    public void Parse_NameWithCharactersMSBuildWouldSplit_IsRejectedNamingIt(string field, string value)
    {
        var arguments = Arguments();
        arguments[field] = value;

        var e = Rejected(arguments);

        Assert.StartsWith($"\"{field}\" '{value}'", e.Message);
    }

    [Theory]
    [InlineData("pi4.local-1_x+y")]
    [InlineData("QEMU")]
    public void Parse_TargetFromTheNameSet_IsAccepted(string target) =>
        Assert.Equal(target, Parse($"\"target\":\"{target}\"").Target);

    [Theory]
    [InlineData("target", "-x")]
    [InlineData("framework", "--no-build")]
    [InlineData("configuration", "--no-restore")]
    [InlineData("configuration", "-p:X=1")]
    [InlineData("target", ".hidden")]
    [InlineData("framework", "_net")]
    [InlineData("configuration", "+Debug")]
    public void Parse_NameNotStartingWithALetterOrDigit_IsRejected(string field, string value)
    {
        // a leading '-' would read as an option: "-f --no-build", "-c --no-restore"
        var arguments = Arguments();
        arguments[field] = value;

        var e = Rejected(arguments);

        Assert.StartsWith($"\"{field}\" '{value}'", e.Message);
    }

    [Fact]
    public void Parse_BadTarget_SaysWhatANameIs() =>
        Assert.Equal("\"target\" '-x' must be a target name ([A-Za-z0-9._+-], starting with a letter or digit)",
                     Rejected(Arguments("\"target\":\"-x\"")).Message);

    [Theory]
    [InlineData("0Debug")]
    [InlineData("Release-Pi")]
    [InlineData("a")]
    public void Parse_ConfigurationStartingWithALetterOrDigit_IsAccepted(string configuration) =>
        Assert.Equal(configuration, Parse($"\"configuration\":\"{configuration}\"").Configuration);

    [Fact]
    public void Parse_EmptyStrings_AreTakenAsMissing()
    {
        var config = Parse("""
            "target":"","framework":"","configuration":"","assemblyName":""
            """);

        Assert.Null(config.Target);
        Assert.Null(config.Framework);
        Assert.Equal("Debug", config.Configuration);
        Assert.Equal("App", config.AssemblyName);
    }

    [Theory]
    [InlineData("target", "4")]
    [InlineData("framework", "true")]
    [InlineData("configuration", "[\"Release\"]")]
    [InlineData("assemblyName", "{}")]
    [InlineData("target", "1.5")]
    public void Parse_NonStringNames_AreRejected(string field, string value) =>
        Assert.Equal($"\"{field}\" must be a string", Rejected(Arguments($"\"{field}\":{value}")).Message);

    [Theory]
    [InlineData("42")]
    [InlineData("[\"C:/a.csproj\"]")]
    [InlineData("{\"path\":\"C:/a.csproj\"}")]
    [InlineData("false")]
    public void Parse_NonStringProject_IsRejected(string value) =>
        Assert.Equal("\"project\" must be a string", Rejected(JsonNode.Parse($"{{\"project\":{value}}}")!.AsObject()).Message);

    [Theory]
    [InlineData("target")]
    [InlineData("framework")]
    [InlineData("configuration")]
    [InlineData("assemblyName")]
    public void Parse_NullNames_AreTakenAsMissing(string field)
    {
        var config = Parse($"\"{field}\":null");

        Assert.Null(config.Target);
        Assert.Null(config.Framework);
        Assert.Equal("Debug", config.Configuration);
        Assert.Equal("App", config.AssemblyName);
    }

    [Theory]
    [InlineData("\"args\":\"a b\"")]
    [InlineData("\"args\":{}")]
    [InlineData("\"args\":42")]
    [InlineData("\"args\":[\"a\",1]")]
    [InlineData("\"args\":[\"a\",null]")]
    [InlineData("\"args\":[[\"a\"]]")]
    [InlineData("\"args\":[true]")]
    public void Parse_ArgsNotAnArrayOfStrings_IsRejected(string member) =>
        Assert.Equal("\"args\" must be an array of strings", Rejected(Arguments(member)).Message);

    [Theory]
    [InlineData("\"args\":null")]
    [InlineData("\"args\":[]")]
    public void Parse_ArgsNullOrEmpty_IsNoArgs(string member) =>
        Assert.Empty(Parse(member).Args);

    [Fact]
    public void Parse_ArgsKeepEmptyStrings() =>
        Assert.Equal(["", "x"], Parse("\"args\":[\"\",\"x\"]").Args);

    [Theory]
    [InlineData("\"noBuild\":true", true)]
    [InlineData("\"noBuild\":false", false)]
    [InlineData("\"noBuild\":null", false)]
    public void Parse_NoBuild_IsJsonTrueOrFalse(string member, bool expected) =>
        Assert.Equal(expected, Parse(member).NoBuild);

    [Theory]
    [InlineData("\"true\"")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void Parse_NoBuildNotABoolean_IsRejected(string value) =>
        Assert.Equal("\"noBuild\" must be true or false", Rejected(Arguments($"\"noBuild\":{value}")).Message);

    [Fact]
    public void Parse_JustMyCodeAbsent_IsOn() =>
        Assert.True(Parse().JustMyCode);

    [Theory]
    [InlineData("\"justMyCode\":true", true)]
    [InlineData("\"justMyCode\":false", false)]
    [InlineData("\"justMyCode\":null", true)]
    public void Parse_JustMyCode_IsJsonTrueOrFalse(string member, bool expected) =>
        Assert.Equal(expected, Parse(member).JustMyCode);

    [Theory]
    [InlineData("\"no\"")]
    [InlineData("\"false\"")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void Parse_JustMyCodeNotABoolean_IsRejected(string value) =>
        Assert.Equal("\"justMyCode\" must be true or false", Rejected(Arguments($"\"justMyCode\":{value}")).Message);

    [Fact]
    public void Parse_JustMyCodeAndNoBuild_AreIndependent()
    {
        var config = Parse("\"noBuild\":true,\"justMyCode\":false");

        Assert.True(config.NoBuild);
        Assert.False(config.JustMyCode);
    }

    [Fact]
    public void Parse_JustMyCode_DoesNotChangeTheDotnetArguments() =>
        Assert.Equal(Parse().DotnetArguments(), Parse("\"justMyCode\":false").DotnetArguments());

    [Fact]
    public void Constructor_WithoutJustMyCode_IsOn() =>
        Assert.True(new LaunchConfig("C:/nowhere/App.csproj", null, null, "Debug", [], false, "App").JustMyCode);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Flag_Absent_IsTheGivenDefault(bool absent)
    {
        Assert.Equal(absent, LaunchConfig.Flag(new JsonObject(), "x", absent));
        Assert.Equal(absent, LaunchConfig.Flag(new JsonObject { ["x"] = null }, "x", absent));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Flag_JsonBoolean_IsItsValueWhateverTheDefault(bool value)
    {
        Assert.Equal(value, LaunchConfig.Flag(new JsonObject { ["x"] = value }, "x", true));
        Assert.Equal(value, LaunchConfig.Flag(new JsonObject { ["x"] = value }, "x", false));
    }

    [Fact]
    public void Flag_NotABoolean_IsRejectedNamingTheArgument() =>
        Assert.Equal("\"terminateDebuggee\" must be true or false",
                     Assert.Throws<ArgumentException>(() => LaunchConfig.Flag(new JsonObject { ["terminateDebuggee"] = "yes" }, "terminateDebuggee", false)).Message);

    [Fact]
    public void Parse_AssemblyName_IsTakenAsGiven() =>
        Assert.Equal("My App", Parse("\"assemblyName\":\"My App\"").AssemblyName);

    [Fact]
    public void DotnetArguments_ProjectOnly_IsRunWithTheDebugProperties() =>
        Assert.Equal(["run", "--project", temp.Project, "-c", "Debug", "-p:QClrDebugPort=0", "-p:QClrStopOnStdin=true"],
                     Parse().DotnetArguments());

    [Fact]
    public void DotnetArguments_EveryField_IsInOrder() =>
        Assert.Equal(["run", "--project", temp.Project, "-c", "Release", "-p:QClrDebugPort=0", "-p:QClrStopOnStdin=true",
                      "-f", "net10.0", "-p:QClrTarget=pi4", "--no-build", "--", "a", "b"],
                     Parse("""
                         "target":"pi4","framework":"net10.0","configuration":"Release","args":["a","b"],"noBuild":true
                         """).DotnetArguments());

    [Fact]
    public void DotnetArguments_FrameworkOnly_AddsDashF() =>
        Assert.Equal(["-f", "net10.0"], Parse("\"framework\":\"net10.0\"").DotnetArguments().Skip(7));

    [Fact]
    public void DotnetArguments_TargetOnly_AddsTheProperty() =>
        Assert.Equal(["-p:QClrTarget=qemu"], Parse("\"target\":\"qemu\"").DotnetArguments().Skip(7));

    [Fact]
    public void DotnetArguments_NoBuildOnly_AddsNoBuild() =>
        Assert.Equal(["--no-build"], Parse("\"noBuild\":true").DotnetArguments().Skip(7));

    [Fact]
    public void DotnetArguments_ArgsWithSpacesAndQuotes_AreSeparateItemsAfterTheSeparator() =>
        Assert.Equal(["--", "hello world", "say \"hi\"", "a'b", "", "--verbose", "-c"],
                     Parse("""
                         "args":["hello world","say \"hi\"","a'b","","--verbose","-c"]
                         """).DotnetArguments().Skip(7));

    [Fact]
    public void DotnetArguments_TokenFile_ComesRightAfterTheStopChannel() =>
        Assert.Equal(["run", "--project", temp.Project, "-c", "Release", "-p:QClrDebugPort=0", "-p:QClrStopOnStdin=true",
                      @"-p:QClrDebugTokenFile=C:\Temp\qclr-debug-1\token", "-f", "netnano1.0", "-p:QClrTarget=pi4", "--no-build", "--", "a"],
                     Parse("""
                         "target":"pi4","framework":"netnano1.0","configuration":"Release","args":["a"],"noBuild":true
                         """).DotnetArguments(@"C:\Temp\qclr-debug-1\token"));

    [Fact]
    public void DotnetArguments_TokenFileWithSpaces_IsOneArgument() =>
        Assert.Equal(@"-p:QClrDebugTokenFile=C:\Users\A B\AppData\Local\Temp\qclr-debug-2\token",
                     Assert.Single(Parse().DotnetArguments(@"C:\Users\A B\AppData\Local\Temp\qclr-debug-2\token").Skip(7)));

    [Theory]
    [InlineData(@"C:\a\b", @"C:\a\b")]
    [InlineData("a;b", "a%3Bb")]
    [InlineData("a,b", "a%2Cb")]
    [InlineData("100%", "100%25")]
    [InlineData("a;b,c%d", "a%3Bb%2Cc%25d")]
    [InlineData("x%3By", "x%253By")] // '%' first: a literal %3B stays literal
    [InlineData("%%", "%25%25")]
    [InlineData(";;,,", "%3B%3B%2C%2C")]
    [InlineData("", "")]
    [InlineData("a=b \"c\" $(d) @(e)", "a=b \"c\" $(d) @(e)")]
    public void MsBuildEscape_EscapesPercentThenSemicolonAndComma(string value, string escaped) =>
        Assert.Equal(escaped, LaunchConfig.MsBuildEscape(value));

    [Fact]
    public void DotnetArguments_TokenFile_IsMsBuildEscaped() =>
        Assert.Equal(@"-p:QClrDebugTokenFile=C:\Users\a%3Bb%2Cc%25\qclr-debug-3\token",
                     Assert.Single(Parse().DotnetArguments(@"C:\Users\a;b,c%\qclr-debug-3\token").Skip(7)));

    [Fact]
    public void DotnetArguments_NoTokenFile_IsAsBefore() =>
        Assert.Equal(Parse().DotnetArguments(), Parse().DotnetArguments(null));

    [Fact]
    public void DotnetArguments_DoNotNeedTheProjectToExistAnyMore()
    {
        var config = new LaunchConfig("C:/nowhere/App.csproj", null, null, "Debug", [], false, "App");

        Assert.Equal("C:/nowhere/App.csproj", config.DotnetArguments()[2]);
    }

    // "trace" (task 0027 phase 1, renamed from "gcTrace" by task 0028): QClrTrace=true for dotnet run

    [Fact]
    public void Parse_GcTraceAbsent_IsOff() =>
        Assert.False(Parse().Trace);

    [Theory]
    [InlineData("\"trace\":true", true)]
    [InlineData("\"trace\":false", false)]
    [InlineData("\"trace\":null", false)]
    public void Parse_GcTrace_IsJsonTrueOrFalse(string member, bool expected) =>
        Assert.Equal(expected, Parse(member).Trace);

    [Theory]
    [InlineData("\"true\"")]
    [InlineData("\"yes\"")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void Parse_GcTraceNotABoolean_IsRejected(string value) =>
        Assert.Equal("\"trace\" must be true or false", Rejected(Arguments($"\"trace\":{value}")).Message);

    [Fact]
    public void Constructor_WithoutGcTrace_IsOff() =>
        Assert.False(new LaunchConfig("C:/nowhere/App.csproj", null, null, "Debug", [], false, "App").Trace);

    [Fact]
    public void DotnetArguments_GcTraceOff_IsAsBefore()
    {
        Assert.Equal(Parse().DotnetArguments(), Parse("\"trace\":false").DotnetArguments());
        Assert.DoesNotContain(Parse().DotnetArguments(), a => a.Contains("QClrTrace"));
    }

    [Fact]
    public void DotnetArguments_GcTraceOnly_AddsTheProperty() =>
        Assert.Equal(["-p:QClrTrace=true"], Parse("\"trace\":true").DotnetArguments().Skip(7));

    [Fact]
    public void DotnetArguments_GcTraceWithEveryField_ComesAfterTheTargetAndBeforeNoBuildAndTheArgs() =>
        Assert.Equal(["run", "--project", temp.Project, "-c", "Release", "-p:QClrDebugPort=0", "-p:QClrStopOnStdin=true",
                      @"-p:QClrDebugTokenFile=C:\t\token", "-f", "net10.0", "-p:QClrTarget=pi4", "-p:QClrTrace=true", "--no-build",
                      "--", "a"],
                     Parse("""
                         "target":"pi4","framework":"net10.0","configuration":"Release","args":["a"],"noBuild":true,"trace":true
                         """).DotnetArguments(@"C:\t\token"));

    [Fact]
    public void Parse_GcTraceAndJustMyCode_AreIndependent()
    {
        var config = Parse("\"trace\":true,\"justMyCode\":false");

        Assert.True(config.Trace);
        Assert.False(config.JustMyCode);
    }
}
