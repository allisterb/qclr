namespace QClr.Run.Tests;

using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// <see cref="Runner.RequestStop"/> before the program starts (task 0013, <c>--stop-on-stdin</c>). A request without
/// natives or <c>--debug</c> reaches the first cancellation check before it touches the session, so no target is needed:
/// the session is null and a test that got further would fail with a NullReferenceException, not 130. Console.Error is
/// captured, so this shares the non-parallel collection.
/// </summary>
[Collection(EnvironmentCollection.Name)]
public sealed class RunnerStopTests
{
    private static RunRequest Request(string runtime) =>
        new(runtime, "App", "x86_64", [new DeployFile("App.dll", "C:/obj/App.dll", 1, new string('0', 64))], [], [], [], Verbose: false);

    private static async Task<(int Code, string Error)> RunAfterStops(string runtime, int stops, DebugOptions? debug = null)
    {
        var runner = new Runner(null!, _ => { });
        for (var i = 0; i < stops; i++) runner.RequestStop();
        var oldError = Console.Error;
        using var error = new StringWriter();
        Console.SetError(error);
        try { return (await runner.RunAsync("/tmp/qclr", Request(runtime) with { Debug = debug }), error.ToString()); }
        finally { Console.SetError(oldError); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5555)]
    public async Task RunAsync_DebugRequestAfterRequestStop_Exits130WithoutOpeningTheForward(int port)
    {
        // opening the forward needs the session's SSH client: with a null session it would throw instead
        var (code, error) = await RunAfterStops("mono", 1, new DebugOptions(port, 300));

        Assert.Equal(130, code);
        Assert.Equal("[qclr-run] stopped before the program started", error.Trim());
        Assert.DoesNotContain(Runner.ReadyPrefix, error);
    }

    [Theory]
    [InlineData("mono")]
    [InlineData("nanoclr")]
    public async Task RunAsync_AfterRequestStop_Exits130BeforeStarting(string runtime)
    {
        var (code, error) = await RunAfterStops(runtime, 1);

        Assert.Equal(130, code);
        Assert.Equal("[qclr-run] stopped before the program started", error.Trim());
    }

    [Fact]
    public async Task RunAsync_AfterTwoRequestStops_StillExits130WithoutKilling()
    {
        var (code, error) = await RunAfterStops("mono", 2);

        Assert.Equal(130, code);
        Assert.DoesNotContain("stopping", error);
    }
}
