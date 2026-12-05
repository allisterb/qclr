namespace QClr.Run.Tests;

using Xunit;

public sealed class SignalsTests
{
    // Every number checked against the QNX 8.0 SDP's <signal.h> (2026-12-04); several differ from Linux's
    [Theory]
    [InlineData("HUP", 1)]
    [InlineData("INT", 2)]
    [InlineData("QUIT", 3)]
    [InlineData("ILL", 4)]
    [InlineData("TRAP", 5)]
    [InlineData("ABRT", 6)]
    [InlineData("EMT", 7)]
    [InlineData("FPE", 8)]
    [InlineData("KILL", 9)]
    [InlineData("BUS", 10)]
    [InlineData("SEGV", 11)]
    [InlineData("SYS", 12)]
    [InlineData("PIPE", 13)]
    [InlineData("ALRM", 14)]
    [InlineData("TERM", 15)]
    [InlineData("USR1", 16)]
    [InlineData("USR2", 17)]
    [InlineData("CHLD", 18)]
    [InlineData("PWR", 19)]
    [InlineData("WINCH", 20)]
    [InlineData("URG", 21)]
    [InlineData("IO", 22)]
    [InlineData("STOP", 23)]
    [InlineData("TSTP", 24)]
    [InlineData("CONT", 25)]
    [InlineData("TTIN", 26)]
    [InlineData("TTOU", 27)]
    [InlineData("VTALRM", 28)]
    [InlineData("PROF", 29)]
    [InlineData("XCPU", 30)]
    [InlineData("XFSZ", 31)]
    public void Number_GivesQnxNumbers(string name, int number)
    {
        Assert.Equal(number, Signals.Number(name));
        Assert.Equal(number, Signals.Number("SIG" + name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("SIG")]
    [InlineData("term")]
    [InlineData("sigterm")]
    [InlineData("RTMIN")]
    [InlineData("SIGSIGTERM")]
    [InlineData("15")]
    [InlineData("TERM ")]
    public void Number_UnknownName_IsNull(string name) => Assert.Null(Signals.Number(name));
}
