using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What a choice that starts a paid session says it costs (#955): the last round of its leg, else the median of the role on legs of that size,
/// else no number; the model in a word; the flight's total; the week past 90 %. On a fake clock and an in-memory ledger.
/// </summary>
public sealed class ChoiceCostsTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-20T10:00:00Z");

    private const string Opus = "claude-opus-5-5";

    private readonly ManualTime _time = new(Start);
    private readonly SpendLedger _ledger;
    private readonly List<LegRow> _legs = [];

    public ChoiceCostsTests() => _ledger = new SpendLedger(null, _time);

    private ChoiceCosts Costs() => new(_ledger, new RoleModels(null), _time);

    private static LegRow Leg(string flight, string name, int steps = 2, int goArounds = 0, LegState state = LegState.Planned) => new()
    {
        Flight = flight, Name = name, Order = 1, Goal = "g", DoneWhen = "d", State = state, Model = Opus, GoArounds = goArounds,
        Checklist = [.. Enumerable.Range(0, steps).Select(i => new CheckItem { Text = $"step {i}" })],
    };

    private static FlightRow Flight(string code) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "/r", Issue = 1, Branch = $"flight/{code}", Worktree = $"/r/{code}", Base = "main", State = FlightState.Flying, CreatedAt = Start,
    };

    // A worker's message of `output` output tokens: 100k of them is 500k weighted tokens, $2.00 on Opus 5.5.
    private void Spend(string session, string flight, string leg, int round, long output, string model = Opus, string role = "worker", string? message = null)
    {
        var usage = new MessageUsage(0, 0, 0, output);
        _ledger.Record(session, session, new SessionRoleInfo(SessionRole.Worker, flight, leg, null), role, round,
            [new SpendMessage(message ?? $"{session}-m", usage, Start, model, "high")], Start);
    }

    // A PR-target's flight: none, unless a test says PIL1 owns PR 7.
    private FlightRow? FlightOf(string target) => target.StartsWith("flight/", StringComparison.Ordinal) ? Flight(target.Split('/')[1]) : target == _ownedPr ? Flight("PIL1") : null;

    private string? _ownedPr;

    // A session of a role that flies no flight: a PR's reviewer or fixer, a watchtower.
    private void SpendAlone(string session, string role, long output) =>
        _ledger.Record(session, session, SessionRoleInfo.AdHoc, role, 0, [new SpendMessage($"{session}-m", new MessageUsage(0, 0, 0, output), Start, Opus, "high")], Start);

    private ChoiceCosts.Facts Facts(UsageRow? usage = null) =>
        new(FlightOf, code => [.. _legs.Where(l => l.Flight == code)], usage);

    private static CardChoice Redo(string flight, string leg) => new() { Label = "Redo it", Verb = Verbs.GoAround, Target = Verbs.LegTarget(flight, leg) };

    private string? Line(ChoiceCosts costs, CardChoice choice, UsageRow? usage = null)
    {
        costs.Refresh(_legs.ForEach);
        return costs.Line(choice, "worker-ended", Facts(usage));
    }

    private static UsageRow Week(double percent, DateTimeOffset read) => new() { ReadAt = read, SevenDay = new UsageWindow { UsedPercent = percent, ResetsAt = Start.AddDays(2) } };

    [Fact]
    public void ARedoShowsTheTokensAndDollarsOfTheLastRoundOfItsLeg()
    {
        _legs.Add(Leg("PIL1", "parser", goArounds: 1));
        Spend("s0", "PIL1", "parser", round: 0, output: 300_000);
        Spend("s1", "PIL1", "parser", round: 1, output: 100_000);

        var line = Line(Costs(), Redo("PIL1", "parser"));

        line.ShouldNotBeNull().ShouldStartWith("About 100k tokens (~$2.00) on Opus, like its last run.");
    }

    [Fact]
    public void TheFlightTotalSoFarIsNamedInDollars()
    {
        _legs.Add(Leg("PIL1", "parser"));
        Spend("s0", "PIL1", "parser", round: 0, output: 100_000);
        Spend("r0", "PIL1", "parser", round: 0, output: 200_000, role: "reviewer");

        Line(Costs(), Redo("PIL1", "parser")).ShouldNotBeNull().ShouldContain("PIL1 has used $6.00 so far.");
    }

    [Fact]
    public void WithNoRunOfItsOwnTheMedianOfTheRoleOnLegsOfThatSizeIsShown()
    {
        // Three small legs flew before, on other flights: 100k, 200k and 300k tokens. A fourth small leg has none of its own.
        foreach (var (flight, tokens) in new[] { ("PIL1", 100_000L), ("PIL2", 200_000L), ("PIL3", 300_000L) })
        {
            _legs.Add(Leg(flight, "a", steps: 2));
            Spend($"s-{flight}", flight, "a", round: 0, output: tokens);
        }
        _legs.Add(Leg("PIL4", "new", steps: 3));

        var line = Line(Costs(), Redo("PIL4", "new"));

        line.ShouldNotBeNull().ShouldStartWith("About 200k tokens (~$4.00) on Opus, the median of earlier worker runs on legs this size.");
        line.ShouldNotContain("PIL4 has used", Case.Sensitive, "the flight has spent nothing yet");
    }

    [Fact]
    public void WithFewerThanThreeRunsOfThatSizeTheRoleAsAWholeIsUsed()
    {
        // Two small legs and three large ones: a small leg has too few of its own size, so the median is over all five (the middle one, 300k).
        foreach (var (flight, steps, tokens) in new[] { ("PIL1", 2, 100_000L), ("PIL2", 2, 200_000L), ("PIL3", 9, 300_000L), ("PIL5", 9, 400_000L), ("PIL6", 9, 500_000L) })
        {
            _legs.Add(Leg(flight, "a", steps));
            Spend($"s-{flight}", flight, "a", round: 0, output: tokens);
        }
        _legs.Add(Leg("PIL4", "new", steps: 2));

        var line = Line(Costs(), Redo("PIL4", "new"));

        line.ShouldNotBeNull().ShouldStartWith("About 300k tokens (~$6.00) on Opus, the median of earlier worker runs.");
        line.ShouldNotContain("legs this size");
    }

    [Fact]
    public void WithNoHistoryAtAllItSaysThereIsNoEarlierRunAndShowsNoNumber()
    {
        _legs.Add(Leg("PIL1", "parser"));

        var line = Line(Costs(), Redo("PIL1", "parser"));

        line.ShouldBe("No earlier run to go by, so no cost is shown.");
    }

    [Fact]
    public void PastNinetyPercentOfTheWeekTheShareSpentIsAdded()
    {
        _legs.Add(Leg("PIL1", "parser"));
        Spend("s0", "PIL1", "parser", round: 0, output: 100_000);
        var costs = Costs();

        Line(costs, Redo("PIL1", "parser"), Week(99.4, _time.GetUtcNow())).ShouldNotBeNull().ShouldEndWith("The week is 99 % spent.");
        Line(costs, Redo("PIL1", "parser"), Week(90, _time.GetUtcNow())).ShouldNotBeNull().ShouldNotContain("The week");
        Line(costs, Redo("PIL1", "parser"), Week(60, _time.GetUtcNow())).ShouldNotBeNull().ShouldNotContain("The week");
    }

    [Fact]
    public void FiguresOlderThanThePlansFreshnessSayNothingOfTheWeek()
    {
        _legs.Add(Leg("PIL1", "parser"));
        Spend("s0", "PIL1", "parser", round: 0, output: 100_000);
        var read = _time.GetUtcNow();
        _time.Advance(ReviewPlan.FreshFor + TimeSpan.FromMinutes(1));

        Line(Costs(), Redo("PIL1", "parser"), Week(99, read)).ShouldNotBeNull().ShouldNotContain("The week");
    }

    [Fact]
    public void AModelWithNoPriceGivesTokensAndNoDollars()
    {
        _legs.Add(Leg("PIL1", "parser") with { Model = "claude-mystery-9" });
        Spend("s0", "PIL1", "parser", round: 0, output: 100_000, model: "claude-mystery-9");

        var line = Line(Costs(), Redo("PIL1", "parser"));

        line.ShouldNotBeNull().ShouldStartWith("About 100k tokens, like its last run.");
        line.ShouldNotContain("$");
        line.ShouldContain("PIL1 has used 100k tokens so far.");
    }

    [Fact]
    public void ADifferentModelThanTheLastRunIsNamedWithTheOldOne()
    {
        _legs.Add(Leg("PIL1", "parser") with { Model = "opus" });
        Spend("s0", "PIL1", "parser", round: 0, output: 100_000, model: "claude-sonnet-5-5");

        Line(Costs(), Redo("PIL1", "parser")).ShouldNotBeNull().ShouldStartWith("About 100k tokens (~$2.00) on Opus, going by its last run on Sonnet.");
    }

    [Fact]
    public void AChoiceThatStartsNoPaidSessionHasNoCost()
    {
        _legs.Add(Leg("PIL1", "parser"));
        Spend("s0", "PIL1", "parser", round: 0, output: 100_000);
        var merge = new CardChoice { Label = "Merge it", Verb = Verbs.Merge, Target = "flight/PIL1" };

        Line(Costs(), merge).ShouldBeNull();
    }

    [Theory]
    [InlineData(Verbs.ReviewPr, "reviewer", "reviews")]
    [InlineData(Verbs.FixPr, "fixer", "fixer runs")]
    [InlineData(Verbs.RestartWatchtower, "watchtower", "watchtower runs")]
    [InlineData(Verbs.StartWatchtower, "watchtower", "watchtower runs")]
    public void TheMedianOfARoleCountsItsSessionsThatFlyNoFlight(string verb, string role, string words)
    {
        SpendAlone("a", role, 100_000);
        SpendAlone("b", role, 200_000);
        SpendAlone("c", role, 300_000);

        var line = Line(Costs(), new CardChoice { Label = "Start it", Verb = verb, Target = "pr/SharpAstro/pilot#7" });

        line.ShouldNotBeNull().ShouldStartWith("About 200k tokens (~$");
        line.ShouldEndWith($"the median of earlier {words}.");
    }

    [Theory]
    [InlineData(Verbs.FixPr, "pr/SharpAstro/pilot#7")]
    [InlineData(Verbs.AllowRound, "flight/PIL1")]
    public void ARedoOfAFlightsLastLegIsPricedFromThatLegsLastRunWithTheFlightsTotal(string verb, string target)
    {
        _ownedPr = "pr/SharpAstro/pilot#7";
        _legs.Add(Leg("PIL1", "first") with { Order = 1 });
        _legs.Add(Leg("PIL1", "last", state: LegState.Done) with { Order = 2 });
        Spend("s0", "PIL1", "first", round: 0, output: 300_000);
        Spend("s1", "PIL1", "last", round: 0, output: 100_000);
        SpendAlone("f", "fixer", 900_000);

        var line = Line(Costs(), new CardChoice { Label = "Redo it", Verb = verb, Target = target });

        line.ShouldBe("About 100k tokens (~$2.00) on Opus, like its last run. PIL1 has used $8.00 so far.");
    }

    [Fact]
    public void TheChoicesArgsSayWhetherItStartsAPaidSession()
    {
        SpendAlone("f", "fixer", 100_000);
        Spend("r", "PIL1", "a", round: 0, output: 100_000, role: "reviewer");
        var costs = Costs();

        Line(costs, new CardChoice { Label = "Pass with notes", Verb = Verbs.Review, Target = "flight/PIL1", Args = ["pass"] }).ShouldBeNull();
        Line(costs, new CardChoice { Label = "Land it without the notes", Verb = Verbs.Clear, Target = "flight/PIL1" }).ShouldBeNull();
        Line(costs, new CardChoice { Label = "Keep as a patch", Verb = Verbs.KeepFixPatch, Target = "pr/SharpAstro/pilot#7" }).ShouldBeNull();
        Line(costs, new CardChoice { Label = "Hand to a new fixer", Verb = Verbs.KeepFixPatch, Target = "pr/SharpAstro/pilot#7", Args = [PrReviews.HandOnArg] }).ShouldNotBeNull().ShouldStartWith("About 100k tokens");
    }

    [Fact]
    public void TheStateFindsTheFlightThatOwnsThePrSoItsCardSaysTheLastLegFliesAgain()
    {
        var state = new NodeState(new InMemoryJournal(), _time);
        state.PutFlight(Flight("PIL1") with { PullRequest = 7, PullRequestUrl = "https://github.com/SharpAstro/pilot/pull/7" });
        CardChoice Fix(int pr) => new() { Label = "Redo the last leg", Verb = Verbs.FixPr, Target = Verbs.PrTarget("SharpAstro/pilot", pr) };

        string? Said(int pr) => state.RaiseCard(CardBin.ForYou, "pr-fix-failed", Verbs.PrTarget("SharpAstro/pilot", pr), "It could not start", "detail", [Fix(pr)]).Choices.Single().Consequence;

        Said(7).ShouldNotBeNull().ShouldContain("no fixer starts");
        Said(77).ShouldNotBeNull().ShouldStartWith("Starts a fixer");
    }

    [Fact]
    public void BeforeTheFirstRefreshThereIsNoLine()
    {
        Costs().Line(Redo("PIL1", "parser"), "worker-ended", Facts()).ShouldBeNull();
    }

    [Theory]
    [InlineData(950, "950")]
    [InlineData(183_400, "180k")]
    [InlineData(1_834_000, "1.8M")]
    [InlineData(999_600, "1M")]
    [InlineData(12, "12")]
    public void TokensAreRoundedToTwoDigits(long tokens, string text) => ChoiceCosts.Tokens(tokens).ShouldBe(text);

    [Theory]
    [InlineData(2.4, "$2.40")]
    [InlineData(2.449, "$2.40")]
    [InlineData(11.3, "$11")]
    [InlineData(1234, "$1200")]
    [InlineData(0.047, "$0.05")]
    public void DollarsAreRoundedToTwoDigits(double dollars, string text) => ChoiceCosts.Money((decimal)dollars).ShouldBe(text);

    [Fact]
    public void ABurstOfMessagesThatLeavesTheTextAlonePublishesNoCardEvent()
    {
        var state = new NodeState(new InMemoryJournal(), _time);
        var costs = Costs();
        state.Costs = costs;
        state.PutFlight(Flight("PIL1"));
        state.PutLeg(Leg("PIL1", "parser", state: LegState.Done));
        _legs.Add(Leg("PIL1", "parser"));
        Spend("s0", "PIL1", "parser", round: 0, output: 100_000, message: "m0");
        state.RefreshChoiceCosts();
        var card = state.RaiseCard(CardBin.ForYou, "worker-ended", "flight/PIL1/parser", "It ended", "detail", [Redo("PIL1", "parser")]);
        var first = state.Cards().Single(c => c.Id == card.Id).Choices.Single().Cost;
        first.ShouldNotBeNull().ShouldStartWith("About 100k tokens (~$2.00) on Opus");

        // Thirty more messages of 10 tokens each move the sum by 300 tokens: the rounded text is the same, so nothing is written.
        var seq = state.Seq;
        for (var i = 0; i < 30; i++)
        {
            Spend("s0", "PIL1", "parser", round: 0, output: 10, message: $"burst-{i}");
            state.RefreshChoiceCosts();
        }

        state.Seq.ShouldBe(seq);
        state.Cards().Single(c => c.Id == card.Id).Choices.Single().Cost.ShouldBe(first);

        // A message that moves the rounded text is written once.
        Spend("s0", "PIL1", "parser", round: 0, output: 100_000, message: "big");
        state.RefreshChoiceCosts();

        state.Seq.ShouldBe(seq + 1);
        state.Cards().Single(c => c.Id == card.Id).Choices.Single().Cost.ShouldNotBeNull().ShouldStartWith("About 200k tokens (~$4.00) on Opus");
    }

    [Fact]
    public void ARereadOfTheLedgerThatChangedNothingDoesNotRebuildTheIndex()
    {
        _legs.Add(Leg("PIL1", "parser"));
        Spend("s0", "PIL1", "parser", round: 0, output: 100_000);
        var costs = Costs();

        costs.Refresh(_legs.ForEach).ShouldBeTrue();
        costs.Refresh(_legs.ForEach).ShouldBeFalse();
        // The same message again with the same usage is no change; one that grew is.
        Spend("s0", "PIL1", "parser", round: 0, output: 100_000);
        costs.Refresh(_legs.ForEach).ShouldBeFalse();
        Spend("s0", "PIL1", "parser", round: 0, output: 100_001);
        costs.Refresh(_legs.ForEach).ShouldBeTrue();
    }

    [Fact]
    public void ARefreshOverThousandsOfSessionsKeepsItsTablesAndMakesNoNewOnes()
    {
        for (var i = 0; i < 6000; i++)
        {
            var flight = "PIL" + (i / 6).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Spend($"s{i}", flight, "leg" + (i % 3).ToString(System.Globalization.CultureInfo.InvariantCulture), round: i % 2, output: 1000 + i);
        }
        _legs.Add(Leg("PIL7", "leg1", steps: 2));
        var costs = Costs();
        // Twice: the index that is read and the one that is filled next each get their size once.
        for (var i = 0; i < 2; i++)
        {
            Spend("s0", "PIL0", "leg0", round: 0, output: 5000 + i);
            costs.Refresh(_legs.ForEach).ShouldBeTrue();
        }
        Spend("s0", "PIL0", "leg0", round: 0, output: 6000);

        var before = GC.GetAllocatedBytesForCurrentThread();
        costs.Refresh(_legs.ForEach).ShouldBeTrue();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // It was over 5 MB for these, every few seconds of a busy node.
        allocated.ShouldBeLessThan(64 * 1024);
        costs.Line(Redo("PIL7", "leg1"), "worker-ended", Facts()).ShouldNotBeNull().ShouldContain("like its last run.");
    }

    [Fact]
    public void TheNodesRefreshReadsItsLegsWithNoCopyOfThem()
    {
        var state = new NodeState(new InMemoryJournal(), _time);
        var costs = Costs();
        for (var i = 0; i < 1200; i++)
        {
            state.PutLeg(Leg("PIL" + (i / 6).ToString(System.Globalization.CultureInfo.InvariantCulture), "leg" + (i % 6).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        // Twice, as above: each of the two indexes gets its size once.
        for (var i = 0; i < 2; i++)
        {
            Spend("s0", "PIL0", "leg0", round: 0, output: 5000 + i);
            costs.Refresh(state.EachLeg).ShouldBeTrue();
        }
        Spend("s0", "PIL0", "leg0", round: 0, output: 6000);

        var before = GC.GetAllocatedBytesForCurrentThread();
        costs.Refresh(state.EachLeg).ShouldBeTrue();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // A sorted copy of these legs alone is 9 kB of references, before the sort's own buffers.
        allocated.ShouldBeLessThan(8 * 1024);
    }

    [Fact]
    public void ARefreshForgetsWhatTheIndexBeforeItSaid()
    {
        _legs.Add(Leg("PIL1", "parser", steps: 2));
        Spend("s0", "PIL1", "parser", round: 0, output: 100_000);
        var costs = Costs();
        Line(costs, Redo("PIL1", "parser")).ShouldNotBeNull().ShouldContain("PIL1 has used $2.00 so far.");

        // Each refresh fills the table the one before last left, so three of them would show a figure that was added up twice.
        foreach (var output in new[] { 200_000, 300_000, 400_000 })
        {
            Spend("s0", "PIL1", "parser", round: 0, output: output);
            var line = Line(costs, Redo("PIL1", "parser")).ShouldNotBeNull();
            line.ShouldStartWith($"About {output / 1000}k tokens");
            line.ShouldContain($"PIL1 has used ${output / 50_000}.00 so far.");
        }
    }

    [Fact]
    public void ThePlainAndMarkdownCardsAndTheChatBlockPrintTheCostAfterTheConsequence()
    {
        var choice = Redo("PIL1", "parser") with { Consequence = "Stops the worker and flies the leg again.", Cost = "About 100k tokens (~$2.00) on Opus, like its last run." };
        var card = new CardRow { Id = "c1", Bin = CardBin.ForYou, Kind = "worker-ended", Subject = "flight/PIL1/parser", Title = "It ended", At = DateTimeOffset.UnixEpoch, State = CardState.Open, Choices = [choice] };
        var snapshot = new SnapshotEvent { Seq = 1, At = DateTimeOffset.UnixEpoch, Stream = "s", Notes = [], Sessions = [], Cards = [card] };

        foreach (var text in new[] { PilotCommand.Cards(snapshot), CardsMarkdown.Build(snapshot), CardContext.Compose(card, "SE1", null, "words") })
        {
            var consequence = text.IndexOf("Stops the worker", StringComparison.Ordinal);
            var cost = text.IndexOf("About 100k tokens", StringComparison.Ordinal);
            consequence.ShouldBeGreaterThan(-1);
            cost.ShouldBeGreaterThan(consequence);
            text[consequence..cost].Count(c => c == '\n').ShouldBe(1, "the cost is on the line after the consequence");
        }
    }

    [Fact]
    public void TheCostIsLeftOffTheWireWhenUnsetAndRoundTripsWhenSet()
    {
        CardRow Card(CardChoice choice) => new() { Id = "c1", Bin = CardBin.ForYou, Kind = "worker-ended", Subject = "flight/PIL1/parser", Title = "It ended", At = DateTimeOffset.UnixEpoch, State = CardState.Open, Choices = [choice] };
        var bare = System.Text.Json.JsonSerializer.Serialize(Card(Redo("PIL1", "parser")), PilotJsonContext.Default.CardRow);
        bare.ShouldNotContain("cost", Case.Insensitive);
        var json = System.Text.Json.JsonSerializer.Serialize(Card(Redo("PIL1", "parser") with { Cost = "About 1k tokens." }), PilotJsonContext.Default.CardRow);
        System.Text.Json.JsonSerializer.Deserialize(json, PilotJsonContext.Default.CardRow)?.Choices.Single().Cost.ShouldBe("About 1k tokens.");
    }
}
