namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Xunit;

/// <summary>MIEngine's LocalLaunchOptions for a Tier 0 program (task 0019): the XML, its commands and quoting, and the refusals.</summary>
public sealed class GdbLaunchOptionsTests
{
    private const string Session = "0123456789abcdef0123456789abcdef";

    private const string Exe = @"C:\src\Loop\bin\Debug\netrt1.0\qnx\x86_64\Loop";

    private const string QnxHost = @"C:\qnx800\host\win64\x86_64";

    private const string QnxTarget = @"C:\qnx800\target\qnx";

    private const string Relay = @"C:\tools\qclr-gdb.exe";

    private static readonly XNamespace ns = GdbLaunchOptions.Namespace;

    private static GdbLaunchRequest Request(string? executable = null, string arch = "x86_64", string appName = "Loop", string host = "192.168.8.202",
                                            int qconnPort = 8000, IReadOnlyList<string>? arguments = null, IReadOnlyList<string>? sourceRoots = null,
                                            string sessionId = Session, string relay = Relay, string qnxHost = QnxHost, string qnxTarget = QnxTarget,
                                            IReadOnlyList<(string Editor, string CompileTime)>? sourceMaps = null) =>
        new(executable ?? Exe, arch, appName, host, qconnPort, relay, qnxHost, qnxTarget, arguments ?? [], sessionId, sourceRoots ?? [], sourceMaps);

    private static XElement Options(GdbLaunchRequest request) => XDocument.Parse(GdbLaunchOptions.Build(request)).Root!;

    private static List<string> Commands(GdbLaunchRequest request) =>
        Options(request).Element(ns + "CustomLaunchSetupCommands")!.Elements(ns + "Command").Select(c => c.Value).ToList();

    private static ToolException Refused(GdbLaunchRequest request) => Assert.Throws<ToolException>(() => GdbLaunchOptions.Build(request));

    // The XML

    [Fact]
    public void Build_IsWellFormedLocalLaunchOptionsInMiEnginesNamespace()
    {
        var root = Options(Request());

        Assert.Equal(ns + "LocalLaunchOptions", root.Name);
        Assert.Equal("http://schemas.microsoft.com/vstudio/MDDDebuggerOptions/2014", GdbLaunchOptions.Namespace);
        Assert.All(root.DescendantsAndSelf(), e => Assert.Equal(ns, e.Name.Namespace));
    }

    [Fact]
    public void Build_Attributes_NameTheRelayTheExecutableAndGdbMode()
    {
        var root = Options(Request());

        Assert.Equal(Relay, (string?)root.Attribute("MIDebuggerPath"));
        Assert.Equal(Exe, (string?)root.Attribute("ExePath"));
        Assert.Equal("gdb", (string?)root.Attribute("MIMode"));
        Assert.Equal("false", (string?)root.Attribute("WaitDynamicLibLoad"));
        Assert.Null(root.Attribute("WorkingDirectory"));
        Assert.Equal(["MIDebuggerPath", "MIDebuggerArgs", "ExePath", "TargetArchitecture", "MIMode", "WaitDynamicLibLoad"],
                     root.Attributes().Where(a => !a.IsNamespaceDeclaration).Select(a => a.Name.LocalName));
    }

    [Fact]
    public void Build_MiDebuggerArgs_NameTheSdpsGdbAndFoldersThenNx() =>
        Assert.Equal(@"--gdb C:\qnx800\host\win64\x86_64\usr\bin\ntox86_64-gdb.exe --qnx-host C:\qnx800\host\win64\x86_64 --qnx-target C:\qnx800\target\qnx -nx",
                     (string?)Options(Request()).Attribute("MIDebuggerArgs"));

    [Fact]
    public void Build_MiDebuggerArgs_QuotesOnlyTheValuesThatNeedIt()
    {
        var request = Request(arch: "aarch64", qnxHost: @"C:\Program Files\qnx 800\host\win64\x86_64\", qnxTarget: @"C:\qnx800\target\qnx",
                              executable: @"C:\src\Loop\bin\Debug\netrt1.0\qnx\aarch64\Loop");

        Assert.Equal("--gdb \"C:\\Program Files\\qnx 800\\host\\win64\\x86_64\\usr\\bin\\ntoaarch64-gdb.exe\" " +
                     "--qnx-host \"C:\\Program Files\\qnx 800\\host\\win64\\x86_64\\\\\" --qnx-target C:\\qnx800\\target\\qnx -nx",
                     (string?)Options(request).Attribute("MIDebuggerArgs"));
    }

    [Theory]
    [InlineData("x86_64", "x64")]
    [InlineData("aarch64", "arm64")]
    public void Build_TargetArchitecture_IsMiEnginesName(string arch, string expected) =>
        Assert.Equal(expected, (string?)Options(Request(arch: arch)).Attribute("TargetArchitecture"));

    [Fact]
    public void Build_Children_AreInTheSchemasOrder() =>
        Assert.Equal(["CustomLaunchSetupCommands", "LaunchCompleteCommand", "SourceMap"],
                     Options(Request()).Elements().Select(e => e.Name.LocalName));

    [Fact]
    public void Build_LaunchCompleteCommand_IsExecRun() =>
        Assert.Equal("exec-run", Options(Request()).Element(ns + "LaunchCompleteCommand")!.Value);

    // The commands

    [Fact]
    public void Build_NoArguments_RunsTheseCommandsInOrder() =>
        Assert.Equal([
            "-file-exec-and-symbols \"C:/src/Loop/bin/Debug/netrt1.0/qnx/x86_64/Loop\"",
            "-target-select qnx 192.168.8.202:8000",
            "-interpreter-exec console \"upload \\\"C:/src/Loop/bin/Debug/netrt1.0/qnx/x86_64/Loop\\\" /tmp/qclr-debug-0123456789abcdef0123456789abcdef-Loop\"",
            "-interpreter-exec console \"set nto-executable /tmp/qclr-debug-0123456789abcdef0123456789abcdef-Loop\"",
            "-interpreter-exec console \"set nto-cwd /tmp\"",
            "-break-insert -t main",
            "-break-insert -f qclr_rt_fail"
        ], Commands(Request()));

    [Fact]
    public void Build_Arguments_GoInOneExecArgumentsAfterTheCwdAndBeforeTheBreakpoints()
    {
        var commands = Commands(Request(arguments: ["2000", "fast"]));

        Assert.Equal(8, commands.Count);
        Assert.Equal("-interpreter-exec console \"set nto-cwd /tmp\"", commands[4]);
        Assert.Equal("-exec-arguments \"2000\" \"fast\"", commands[5]);
        Assert.Equal("-break-insert -t main", commands[6]);
    }

    [Theory]
    [InlineData("a b", "\"a b\"")]
    [InlineData(@"C:\data\in.txt", @"""C:\\data\\in.txt""")]
    [InlineData("say \"hi\"", @"""say \""hi\""""")]
    [InlineData(@"\""", @"""\\\""""")]
    [InlineData("'", "\"'\"")]
    public void Build_Argument_IsAnMiCString(string argument, string expected) =>
        Assert.Equal("-exec-arguments " + expected, Commands(Request(arguments: [argument]))[5]);

    [Fact]
    public void Build_NoArguments_HasNoExecArguments() =>
        Assert.DoesNotContain(Commands(Request()), c => c.StartsWith("-exec-arguments"));

    [Fact]
    public void Build_ExecutableWithASpace_IsQuotedOnceForSymbolsAndTwiceForUpload()
    {
        var commands = Commands(Request(executable: @"C:\My Apps\Loop"));

        Assert.Equal("-file-exec-and-symbols \"C:/My Apps/Loop\"", commands[0]);
        Assert.Equal("-interpreter-exec console \"upload \\\"C:/My Apps/Loop\\\" /tmp/qclr-debug-" + Session + "-Loop\"", commands[2]);
    }

    [Fact]
    public void Build_UncExecutable_HasNoBackslashLeftInTheCommands()
    {
        var commands = Commands(Request(executable: @"\\build\share\Loop"));

        Assert.Equal("-file-exec-and-symbols \"//build/share/Loop\"", commands[0]);
        Assert.Equal("-interpreter-exec console \"upload \\\"//build/share/Loop\\\" /tmp/qclr-debug-" + Session + "-Loop\"", commands[2]);
        Assert.DoesNotContain(commands, c => c.Replace("\\\"", "").Contains('\\'));
    }

    [Fact]
    public void Build_TargetSelect_UsesTheHostAndQconnPort() =>
        Assert.Equal("-target-select qnx pi.local:8100", Commands(Request(host: "pi.local", qconnPort: 8100))[1]);

    [Fact]
    public void Build_Descriptions_LabelTheSlowCommandsOnly()
    {
        var descriptions = Options(Request(qconnPort: 8100)).Element(ns + "CustomLaunchSetupCommands")!.Elements()
                                                             .Select(c => (string?)c.Attribute("Description")).ToList();

        Assert.Equal(["Loading the symbols", "Connecting to qconn on 192.168.8.202:8100", "Uploading the program", null, null, null, null], descriptions);
    }

    // SourceMap

    private static List<(string? Editor, string? Compile, string? Breakpoints)> SourceMap(GdbLaunchRequest request) =>
        Options(request).Element(ns + "SourceMap")!.Elements(ns + "SourceMapEntry")
                        .Select(e => ((string?)e.Attribute("EditorPath"), (string?)e.Attribute("CompileTimePath"), (string?)e.Attribute("UseForBreakpoints")))
                        .ToList();

    [Fact]
    public void Build_SourceMap_MapsTheExecutablesDriveToItself() =>
        Assert.Equal([(@"C:\", @"C:\", "true")], SourceMap(Request()));

    [Fact]
    public void Build_SourceMap_HasOneEntryPerDriveIgnoringCase() =>
        Assert.Equal([(@"C:\", @"C:\", "true"), (@"D:\", @"D:\", "true")],
                     SourceMap(Request(sourceRoots: [@"c:\src\Lib", @"D:\work\Shared", @"d:\other", @"C:\src\Loop"])));

    [Fact]
    public void Build_SourceMap_UncShareEndsWithASeparator() =>
        Assert.Equal([(@"C:\", @"C:\", "true"), (@"\\build\share\", @"\\build\share\", "true")],
                     SourceMap(Request(sourceRoots: [@"\\build\share\src"])));

    [Fact]
    public void Build_SourceMaps_ComeBeforeTheDriveEntriesInTheirOrder() =>
        Assert.Equal([(@"C:\work\Loop\", @"C:\build\Loop\", "true"), (@"D:\lib\", "G:/ci/lib/", "true"), (@"C:\", @"C:\", "true")],
                     SourceMap(Request(sourceMaps: [(@"C:\work\Loop", @"C:\build\Loop\"), (@"D:\lib\", "G:/ci/lib/")])));

    [Fact]
    public void Build_SourceMaps_GetATrailingBackslashOnlyWhenTheyLackASeparator() =>
        Assert.Equal([(@"C:\a\", "C:\\b/", "true"), (@"\\srv\share\x\", @"C:\c\", "true"), (@"C:\", @"C:\", "true")],
                     SourceMap(Request(sourceMaps: [(@"C:\a", "C:\\b/"), (@"\\srv\share\x", @"C:\c\")])));

    [Fact]
    public void Build_SourceMapOnAnotherDrive_AddsNoIdentityEntryForThatDrive() =>
        Assert.Equal([(@"E:\src\", @"F:\ci\src\", "true"), (@"C:\", @"C:\", "true")],
                     SourceMap(Request(sourceMaps: [(@"E:\src", @"F:\ci\src")])));

    [Fact]
    public void Build_NullSourceMaps_IsTheSameAsAnEmptyList() =>
        Assert.Equal(GdbLaunchOptions.Build(Request()), GdbLaunchOptions.Build(Request(sourceMaps: [])));

    [Theory]
    [InlineData(@"src\Loop", @"C:\build")]
    [InlineData(@"C:\work", "build")]
    [InlineData(@"\work", @"C:\build")]
    [InlineData(@"C:\work", @"C:build")]
    [InlineData("", @"C:\build")]
    public void Build_RelativeSourceMapFolder_IsQclr1069(string editor, string compileTime)
    {
        var e = Refused(Request(sourceMaps: [(@"C:\ok", @"C:\ok"), (editor, compileTime)]));

        Assert.Equal("QCLR1069", e.Code);
        Assert.Equal($"the source map folder '{(Path.IsPathFullyQualified(editor) ? compileTime : editor)}' isn't absolute", e.Message);
    }

    [Theory]
    [InlineData("C:\\wo\nrk", @"C:\build")]
    [InlineData(@"C:\work", "C:\\bu\u0001ild")]
    [InlineData("src\t", @"C:\build")]
    public void Build_ControlCharacterInASourceMapFolder_IsQclr1069(string editor, string compileTime)
    {
        var e = Refused(Request(sourceMaps: [(editor, compileTime)]));

        Assert.Equal("QCLR1069", e.Code);
        Assert.StartsWith("a source map folder contains a control character", e.Message);
    }

    // Helpers

    [Fact]
    public void RemotePath_IsAPerSessionFileInTmp() =>
        Assert.Equal("/tmp/qclr-debug-" + Session + "-Loop", GdbLaunchOptions.RemotePath("Loop", Session));

    // IsRemotePath (task 0019 step 3): gdb-clean deletes only what gdb-options makes

    [Theory]
    [InlineData("Loop")]
    [InlineData("App")]
    [InlineData("a")]
    [InlineData("my.app-1_x+y")]
    [InlineData("libc++.so.1")]
    [InlineData("...")]
    [InlineData("a-")]
    public void IsRemotePath_RemotePathsForValidAppNames_AreTrue(string app) =>
        Assert.True(GdbLaunchOptions.IsRemotePath(GdbLaunchOptions.RemotePath(app, Session)));

    [Fact]
    public void IsRemotePath_RoundTripsFreshSessions()
    {
        for (var i = 0; i < 100; i++)
            Assert.True(GdbLaunchOptions.IsRemotePath(GdbLaunchOptions.RemotePath("Loop", Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void IsRemotePath_AppNameStartingWithTheSessionsDash_IsTrue() =>
        Assert.True(GdbLaunchOptions.IsRemotePath("/tmp/qclr-debug-" + Session + "-a-b"));

    [Theory]
    [InlineData("/tmp/qclr-debug-0123456789ABCDEF0123456789abcdef-Loop")]   // upper-case hex
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcde-Loop")]    // 31 hex
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef0-Loop")]  // 33 hex
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdefLoop")]    // no dash
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef_Loop")]   // not a dash
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-")]       // empty app
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef")]        // no app at all
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdeg-Loop")]   // not hex
    [InlineData("/tmp/qclr-debug-{0123456789abcdef0123456789abcde}-Loop")]  // braces
    [InlineData("/tmp/qclr-debug-01234567-89ab-cdef-0123-456789abcdef-Loop")] // a GUID's "D" form
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-..")]
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-.")]
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef--x")]     // app starting with -
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-a/b")]
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-a/../../etc/passwd")]
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-Loop/")]  // trailing slash
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-Loop ")]  // trailing space
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-Loop\n")] // trailing newline
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-a b")]
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-a;rm")]
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-a*")]
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-$HOME")]
    [InlineData("/tmp/qclr-debug-0123456789abcdef0123456789abcdef-é")]
    [InlineData(" /tmp/qclr-debug-0123456789abcdef0123456789abcdef-Loop")]  // leading space
    [InlineData("/tmp//qclr-debug-0123456789abcdef0123456789abcdef-Loop")]
    [InlineData("/tmp/x/qclr-debug-0123456789abcdef0123456789abcdef-Loop")] // another folder
    [InlineData("/var/qclr-debug-0123456789abcdef0123456789abcdef-Loop")]
    [InlineData("tmp/qclr-debug-0123456789abcdef0123456789abcdef-Loop")]    // relative
    [InlineData("/TMP/qclr-debug-0123456789abcdef0123456789abcdef-Loop")]
    [InlineData("/tmp/QCLR-debug-0123456789abcdef0123456789abcdef-Loop")]
    [InlineData("/tmp/qclr-debug0123456789abcdef0123456789abcdef-Loop")]
    [InlineData("/tmp/qclr-run-0123456789abcdef0123456789abcdef-Loop")]
    [InlineData("\\tmp\\qclr-debug-0123456789abcdef0123456789abcdef-Loop")]
    [InlineData("/tmp/qclr-debug-")]
    [InlineData("/tmp")]
    [InlineData("/")]
    [InlineData("")]
    public void IsRemotePath_AnythingElse_IsFalse(string path) => Assert.False(GdbLaunchOptions.IsRemotePath(path));

    [Fact]
    public void IsRemotePath_FullWidthDigits_AreFalse() =>
        Assert.False(GdbLaunchOptions.IsRemotePath("/tmp/qclr-debug-" + new string('０', 32) + "-Loop"));

    [Theory]
    [InlineData("x86_64", @"C:\qnx800\host\win64\x86_64\usr\bin\ntox86_64-gdb.exe")]
    [InlineData("aarch64", @"C:\qnx800\host\win64\x86_64\usr\bin\ntoaarch64-gdb.exe")]
    public void GdbPath_IsTheSdpsNtoGdb(string arch, string expected) => Assert.Equal(expected, GdbLaunchOptions.GdbPath(QnxHost, arch));

    [Theory]
    [InlineData("", "\"\"")]
    [InlineData("abc", "\"abc\"")]
    [InlineData(@"a\b", @"""a\\b""")]
    [InlineData("a\"b", @"""a\""b""")]
    [InlineData(@"a\", @"""a\\""")]
    public void MiString_EscapesBackslashesAndQuotes(string value, string expected) => Assert.Equal(expected, GdbLaunchOptions.MiString(value));

    // Refusals

    [Theory]
    [InlineData("executable")]
    [InlineData("app")]
    [InlineData("host")]
    [InlineData("relay")]
    [InlineData("qnxHost")]
    [InlineData("qnxTarget")]
    [InlineData("sourceRoot")]
    [InlineData("argument")]
    public void Build_ControlCharacterInAnyValue_IsQclr1069(string field)
    {
        var bad = field switch
        {
            "executable" => Request(executable: Exe + "\u0001"),
            "app" => Request(appName: "Lo\u007Fop"),
            "host" => Request(host: "pi\n.local"),
            "relay" => Request(relay: Relay + "\r"),
            "qnxHost" => Request(qnxHost: QnxHost + "\0"),
            "qnxTarget" => Request(qnxTarget: QnxTarget + "\t"),
            "sourceRoot" => Request(sourceRoots: [@"C:\src", "D:\\x\u001B"]),
            _ => Request(arguments: ["ok", "a\u0085b"])
        };

        var e = Refused(bad);

        Assert.Equal("QCLR1069", e.Code);
        Assert.Contains("control character", e.Message);
    }

    [Theory]
    [InlineData("a\rb")]
    [InlineData("a\nb")]
    [InlineData("a\r\n-gdb-exit")]
    [InlineData("a\tb")]
    public void Build_ArgumentWithCrLfOrTab_IsQclr1069(string argument)
    {
        var e = Refused(Request(arguments: [argument]));

        Assert.Equal("QCLR1069", e.Code);
        Assert.Contains("a program argument", e.Message);
    }

    [Fact]
    public void Build_ControlCharacterInTheAppName_IsQclr1069BeforeTheNameCheck() =>
        Assert.Equal("QCLR1069", Refused(Request(appName: "Lo\nop")).Code);

    [Theory]
    [InlineData(@"C:\Projets\Café\Loop")]
    [InlineData(@"C:\src\Ļoop")]
    [InlineData(@"C:\src\日本\Loop")]
    public void Build_NonAsciiExecutable_IsQclr1069(string executable)
    {
        var e = Refused(Request(executable: executable));

        Assert.Equal("QCLR1069", e.Code);
        Assert.Contains("non-ASCII", e.Message);
    }

    [Fact]
    public void Build_NonAsciiSourceRoot_IsAllowed() =>
        Assert.Equal(2, SourceMap(Request(sourceRoots: [@"D:\Café\src"])).Count);

    [Theory]
    [InlineData(@"bin\Debug\Loop")]
    [InlineData(@"\src\Loop")]
    [InlineData(@"C:src\Loop")]
    [InlineData("Loop")]
    public void Build_RelativeExecutable_IsQclr1069(string executable)
    {
        var e = Refused(Request(executable: executable));

        Assert.Equal("QCLR1069", e.Code);
        Assert.Contains("isn't absolute", e.Message);
    }

    [Theory]
    [InlineData("arm64")]
    [InlineData("X86_64")]
    [InlineData("x64")]
    [InlineData("")]
    public void Build_UnknownArch_IsQclr1069(string arch)
    {
        var e = Refused(Request(arch: arch));

        Assert.Equal("QCLR1069", e.Code);
        Assert.Contains($"architecture '{arch}'", e.Message);
    }

    [Theory]
    [InlineData("-Loop")]
    [InlineData("my app")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("")]
    public void Build_BadAppName_IsQclr1069(string appName)
    {
        var e = Refused(Request(appName: appName));

        Assert.Equal("QCLR1069", e.Code);
        Assert.StartsWith($"the app name '{appName}' must be", e.Message);
    }

    [Theory]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("[::1]")]
    [InlineData("bad host")]
    [InlineData("pi;rm")]
    [InlineData("")]
    public void Build_HostGdbCantTake_IsQclr1069(string host)
    {
        var e = Refused(Request(host: host));

        Assert.Equal("QCLR1069", e.Code);
        Assert.Contains($"'{host}'", e.Message);
    }

    [Theory]
    [InlineData("pi.local")]
    [InlineData("192.168.8.202")]
    [InlineData("qnx-vm")]
    public void Build_HostNameOrIpv4_Passes(string host) => Assert.Contains($"-target-select qnx {host}:8000", Commands(Request(host: host)));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void Build_PortOutOfRange_IsQclr1069(int port)
    {
        var e = Refused(Request(qconnPort: port));

        Assert.Equal("QCLR1069", e.Code);
        Assert.Contains($"qconn port {port}", e.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65535)]
    public void Build_PortAtTheLimits_Passes(int port) => Assert.Contains($"-target-select qnx 192.168.8.202:{port}", Commands(Request(qconnPort: port)));

    [Theory]
    [InlineData("")]
    [InlineData("0123456789abcdef0123456789abcde")]
    [InlineData("0123456789abcdef0123456789abcdef0")]
    [InlineData("0123456789abcdef0123456789abcdeg")]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("../../../../../etc/passwd/xxxxxx")]
    public void Build_SessionIdNot32HexDigits_IsQclr1069(string sessionId)
    {
        var e = Refused(Request(sessionId: sessionId));

        Assert.Equal("QCLR1069", e.Code);
        Assert.Contains("32 hex digits", e.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("first", "")]
    [InlineData("", "last")]
    public void Build_EmptyArgument_IsQclr1069(params string[] arguments)
    {
        var e = Refused(Request(arguments: arguments));

        Assert.Equal("QCLR1069", e.Code);
        Assert.Contains("empty", e.Message);
    }

    // WindowsArgument

    [Theory]
    [InlineData("", "\"\"")]
    [InlineData("abc", "abc")]
    [InlineData(@"C:\a\b", @"C:\a\b")]
    [InlineData(@"C:\a\", @"C:\a\")]
    [InlineData("a b", "\"a b\"")]
    [InlineData("a\tb", "\"a\tb\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("\"", "\"\\\"\"")]
    [InlineData(@"C:\a b\", @"""C:\a b\\""")]
    [InlineData(@"C:\a b\\", @"""C:\a b\\\\""")]
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
    [InlineData("a\\\\\"b", "\"a\\\\\\\\\\\"b\"")]
    [InlineData(@"\\srv\share dir\x", @"""\\srv\share dir\x""")]
    public void WindowsArgument_QuotesOnlyWhenNeeded(string value, string expected) => Assert.Equal(expected, GdbLaunchOptions.WindowsArgument(value));

    public static TheoryData<string> WindowsValues =>
    [
        "", "abc", @"C:\a\b", @"C:\a\", "a b", "a\tb", "a\"b", "\"", "\"\"", @"C:\a b\", @"C:\a b\\", "a\\\"b", "a\\\\\"b",
        @"\\srv\share dir\x", "  ", "\\", "\\\"", "end with quote\"", "\"start", @"C:\Program Files\qnx 800\host\win64\x86_64\"
    ];

    [Theory]
    [MemberData(nameof(WindowsValues))]
    public void WindowsArgument_RoundTripsThroughCommandLineToArgvW(string value)
    {
        RequireWindows();

        Assert.Equal(["prog", value], CommandLineToArgv("prog " + GdbLaunchOptions.WindowsArgument(value)));
    }

    [Fact]
    public void Build_MiDebuggerArgs_ParseBackToTheValues()
    {
        RequireWindows();
        const string host = @"C:\Program Files\qnx ""800""\host\win64\x86_64\";
        const string target = @"C:\qnx 800\target\qnx\\";

        var args = (string)Options(Request(qnxHost: host, qnxTarget: target)).Attribute("MIDebuggerArgs")!;

        Assert.Equal(["qclr-gdb", "--gdb", GdbLaunchOptions.GdbPath(host, "x86_64"), "--qnx-host", host, "--qnx-target", target, "-nx"],
                     CommandLineToArgv("qclr-gdb " + args));
    }

    internal static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("CommandLineToArgvW is Windows-only");
    }

    internal static string[] CommandLineToArgv(string commandLine)
    {
        var argv = CommandLineToArgvW(commandLine, out var count);
        if (argv == IntPtr.Zero) throw new InvalidOperationException($"CommandLineToArgvW failed ({Marshal.GetLastWin32Error()})");
        try { return Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!).ToArray(); }
        finally { LocalFree(argv); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
