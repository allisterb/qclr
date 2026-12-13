namespace QClr.Run.Tests;

using Xunit;

/// <summary>
/// <see cref="TargetLock.Staleness"/>: when a target lock is stale (task 0011, "The target lock"). A user without /proc
/// access records no executable and sees none, so only the holder's liveness and the 15-minute age limit decide.
/// </summary>
public sealed class TargetLockTests
{
    private const string Sshd = "/usr/sbin/sshd";

    // a holder

    [Fact]
    public void Staleness_HolderGone_IsStaleSayingSo()
    {
        var stale = TargetLock.Staleness("4242", 5, Sshd, "", alive: false);

        Assert.NotNull(stale);
        Assert.Contains("is gone", stale);
        Assert.Contains("4242", stale);
    }

    [Fact]
    public void Staleness_PidNowRunsAnotherExecutable_IsStaleNamingBoth()
    {
        var stale = TargetLock.Staleness("4242", 5, Sshd, "/proc/boot/sleep", alive: true);

        Assert.NotNull(stale);
        Assert.Contains("/proc/boot/sleep", stale);
        Assert.Contains(Sshd, stale);
    }

    [Fact]
    public void Staleness_LiveHolderWhoseExecutableIsUnreadable_IsLive() =>
        Assert.Null(TargetLock.Staleness("4242", 5, Sshd, "", alive: true));

    [Theory]
    [InlineData(0)]
    [InlineData(899)]
    [InlineData(900)]
    public void Staleness_LiveHolderSameExecutableWithinFifteenMinutes_IsLive(long age) =>
        Assert.Null(TargetLock.Staleness("4242", age, Sshd, Sshd, alive: true));

    [Theory]
    [InlineData(901)]
    [InlineData(100_000)]
    public void Staleness_LiveHolderSameExecutableOverFifteenMinutes_IsStaleGivingTheAge(long age)
    {
        var stale = TargetLock.Staleness("4242", age, Sshd, Sshd, alive: true);

        Assert.NotNull(stale);
        Assert.Contains($"{age}s old", stale);
    }

    // a user without /proc access: no executable recorded, none seen

    [Theory]
    [InlineData(0)]
    [InlineData(899)]
    [InlineData(900)]
    public void Staleness_NonRootLiveHolderWithinFifteenMinutes_IsLive(long age) =>
        Assert.Null(TargetLock.Staleness("4242", age, "", "", alive: true));

    [Fact]
    public void Staleness_NonRootLiveHolderOverFifteenMinutes_IsStale() =>
        Assert.NotNull(TargetLock.Staleness("4242", 901, "", "", alive: true));

    [Fact]
    public void Staleness_NonRootDeadHolder_IsStaleSayingItIsGone()
    {
        var stale = TargetLock.Staleness("4242", 5, "", "", alive: false);

        Assert.NotNull(stale);
        Assert.Contains("is gone", stale);
    }

    [Fact]
    public void Staleness_ExecutableRecordedButNoneSeenAndAlive_IsLive() =>
        Assert.Null(TargetLock.Staleness("4242", 5, Sshd, "", alive: true));

    [Fact]
    public void Staleness_NoExecutableRecordedButOneSeen_IsLive() =>
        Assert.Null(TargetLock.Staleness("4242", 5, "", Sshd, alive: true));

    // Can't signal it, but /proc shows the recorded executable: kept, by design (root can always signal, so for root
    // this doesn't happen; for another user it is another user's sshd that is still there)
    [Fact]
    public void Staleness_NotSignallableButProcShowsTheRecordedExecutable_IsLive() =>
        Assert.Null(TargetLock.Staleness("4242", 5, Sshd, Sshd, alive: false));

    // no holder: a lock still being written gets 10 seconds

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(10)]
    public void Staleness_NoHolderUpToTenSeconds_IsLive(long age) =>
        Assert.Null(TargetLock.Staleness("", age, "", "", alive: false));

    [Theory]
    [InlineData(11)]
    [InlineData(901)]
    [InlineData(-1)]
    public void Staleness_NoHolderOlderOrOfUnknownAge_IsStaleSayingSo(long age) =>
        Assert.Equal("it names no holder", TargetLock.Staleness("", age, "", "", alive: false));
}
