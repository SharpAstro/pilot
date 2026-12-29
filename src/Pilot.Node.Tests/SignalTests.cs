using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Signals: the digest twice a day, and a worker past its budget rung for until the budget is raised.</summary>
public sealed class SignalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 10, 20, 7, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;

    public SignalTests() => _state = new NodeState(new InMemoryJournal(), _time);

    private static FlightRow Flight(string code, FlightState state, DateTimeOffset? landedAt = null, string[]? connections = null) => new FlightRow
    {
        Code = code,
        Repo = "tianwen",
        RepoPath = "/r/tianwen",
        Issue = 1,
        Title = "Planets " + code,
        Worktree = "/r/tianwen/.claude/worktrees/" + code.ToLowerInvariant(),
        Branch = "flight/" + code.ToLowerInvariant(),
        Base = "origin/main",
        State = state,
        Connections = connections ?? [],
        CreatedAt = Start.AddDays(-1),
        LandedAt = landedAt,
    };

    [Theory]
    [InlineData("07:59", "08:00", true)]
    [InlineData("08:00", "08:01", false)]
    [InlineData("08:01", "17:59", false)]
    [InlineData("17:59", "18:30", true)]
    public void ADigestIsDueWhenEightOrSixPassed(string from, string to, bool due)
    {
        var digest = new Digest(_state, _time);
        var day = new DateTimeOffset(2026, 10, 20, 0, 0, 0, TimeSpan.Zero);

        digest.Due(day + TimeSpan.Parse(from), day + TimeSpan.Parse(to)).ShouldBe(due);
    }

    [Fact]
    public void TheDigestTimesAreLocal()
    {
        _time.Zone = TimeZoneInfo.CreateCustomTimeZone("plus2", TimeSpan.FromHours(2), "plus2", "plus2");
        var digest = new Digest(_state, _time);
        var day = new DateTimeOffset(2026, 10, 20, 0, 0, 0, TimeSpan.Zero);

        // 08:00 at +2 is 06:00 UTC.
        digest.Due(day.AddHours(5.9), day.AddHours(6)).ShouldBeTrue();
        digest.Due(day.AddHours(7.9), day.AddHours(8.1)).ShouldBeFalse();
    }

    [Fact]
    public void TheDigestOpensWithGoneStaleAndCountsItInTheTitle()
    {
        _state.PutFlight(Flight("TIA3", FlightState.Flying));
        _state.PutLeg(new LegRow { Flight = "TIA3", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });

        var (title, detail) = new Digest(_state, _time).Compose(Start.AddHours(-12), Start);

        title.ShouldContain("1 gone stale");
        var lines = detail.Split(Environment.NewLine);
        lines[0].ShouldBe("Gone stale:");
        lines[1].ShouldStartWith("- TIA3, open 1 d 0 h: no progress for 1 d 0 h, waiting on leg parser flying. Next: ");
        lines[1].ShouldContain("\"07:00 flight created");
        lines[2].ShouldBe("Landed: none.");
    }

    [Fact]
    public void TheDigestHasNoGoneStaleSectionWhenEverythingIsFresh()
    {
        _state.PutFlight(Flight("TIA3", FlightState.Flying) with { CreatedAt = Start.AddHours(-1) });

        var (title, detail) = new Digest(_state, _time).Compose(Start.AddHours(-12), Start);

        title.ShouldNotContain("stale");
        detail.ShouldNotContain("Gone stale");
        detail.ShouldStartWith("Landed:");
    }

    [Fact]
    public void TheDigestListsWhatLandedWhatWasHandledAndWhatIsParkedAndReplacesTheLastOne()
    {
        _state.PutFlight(Flight("TIA1", FlightState.Landed, landedAt: Start.AddHours(-1)));
        _state.PutFlight(Flight("TIA2", FlightState.Held, connections: ["TIA3"]));
        _state.PutFlight(Flight("TIA3", FlightState.Flying));
        _state.PutLeg(new LegRow { Flight = "TIA3", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Failed, Report = "the API is down\nmore" });
        _state.RaiseCard(CardBin.Handled, "worker-nudged", "flight/TIA3/parser", "TIA3/parser's worker went idle; nudged (1 of 2)");
        _state.RaiseCard(CardBin.Ring, "leg-failed", "flight/TIA3/parser", "TIA3/parser failed");
        var digest = new Digest(_state, _time) { Bounds = () => new StaleBounds { FlightHours = 9999, CardHours = 9999 } };

        var first = digest.Raise(_time.GetUtcNow());

        (first.Bin, first.Kind, first.Subject).ShouldBe((CardBin.ForYou, Digest.Kind, "node"));
        first.Title.ShouldBe("Digest: 1 landed, 1 at the gate · 1 on layover, 1 card open");
        // The golden card (#797): a card only to be read says so, with the one button that closes it.
        first.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([("Mark it read", Verbs.Dismiss)]);
        // The parked line of a flight waiting for another says its place in the Flights header's words, then what it waits for (#1891).
        var lines = first.Detail.ShouldNotBeNull().Split(Environment.NewLine);
        lines.Where(l => !l.StartsWith("- TIA2 ", StringComparison.Ordinal)).ShouldBe(
        [
            "Landed:",
            "- TIA1: Planets TIA1",
            "Handled:",
            "- TIA3/parser's worker went idle; nudged (1 of 2)",
            "Parked:",
            "- TIA3/parser failed: the API is down",
            "- TIA3c2 open: TIA3/parser failed",
        ]);
        lines.Single(l => l.StartsWith("- TIA2 ", StringComparison.Ordinal)).ShouldContain("waiting for TIA3");

        _time.Advance(TimeSpan.FromHours(10));
        var second = digest.Raise(_time.GetUtcNow());
        second.Title.ShouldBe("Digest: 0 landed, 1 at the gate · 1 on layover, 1 card open");
        _state.Cards().Single(c => c.Id == first.Id).Outcome.ShouldBe("a newer digest");
    }

    // #2236: the title is only counts, so a dismissed digest would hold back every later one that counts the same for a day (#853).
    // Another kind's dismissal still holds: DismissedCardTests.ADismissalHoldsForADayAndTheSameCauseRaisedAfterItIsACardAgain.
    [Theory]
    [InlineData("gui")]
    [InlineData("se1-watchtower")]
    public void ADismissedDigestDoesNotHoldBackTheNextWithTheSameTitle(string by)
    {
        var digest = new Digest(_state, _time);
        var first = digest.Raise(_time.GetUtcNow());
        _state.CloseCard(first.Id, "dismissed", by).ShouldBeTrue();
        _time.Advance(TimeSpan.FromHours(10));

        var second = digest.Raise(_time.GetUtcNow());

        second.Title.ShouldBe(first.Title);
        second.State.ShouldBe(CardState.Open);
        second.Id.ShouldNotBe(first.Id);
    }

    // #2236: 18:00 to 08:00 is 14 hours, and the node restarts in between.
    [Fact]
    public void ARestartKeepsTheWindowFromTheLastDigestCard()
    {
        _time.Advance(TimeSpan.FromHours(11));
        new Digest(_state, _time).Raise(_time.GetUtcNow());
        _time.Advance(TimeSpan.FromMinutes(30));
        _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/TIA9", "TIA9's PR was queued");
        _time.Advance(TimeSpan.FromHours(13.5));

        var next = new Digest(_state, _time).Raise(_time.GetUtcNow());

        next.Detail.ShouldNotBeNull().ShouldContain("- TIA9's PR was queued");
    }

    [Fact]
    public void WithNoEarlierDigestTheWindowIsTwelveHours()
    {
        _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/TIA9", "Thirteen hours old");
        _time.Advance(TimeSpan.FromHours(2));
        _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/TIA9", "Eleven hours old");
        _time.Advance(TimeSpan.FromHours(11));

        var detail = new Digest(_state, _time).Raise(_time.GetUtcNow()).Detail.ShouldNotBeNull();

        detail.ShouldContain("Eleven hours old");
        detail.ShouldNotContain("Thirteen hours old");
    }

    // The digest is composed at a moment before the card is stored: what is written in between is the next digest's.
    [Fact]
    public void ALineWrittenBetweenTheComposeMomentAndTheCardIsInTheNextDigest()
    {
        var digest = new Digest(_state, _time);
        var composedAt = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromMinutes(1));
        _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/TIA9", "Written in between");

        var first = digest.Raise(composedAt);
        _time.Advance(TimeSpan.FromHours(10));
        var second = digest.Raise(_time.GetUtcNow());

        first.Detail.ShouldNotBeNull().ShouldNotContain("Written in between");
        Digest.NewsItems(_state, first).ShouldBeEmpty();
        second.Detail.ShouldNotBeNull().ShouldContain("Written in between");
        Digest.NewsItems(_state, second).ShouldBe(["handled:Written in between"]);
    }

    [Fact]
    public async Task AWorkerPastItsBudgetRingsUntilTheBudgetIsRaised()
    {
        var root = Path.Combine(Path.GetTempPath(), "p2b-" + Guid.NewGuid().ToString("N")[..8]);
        _state.PutFlight(Flight("TIA3", FlightState.Flying));
        _state.PutLeg(new LegRow { Flight = "TIA3", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, Budget = 1_000_000, WorkerJob = "a1b2c3d4", StartedAt = Start });
        _state.PutSession(new SessionRow
        {
            Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = "se1-tia3-parser", Kind = SessionKind.Background, Cwd = "/w",
            Role = SessionRole.Worker, Flight = "TIA3", Leg = "parser", ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Working,
            SpendWeighted = 1_200_000, Budget = 1_000_000, StartedAt = Start,
        });
        var watch = new LegWatch(_state, (c, _) => Task.FromResult(_state.Complete(c, null)), _time);

        await watch.LookAsync(Ct);

        var card = _state.Cards(openOnly: true).ShouldHaveSingleItem();
        (card.Bin, card.Kind, card.Title).ShouldBe((CardBin.Ring, LegWatch.OverBudget, "TIA3/parser's worker has spent 1,200,000 of its 1,000,000 budget"));
        card.Detail.ShouldNotBeNull().ShouldContain("it keeps working until you choose");
        card.Choices.Select(c => (c.Label, c.Verb, c.Args.FirstOrDefault())).ShouldBe(
            [("Raise the budget", Verbs.ExtendBudget, "1500000"), (Verbs.RestartWorker, Verbs.GoAround, "the last worker spent 1,200,000 of a 1,000,000 budget")]);
        card.Summary.ShouldBe("The worker of TIA3/parser is past its budget but keeps working. Give it more room, or let it go and start another.");

        var git = new GitCli();
        var legs = new LegCommander(_state, new FakeWorkers(), new FakeChecks(), new FakeGitHub(), git, new Planes(git), new FlightCommander(_state, new Planes(git), _time),
            new NodeOptions(Path.Combine(root, "n.sock"), root, MachinePrefix: "SE1"), _time);
        Task<CommandResult> Extend(string tokens) =>
            legs.RunAsync(new CommandRequest { Verb = Verbs.ExtendBudget, Target = "flight/TIA3/parser", Args = [tokens], Who = "tests" }, Ct);

        (await Extend("900000")).Error.ShouldBe("TIA3/parser's budget is 1,000,000 already; an extension raises it");
        (await Extend("1500000")).Ok.ShouldBeTrue();

        _state.Legs("TIA3").Single().Budget.ShouldBe(1_500_000);
        _state.Cards(openOnly: true).ShouldBeEmpty();
        _state.Cards().Single().Outcome.ShouldBe("budget extended to 1,500,000 by tests");
    }
}
