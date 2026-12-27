using Microsoft.AspNetCore.Http;
using Pilot.Contracts;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A session is known by its process once it is listed. One that speaks before that is looked for (<see cref="SessionLooks"/>), so its first words count as its own.</summary>
public sealed class SessionLooksTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ManualTime _clock = new(new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task CallsThatComeTogetherShareALookAndItHoldsForSomeSeconds()
    {
        var looks = 0;
        var listed = new TaskCompletionSource();
        var sessions = new SessionLooks(_ => { looks++; return listed.Task; }, time: _clock);

        var first = sessions.ForAsync(7, Ct);
        var second = sessions.ForAsync(7, Ct);
        (first.IsCompleted, second.IsCompleted, looks).ShouldBe((false, false, 1));
        listed.SetResult();
        await first;
        await second;

        _clock.Advance(SessionLooks.Holds - TimeSpan.FromSeconds(1));
        await sessions.ForAsync(7, Ct);
        looks.ShouldBe(1);
        await sessions.ForAsync(8, Ct);
        looks.ShouldBe(2, "another process has a look of its own");
        _clock.Advance(TimeSpan.FromSeconds(1));
        await sessions.ForAsync(7, Ct);
        looks.ShouldBe(3);
    }

    [Fact]
    public async Task ALookThatFailsLeavesTheProcessUnknown() =>
        await Should.NotThrowAsync(() => new SessionLooks(_ => throw new InvalidOperationException("claude is not to be had"), time: _clock).ForAsync(7, Ct));

    /// <summary>A leg's worker ticks its first step before the node has listed it.</summary>
    [Fact]
    public async Task ASessionThatIsNotListedYetIsLookedForAndSpeaksUnderItsName()
    {
        const int caller = 100, claude = 102;
        var start = _clock.GetUtcNow();
        var table = new FakeProcessTable()
            .Add(caller, 101, "pilot.exe", start, "pilot check 1")
            .Add(101, claude, "bash.exe", start, "bash -c \"source /c/x.sh && eval 'pilot check 1'\"")
            .Add(claude, 1, "claude.exe", start.AddMinutes(-1), "claude.exe --session-id x");
        List<(int, string)> sessions = [];
        var looks = 0;
        CallerChain On(Action look) => new(table)
        {
            PeerOf = _ => caller, Self = 1, CanLook = true, Sessions = () => sessions, IsSessions = name => name == "se1-tia1-parser",
            Looks = new SessionLooks(_ => { looks++; look(); return Task.CompletedTask; }, time: _clock),
        };
        var check = new CommandRequest { Verb = Verbs.Check, Target = "flight/TIA1/parser", Args = ["1"], Who = "se1-tia1-parser", Agent = true };

        // One that the look does not find either is somebody in its name.
        var seen = await On(() => { }).AsSeenAsync(check, new DefaultHttpContext(), Ct);
        (seen.Unseen, seen.NameNotSeen, looks).ShouldBe((true, true, 1));

        seen = await On(() => sessions.Add((claude, "se1-tia1-parser"))).AsSeenAsync(check, new DefaultHttpContext(), Ct);
        (seen.Who, seen.IsItsOwn, looks).ShouldBe(("se1-tia1-parser", true, 2));

        // A session that is listed, and a program that is no Claude Code, ask for no look.
        await On(() => { }).AsSeenAsync(check, new DefaultHttpContext(), Ct);
        table.Remove(claude);
        (await On(() => { }).AsSeenAsync(check, new DefaultHttpContext(), Ct)).NameNotSeen.ShouldBeTrue();
        looks.ShouldBe(2);
    }
}
