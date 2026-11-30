using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The shared bounded exit wait (#1516, PIL1511:R2.3) over its seam: a fake exit task, a fake clock and a kill counter, no real process.</summary>
public sealed class ProcessExitTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Max = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnExitInTimeReturnsTrueAndKillsNothing()
    {
        var time = new TimerTime(Start);
        var kills = 0;

        var exited = await ProcessContainment.WaitBoundedAsync(_ => Task.CompletedTask, () => kills++, Max, time, Ct);

        exited.ShouldBeTrue();
        kills.ShouldBe(0);
    }

    [Fact]
    public async Task ADeadlinePassedKillsOnceAndReportsTheTimeout()
    {
        var time = new TimerTime(Start);
        var kills = 0;
        var seen = CancellationToken.None;

        var wait = ProcessContainment.WaitBoundedAsync(token =>
        {
            seen = token;
            return Task.Delay(Timeout.Infinite, token);
        }, () => kills++, Max, time, Ct);
        await time.WhenWaiting(1);
        wait.IsCompleted.ShouldBeFalse();
        time.Advance(Max);

        (await wait).ShouldBeFalse();
        kills.ShouldBe(1);
        // The exit wait is let go, so a timed-out wait holds no handle registration.
        seen.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task ACallerCancelThrowsAndKills()
    {
        var time = new TimerTime(Start);
        var kills = 0;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var wait = ProcessContainment.WaitBoundedAsync(token => Task.Delay(Timeout.Infinite, token), () => kills++, Max, time, cancel.Token);
        await time.WhenWaiting(1);
        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => wait);
        kills.ShouldBe(1);
    }

    [Fact]
    public async Task AnExitJustBeforeTheDeadlineIsAnExit()
    {
        var time = new TimerTime(Start);
        var kills = 0;
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var wait = ProcessContainment.WaitBoundedAsync(_ => exit.Task, () => kills++, Max, time, Ct);
        await time.WhenWaiting(1);
        time.Advance(Max - TimeSpan.FromSeconds(1));
        exit.SetResult();

        (await wait).ShouldBeTrue();
        kills.ShouldBe(0);
    }
}
