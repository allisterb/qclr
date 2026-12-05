namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

/// <summary>
/// Cross-checks <see cref="ElfFile.Read"/> against the QNX SDP's readelf on the fixtures, ONNX Runtime's aarch64 stage
/// (task 0008) and a Linux runtime-pack library. Each test skips when its readelf or inputs aren't on this machine.
/// </summary>
public sealed partial class ElfReadelfTests
{
    private const string SdpBin = @"D:\qnx800\host\win64\x86_64\usr\bin";

    private const string OrtStage = @"D:\qflat-ort\stage-aarch64\lib";

    private const string LinuxLibrary = @"D:\qflat-runtime-build\packages\linux-x64-10.0.15\runtimes\linux-x64\native\libSystem.Native.so";

    private sealed record Facts(ushort Type, ushort Machine, string? SoName, List<string> Needed, List<string> RPath, List<string> RunPath,
                                List<string> VersionNeedFiles, List<string> VersionNeedNames);

    private static string Readelf(string arch)
    {
        var exe = Path.Combine(SdpBin, arch == "aarch64" ? "ntoaarch64-readelf.exe" : "ntox86_64-readelf.exe");
        if (!OperatingSystem.IsWindows() || !File.Exists(exe)) Assert.Skip($"the SDP's readelf isn't at {exe}");
        return exe;
    }

    // readelf -h -d -V -W on several files: a "File: <path>" line starts each file's part
    private static List<Facts> Run(string readelf, IReadOnlyList<string> files)
    {
        var info = new ProcessStartInfo(readelf, ["-h", "-d", "-V", "-W", .. files])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var p = Process.Start(info)!;
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(error.Result.Trim().Length == 0, error.Result);
        var parts = files.Count == 1 ? [output] : Regex.Split(output, "^File: .*$", RegexOptions.Multiline).Skip(1).ToList();
        Assert.Equal(files.Count, parts.Count);
        return parts.Select(Parse).ToList();
    }

    private static Facts Parse(string text)
    {
        var facts = new Facts(0, 0, null, [], [], [], [], []);
        var inVersionNeeds = false;
        foreach (var line in text.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.Contains(" section '")) inVersionNeeds = line.StartsWith("Version needs section", StringComparison.Ordinal);
            if (TypeLine().Match(line) is { Success: true } t)
                facts = facts with { Type = t.Groups[1].Value switch { "REL" => 1, "EXEC" => 2, "DYN" => 3, _ => 0xFFFF } };
            else if (MachineLine().Match(line) is { Success: true } m)
                facts = facts with { Machine = m.Groups[1].Value.Trim() switch { "Advanced Micro Devices X86-64" => 62, "AArch64" => 183, _ => 0xFFFF } };
            else if (DynamicLine().Match(line) is { Success: true } d)
            {
                var value = d.Groups[2].Value;
                switch (d.Groups[1].Value)
                {
                    case "NEEDED": facts.Needed.Add(value); break;
                    case "SONAME": facts = facts with { SoName = facts.SoName ?? value }; break;
                    case "RPATH": facts.RPath.AddRange(value.Split(':', StringSplitOptions.RemoveEmptyEntries)); break;
                    case "RUNPATH": facts.RunPath.AddRange(value.Split(':', StringSplitOptions.RemoveEmptyEntries)); break;
                }
            }
            else if (inVersionNeeds && NeedFileLine().Match(line) is { Success: true } f) facts.VersionNeedFiles.Add(f.Groups[1].Value);
            else if (inVersionNeeds && NeedNameLine().Match(line) is { Success: true } n) facts.VersionNeedNames.Add(n.Groups[1].Value);
        }
        return facts;
    }

    private static void AssertSame(Facts expected, string path)
    {
        var elf = ElfFile.Read(path);
        var name = Path.GetFileName(path);
        Assert.True(expected.Type == elf.Type, $"{name}: type {elf.Type}, readelf {expected.Type}");
        Assert.True(expected.Machine == elf.Machine, $"{name}: machine {elf.Machine}, readelf {expected.Machine}");
        Assert.True(expected.SoName == elf.SoName, $"{name}: SONAME {elf.SoName}, readelf {expected.SoName}");
        Assert.True(expected.Needed.SequenceEqual(elf.Needed), $"{name}: NEEDED [{string.Join(", ", elf.Needed)}], readelf [{string.Join(", ", expected.Needed)}]");
        Assert.True(expected.RPath.SequenceEqual(elf.RPath), $"{name}: RPATH");
        Assert.True(expected.RunPath.SequenceEqual(elf.RunPath), $"{name}: RUNPATH [{string.Join(", ", elf.RunPath)}], readelf [{string.Join(", ", expected.RunPath)}]");
        Assert.True(expected.VersionNeedFiles.SequenceEqual(elf.VersionNeedFiles), $"{name}: version need files");
        Assert.True(expected.VersionNeedNames.SequenceEqual(elf.VersionNeedNames), $"{name}: version need names");
    }

    private static bool IsElf(string path)
    {
        using var f = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[4];
        return f.Read(magic) == 4 && magic[0] == 0x7f && magic[1..].SequenceEqual("ELF"u8);
    }

    [Theory]
    [InlineData("x86_64")]
    [InlineData("aarch64")]
    public void Read_Fixtures_MatchReadelf(string arch)
    {
        var readelf = Readelf(arch);
        var files = Fixtures.Names.Select(n => Fixtures.Path(arch, n)).ToList();

        foreach (var (facts, path) in Run(readelf, files).Zip(files)) AssertSame(facts, path);
    }

    [Fact]
    public void Read_OrtAarch64Stage_MatchesReadelfForEveryLibrary()
    {
        var readelf = Readelf("aarch64");
        if (!Directory.Exists(OrtStage)) Assert.Skip($"ONNX Runtime's stage isn't at {OrtStage}");
        var files = Directory.GetFiles(OrtStage).Where(IsElf).Order(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(files);

        var facts = Run(readelf, files);

        foreach (var (f, path) in facts.Zip(files)) AssertSame(f, path);
        Assert.All(files, f => Assert.False(ElfFile.Read(f).LooksLinux, f));
        Assert.All(files, f => Assert.Equal("aarch64", ElfFile.Read(f).Arch));
        TestContext.Current.SendDiagnosticMessage($"checked {files.Count} ELF files in {OrtStage}");
    }

    [Fact]
    public void Read_LinuxRuntimePackLibrary_MatchesReadelfAndLooksLinux()
    {
        var readelf = Readelf("x86_64");
        if (!File.Exists(LinuxLibrary)) Assert.Skip($"the Linux runtime pack library isn't at {LinuxLibrary}");

        var facts = Run(readelf, [LinuxLibrary, Fixtures.Path("x86_64", "libqclrb.so.1")]);
        AssertSame(facts[0], LinuxLibrary);

        var elf = ElfFile.Read(LinuxLibrary);
        Assert.True(elf.LooksLinux);
        Assert.Contains(elf.Needed, n => n.StartsWith("ld-linux", StringComparison.Ordinal));
        Assert.Contains(elf.VersionNeedNames, n => n.StartsWith("GLIBC_", StringComparison.Ordinal));
        Assert.Contains("libc.so.6", elf.VersionNeedFiles);
        Assert.Single(NativeLibraries.Warnings(elf, LinuxLibrary), w => w.Contains("looks like a Linux build"));
    }

    [GeneratedRegex(@"^\s+Type:\s+(\w+)\s")]
    private static partial Regex TypeLine();

    [GeneratedRegex(@"^\s+Machine:\s+(.+)$")]
    private static partial Regex MachineLine();

    [GeneratedRegex(@"\((NEEDED|SONAME|RPATH|RUNPATH)\)\s+[^\[]*\[(.*)\]\s*$")]
    private static partial Regex DynamicLine();

    [GeneratedRegex(@"\sFile: (\S+)\s+Cnt:")]
    private static partial Regex NeedFileLine();

    [GeneratedRegex(@"\sName: (\S+)\s+Flags:")]
    private static partial Regex NeedNameLine();
}
