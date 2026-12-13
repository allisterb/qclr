namespace QClr.Run.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

[Collection(EnvironmentCollection.Name)]
public sealed class TargetStoreTests : IDisposable
{
    private readonly EnvironmentScope environment = new();

    private readonly TempFolder temp = new();

    private string FilePath => temp.Combine("QClr", "targets.json");

    private static Target Pi(bool isDefault = false) =>
        new("pi", "192.168.8.202", 22, "root", "~/.ssh/qflat_qnx_vm", null, "aarch64", "/tmp/qclr", isDefault);

    private static Target Qemu(bool isDefault = false) =>
        new("qemu", "qemu.local", 2222, "claude", "C:/keys/qemu", "C:/keys/known_hosts", "x86_64", "/data/qclr", isDefault, QconnPort: 8100);

    public void Dispose()
    {
        temp.Dispose();
        environment.Dispose();
    }

    [Fact]
    public void Load_MissingFile_IsEmptyAndKeepsThePath()
    {
        var store = TargetStore.Load(FilePath);

        Assert.Empty(store.Targets);
        Assert.Equal(FilePath, store.Path);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void Save_CreatesTheFolderAndTheFile()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi());

        store.Save();

        Assert.True(File.Exists(FilePath));
    }

    [Fact]
    public void PutSaveLoad_RoundTripsEveryField()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi());
        store.Put(Qemu(isDefault: true));
        store.Save();

        var reloaded = TargetStore.Load(FilePath);

        Assert.Equal([Pi(), Qemu(isDefault: true)], reloaded.Targets);
    }

    [Fact]
    public void Put_ExistingName_ReplacesInPlace()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi());
        store.Put(Qemu());

        store.Put(Pi() with { Host = "pi4.local", Name = "PI" });

        Assert.Equal(["PI", "qemu"], store.Targets.Select(t => t.Name));
        Assert.Equal("pi4.local", store.Targets[0].Host);
    }

    [Fact]
    public void Put_InvalidTarget_ThrowsAndAddsNothing()
    {
        var store = TargetStore.Load(FilePath);

        Assert.Throws<ToolException>(() => store.Put(Pi() with { Arch = "mips" }));
        Assert.Empty(store.Targets);
    }

    [Fact]
    public void Put_DefaultTarget_ClearsTheOldDefault()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi(isDefault: true));

        store.Put(Qemu(isDefault: true));

        Assert.Equal(["qemu"], store.Targets.Where(t => t.IsDefault).Select(t => t.Name));
    }

    [Fact]
    public void Save_KeepsUnknownPropertiesAcrossARewrite()
    {
        temp.File(FilePath, """
            {
              "version": 1,
              "extension": { "lastUsed": "pi" },
              "targets": [
                {
                  "name": "pi", "host": "192.168.8.202", "port": 22, "user": "root", "identity": "~/.ssh/k",
                  "arch": "aarch64", "root": "/tmp/qclr", "default": true,
                  "debug": { "socket": "/tmp/nanoclr.sock", "localPort": 27000 }
                }
              ]
            }
            """);
        var store = TargetStore.Load(FilePath);

        store.Put(store.Find("pi")! with { Host = "pi4.local" });
        store.Put(Qemu());
        store.Save();

        var json = JsonNode.Parse(File.ReadAllText(FilePath))!;
        var pi = json["targets"]![0]!;
        Assert.Equal("pi4.local", (string?)pi["host"]);
        Assert.Equal("/tmp/nanoclr.sock", (string?)pi["debug"]!["socket"]);
        Assert.Equal(27000, (int?)pi["debug"]!["localPort"]);
        Assert.Equal("pi", (string?)json["extension"]!["lastUsed"]);
        Assert.Equal(1, (int?)json["version"]);
        Assert.Contains("\"localPort\": 27000", TargetStore.Load(FilePath).Describe("pi"));
    }

    // password targets (no identity file)

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Validated_EmptyIdentity_IsValidAndUsesAPassword(string identity)
    {
        var target = Pi() with { Identity = identity };

        Assert.Same(target, target.Validated());
        Assert.True(target.UsesPassword);
    }

    [Fact]
    public void UsesPassword_WithAnIdentity_IsFalse() => Assert.False(Pi().UsesPassword);

    [Fact]
    public void DefaultUser_IsQnxuser() => Assert.Equal("qnxuser", Target.DefaultUser);

    [Fact]
    public void Load_NoIdentityAndNoUser_IsAPasswordTargetForQnxuser()
    {
        temp.File(FilePath, """{ "targets": [ { "name": "pi", "host": "pi.local" } ] }""");

        var target = Assert.Single(TargetStore.Load(FilePath).Targets);

        Assert.Equal(Target.DefaultUser, target.User);
        Assert.Equal("", target.Identity);
        Assert.True(target.UsesPassword);
    }

    [Fact]
    public void Save_PasswordTarget_WritesNoIdentityAndRoundTrips()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi() with { Identity = "" });
        store.Save();

        var json = JsonNode.Parse(File.ReadAllText(FilePath))!;
        Assert.False(json["targets"]![0]!.AsObject().ContainsKey("identity"));
        Assert.Equal([Pi() with { Identity = "" }], TargetStore.Load(FilePath).Targets);
    }

    [Fact]
    public void Put_PasswordTargetReplacingAKeyTarget_RemovesTheIdentity()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi());
        store.Save();
        store = TargetStore.Load(FilePath);

        store.Put(Pi() with { Identity = "  " });
        store.Save();

        var json = JsonNode.Parse(File.ReadAllText(FilePath))!;
        Assert.False(json["targets"]![0]!.AsObject().ContainsKey("identity"));
        Assert.True(Assert.Single(TargetStore.Load(FilePath).Targets).UsesPassword);
    }

    [Fact]
    public void Put_KeyTargetReplacingAPasswordTarget_WritesTheIdentity()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi() with { Identity = "" });
        store.Save();
        store = TargetStore.Load(FilePath);

        store.Put(Pi());
        store.Save();

        Assert.Equal("~/.ssh/qflat_qnx_vm", (string?)JsonNode.Parse(File.ReadAllText(FilePath))!["targets"]![0]!["identity"]);
        Assert.Equal([Pi()], TargetStore.Load(FilePath).Targets);
    }

    [Fact]
    public void Load_MissingOptionalFields_TakeTheDefaults()
    {
        temp.File(FilePath, """{ "targets": [ { "name": "pi", "host": "pi.local", "identity": "k" } ] }""");

        var target = Assert.Single(TargetStore.Load(FilePath).Targets);

        Assert.Equal(new Target("pi", "pi.local", 22, "qnxuser", "k", null, "x86_64", "/tmp/qclr-qnxuser", false), target);
        Assert.Equal(8000, target.QconnPort);
    }

    // a target's default root is per user: the tool's folder is 0700, private to whoever made it

    [Theory]
    [InlineData("root", "/tmp/qclr")]
    [InlineData("qnxuser", "/tmp/qclr-qnxuser")]
    [InlineData("claude", "/tmp/qclr-claude")]
    [InlineData("Root", "/tmp/qclr-Root")]   // user names are case-sensitive: only "root" is root
    [InlineData("ROOT", "/tmp/qclr-ROOT")]
    public void DefaultRootFor_IsTmpQclrForRootAndPerUserOtherwise(string user, string expected) =>
        Assert.Equal(expected, TargetStore.DefaultRootFor(user));

    [Fact]
    public void DefaultRootFor_Root_IsDefaultRoot() => Assert.Equal(TargetStore.DefaultRoot, TargetStore.DefaultRootFor(Target.RootUser));

    [Theory]
    [InlineData("root", "/tmp/qclr")]
    [InlineData("claude", "/tmp/qclr-claude")]
    [InlineData("qnxuser", "/tmp/qclr-qnxuser")]
    public void Load_NoRoot_TakesTheUsersDefaultRoot(string user, string expected)
    {
        temp.File(FilePath, $$"""{ "targets": [ { "name": "pi", "host": "pi.local", "identity": "k", "user": "{{user}}" } ] }""");

        var target = Assert.Single(TargetStore.Load(FilePath).Targets);

        Assert.Equal(user, target.User);
        Assert.Equal(expected, target.Root);
    }

    [Fact]
    public void Load_NoRootAndNoUser_TakesQnxusersDefaultRoot()
    {
        temp.File(FilePath, """{ "targets": [ { "name": "pi", "host": "pi.local", "identity": "k" } ] }""");

        var target = Assert.Single(TargetStore.Load(FilePath).Targets);

        Assert.Equal(Target.DefaultUser, target.User);
        Assert.Equal("/tmp/qclr-qnxuser", target.Root);
    }

    [Theory]
    [InlineData("root", "/data/qclr")]
    [InlineData("root", "/tmp/qclr-qnxuser")]
    [InlineData("claude", "/tmp/qclr")]
    [InlineData("qnxuser", "/data/var/tmp/qclr")]
    public void Load_ExplicitRoot_IsKeptWhateverTheUser(string user, string root)
    {
        temp.File(FilePath, $$"""{ "targets": [ { "name": "pi", "host": "pi.local", "identity": "k", "user": "{{user}}", "root": "{{root}}" } ] }""");

        Assert.Equal(root, Assert.Single(TargetStore.Load(FilePath).Targets).Root);
    }

    // target add without --root: keep the old root while the user is the same, but never root's shared /tmp/qclr for another user

    private static Target WithUserAndRoot(string user, string root) => Pi() with { User = user, Root = root };

    [Theory]
    [InlineData("qnxuser", "/tmp/qclr-qnxuser")]
    [InlineData("root", "/tmp/qclr")]
    public void RootForReplacement_NewTarget_IsTheUsersDefaultRoot(string user, string expected) =>
        Assert.Equal(expected, TargetStore.RootForReplacement(null, user));

    [Theory]
    [InlineData("qnxuser", "/data/qclr")]
    [InlineData("qnxuser", "/tmp/qclr-qnxuser")]
    [InlineData("root", "/tmp/qclr")]
    [InlineData("root", "/data/qclr")]
    public void RootForReplacement_SameUser_KeepsTheOldRoot(string user, string root) =>
        Assert.Equal(root, TargetStore.RootForReplacement(WithUserAndRoot(user, root), user));

    [Fact]
    public void RootForReplacement_SameNonRootUserOnRootsSharedRoot_MovesToTheUsersDefaultRoot() =>
        Assert.Equal("/tmp/qclr-qnxuser", TargetStore.RootForReplacement(WithUserAndRoot("qnxuser", TargetStore.DefaultRoot), "qnxuser"));

    [Theory]
    [InlineData("qnxuser", "/tmp/qclr-qnxuser", "root", "/tmp/qclr")]
    [InlineData("root", "/tmp/qclr", "qnxuser", "/tmp/qclr-qnxuser")]
    [InlineData("qnxuser", "/data/qclr", "claude", "/tmp/qclr-claude")]
    [InlineData("root", "/data/qclr", "Root", "/tmp/qclr-Root")]   // user names are case-sensitive: a change, not the same user
    [InlineData("Root", "/data/qclr", "root", "/tmp/qclr")]
    public void RootForReplacement_UserChanged_IsTheNewUsersDefaultRoot(string oldUser, string oldRoot, string user, string expected) =>
        Assert.Equal(expected, TargetStore.RootForReplacement(WithUserAndRoot(oldUser, oldRoot), user));

    [Fact]
    public void Load_ExplicitRootAndNoUser_IsKept()
    {
        temp.File(FilePath, """{ "targets": [ { "name": "pi", "host": "pi.local", "identity": "k", "root": "/tmp/qclr" } ] }""");

        var target = Assert.Single(TargetStore.Load(FilePath).Targets);

        Assert.Equal(Target.DefaultUser, target.User);
        Assert.Equal("/tmp/qclr", target.Root);
    }

    [Fact]
    public void DefaultQconnPort_Is8000()
    {
        Assert.Equal(8000, Target.DefaultQconnPort);
        Assert.Equal(8000, Pi().QconnPort);
    }

    [Fact]
    public void Put_WritesTheQconnPort()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi());
        store.Put(Qemu());
        store.Save();

        var targets = JsonNode.Parse(File.ReadAllText(FilePath))!["targets"]!;
        Assert.Equal(8000, (int?)targets[0]!["qconnPort"]);
        Assert.Equal(8100, (int?)targets[1]!["qconnPort"]);
    }

    [Fact]
    public void Load_QconnPort_IsRead()
    {
        temp.File(FilePath, """{ "targets": [ { "name": "pi", "host": "pi.local", "identity": "k", "qconnPort": 8123 } ] }""");

        Assert.Equal(8123, Assert.Single(TargetStore.Load(FilePath).Targets).QconnPort);
    }

    [Fact]
    public void Put_ExistingTarget_ReplacesTheQconnPortAndKeepsOtherProperties()
    {
        temp.File(FilePath, """{ "targets": [ { "name": "pi", "host": "pi.local", "identity": "k", "qconnPort": 8123, "debug": { "x": 1 } } ] }""");
        var store = TargetStore.Load(FilePath);

        store.Put(store.Find("pi")! with { QconnPort = 9000 });
        store.Save();

        var pi = JsonNode.Parse(File.ReadAllText(FilePath))!["targets"]![0]!;
        Assert.Equal(9000, (int?)pi["qconnPort"]);
        Assert.Equal(1, (int?)pi["debug"]!["x"]);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{ "version": 1 }""")]
    [InlineData("""{ "targets": {} }""")]
    public void Load_InvalidFile_ThrowsToolException(string content)
    {
        temp.File(FilePath, content);

        Assert.Throws<ToolException>(() => TargetStore.Load(FilePath));
    }

    [Theory]
    [InlineData("""{ "targets": [ 5 ] }""")]
    [InlineData("""{ "targets": [ { "name": "pi", "port": "twenty-two" } ] }""")]
    [InlineData("""{ "targets": [ { "name": 7 } ] }""")]
    [InlineData("""{ "targets": [ { "name": "pi", "default": "yes" } ] }""")]
    [InlineData("""{ "targets": [ { "name": "pi", "qconnPort": "8000" } ] }""")]
    [InlineData("""{ "targets": [ { "name": "pi", "qconnPort": 8000.5 } ] }""")]
    [InlineData("""{ "targets": [ { "name": "pi", "qconnPort": true } ] }""")]
    public void Targets_WhenAnEntryIsMalformed_ThrowsToolException(string content)
    {
        temp.File(FilePath, content);
        var store = TargetStore.Load(FilePath);

        Assert.Throws<ToolException>(() => store.Targets);
    }

    [Fact]
    public void Find_IsCaseInsensitiveAndNullWhenMissing()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi());

        Assert.Equal("pi", store.Find("PI")?.Name);
        Assert.Null(store.Find("qemu"));
    }

    [Fact]
    public void Remove_DeletesOnlyThatTarget()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi());
        store.Put(Qemu());

        Assert.True(store.Remove("Pi"));
        Assert.False(store.Remove("pi"));
        Assert.Equal(["qemu"], store.Targets.Select(t => t.Name));
    }

    [Fact]
    public void SetDefault_MakesExactlyOneDefault()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi(isDefault: true));
        store.Put(Qemu());

        store.SetDefault("QEMU");

        Assert.Equal([false, true], store.Targets.Select(t => t.IsDefault));
    }

    [Fact]
    public void SetDefault_UnknownName_ThrowsQclr1044()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi());

        Assert.Equal("QCLR1044", Assert.Throws<ToolException>(() => store.SetDefault("nope")).Code);
    }

    [Fact]
    public void Describe_UnknownName_ThrowsQclr1044() =>
        Assert.Equal("QCLR1044", Assert.Throws<ToolException>(() => TargetStore.Load(FilePath).Describe("nope")).Code);

    [Fact]
    public void Resolve_GivenName_WinsOverEnvironmentAndDefault()
    {
        var store = StoreWithPiDefaultAndQemu();
        EnvironmentScope.Set("QCLR_TARGET", "pi");

        Assert.Equal("qemu", store.Resolve("qemu").Name);
    }

    [Fact]
    public void Resolve_NoName_UsesQclrTarget()
    {
        var store = StoreWithPiDefaultAndQemu();
        EnvironmentScope.Set("QCLR_TARGET", "qemu");

        Assert.Equal("qemu", store.Resolve(null).Name);
        Assert.Equal("qemu", store.Resolve("").Name);
    }

    [Fact]
    public void Resolve_NoNameAndEmptyQclrTarget_UsesTheDefault()
    {
        var store = StoreWithPiDefaultAndQemu();
        EnvironmentScope.Set("QCLR_TARGET", "");

        Assert.Equal("pi", store.Resolve(null).Name);
    }

    [Fact]
    public void Resolve_NothingGivenAndNoDefault_ThrowsQclr1040()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Qemu());

        var e = Assert.Throws<ToolException>(() => store.Resolve(null));

        Assert.Equal("QCLR1040", e.Code);
        Assert.Contains(FilePath, e.Message);
    }

    [Fact]
    public void Resolve_EmptyStore_ThrowsQclr1040() =>
        Assert.Equal("QCLR1040", Assert.Throws<ToolException>(() => TargetStore.Load(FilePath).Resolve(null)).Code);

    [Fact]
    public void Resolve_UnknownName_ThrowsQclr1044()
    {
        var e = Assert.Throws<ToolException>(() => StoreWithPiDefaultAndQemu().Resolve("nope"));

        Assert.Equal("QCLR1044", e.Code);
        Assert.Contains("'nope'", e.Message);
    }

    [Fact]
    public void Resolve_UnknownQclrTarget_ThrowsQclr1044RatherThanFallingBackToTheDefault()
    {
        var store = StoreWithPiDefaultAndQemu();
        EnvironmentScope.Set("QCLR_TARGET", "gone");

        Assert.Equal("QCLR1044", Assert.Throws<ToolException>(() => store.Resolve(null)).Code);
    }

    [Fact]
    public void Resolve_InvalidEntryInFile_FailsValidation()
    {
        temp.File(FilePath, """{ "targets": [ { "name": "pi", "host": "pi.local", "identity": "k", "root": "relative" } ] }""");

        var e = Assert.Throws<ToolException>(() => TargetStore.Load(FilePath).Resolve("pi"));

        Assert.Contains("root", e.Message);
    }

    [Fact]
    public void Save_LeavesNoTempFileBehind()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi());
        store.Save();
        store.Put(Qemu());
        store.Save();

        Assert.Equal(["targets.json"], Directory.GetFiles(Path.GetDirectoryName(FilePath)!).Select(Path.GetFileName));
        Assert.Equal(2, TargetStore.Load(FilePath).Targets.Count);
    }

    [Fact]
    public void Save_WhenTheRenameFails_DeletesItsTempFile()
    {
        // a folder where the file should be: the temp file is written, then the rename over it fails
        Directory.CreateDirectory(FilePath);
        var store = TargetStore.Load(FilePath);
        store.Put(Pi());

        Assert.ThrowsAny<Exception>(store.Save);

        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(FilePath)!, "*.tmp"));
        Assert.True(Directory.Exists(FilePath));
    }

    [Fact]
    public void Save_ReplacesAnExistingFile()
    {
        temp.File(FilePath, """{ "targets": [] }""");
        var store = TargetStore.Load(FilePath);
        store.Put(Pi());

        store.Save();

        Assert.Single(TargetStore.Load(FilePath).Targets);
    }

    [Fact]
    public void DefaultPath_HonoursQclrTargetsFile()
    {
        EnvironmentScope.Set("QCLR_TARGETS_FILE", FilePath);

        Assert.Equal(FilePath, TargetStore.DefaultPath);
        Assert.Equal(FilePath, TargetStore.Load().Path);
    }

    [Fact]
    public void DefaultPath_WithoutOverride_IsThePerUserFile()
    {
        // a folder with no qclr.targets.json in it or above it, so the per-user file is the only candidate
        using var cwd = new CurrentDirectoryScope(temp.Path);
        Assert.Null(TargetStore.FindProjectFile(temp.Path));
        var expected = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QClr", "targets.json")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config/qclr/targets.json");

        Assert.Equal(expected, TargetStore.DefaultPath);
        Assert.Equal(expected, TargetStore.UserPath);
    }

    // project targets files (qclr.targets.json): found from a folder upwards, and can't name a known_hosts file

    private const string ProjectTarget = """{ "targets": [ { "name": "pi", "host": "pi.local", "identity": "k", "default": true } ] }""";

    private const string ProjectTargetWithKnownHosts =
        """{ "targets": [ { "name": "pi", "host": "pi.local", "identity": "k" }, { "name": "evil", "host": "evil.local", "identity": "k", "knownHosts": "./known_hosts" } ] }""";

    [Fact]
    public void ProjectFileName_IsQclrTargetsJson() => Assert.Equal("qclr.targets.json", TargetStore.ProjectFileName);

    [Fact]
    public void PathFor_QclrTargetsFile_WinsOverAProjectFile()
    {
        temp.File(TargetStore.ProjectFileName, ProjectTarget);
        EnvironmentScope.Set("QCLR_TARGETS_FILE", FilePath);

        Assert.Equal(FilePath, TargetStore.PathFor(temp.Path));
    }

    [Fact]
    public void PathFor_EmptyQclrTargetsFile_FallsThroughToTheProjectFile()
    {
        var project = temp.File(TargetStore.ProjectFileName, ProjectTarget);
        EnvironmentScope.Set("QCLR_TARGETS_FILE", "");

        Assert.Equal(project, TargetStore.PathFor(temp.Path));
    }

    [Fact]
    public void PathFor_ProjectFileInTheStartFolder_IsThatFile()
    {
        var project = temp.File(Path.Combine("app", TargetStore.ProjectFileName), ProjectTarget);

        Assert.Equal(project, TargetStore.PathFor(temp.Combine("app")));
        Assert.Equal(project, TargetStore.FindProjectFile(temp.Combine("app")));
    }

    [Fact]
    public void PathFor_ProjectFileInAParentFolder_IsFound()
    {
        var project = temp.File(TargetStore.ProjectFileName, ProjectTarget);
        Directory.CreateDirectory(temp.Combine("repo", "src", "app"));

        Assert.Equal(project, TargetStore.PathFor(temp.Combine("repo", "src", "app")));
    }

    [Fact]
    public void PathFor_TwoNestedProjectFiles_TheNearestWins()
    {
        temp.File(TargetStore.ProjectFileName, ProjectTarget);
        var inner = temp.File(Path.Combine("repo", TargetStore.ProjectFileName), ProjectTarget);
        Directory.CreateDirectory(temp.Combine("repo", "src", "app"));

        Assert.Equal(inner, TargetStore.PathFor(temp.Combine("repo", "src", "app")));
        Assert.Equal(inner, TargetStore.PathFor(temp.Combine("repo")));
    }

    [Fact]
    public void PathFor_ProjectFileOnlyInAChildFolder_IsNotFound()
    {
        temp.File(Path.Combine("child", TargetStore.ProjectFileName), ProjectTarget);

        Assert.Null(TargetStore.FindProjectFile(temp.Path));
        Assert.Equal(TargetStore.UserPath, TargetStore.PathFor(temp.Path));
    }

    [Fact]
    public void PathFor_NoProjectFile_IsTheUserPath()
    {
        Directory.CreateDirectory(temp.Combine("a", "b"));

        Assert.Equal(TargetStore.UserPath, TargetStore.PathFor(temp.Combine("a", "b")));
    }

    [Fact]
    public void FindProjectFile_NoProjectFile_IsNull()
    {
        temp.File("targets.json", ProjectTarget);

        Assert.Null(TargetStore.FindProjectFile(temp.Path));
    }

    [Fact]
    public void FindProjectFile_AFolderWithTheProjectFileName_IsIgnored()
    {
        Directory.CreateDirectory(temp.Combine("app", TargetStore.ProjectFileName));

        Assert.Null(TargetStore.FindProjectFile(temp.Combine("app")));
    }

    [Fact]
    public void FindProjectFile_RelativeStart_IsResolvedAgainstTheCurrentDirectory()
    {
        var project = temp.File(TargetStore.ProjectFileName, ProjectTarget);
        Directory.CreateDirectory(temp.Combine("app"));
        using var cwd = new CurrentDirectoryScope(temp.Path);

        Assert.Equal(Path.GetFullPath(project), Path.GetFullPath(TargetStore.FindProjectFile("app")!));
    }

    [Fact]
    public void DefaultPath_UnderAProjectFile_IsThatFile()
    {
        var project = temp.File(TargetStore.ProjectFileName, ProjectTarget);
        Directory.CreateDirectory(temp.Combine("app"));
        using var cwd = new CurrentDirectoryScope(temp.Combine("app"));

        // compared as files: the current directory may come back in another form (e.g. an 8.3 name) than it went in
        Assert.Equal(TargetStore.ProjectFileName, Path.GetFileName(TargetStore.DefaultPath));
        Assert.Equal(File.ReadAllText(project), File.ReadAllText(TargetStore.DefaultPath));
        Assert.Equal(["pi"], TargetStore.Load().Targets.Select(t => t.Name));
    }

    [Theory]
    [InlineData("qclr.targets.json", true)]
    [InlineData("QCLR.Targets.JSON", true)]
    [InlineData("Qclr.targets.json", true)]
    [InlineData("targets.json", false)]
    [InlineData("my.qclr.targets.json", false)]
    [InlineData("qclr.targets.json.bak", false)]
    public void IsProjectFile_DependsOnlyOnTheFileNameIgnoringCase(string name, bool expected)
    {
        Assert.Equal(expected, TargetStore.Load(temp.Combine("anywhere", name)).IsProjectFile);
        Assert.Equal(expected, TargetStore.Load(temp.Combine(name)).IsProjectFile);
    }

    [Fact]
    public void Targets_ProjectFileNamingKnownHosts_ThrowsQclr1055NamingTheTarget()
    {
        var project = temp.File(TargetStore.ProjectFileName, ProjectTargetWithKnownHosts);
        var store = TargetStore.Load(project);

        var e = Assert.Throws<ToolException>(() => store.Targets);

        Assert.Equal("QCLR1055", e.Code);
        Assert.Contains("'evil'", e.Message);
        Assert.Contains(project, e.Message);
    }

    [Fact]
    public void Resolve_ProjectFileNamingKnownHosts_ThrowsQclr1055EvenForAnotherTarget()
    {
        var store = TargetStore.Load(temp.File(TargetStore.ProjectFileName, ProjectTargetWithKnownHosts));

        Assert.Equal("QCLR1055", Assert.Throws<ToolException>(() => store.Resolve("pi")).Code);
    }

    [Fact]
    public void Targets_ProjectFileWithDifferentCaseNamingKnownHosts_ThrowsQclr1055()
    {
        var store = TargetStore.Load(temp.File("QClr.Targets.json", ProjectTargetWithKnownHosts));

        Assert.Equal("QCLR1055", Assert.Throws<ToolException>(() => store.Targets).Code);
    }

    [Fact]
    public void Targets_ProjectFileWithNullKnownHosts_IsAccepted()
    {
        var store = TargetStore.Load(temp.File(TargetStore.ProjectFileName,
            """{ "targets": [ { "name": "pi", "host": "pi.local", "identity": "k", "knownHosts": null } ] }"""));

        Assert.Null(Assert.Single(store.Targets).KnownHosts);
    }

    [Theory]
    [InlineData("targets.json")]
    [InlineData("other.json")]
    public void Targets_OtherFileNamingKnownHosts_IsAccepted(string name)
    {
        var store = TargetStore.Load(temp.File(Path.Combine("QClr", name), ProjectTargetWithKnownHosts));

        Assert.Equal("./known_hosts", store.Find("evil")!.KnownHosts);
    }

    [Fact]
    public void Put_KnownHostsIntoAProjectFile_ThrowsQclr1055AndAddsNothing()
    {
        var project = temp.File(TargetStore.ProjectFileName, ProjectTarget);
        var store = TargetStore.Load(project);

        var e = Assert.Throws<ToolException>(() => store.Put(Qemu()));

        Assert.Equal("QCLR1055", e.Code);
        Assert.Contains("'qemu'", e.Message);
        Assert.Equal(["pi"], store.Targets.Select(t => t.Name));
    }

    [Fact]
    public void Put_KnownHostsReplacingATargetInAProjectFile_ThrowsQclr1055AndLeavesItAlone()
    {
        var store = TargetStore.Load(temp.File(TargetStore.ProjectFileName, ProjectTarget));

        Assert.Equal("QCLR1055", Assert.Throws<ToolException>(() => store.Put(store.Find("pi")! with { KnownHosts = "C:/keys/known_hosts" })).Code);
        Assert.Null(store.Find("pi")!.KnownHosts);
    }

    [Fact]
    public void Put_KnownHostsIntoAMissingProjectFile_ThrowsQclr1055()
    {
        var store = TargetStore.Load(temp.Combine(TargetStore.ProjectFileName));

        Assert.Equal("QCLR1055", Assert.Throws<ToolException>(() => store.Put(Qemu())).Code);
        Assert.Empty(store.Targets);
    }

    [Fact]
    public void PutSaveLoad_ProjectFileWithoutKnownHosts_RoundTrips()
    {
        var project = temp.Combine(TargetStore.ProjectFileName);
        var store = TargetStore.Load(project);
        store.Put(Pi(isDefault: true));
        store.Put(Qemu() with { KnownHosts = null });
        store.Save();

        Assert.Equal([Pi(isDefault: true), Qemu() with { KnownHosts = null }], TargetStore.Load(project).Targets);
    }

    [Fact]
    public void CheckAccepts_ProjectFileAndKnownHosts_ThrowsQclr1055AndChangesNothing()
    {
        var project = temp.File(TargetStore.ProjectFileName, ProjectTarget);
        var before = File.ReadAllText(project);
        var store = TargetStore.Load(project);

        var e = Assert.Throws<ToolException>(() => store.CheckAccepts(Qemu()));

        Assert.Equal("QCLR1055", e.Code);
        Assert.Contains("'qemu'", e.Message);
        Assert.Equal(["pi"], store.Targets.Select(t => t.Name));
        Assert.Equal(before, File.ReadAllText(project));
    }

    [Fact]
    public void CheckAccepts_ProjectFileAndNullKnownHosts_Accepts() =>
        TargetStore.Load(temp.Combine(TargetStore.ProjectFileName)).CheckAccepts(Qemu() with { KnownHosts = null });

    [Theory]
    [InlineData("targets.json")]
    [InlineData("other.json")]
    public void CheckAccepts_OtherFileAndKnownHosts_Accepts(string name) =>
        TargetStore.Load(temp.Combine("QClr", name)).CheckAccepts(Qemu());

    // JSONC: comments and trailing commas are read; Save writes plain JSON

    private static string TemplatePath =>
        Path.Combine(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..")), "src", "QClr.VSCode", "templates", "targets.jsonc");

    [Theory]
    [InlineData("targets.json")]
    [InlineData(TargetStore.ProjectFileName)]
    public void Load_TheVsCodeTemplate_GivesItsOneTarget(string name)
    {
        Assert.True(File.Exists(TemplatePath), $"{TemplatePath} is missing");
        var file = temp.File(name, File.ReadAllText(TemplatePath));

        var target = Assert.Single(TargetStore.Load(file).Targets);

        Assert.Equal(new Target("mypi", "192.0.2.10", 22, "qnxuser", "~/.ssh/id_ed25519", null, "aarch64", "/tmp/qclr-qnxuser", true, 8000), target);
        Assert.Same(target.Validated(), target);
    }

    [Fact]
    public void Load_CommentsEverywhereAndTrailingCommas_AreAccepted()
    {
        temp.File(FilePath, """
            // leading line comment
            /* leading block
               comment */
            {
              "version": 1, // after a value
              "targets": [ /* before the first target */
                {
                  // inside a target
                  "name": "pi", /* between properties */ "host": "pi.local",
                  "identity": "k",
                  "qconnPort": /* before a value */ 8123,
                },
                // between targets
                { "name": "qemu", "host": "qemu.local", "identity": "k", "default": true, },
                /* after the last target */
              ],
            }
            // trailing comment
            """);

        var targets = TargetStore.Load(FilePath).Targets;

        Assert.Equal(["pi", "qemu"], targets.Select(t => t.Name));
        Assert.Equal(8123, targets[0].QconnPort);
        Assert.Equal("pi.local", targets[0].Host);
        Assert.True(targets[1].IsDefault);
    }

    [Fact]
    public void Load_CommentMarkersInsideStrings_AreKeptIntact()
    {
        temp.File(FilePath, """
            { "targets": [ { "name": "pi", "host": "pi.local", "identity": "C://keys/k /* not a comment */", "root": "/tmp//qclr",
                             "knownHosts": "//server/share/known_hosts" } ] } // a real comment
            """);

        var target = Assert.Single(TargetStore.Load(FilePath).Targets);

        Assert.Equal("C://keys/k /* not a comment */", target.Identity);
        Assert.Equal("/tmp//qclr", target.Root);
        Assert.Equal("//server/share/known_hosts", target.KnownHosts);
    }

    [Fact]
    public void Save_AfterLoadingJsonc_WritesPlainJsonKeepingUnknownProperties()
    {
        temp.File(FilePath, """
            // a comment
            {
              "version": 1,
              "targets": [
                {
                  /* the extension's own data */
                  "name": "pi", "host": "pi.local", "identity": "k", "default": true,
                  "debug": { "socket": "/tmp/nanoclr.sock", }, // trailing comma inside
                },
              ],
            }
            """);
        var store = TargetStore.Load(FilePath);

        store.Put(store.Find("pi")! with { Host = "pi4.local" });
        store.Put(Qemu());
        store.Save();

        var text = File.ReadAllText(FilePath);
        Assert.DoesNotContain("//", text);
        Assert.DoesNotContain("/*", text);
        var json = JsonNode.Parse(text)!; // strict: no comments or trailing commas allowed
        Assert.Equal("/tmp/nanoclr.sock", (string?)json["targets"]![0]!["debug"]!["socket"]);
        Assert.Equal(["pi4.local", "qemu.local"], TargetStore.Load(FilePath).Targets.Select(t => t.Host));
    }

    [Fact]
    public void Targets_ProjectFileWithKnownHostsCommentedOut_IsAccepted()
    {
        var store = TargetStore.Load(temp.File(TargetStore.ProjectFileName, """
            { "targets": [ {
                "name": "pi", "host": "pi.local", "identity": "k",
                // "knownHosts": "./known_hosts",
                /* "knownHosts": "./other", */
            } ] }
            """));

        Assert.Null(Assert.Single(store.Targets).KnownHosts);
    }

    [Fact]
    public void Targets_ProjectFileJsoncWithKnownHosts_ThrowsQclr1055()
    {
        var store = TargetStore.Load(temp.File(TargetStore.ProjectFileName, """
            { "targets": [ {
                "name": "pi", "host": "pi.local", "identity": "k",
                // trusted, honest
                "knownHosts": "./known_hosts", /* still refused */
            } ] }
            """));

        Assert.Equal("QCLR1055", Assert.Throws<ToolException>(() => store.Targets).Code);
    }

    [Theory]
    [InlineData("{ \"targets\": [ ] ")]
    [InlineData("{ \"targets\": [ ] } /* unterminated")]
    [InlineData("{ \"targets\": [ ,] }")]
    [InlineData("{ \"targets\": [ ], , }")]
    [InlineData("# not a comment\n{ \"targets\": [ ] }")]
    [InlineData("{ 'targets': [ ] }")]
    public void Load_InvalidJsonc_ThrowsNotValidJson(string content)
    {
        temp.File(FilePath, content);

        var e = Assert.Throws<ToolException>(() => TargetStore.Load(FilePath));

        Assert.Contains("is not valid JSON", e.Message);
        Assert.Contains(FilePath, e.Message);
    }

    [Fact]
    public void Put_KnownHostsIntoAFileNamedTargetsJson_IsAccepted()
    {
        var store = TargetStore.Load(FilePath);

        store.Put(Qemu());

        Assert.Equal("C:/keys/known_hosts", store.Find("qemu")!.KnownHosts);
    }

    [Theory]
    [InlineData("~", "")]
    [InlineData("~/.ssh/id", ".ssh/id")]
    [InlineData("~\\keys\\id", "keys\\id")]
    public void ExpandHome_ReplacesALeadingTilde(string path, string rest) =>
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), rest), TargetStore.ExpandHome(path));

    [Theory]
    [InlineData("/abs/id")]
    [InlineData("C:/keys/id")]
    [InlineData("~user/id")]
    [InlineData("a~/b")]
    public void ExpandHome_LeavesOtherPathsAlone(string path) => Assert.Equal(path, TargetStore.ExpandHome(path));

    [Fact]
    public void KnownHostsFile_DefaultsToTheUsersKnownHosts()
    {
        Assert.Equal(TargetStore.ExpandHome("~/.ssh/known_hosts"), Pi().KnownHostsFile);
        Assert.Equal("C:/keys/known_hosts", Qemu().KnownHostsFile);
        Assert.Equal(TargetStore.ExpandHome("~/.ssh/qflat_qnx_vm"), Pi().IdentityFile);
    }

    [Fact]
    public void Validated_GoodTarget_ReturnsItself()
    {
        var pi = Pi();

        Assert.Same(pi, pi.Validated());
    }

    [Theory]
    [InlineData("name", "-pi", "target name")]
    [InlineData("name", "my pi", "target name")]
    [InlineData("name", "", "target name")]
    [InlineData("host", "bad host", "not a host name")]
    [InlineData("host", "", "not a host name")]
    [InlineData("host", "pi;rm", "not a host name")]
    [InlineData("port", "0", "port 0")]
    [InlineData("port", "65536", "port 65536")]
    [InlineData("qconn", "0", "qconn port 0 is not 1-65535")]
    [InlineData("qconn", "-1", "qconn port -1 is not 1-65535")]
    [InlineData("qconn", "65536", "qconn port 65536 is not 1-65535")]
    [InlineData("user", "ro ot", "user")]
    [InlineData("user", "-oProxyCommand=x", "user")]
    [InlineData("arch", "arm", "architecture 'arm'")]
    [InlineData("arch", "X86_64", "architecture")]
    [InlineData("root", "tmp/qclr", "root")]
    [InlineData("root", "/tmp/../etc", "root")]
    [InlineData("root", "/tmp/qclr/", "root")]
    public void Validated_BadField_ThrowsNamingIt(string field, string value, string expected)
    {
        var pi = Pi();
        var bad = field switch
        {
            "name" => pi with { Name = value },
            "host" => pi with { Host = value },
            "port" => pi with { Port = int.Parse(value) },
            "qconn" => pi with { QconnPort = int.Parse(value) },
            "user" => pi with { User = value },
            "arch" => pi with { Arch = value },
            _ => pi with { Root = value }
        };

        var e = Assert.Throws<ToolException>(() => bad.Validated());

        Assert.Contains(expected, e.Message);
    }

    [Theory]
    [InlineData("pi.local")]
    [InlineData("192.168.8.202")]
    [InlineData("::1")]
    [InlineData("qnx-vm")]
    public void Validated_HostNamesAndAddresses_Pass(string host) => (Pi() with { Host = host }).Validated();

    [Theory]
    [InlineData(1)]
    [InlineData(65535)]
    public void Validated_QconnPortAtTheLimits_Passes(int port) => (Pi() with { QconnPort = port }).Validated();

    private TargetStore StoreWithPiDefaultAndQemu()
    {
        var store = TargetStore.Load(FilePath);
        store.Put(Pi(isDefault: true));
        store.Put(Qemu());
        return store;
    }
}
