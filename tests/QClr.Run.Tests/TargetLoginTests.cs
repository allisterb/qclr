namespace QClr.Run.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;

/// <summary>
/// How a target logs in (key, QCLR_SSH_PASSWORD, or QNX's default password). LoginHint, ConnectionInfoFor and
/// EnvironmentPassword read QCLR_SSH_PASSWORD and QCLR_SSH_PASSWORD_FOR, so this class is in the non-parallel collection
/// and EnvironmentScope clears and restores them.
/// </summary>
[Collection(EnvironmentCollection.Name)]
public sealed class TargetLoginTests : IDisposable
{
    private readonly EnvironmentScope environment = new();

    private readonly TempFolder temp = new();

    private static Target PasswordTarget(string user = Target.DefaultUser, string identity = "", string host = "192.0.2.1", int port = 22) =>
        new("pi", host, port, user, identity, null, "aarch64", "/tmp/qclr", false);

    // an unencrypted PKCS#1 RSA key, which SSH.NET's PrivateKeyFile loads
    private string KeyFile()
    {
        using var rsa = RSA.Create(2048);
        return temp.File("id_rsa", rsa.ExportRSAPrivateKeyPem());
    }

    public void Dispose()
    {
        temp.Dispose();
        environment.Dispose();
    }

    [Fact]
    public void PasswordVariable_IsQclrSshPassword() =>
        Assert.Equal("QCLR_SSH_PASSWORD", TargetSession.PasswordVariable);

    // HasDefaultPassword: an ordinal, case-sensitive match (QNX user names are case-sensitive)

    [Theory]
    [InlineData("qnxuser")]
    [InlineData("root")]
    public void HasDefaultPassword_QnxuserAndRoot_IsTrue(string user) =>
        Assert.True(TargetSession.HasDefaultPassword(user));

    [Fact]
    public void HasDefaultPassword_TheDefaultUser_IsTrue() =>
        Assert.True(TargetSession.HasDefaultPassword(Target.DefaultUser));

    [Theory]
    [InlineData("claude")]
    [InlineData("")]
    [InlineData("Root")]
    [InlineData("ROOT")]
    [InlineData("QNXUSER")]
    [InlineData("QnxUser")]
    [InlineData(" root")]
    [InlineData("qnxuser ")]
    public void HasDefaultPassword_OtherUsers_IsFalse(string user) =>
        Assert.False(TargetSession.HasDefaultPassword(user));

    // LoginFor

    [Fact]
    public void LoginFor_Identity_IsOnePrivateKeyLoginForTheUser()
    {
        var target = PasswordTarget(user: "claude", identity: KeyFile());

        var (methods, warning) = TargetSession.LoginFor(target, "ignored");

        var key = Assert.IsType<PrivateKeyAuthenticationMethod>(Assert.Single(methods));
        Assert.Equal("claude", key.Username);
        Assert.Null(warning);
    }

    [Fact]
    public void LoginFor_MissingIdentityFile_ThrowsNamingIt()
    {
        var missing = temp.Combine("no-key");

        var e = Assert.Throws<ToolException>(() => TargetSession.LoginFor(PasswordTarget(identity: missing), "secret"));

        Assert.Contains($"identity file {missing} doesn't exist", e.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void LoginFor_NoIdentityAndAPassword_IsPasswordThenKeyboardInteractiveForTheUser(string identity)
    {
        var (methods, warning) = TargetSession.LoginFor(PasswordTarget(user: "claude", identity: identity), "s3cret");

        Assert.Collection(methods,
            m => Assert.Equal("claude", Assert.IsType<PasswordAuthenticationMethod>(m).Username),
            m => Assert.Equal("claude", Assert.IsType<KeyboardInteractiveAuthenticationMethod>(m).Username));
        Assert.Null(warning);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void LoginFor_NoIdentityNoPasswordDefaultUser_UsesPasswordLoginsAndWarns(string? password)
    {
        var (methods, warning) = TargetSession.LoginFor(PasswordTarget(), password);

        Assert.Collection(methods,
            m => Assert.Equal(Target.DefaultUser, Assert.IsType<PasswordAuthenticationMethod>(m).Username),
            m => Assert.Equal(Target.DefaultUser, Assert.IsType<KeyboardInteractiveAuthenticationMethod>(m).Username));
        Assert.NotNull(warning);
        Assert.StartsWith("warning:", warning);
        Assert.Contains(TargetSession.PasswordVariable, warning);
        Assert.Contains("pi", warning);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void LoginFor_NoIdentityNoPasswordRoot_UsesPasswordLoginsAndWarns(string? password)
    {
        var (methods, warning) = TargetSession.LoginFor(PasswordTarget(user: "root"), password);

        Assert.Collection(methods,
            m => Assert.Equal("root", Assert.IsType<PasswordAuthenticationMethod>(m).Username),
            m => Assert.Equal("root", Assert.IsType<KeyboardInteractiveAuthenticationMethod>(m).Username));
        Assert.NotNull(warning);
        Assert.StartsWith("warning:", warning);
        Assert.Contains("as root", warning);
        Assert.Contains(TargetSession.PasswordVariable, warning);
        Assert.Contains("pi", warning);
    }

    [Theory]
    [InlineData("Root")]
    [InlineData("QNXUSER")]
    public void LoginFor_NoIdentityNoPasswordCaseVariantOfADefaultUser_Throws(string user)
    {
        var e = Assert.Throws<ToolException>(() => TargetSession.LoginFor(PasswordTarget(user: user), null));

        Assert.Contains(TargetSession.PasswordVariable, e.Message);
        Assert.Contains(user, e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void LoginFor_NoIdentityNoPasswordOtherUser_ThrowsNamingTheVariableAndTheUser(string? password)
    {
        var e = Assert.Throws<ToolException>(() => TargetSession.LoginFor(PasswordTarget(user: "claude"), password));

        Assert.Contains(TargetSession.PasswordVariable, e.Message);
        Assert.Contains("claude", e.Message);
        Assert.Contains("'pi'", e.Message);
    }

    // ConnectionInfoFor: the password comes from QCLR_SSH_PASSWORD and the warning goes to the log

    [Fact]
    public void ConnectionInfoFor_PasswordTargetWithTheVariableSet_UsesPasswordLoginsAndLogsNothing()
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, "s3cret");
        var logged = new List<string>();

        var info = TargetSession.ConnectionInfoFor(PasswordTarget(user: "claude"), null, logged.Add);

        Assert.Collection(info.AuthenticationMethods,
            m => Assert.IsType<PasswordAuthenticationMethod>(m),
            m => Assert.IsType<KeyboardInteractiveAuthenticationMethod>(m));
        Assert.Equal("claude", info.Username);
        Assert.Empty(logged);
    }

    [Fact]
    public void ConnectionInfoFor_DefaultUserWithoutTheVariable_LogsTheWarningOnce()
    {
        var logged = new List<string>();

        var info = TargetSession.ConnectionInfoFor(PasswordTarget(), null, logged.Add);

        Assert.Equal(2, info.AuthenticationMethods.Count);
        Assert.StartsWith("warning:", Assert.Single(logged));
    }

    [Fact]
    public void ConnectionInfoFor_RootWithoutTheVariable_LogsTheWarningOnce()
    {
        var logged = new List<string>();

        var info = TargetSession.ConnectionInfoFor(PasswordTarget(user: "root"), null, logged.Add);

        Assert.Equal(2, info.AuthenticationMethods.Count);
        Assert.Equal("root", info.Username);
        Assert.StartsWith("warning:", Assert.Single(logged));
    }

    [Fact]
    public void ConnectionInfoFor_OtherUserWithoutTheVariable_Throws()
    {
        var e = Assert.Throws<ToolException>(() => TargetSession.ConnectionInfoFor(PasswordTarget(user: "claude"), null, _ => { }));

        Assert.Contains(TargetSession.PasswordVariable, e.Message);
    }

    // LoginHint

    public static TheoryData<Exception> OtherFailures => new()
    {
        new SshConnectionException("connection lost"),
        new SshOperationTimeoutException("timed out"),
        new SocketException((int)SocketError.ConnectionRefused),
        new InvalidOperationException("x")
    };

    [Theory]
    [MemberData(nameof(OtherFailures))]
    public void LoginHint_NotAnAuthenticationFailure_IsEmpty(Exception failure)
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, "s3cret");

        Assert.Equal("", TargetSession.LoginHint(PasswordTarget(), failure));
        Assert.Equal("", TargetSession.LoginHint(PasswordTarget(identity: "~/.ssh/k"), failure));
    }

    [Fact]
    public void LoginHint_KeyTargetAuthenticationFailure_NamesTheKeyFile()
    {
        var target = PasswordTarget(identity: temp.Combine("id_rsa"));

        var hint = TargetSession.LoginHint(target, new SshAuthenticationException("denied"));

        Assert.Equal($" Tried the key {target.IdentityFile}.", hint);
    }

    [Fact]
    public void LoginHint_PasswordFromTheVariable_NamesTheVariableButNotThePassword()
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, "s3cret");

        var hint = TargetSession.LoginHint(PasswordTarget(user: "claude"), new SshAuthenticationException("denied"));

        Assert.Equal($" Tried the password in {TargetSession.PasswordVariable}.", hint);
        Assert.DoesNotContain("s3cret", hint);
    }

    [Fact]
    public void LoginHint_DefaultPassword_SaysSoAndNamesTheVariable()
    {
        var hint = TargetSession.LoginHint(PasswordTarget(), new SshAuthenticationException("denied"));

        Assert.StartsWith($" Tried QNX's default password for {Target.DefaultUser}", hint);
        Assert.Contains(TargetSession.PasswordVariable, hint);
        Assert.DoesNotContain("the password in", hint);
    }

    [Fact]
    public void LoginHint_RootDefaultPassword_MentionsPermitRootLogin()
    {
        var hint = TargetSession.LoginHint(PasswordTarget(user: "root"), new SshAuthenticationException("denied"));

        Assert.StartsWith(" Tried QNX's default password for root", hint);
        Assert.Contains(TargetSession.PasswordVariable, hint);
        Assert.Contains("PermitRootLogin", hint);
    }

    [Fact]
    public void LoginHint_QnxuserDefaultPassword_DoesNotMentionPermitRootLogin()
    {
        var hint = TargetSession.LoginHint(PasswordTarget(), new SshAuthenticationException("denied"));

        Assert.DoesNotContain("PermitRootLogin", hint);
    }

    [Fact]
    public void LoginHint_RootWithThePasswordVariable_DoesNotMentionPermitRootLogin()
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, "s3cret");

        var hint = TargetSession.LoginHint(PasswordTarget(user: "root"), new SshAuthenticationException("denied"));

        Assert.Equal($" Tried the password in {TargetSession.PasswordVariable}.", hint);
    }

    // The password's binding to one target: QCLR_SSH_PASSWORD_FOR names user@host:port (LoginName)

    [Fact]
    public void PasswordTargetVariable_IsQclrSshPasswordFor() =>
        Assert.Equal("QCLR_SSH_PASSWORD_FOR", TargetSession.PasswordTargetVariable);

    [Fact]
    public void LoginName_IsUserAtHostColonPort() =>
        Assert.Equal("claude@pi.local:2222", TargetSession.LoginName(PasswordTarget(user: "claude", host: "pi.local", port: 2222)));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void EnvironmentPassword_PasswordUnsetOrEmpty_IsNull(string? password)
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, password);

        Assert.Null(TargetSession.EnvironmentPassword(PasswordTarget(user: "claude")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void EnvironmentPassword_NoBinding_IsThePassword(string? boundTo)
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, "s3cret");
        EnvironmentScope.Set(TargetSession.PasswordTargetVariable, boundTo);

        Assert.Equal("s3cret", TargetSession.EnvironmentPassword(PasswordTarget(user: "claude")));
    }

    [Fact]
    public void EnvironmentPassword_BoundToThisTarget_IsThePassword()
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, "s3cret");
        EnvironmentScope.Set(TargetSession.PasswordTargetVariable, "claude@192.0.2.1:22");

        Assert.Equal("s3cret", TargetSession.EnvironmentPassword(PasswordTarget(user: "claude")));
    }

    [Theory]
    [InlineData("claude@192.0.2.2:22")]   // another host
    [InlineData("claude@192.0.2.1:2222")] // another port
    [InlineData("root@192.0.2.1:22")]     // another user
    [InlineData("Claude@192.0.2.1:22")]   // ordinal: case matters
    [InlineData("claude@192.0.2.1")]      // no port
    [InlineData("claude@192.0.2.1:22 ")]  // not trimmed
    [InlineData("pi")]                    // the target's name isn't its login name
    public void EnvironmentPassword_BoundToAnotherTarget_IsNull(string boundTo)
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, "s3cret");
        EnvironmentScope.Set(TargetSession.PasswordTargetVariable, boundTo);

        Assert.Null(TargetSession.EnvironmentPassword(PasswordTarget(user: "claude")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void EnvironmentPassword_BoundToThisTargetButNoPassword_IsNull(string? password)
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, password);
        EnvironmentScope.Set(TargetSession.PasswordTargetVariable, "claude@192.0.2.1:22");

        Assert.Null(TargetSession.EnvironmentPassword(PasswordTarget(user: "claude")));
    }

    [Fact]
    public void ConnectionInfoFor_PasswordBoundToThisTarget_UsesPasswordLoginsAndLogsNothing()
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, "s3cret");
        EnvironmentScope.Set(TargetSession.PasswordTargetVariable, "claude@192.0.2.1:22");
        var logged = new List<string>();

        var info = TargetSession.ConnectionInfoFor(PasswordTarget(user: "claude"), null, logged.Add);

        Assert.Collection(info.AuthenticationMethods,
            m => Assert.IsType<PasswordAuthenticationMethod>(m),
            m => Assert.IsType<KeyboardInteractiveAuthenticationMethod>(m));
        Assert.Empty(logged);
    }

    [Fact]
    public void ConnectionInfoFor_PasswordBoundToAnotherTargetOtherUser_WarnsNamingTheBindingThenThrows()
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, "s3cret");
        EnvironmentScope.Set(TargetSession.PasswordTargetVariable, "claude@192.0.2.9:22");
        var logged = new List<string>();

        var e = Assert.Throws<ToolException>(() => TargetSession.ConnectionInfoFor(PasswordTarget(user: "claude"), null, logged.Add));

        var warning = Assert.Single(logged);
        Assert.StartsWith("warning:", warning);
        Assert.Contains(TargetSession.PasswordTargetVariable, warning);
        Assert.Contains("claude@192.0.2.9:22", warning);
        Assert.Contains("claude@192.0.2.1:22", warning);
        Assert.DoesNotContain("s3cret", warning);
        Assert.Contains(TargetSession.PasswordVariable, e.Message);
    }

    [Theory]
    [InlineData(Target.DefaultUser)]
    [InlineData(Target.RootUser)]
    public void ConnectionInfoFor_PasswordBoundToAnotherTargetDefaultUser_WarnsTwiceAndUsesTheDefaultPassword(string user)
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, "s3cret");
        EnvironmentScope.Set(TargetSession.PasswordTargetVariable, $"{user}@192.0.2.1:2222");
        var logged = new List<string>();

        var info = TargetSession.ConnectionInfoFor(PasswordTarget(user: user), null, logged.Add);

        Assert.Equal(2, info.AuthenticationMethods.Count);
        Assert.Collection(logged,
            l =>
            {
                Assert.StartsWith("warning:", l);
                Assert.Contains(TargetSession.PasswordTargetVariable, l);
                Assert.DoesNotContain("s3cret", l);
            },
            l =>
            {
                Assert.StartsWith("warning:", l);
                Assert.Contains("default password", l);
            });
    }

    [Fact]
    public void ConnectionInfoFor_BindingWithoutAPassword_LogsOnlyTheDefaultPasswordWarning()
    {
        EnvironmentScope.Set(TargetSession.PasswordTargetVariable, "claude@192.0.2.9:22");
        var logged = new List<string>();

        TargetSession.ConnectionInfoFor(PasswordTarget(), null, logged.Add);

        var warning = Assert.Single(logged);
        Assert.Contains("default password", warning);
        Assert.DoesNotContain(TargetSession.PasswordTargetVariable, warning);
    }

    [Fact]
    public void ConnectionInfoFor_KeyTargetWithAPasswordBoundElsewhere_LogsNothing()
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, "s3cret");
        EnvironmentScope.Set(TargetSession.PasswordTargetVariable, "claude@192.0.2.9:22");
        var logged = new List<string>();

        var info = TargetSession.ConnectionInfoFor(PasswordTarget(user: "claude", identity: KeyFile()), null, logged.Add);

        Assert.IsType<PrivateKeyAuthenticationMethod>(Assert.Single(info.AuthenticationMethods));
        Assert.Empty(logged);
    }

    [Fact]
    public void LoginHint_PasswordBoundToAnotherTarget_SaysTheDefaultPasswordWasTried()
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, "s3cret");
        EnvironmentScope.Set(TargetSession.PasswordTargetVariable, "qnxuser@192.0.2.9:22");

        var hint = TargetSession.LoginHint(PasswordTarget(), new SshAuthenticationException("denied"));

        Assert.StartsWith($" Tried QNX's default password for {Target.DefaultUser}", hint);
    }

    [Fact]
    public void LoginHint_PasswordBoundToThisTarget_SaysThePasswordInTheVariableWasTried()
    {
        EnvironmentScope.Set(TargetSession.PasswordVariable, "s3cret");
        EnvironmentScope.Set(TargetSession.PasswordTargetVariable, "qnxuser@192.0.2.1:22");

        var hint = TargetSession.LoginHint(PasswordTarget(), new SshAuthenticationException("denied"));

        Assert.Equal($" Tried the password in {TargetSession.PasswordVariable}.", hint);
    }

    // Answer: keyboard-interactive prompts

    [Fact]
    public void Answer_HiddenPrompt_GetsThePassword()
    {
        var prompt = new AuthenticationPrompt(0, false, "Password: ");

        TargetSession.Answer([prompt], "s3cret");

        Assert.Equal("s3cret", prompt.Response);
    }

    [Fact]
    public void Answer_EchoedPrompt_GetsNothing()
    {
        var prompt = new AuthenticationPrompt(0, true, "Login: ");

        TargetSession.Answer([prompt], "s3cret");

        Assert.Equal("", prompt.Response);
    }

    [Fact]
    public void Answer_MixedPrompts_AnswersEachByWhetherItEchoes()
    {
        AuthenticationPrompt[] prompts = [new(0, true, "Name: "), new(1, false, "Password: "), new(2, false, "Again: ")];

        TargetSession.Answer(prompts, "s3cret");

        Assert.Equal(["", "s3cret", "s3cret"], prompts.Select(p => p.Response));
    }

    [Fact]
    public void Answer_NoPrompts_DoesNothing() => TargetSession.Answer([], "s3cret");
}
