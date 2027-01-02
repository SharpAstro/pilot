using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Pilot.Node.Updates;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1701: a digest can say what its news items are, keyed by what they are about, so a digest that only repeats what was decided has none.
/// Routine Handled kinds and the whole Autopilot part are never items.
/// </summary>
public sealed class DigestNewsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly Digest _digest;

    public DigestNewsTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _digest = new Digest(_state, _time) { Autopilot = () => true };
    }

    private CardRow Raise() => _digest.Raise(_time.GetUtcNow());

    private IReadOnlyList<string> News(CardRow card) => Digest.NewsItems(_state, card);

    private FlightRow Flight(string code, FlightState state, DateTimeOffset? landedAt = null, FlightOnHold? hold = null)
    {
        var flight = new FlightRow
        {
            Code = code, Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Branch = $"flight/{code}", Worktree = $"/r/pilot/{code}", Base = "origin/main",
            State = state, CreatedAt = Start.AddDays(-5), LandedAt = landedAt, OnHold = hold, Title = $"Work of {code}",
        };
        _state.PutFlight(flight);
        return flight;
    }

    [Fact]
    public void RoutineHandledKindsAndTheAutopilotPartAreNoItems()
    {
        foreach (var kind in Digest.RoutineHandledKinds)
        {
            _state.RaiseCard(CardBin.Handled, kind, Verbs.NodeTarget, $"A routine line of {kind}", "detail");
        }
        _state.RecordDecision("flight/PIL1", "investigation", "what?", ["action"], "action", "de1-investigate-pil1", Investigator.By, "sent a go-around");
        _state.RecordDecision("flight/PIL3", DecisionKinds.GoAround, "go around?", ["go-around"], "go-around", "watchtower", DecisionByKinds.Watchtower, "stalled");
        _digest.Ledger = new Pilot.Node.Sessions.SpendLedger();

        var card = Raise();

        card.Detail.ShouldNotBeNull().ShouldContain("  Did:");
        card.Detail.ShouldNotBeNull().ShouldContain("Investigator spend");
        card.Detail.ShouldNotBeNull().ShouldContain("A routine line of investigation");
        News(card).ShouldBeEmpty();
    }

    [Fact]
    public void AHandledLineOutsideTheRoutineSetIsAnItemByTitleEvenPastTheCap()
    {
        _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/PIL9", "PIL9's PR #9 was queued", "detail");
        for (var i = 1; i <= 10; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            _state.RaiseCard(CardBin.Handled, "line", $"flight/PIL{i}", $"Line {i}", "detail");
        }
        _time.Advance(TimeSpan.FromMinutes(1));
        _state.RaiseCard(CardBin.Handled, "line", "flight/PIL11", "Line 11", "detail");

        var card = Raise();

        card.Detail.ShouldNotBeNull().ShouldContain("- and 4 more (pilot cards --all)");
        card.Detail.ShouldNotBeNull().ShouldNotContain("- Line 11");
        var news = News(card);
        news.ShouldContain("handled:PIL9's PR #9 was queued");
        news.ShouldContain("handled:Line 11");
        news.Count.ShouldBe(12);
    }

    [Fact]
    public void ALandedFlightAParkedCardAHeldFlightAndAFailedLegAreItems()
    {
        Flight("PIL4", FlightState.Landed, landedAt: Start.AddHours(-1));
        Flight("PIL5", FlightState.Held);
        Flight("PIL6", FlightState.Flying);
        _state.PutLeg(new LegRow { Flight = "PIL6", Name = "digest-items", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Failed, Report = "broke" });
        var open = _state.RaiseCard(CardBin.ForYou, "ring", "flight/PIL6", "PIL6 needs a look", "detail");

        var news = News(Raise());

        news.ShouldContain("landed:PIL4");
        news.ShouldContain("held:PIL5");
        news.ShouldContain("failed:PIL6/digest-items");
        news.ShouldContain($"card:{open.Id}");
    }

    [Fact]
    public void AFlightOnHoldIsAnItemOfItsOwnKind()
    {
        Flight("PIL7", FlightState.Flying, hold: new FlightOnHold { By = "the owner", Reason = "wait for the release", Since = Start.AddHours(-2) });

        News(Raise()).ShouldContain("hold:PIL7");
    }

    [Fact]
    public void AnArchiveHeldLineIsAnItem()
    {
        _state.RaiseCard(CardBin.Handled, FlightArchiveSweep.HeldKind, "flight/PIL8", "PIL8 is kept: its branch holds commits past the merge", "detail");

        News(Raise()).ShouldContain("handled:PIL8 is kept: its branch holds commits past the merge");
    }

    [Fact]
    public void TheSameParkedOrStaleSubjectKeepsItsKeyThoughItsAgeChanged()
    {
        Flight("PIL5", FlightState.Held);
        Flight("PIL10", FlightState.Flying, hold: new FlightOnHold { By = "the owner", Reason = "wait", Since = Start.AddDays(-3) });
        var open = _state.RaiseCard(CardBin.ForYou, "ring", "flight/PIL5", "PIL5 needs a look", "detail");

        var first = Raise();
        _time.Advance(TimeSpan.FromHours(9));
        var second = Raise();

        first.Detail.ShouldNotBe(second.Detail);
        var before = News(first);
        before.ShouldContain($"card:{open.Id}");
        before.ShouldContain("held:PIL5");
        before.ShouldContain("hold:PIL10");
        News(second).ShouldBe(before);
    }

    [Fact]
    public void ANodeRanLineAskedByAnInvestigatorIsNoItemButOneAskedBySomeoneElseIs()
    {
        _state.RaiseCard(CardBin.Handled, CardKinds.NodeRan, "flight/PIL395", "The node did for de1-investigate-digest: went around PIL395", "detail", askedBy: "de1-investigate-digest");
        _state.RaiseCard(CardBin.Handled, CardKinds.NodeRan, "flight/PIL7", "The node did for watchtower: re-reviewed PR #7", "detail", askedBy: "watchtower");

        var news = News(Raise());

        news.ShouldBe(["handled:The node did for watchtower: re-reviewed PR #7"]);
    }

    [Fact]
    public void AFollowUpLineThatChangesOnlyInItsCountsKeepsItsKey()
    {
        _state.PutFollowUps(new FollowUpsRow { Repos = [new FollowUpRepoRow { Repo = "SharpAstro/pilot", Open = 3, NoFlight = [11, 12] }] });
        var first = News(Raise());
        _time.Advance(TimeSpan.FromHours(1));
        _state.PutFollowUps(new FollowUpsRow { Repos = [new FollowUpRepoRow { Repo = "SharpAstro/pilot", Open = 2, NoFlight = [12] }] });

        var second = News(Raise());

        first.ShouldBe(["follow-up:SharpAstro/pilot"]);
        second.ShouldBe(first);
    }

    [Fact]
    public void AStaleLegsLineSaysItsRoundsAndIsKeyedDespiteTheCommaAfterStale()
    {
        Flight("PIL6", FlightState.Flying);
        _state.PutLeg(new LegRow { Flight = "PIL6", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, StartedAt = Start });
        for (var round = 0; round < 2; round++)
        {
            _time.Advance(TimeSpan.FromHours(3));
            _state.PutLeg(_state.Legs("PIL6").Single() with { StartedAt = _time.GetUtcNow() });
        }
        _time.Advance(TimeSpan.FromHours(1));

        var card = Raise();

        card.Detail.ShouldNotBeNull().ShouldContain("in 3 rounds");
        News(card).ShouldContain("stale:PIL6/parser, stale");
    }

    [Fact]
    public void AStaleLineIsKeyedBySubjectAndWordEvenWhenItsSummaryNamesAnotherWord()
    {
        Flight("PIL5", FlightState.Held);

        var card = Raise();

        // The Stale part exists for a flight open 5 days; its key names the subject and the word that follows it.
        News(card).ShouldContain(k => k.StartsWith("stale:PIL5, ", StringComparison.Ordinal));
    }

    [Fact]
    public void AUsageHighLineIsNoItem()
    {
        // #2307: the title holds the percent, so every percent of a 5-hour window read as news.
        _state.RaiseCard(CardBin.Handled, UsageReader.HighKind, Verbs.NodeTarget, "5-hour usage is at 91%; it resets at 23:20", "detail");
        _state.RaiseCard(CardBin.Handled, UsageReader.HighKind, Verbs.NodeTarget, "5-hour usage now reads 92%; it resets at 23:20", "detail");

        News(Raise()).ShouldBeEmpty();
    }

    [Fact]
    public void ASuccessfulSelfUpdateIsNoItem()
    {
        // The title as NodeUpdater.InstallAsync writes it: both version numbers move with every release.
        _state.RaiseCard(CardBin.Handled, NodeUpdater.Kind, Verbs.NodeTarget, "pilot 2.3.1 -> 2.3.2, installed by the node; the node restarts", null);

        News(Raise()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(CardBin.ForYou, "pilot 2.3.2 could not be installed: the download failed")]
    [InlineData(CardBin.Ring, "pilot 2.3.2 is installed but the node did not restart")]
    public void AnOpenUpdateCardIsStillAnItem(CardBin bin, string title)
    {
        var open = _state.RaiseCard(bin, NodeUpdater.Kind, Verbs.NodeTarget, title, "detail");

        News(Raise()).ShouldBe([$"card:{open.Id}"]);
    }

    [Fact]
    public void ABranchesLineThatDeletedAndFailedNothingIsNoItemWhateverItKept()
    {
        _state.RaiseCard(CardBin.Handled, LandedBranchSweep.SummaryKind, "branches", "branches: deleted 0, kept 1: 1 repo-gone");
        _state.RaiseCard(CardBin.Handled, LandedBranchSweep.SummaryKind, "branches", "branches: deleted 0, 2 tried again next sweep: 2 read-failed, kept 3: 3 repo-gone");

        News(Raise()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("branches: deleted 2, kept 1: 1 repo-gone")]
    [InlineData("branches: deleted 10, kept 0")]
    [InlineData("branches: deleted 0, 1 push-failed, left until answered, kept 0")]
    [InlineData("branches: deleted 0, kept 4: 4 an error")]
    [InlineData("branches: deleted 0, 1 tried again next sweep: 1 local-delete-failed, kept 0")]
    public void ABranchesLineThatDeletedOrFailedSomethingIsAnItem(string title)
    {
        _state.RaiseCard(CardBin.Handled, LandedBranchSweep.SummaryKind, "branches", title);

        News(Raise()).ShouldBe([$"handled:{title}"]);
    }

    [Theory]
    [InlineData(CardBin.ForYou, DiskSweep.DiskLowKind, "node", "3 GB free")]
    [InlineData(CardBin.Ring, Watchtower.Down, "watchtower", "The watchtower could not be started")]
    public void ALowDiskAndAFailedWatchtowerStartAreStillItems(CardBin bin, string kind, string subject, string title)
    {
        var open = _state.RaiseCard(bin, kind, subject, title, "detail");

        News(Raise()).ShouldBe([$"card:{open.Id}"]);
    }

    // #2236: the text and the news read one window, also with a restart between two digests.
    [Fact]
    public void AfterARestartTheItemsAreTheHandledLinesTheDigestListed()
    {
        _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/PIL1", "Before the last digest");
        _time.Advance(TimeSpan.FromMinutes(1));
        Raise();
        _time.Advance(TimeSpan.FromMinutes(30));
        _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/PIL2", "In the evening");
        _time.Advance(TimeSpan.FromHours(13.5));
        _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/PIL3", "In the morning");

        var card = new Digest(_state, _time).Raise(_time.GetUtcNow());

        var listed = card.Detail.ShouldNotBeNull().Split('\n').Select(l => l.TrimEnd('\r'))
            .SkipWhile(l => l != "Handled:").Skip(1).TakeWhile(l => l.StartsWith("- ", StringComparison.Ordinal)).Select(l => $"handled:{l[2..]}").ToList();
        listed.ShouldBe(["handled:In the evening", "handled:In the morning"]);
        News(card).ShouldBe(listed);
    }

    [Fact]
    public void APushFailedBranchCardIsStillAnItem()
    {
        LandedBranchSweep.RaisePushFailedCard(_state, "repo/pilot", [new LandedBranchOutcome("PIL1", "flight/pil1", LandedBranchResult.Failed, LandedBranchGroups.PushFailed, "refused")]);
        var open = _state.Cards(openOnly: true).Single();

        News(Raise()).ShouldBe([$"card:{open.Id}"]);
    }
}
