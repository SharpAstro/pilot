using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1285, the thinking tier: with the switch on, a find-the-cause task, a flight past its stale bound, a card bound for the ring and the
/// digest each start one investigator (Opus, its own range) with the evidence in its brief; a second trigger on the same subject joins it;
/// its one outcome is a Handled line and a decision by the investigator, and the node ends the session; a held card rings only on the
/// ring outcome, carrying what was tried; a per-day bound holds the rest. With the switch off every ring is as before. A fake launcher
/// and a manual clock: no real process.
/// </summary>
public sealed class InvestigatorTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 24, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly FailureLedger _failures = new();
    private readonly FakeWorkers _workers = new();
    private NodeSettings _settings = Set(new NodeSettings(), NodeSettings.AutopilotKey, "on");
    private readonly RoleModels _models;
    private readonly Investigator _investigator;

    public InvestigatorTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _models = new RoleModels(_settings);
        _investigator = new Investigator(_state, _workers, _models, new StartGate(_state, _time), _failures, _time)
        {
            Machine = "DE1",
            DefaultFolder = "C:/watchtower",
            Pilot = "pilot",
            RepoOf = code => code == "PIL1" ? "C:/r/pilot" : null,
        };
        _state.Investigations = _investigator;
    }

    private static NodeSettings Set(NodeSettings settings, string key, string value) => NodeSettings.With(settings, key, [value]).Settings.ShouldNotBeNull();

    private void Setting(string key, string value)
    {
        _settings = Set(_settings, key, value);
        _models.Apply(_settings);
    }

    private static FlightRow Flight(string code, TimeSpan age) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "C:/r/pilot", Issue = 1, Branch = $"flight/{code.ToLowerInvariant()}", Worktree = $"C:/r/pilot/.claude/worktrees/{code}",
        Base = "origin/main", State = FlightState.Flying, CreatedAt = Start - age,
    };

    private CardRow Card(string id) => _state.Cards().Single(c => c.Id == id);

    private CardRow RingBound(string subject = "flight/PIL1/node", string kind = "worker-idle") =>
        _state.RaiseCard(CardBin.Ring, kind, subject, "PIL1's worker is idle", "its session sat idle 40 m with the leg unfinished (job j962)",
            [new CardChoice { Label = "Nudge it", Verb = Verbs.Say, Target = "session/abc" }]);

    private InvestigationRun Run() => _investigator.Runs.ShouldHaveSingleItem();

    [Fact]
    public void TheRoleIsOpusByDefaultWithItsOwnRangeAndASettingChangesIt()
    {
        RoleModels.Roles.ShouldContain(RoleModels.Investigator);
        RoleModels.RangeKey(RoleModels.Investigator).ShouldBe("investigator-range");
        RoleModels.BuiltIn(RoleModels.Investigator).ToString().ShouldBe("opus..opus-high");
        RoleModels.BuiltInWhy(RoleModels.Investigator).ShouldContain("opus by default");
        _models.Model(RoleModels.Investigator).ShouldBe("opus");
        _models.Model(RoleModels.Watchtower).ShouldBe("sonnet");

        Setting("investigator-range", "sonnet-high..opus-high");
        _models.Model(RoleModels.Investigator).ShouldBe("sonnet");
        _models.Effort(RoleModels.Investigator).ShouldBe("high");
        _models.Model(RoleModels.Watchtower).ShouldBe("sonnet");
    }

    [Fact]
    public void TheSessionIsKnownByItsNameAndCountsAsTheInvestigatorsSpend()
    {
        SessionRoles.Resolve("de1-investigate-pil1285").ShouldBe(new SessionRoleInfo(SessionRole.Investigator, null, null, null));
        SessionRoles.Resolve("de1-investigate-c2737").Role.ShouldBe(SessionRole.Investigator);
        SessionRoles.Resolve("de1-pil1285-investigator").Role.ShouldBe(SessionRole.Worker);
        SpendRoles.Of("de1-investigate-pil1", SessionRole.Investigator).ShouldBe("investigator");
        _investigator.NameOf("PIL1285").ShouldBe("de1-investigate-pil1285");
        SessionRoles.IsInvestigatorName(_investigator.NameOf("c2737")).ShouldBeTrue();
    }

    [Fact]
    public void TheBoundIsANullableSettingWithEightAsItsDefault()
    {
        new RoleModels(new NodeSettings()).AutopilotInvestigations.ShouldBe(8);
        new NodeSettings().AutopilotInvestigations.ShouldBeNull();
        NodeSettings.Keys.ShouldContain(NodeSettings.AutopilotInvestigationsKey);
        Setting(NodeSettings.AutopilotInvestigationsKey, "3");
        _models.AutopilotInvestigations.ShouldBe(3);
        NodeSettings.With(_settings, NodeSettings.AutopilotInvestigationsKey, ["-1"]).Error.ShouldNotBeNull();
    }

    [Fact]
    public void ARingBoundCardWaitsInHandledQuietlyAndStartsOneInvestigatorWithTheCardWholeInItsBrief()
    {
        var card = RingBound();

        Card(card.Id).Bin.ShouldBe(CardBin.Handled);
        var start = _workers.Started.ShouldHaveSingleItem();
        start.Name.ShouldBe("de1-investigate-pil1");
        start.Model.ShouldBe("opus");
        start.Reason.ShouldBe(SessionStartReasons.Investigator);
        start.Plane.ShouldBeNull();
        start.RepoPath.ShouldBe("C:/r/pilot");
        start.Brief.ShouldContain(card.Id);
        start.Brief.ShouldContain("PIL1's worker is idle");
        start.Brief.ShouldContain("job j962");
        start.Brief.ShouldContain("Nudge it");
        start.Brief.ShouldContain("pilot investigated PIL1 issue");
        start.Brief.ShouldContain("pilot investigated PIL1 action");
        start.Brief.ShouldContain("pilot investigated PIL1 ring");
        // #2220: what it flags waits until it ends, and it may take back a card of its own.
        start.Brief.ShouldContain("end with ring when the person has to do something");
        start.Brief.ShouldContain("pilot dismiss <card> <why>");
        Run().Held.ShouldBe([card.Id]);
    }

    [Fact]
    public void AFindTheCauseTaskStartsOneWithBothOccurrencesAndTheFailureLedgerInItsBrief()
    {
        _state.PutFlight(Flight("PIL1", TimeSpan.FromHours(1)));
        _failures.Add(new FailureRecord("pilot", 12, "PIL1", "abc1234", FailureWhere.Ci, 0, "Some.Test", "expected 1 but was 2", "sig-1", "", 0, Start));
        var task = _state.RaiseCard(CardBin.Handled, CardKinds.RepeatTask, "flight/PIL1", "Find the cause: pr-red on flight/PIL1 happened twice", "card c1 raised ...\ncard c2 raised ...\n[pair: c1 + c2]");

        _investigator.Look();
        _investigator.Look();

        var start = _workers.Started.ShouldHaveSingleItem();
        start.Brief.ShouldContain(task.Id);
        start.Brief.ShouldContain("[pair: c1 + c2]");
        start.Brief.ShouldContain("sig-1");
        start.Brief.ShouldContain("expected 1 but was 2");
        start.Brief.ShouldContain("Flight PIL1 (pilot): Flying");
        Run().Triggers.ShouldBe([InvestigationTrigger.Repeat]);
    }

    [Fact]
    public void AFlightPastItsStaleBoundStartsOneOnce()
    {
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(4)));

        _investigator.Look();
        _investigator.Look();

        var start = _workers.Started.ShouldHaveSingleItem();
        start.Brief.ShouldContain("Past the stale bound");
        start.Brief.ShouldContain("a flight past its stale bound");
        Run().Triggers.ShouldBe([InvestigationTrigger.Stale]);
    }

    [Fact]
    public void AFlightWaitingItsTurnPastTheStaleBoundStartsNoInvestigator()
    {
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(4)) with { Queued = "waiting for the repo pilot: PIL2 holds it (a leg is flying)" });

        _investigator.Look();

        _workers.Started.ShouldBeEmpty();
        _investigator.Runs.ShouldBeEmpty();
    }

    [Fact]
    public void AFlightHeldOnAConnectedFlightStillFlyingStartsNoInvestigator()
    {
        _state.PutFlight(Flight("PIL2", TimeSpan.FromHours(1)));
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(4)) with { State = FlightState.Held, Connections = ["PIL2"] });

        _investigator.Look();

        _workers.Started.ShouldBeEmpty();
        _investigator.Runs.ShouldBeEmpty();
    }

    [Fact]
    public void AFlightHeldOnAConnectedFlightThatJustLandedStartsNoInvestigator()
    {
        _state.PutFlight(Flight("PIL2", TimeSpan.FromHours(1)) with { State = FlightState.Landed, LandedAt = Start.AddSeconds(-10) });
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(4)) with { State = FlightState.Held, Connections = ["PIL2"] });

        _investigator.Look();

        _workers.Started.ShouldBeEmpty();
        _investigator.Runs.ShouldBeEmpty();
    }

    [Fact]
    public void TheDigestStartsOneThatReadsIt()
    {
        // A digest made by Digest, with an item (#1701): a flight landed since the last one. Its hand-written detail would have no items.
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(2)) with { State = FlightState.Landed, LandedAt = Start.AddHours(-1), Title = "Work of PIL1" });
        var digest = new Digest(_state, _time).Raise(_time.GetUtcNow());

        _investigator.Look();

        var start = _workers.Started.ShouldHaveSingleItem();
        start.Name.ShouldBe("de1-investigate-digest");
        start.RepoPath.ShouldBe("C:/watchtower");
        start.Brief.ShouldContain(digest.Id);
        start.Brief.ShouldContain("- PIL1: Work of PIL1");
    }

    /// <summary>
    /// #1411: autopilot turned on over a day's backlog found nine repeat pairs at its first look and started eight investigators in two
    /// seconds. A look starts at most MostAtOnce; the rest are taken at later looks, one as each run ends.
    /// </summary>
    [Fact]
    public async Task ABacklogFoundAtOneLookStartsAFewAndTheRestAsRunsEnd()
    {
        for (var i = 1; i <= 9; i++)
        {
            _state.PutFlight(Flight($"PIL{i}", TimeSpan.FromHours(1)));
            _state.RaiseCard(CardBin.Handled, CardKinds.RepeatTask, $"flight/PIL{i}", $"Find the cause: pr-red on flight/PIL{i} happened twice", $"[pair: c{2 * i} + c{2 * i + 1}]");
        }

        _investigator.Look();
        _investigator.Look();
        _workers.Started.Count.ShouldBe(_investigator.MostAtOnce, "a backlog starts a few, not one per pair");
        _investigator.Runs.Count.ShouldBe(_investigator.MostAtOnce);

        // One run ends: the next look starts one more, and the live runs stay at the most at once.
        var ended = _investigator.Runs[0];
        await _investigator.SettledAsync();
        _investigator.Outcome(ended.Name, ended.Key, Investigator.ActionOutcome, "sent a go-around: job j962 shows its worker hung on a prompt").ShouldBeNull();
        await _investigator.SettledAsync();
        _investigator.Look();

        _workers.Started.Count.ShouldBe(_investigator.MostAtOnce + 1);
        _investigator.Runs.Count.ShouldBe(_investigator.MostAtOnce);
        _investigator.Runs.ShouldNotContain(r => r.Key == ended.Key);
    }

    [Fact]
    public void ACardWaitingToRingWhileTheMostRunsAreLiveRingsSayingSo()
    {
        for (var i = 1; i <= 2; i++)
        {
            _state.PutFlight(Flight($"PIL{i}", TimeSpan.FromHours(1)));
            _state.RaiseCard(CardBin.Handled, CardKinds.RepeatTask, $"flight/PIL{i}", $"Find the cause: pr-red on flight/PIL{i} happened twice", $"[pair: c{2 * i} + c{2 * i + 1}]");
        }
        _investigator.Look();
        _investigator.Runs.Count.ShouldBe(_investigator.MostAtOnce);

        var card = RingBound("flight/PIL9/node");

        Card(card.Id).Bin.ShouldBe(CardBin.Ring);
        Card(card.Id).Detail.ShouldNotBeNull().ShouldContain("investigators are running already, the most at once");
        _investigator.Runs.Count.ShouldBe(_investigator.MostAtOnce);
    }

    [Fact]
    public void ASecondTriggerOnTheSameSubjectJoinsTheRunningInvestigation()
    {
        var first = RingBound();
        var second = RingBound("flight/PIL1", "pr-red");
        _state.RaiseCard(CardBin.Handled, CardKinds.RepeatTask, "flight/PIL1", "Find the cause: pr-red on flight/PIL1 happened twice", "[pair: c1 + c2]");
        _investigator.Look();

        _workers.Started.ShouldHaveSingleItem();
        var run = Run();
        run.Held.ShouldBe([first.Id, second.Id]);
        run.Triggers.ShouldBe([InvestigationTrigger.Ring, InvestigationTrigger.Ring, InvestigationTrigger.Repeat]);
        Card(second.Id).Bin.ShouldBe(CardBin.Handled);
    }

    [Fact]
    public async Task AnActionOutcomeIsAHandledLineAndADecisionByTheInvestigatorAndEndsTheSession()
    {
        var card = RingBound();
        var name = Run().Name;
        await _investigator.SettledAsync();

        _investigator.Outcome(name, "PIL1", Investigator.ActionOutcome, "it looks fine").ShouldNotBeNull();
        _investigator.Outcome(name, "PIL1", Investigator.ActionOutcome, "sent a go-around: job j962 shows the worker hung on a prompt").ShouldBeNull();
        await _investigator.SettledAsync();

        var line = _state.Cards().Single(c => c.Kind == Investigator.HandledKind);
        line.Bin.ShouldBe(CardBin.Handled);
        line.Subject.ShouldBe("flight/PIL1");
        line.Detail.ShouldNotBeNull().ShouldContain("job j962 shows the worker hung");
        var decision = _state.Decisions(kind: Investigator.DecisionKind).ShouldHaveSingleItem();
        (decision.ByKind, decision.By, decision.Choice).ShouldBe((Investigator.By, name, Investigator.ActionOutcome));
        decision.Reason.ShouldContain("job j962");
        var held = Card(card.Id);
        held.Bin.ShouldBe(CardBin.Handled);
        held.Detail.ShouldNotBeNull().ShouldStartWith(Investigator.QuietPrefix);
        var stop = _workers.StopReasons.ShouldHaveSingleItem();
        stop.Reason.ShouldStartWith(SessionEndReasons.Investigated);
        stop.By.ShouldBe("node");
        _investigator.Runs.ShouldBeEmpty();
        _investigator.Outcome(name, "PIL1", Investigator.ActionOutcome, "again, job j962").ShouldNotBeNull();
    }

    [Fact]
    public async Task AnIssueOutcomeNamesTheIssueAndIsRecorded()
    {
        _investigator.Begin(InvestigationTrigger.Stale, "PIL1", "flight/PIL1", ["evidence"]);
        await _investigator.SettledAsync();

        _investigator.Outcome("de1-investigate-pil1", "flight/PIL1", Investigator.IssueOutcome, "the leg check is wrong").ShouldNotBeNull();
        _investigator.Outcome("de1-investigate-pil1", "flight/PIL1", Investigator.IssueOutcome, "filed #1300 and flight PIL1300: the leg check filters a removed class").ShouldBeNull();

        _state.Decisions(kind: Investigator.DecisionKind).ShouldHaveSingleItem().Choice.ShouldBe(Investigator.IssueOutcome);
        _state.Cards().Single(c => c.Kind == Investigator.HandledKind).Title.ShouldContain("filed an issue and a flight");
    }

    [Fact]
    public async Task ARingOutcomeRingsTheHeldCardOnceCarryingWhatWasTried()
    {
        var card = RingBound();
        await _investigator.SettledAsync();

        _investigator.Outcome("de1-investigate-pil1", "PIL1", Investigator.RingOutcome, "Tried: a go-around (job j962). Needed: the GitHub token is expired; renew it.").ShouldBeNull();

        var rung = Card(card.Id);
        rung.Bin.ShouldBe(CardBin.Ring);
        rung.Detail.ShouldNotBeNull().ShouldStartWith(Investigator.TriedPrefix + "Tried: a go-around");
        rung.Detail.ShouldContain("its session sat idle");
        rung.Summary.ShouldBe("The investigator needs you to: the GitHub token is expired; renew it");
        _state.Cards().Count(c => c.Bin == CardBin.Ring).ShouldBe(1);
        _state.Decisions(kind: Investigator.DecisionKind).ShouldHaveSingleItem().Choice.ShouldBe(Investigator.RingOutcome);
    }

    [Fact]
    public async Task ARingOutcomeOnASubjectWithNoHeldCardRaisesOneRingSayingWhatWasTried()
    {
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(4)));
        _investigator.Look();
        await _investigator.SettledAsync();

        _investigator.Outcome("de1-investigate-pil1", "PIL1", Investigator.RingOutcome, "Tried: rerun of checks. Needed: merge the base fix first.").ShouldBeNull();

        var ring = _state.Cards().Single(c => c.Kind == Investigator.RingKind);
        ring.Bin.ShouldBe(CardBin.Ring);
        ring.Detail.ShouldNotBeNull().ShouldContain("Needed: merge the base fix first.");
        ring.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.Tell);
    }

    [Fact]
    public async Task ARingsFaceIsWhatItAsksAndItsTitleOpensThePrItNames()
    {
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(4)));
        _investigator.Look();
        await _investigator.SettledAsync();

        _investigator.Outcome("de1-investigate-pil1", "PIL1", Investigator.RingOutcome,
            "Tried: a bump of the submodule (j980). Needed: merge DrawboardLtd/SdlVulkanRenderer#143 so leg pin-fork can bump the submodule.").ShouldBeNull();

        var ring = _state.Cards().Single(c => c.Kind == Investigator.RingKind);
        ring.Title.ShouldBe("PIL1 needs you: merge DrawboardLtd/SdlVulkanRenderer#143 so leg pin-fork can bump the submodule");
        ring.Link.ShouldBe("https://github.com/DrawboardLtd/SdlVulkanRenderer/pull/143");
        ring.Summary.ShouldBe("Only you can do this. Once it is done, the button sends the watchtower back to PIL1; what the investigator tried is in the detail.");
        var done = ring.Choices.ShouldHaveSingleItem();
        done.Label.ShouldBe(Investigator.DoneLabel);
        done.Target.ShouldBe(Verbs.WatchtowerTarget);
    }

    [Fact]
    public async Task ALongAskIsClippedInTheTitleAndTheWholeOfItStaysInTheDetail()
    {
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(4)));
        _investigator.Look();
        await _investigator.SettledAsync();
        var ask = "merge DrawboardLtd/SdlVulkanRenderer#143 " + string.Join(' ', Enumerable.Repeat("and then wait for the release to settle", 8));

        _investigator.Outcome("de1-investigate-pil1", "PIL1", Investigator.RingOutcome, $"Tried: a rerun. Needed: {ask}.").ShouldBeNull();

        var ring = _state.Cards().Single(c => c.Kind == Investigator.RingKind);
        ring.Title.ShouldEndWith("…");
        ring.Title.Length.ShouldBeLessThanOrEqualTo("PIL1 needs you: ".Length + Investigator.MaxAsk);
        ring.Detail.ShouldNotBeNull().ShouldContain(ask);
        ring.Link.ShouldBe("https://github.com/DrawboardLtd/SdlVulkanRenderer/pull/143");
    }

    [Fact]
    public async Task AShaInARingsTriedTextLinksToTheFlightsRepoWhenTheAskNamesAPrInAnotherRepo()
    {
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(4)) with { PullRequestUrl = "https://github.com/SharpAstro/pilot/pull/9" });
        _investigator.Look();
        await _investigator.SettledAsync();

        _investigator.Outcome("de1-investigate-pil1", "PIL1", Investigator.RingOutcome,
            "Tried: a bump, see commit a1b2c3d4e. Needed: merge DrawboardLtd/SdlVulkanRenderer#143.").ShouldBeNull();

        var ring = _state.Cards().Single(c => c.Kind == Investigator.RingKind);
        ring.Link.ShouldBe("https://github.com/DrawboardLtd/SdlVulkanRenderer/pull/143");
        ring.Commits.ShouldNotBeEmpty();
        ring.Commits.Values.ShouldAllBe(url => url.Contains("github.com/SharpAstro/pilot/commit/"));
    }

    [Fact]
    public void AShaInARingOnTheNodeCarriesNoCommitLinkIntoTheRepoTheAskNames()
    {
        // The digest's run has the node as its subject, so there is no flight repo: the PR the ask names is not a guess for the sha's repo.
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(2)) with { State = FlightState.Landed, LandedAt = Start.AddHours(-1), Title = "Work of PIL1" });
        new Digest(_state, _time).Raise(_time.GetUtcNow());
        _investigator.Look();
        var run = _investigator.Runs.ShouldHaveSingleItem();

        _investigator.Outcome("de1-investigate-digest", run.Key, Investigator.RingOutcome,
            "Tried: a bump, see commit a1b2c3d4e. Needed: merge DrawboardLtd/SdlVulkanRenderer#143.").ShouldBeNull();

        var ring = _state.Cards().Single(c => c.Kind == Investigator.RingKind);
        ring.Link.ShouldBe("https://github.com/DrawboardLtd/SdlVulkanRenderer/pull/143");
        ring.Commits.Values.ShouldNotContain(url => url.Contains("DrawboardLtd/SdlVulkanRenderer"));
    }

    [Fact]
    public async Task ARingThatSaysNothingItNeedsIsRefused()
    {
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(4)));
        _investigator.Look();
        await _investigator.SettledAsync();

        _investigator.Outcome("de1-investigate-pil1", "PIL1", Investigator.RingOutcome, "Tried: a rerun of checks; it still fails.").ShouldNotBeNull().ShouldContain("Needed:");

        _state.Cards().ShouldNotContain(c => c.Kind == Investigator.RingKind);
        _investigator.Runs.ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("Tried: x. Needed: renew the token.", "renew the token")]
    [InlineData("Tried: x.\nneeded:  your word\n", "your word")]
    [InlineData("Tried: x. Needed: .", null)]
    [InlineData("Tried: x.", null)]
    public void NeededIsWhatFollowsTheLastNeeded(string why, string? needed) => Investigator.NeededOf(why).ShouldBe(needed);

    [Theory]
    [InlineData("merge DrawboardLtd/SdlVulkanRenderer#143 first", "DrawboardLtd/SdlVulkanRenderer#143")]
    [InlineData("merge https://github.com/SharpAstro/pilot/pull/12.", "SharpAstro/pilot#12")]
    [InlineData("renew the GitHub token", null)]
    public void ThePrAnAskNamesIsFound(string needed, string? pr) => (Investigator.PullRequestOf(needed)?.ToString()).ShouldBe(pr);

    [Fact]
    public async Task ARunWithNoOutcomeInItsTimeIsEndedAndWhatItHeldRings()
    {
        var card = RingBound();
        await _investigator.SettledAsync();

        _time.Advance(_investigator.RunFor);
        _investigator.Look();
        await _investigator.SettledAsync();

        var rung = Card(card.Id);
        rung.Bin.ShouldBe(CardBin.Ring);
        rung.Detail.ShouldNotBeNull().ShouldContain("gave no outcome");
        _workers.StopReasons.ShouldHaveSingleItem().Reason.ShouldStartWith(SessionEndReasons.InvestigatorTimedOut);
        _investigator.Runs.ShouldBeEmpty();
    }

    /// <summary>
    /// #1441: nearly every ring of a day carried "Rung without an investigation: the investigator bound of 32 runs a day is reached", node state
    /// the watchtower and the person read on each. A held card past the bound rings as it would have, with its own detail only, and the bound is
    /// said once, on its own card.
    /// </summary>
    [Fact]
    public void PastThePerDayBoundAHeldCardRingsAsItWouldHaveAndTheBoundIsSaidOnceOnItsOwnCard()
    {
        Setting(NodeSettings.AutopilotInvestigationsKey, "1");
        RingBound();
        var second = RingBound("flight/PIL2/node");
        var third = RingBound("flight/PIL3/node", "pr-red");

        _workers.Started.ShouldHaveSingleItem();
        foreach (var rung in new[] { Card(second.Id), Card(third.Id) })
        {
            rung.Bin.ShouldBe(CardBin.Ring);
            (rung.Detail ?? "").ShouldNotContain("bound of");
            (rung.Detail ?? "").ShouldNotContain("Rung without an investigation");
        }
        var bound = _state.Cards(openOnly: true).Where(c => c.Kind == Investigator.BoundKind).ShouldHaveSingleItem();
        (bound.Bin, bound.Title).ShouldBe((CardBin.Ring, "The investigator bound of 1 runs a day is reached"));
    }

    [Fact]
    public void PastThePerDayBoundATriggerWithNoCardRingsOneBoundCard()
    {
        Setting(NodeSettings.AutopilotInvestigationsKey, "1");
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(4)));
        _state.PutFlight(Flight("PIL2", TimeSpan.FromDays(4)));
        _state.PutFlight(Flight("PIL3", TimeSpan.FromDays(4)));

        _investigator.Look();

        _workers.Started.ShouldHaveSingleItem();
        var bound = _state.Cards().Single(c => c.Kind == Investigator.BoundKind);
        bound.Bin.ShouldBe(CardBin.Ring);
        bound.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.AllowInvestigations);

        // The next local day the bound starts afresh.
        _time.Advance(TimeSpan.FromDays(1));
        _investigator.StartedToday.ShouldBe(0);
        _investigator.Begin(InvestigationTrigger.Stale, "PIL9", "flight/PIL9", ["e"]).ShouldBe(InvestigationStart.Started);
    }

    private void PutBoundFlights()
    {
        Setting(NodeSettings.AutopilotInvestigationsKey, "1");
        _time.Zone = TimeZoneInfo.CreateCustomTimeZone("plus10", TimeSpan.FromHours(10), "plus10", "plus10");
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(4)));
        _state.PutFlight(Flight("PIL2", TimeSpan.FromDays(4)));
    }

    [Fact]
    public void ABoundCardStaysOpenThroughItsDayAndClosesAtTheFirstLookOfTheNext()
    {
        PutBoundFlights();
        _investigator.Look();
        var bound = _state.Cards().Single(c => c.Kind == Investigator.BoundKind);

        // 09:00 UTC is 19:00 local; 3 h on is 22:00, the same local day.
        _time.Advance(TimeSpan.FromHours(3));
        _investigator.Look();
        Card(bound.Id).State.ShouldBe(CardState.Open);

        // 2 h more is 00:00 local, though still the same UTC day.
        _time.Advance(TimeSpan.FromHours(2));
        _investigator.Look();
        var closed = Card(bound.Id);
        closed.State.ShouldBe(CardState.Closed);
        closed.ClosedBy.ShouldBe("node");
        closed.Outcome.ShouldNotBeNull().ShouldContain("a new day: the bound has room again");
    }

    [Fact]
    public void TheBoundReachedAgainOnTheNextDayThroughBeginRaisesAFreshCard()
    {
        PutBoundFlights();
        _investigator.Look();
        var old = _state.Cards().Single(c => c.Kind == Investigator.BoundKind);

        _time.Advance(TimeSpan.FromHours(6));
        _investigator.Begin(InvestigationTrigger.Stale, "PIL8", "flight/PIL8", ["e"]).ShouldBe(InvestigationStart.Started);
        _investigator.Begin(InvestigationTrigger.Stale, "PIL9", "flight/PIL9", ["e"]).ShouldBe(InvestigationStart.Bound);

        Card(old.Id).State.ShouldBe(CardState.Closed);
        var fresh = _state.Cards(openOnly: true).Single(c => c.Kind == Investigator.BoundKind);
        fresh.Id.ShouldNotBe(old.Id);
    }

    [Fact]
    public void APersonsDismissalOfOneDaysBoundCardDoesNotSilenceTheNextDays()
    {
        PutBoundFlights();
        _investigator.Look();
        var old = _state.Cards().Single(c => c.Kind == Investigator.BoundKind);
        _state.CloseCard(old.Id, "dismissed", "person").ShouldBeTrue();

        _time.Advance(TimeSpan.FromHours(6));
        _investigator.Begin(InvestigationTrigger.Stale, "PIL8", "flight/PIL8", ["e"]).ShouldBe(InvestigationStart.Started);
        _investigator.Begin(InvestigationTrigger.Stale, "PIL9", "flight/PIL9", ["e"]).ShouldBe(InvestigationStart.Bound);

        var fresh = _state.Cards(openOnly: true).Single(c => c.Kind == Investigator.BoundKind);
        fresh.Id.ShouldNotBe(old.Id);
    }

    // The command route as AccountLimitTests builds it: it asks for the watchtower and the role models whatever the verb.
    private NodeCommands Commands()
    {
        var options = new NodeOptions(Path.Combine(Path.GetTempPath(), "allow-investigations-node.sock"), Path.Combine(Path.GetTempPath(), "allow-investigations-data"), MachinePrefix: "DU1");
        var tower = new Watchtower(_state, new FakeWorkers(), (command, _) => Task.FromResult(_state.Complete(command, null)), options, TimeProvider.System);
        return new NodeCommands(new ServiceCollection()
            .AddSingleton<TimeProvider>(_time).AddSingleton(_investigator).AddSingleton(tower).AddSingleton(_models).BuildServiceProvider(), _state);
    }

    private Task<CommandResult> Press(NodeCommands commands, CardChoice choice) =>
        commands.RunAsync(new CommandRequest { Verb = choice.Verb, Target = choice.Target, Args = choice.Args, Who = "person" }, TestContext.Current.CancellationToken);

    private CardChoice ReachBoundAndTakeItsChoice()
    {
        Setting(NodeSettings.AutopilotInvestigationsKey, "1");
        _investigator.Begin(InvestigationTrigger.Stale, "PIL1", "flight/PIL1", ["e"]).ShouldBe(InvestigationStart.Started);
        _investigator.Begin(InvestigationTrigger.Stale, "PIL2", "flight/PIL2", ["e"]).ShouldBe(InvestigationStart.Bound);
        return _state.Cards(openOnly: true).Single(c => c.Kind == Investigator.BoundKind).Choices.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task PressingTheBoundCardsChoiceAllowsMoreRunsTodayAndLeavesTheSettingAlone()
    {
        var choice = ReachBoundAndTakeItsChoice();
        choice.Label.ShouldBe("Allow twice as many today");
        choice.Args.ShouldBe(["1", "2026-11-24"]);

        var pressed = await Press(Commands(), choice);

        pressed.Ok.ShouldBeTrue(pressed.Error);
        _investigator.BoundToday.ShouldBe(2);
        _models.AutopilotInvestigations.ShouldBe(1);
        // The allowance is a Handled line kept in state; the setting is read through the role models the node runs on (the test's own settings object is never touched by a press).
        _state.Cards().Count(c => c.Kind == Investigator.AllowanceKind).ShouldBe(1);
        _investigator.Begin(InvestigationTrigger.Stale, "PIL2", "flight/PIL2", ["e"]).ShouldBe(InvestigationStart.Started);
        _investigator.Begin(InvestigationTrigger.Stale, "PIL3", "flight/PIL3", ["e"]).ShouldBe(InvestigationStart.Bound);
    }

    [Fact]
    public async Task TheAllowanceLapsesAtLocalMidnightOfANonUtcZone()
    {
        _time.Zone = TimeZoneInfo.CreateCustomTimeZone("plus10", TimeSpan.FromHours(10), "plus10", "plus10");
        var choice = ReachBoundAndTakeItsChoice();
        choice.Args.ShouldBe(["1", "2026-11-24"]);
        (await Press(Commands(), choice)).Ok.ShouldBeTrue();
        _investigator.BoundToday.ShouldBe(2);

        // 09:00 UTC is 19:00 local; 5 h on is 00:00 local the next day, though still the same UTC day.
        _time.Advance(TimeSpan.FromHours(5));

        _investigator.BoundToday.ShouldBe(1);
    }

    [Fact]
    public async Task AnAllowanceSurvivesARestart()
    {
        var choice = ReachBoundAndTakeItsChoice();
        (await Press(Commands(), choice)).Ok.ShouldBeTrue();
        _state.Cards().Count(c => c.Kind == Investigator.AllowanceKind).ShouldBe(1);

        var (next, _) = Restarted();

        next.BoundToday.ShouldBe(2);
        next.Begin(InvestigationTrigger.Stale, "PIL2", "flight/PIL2", ["e"]).ShouldBe(InvestigationStart.Started);
    }

    [Fact]
    public async Task APressNamingAnEarlierDayRecordsNothingAndIsNotARefusal()
    {
        ReachBoundAndTakeItsChoice();

        var pressed = await Press(Commands(), new CardChoice { Label = "x", Verb = Verbs.AllowInvestigations, Target = Verbs.NodeTarget, Args = ["1", "2026-11-23"] });

        pressed.Ok.ShouldBeTrue(pressed.Error);
        pressed.Way.ShouldNotBeNull().ShouldContain("bound has room again");
        _investigator.BoundToday.ShouldBe(1);
        _state.Cards().ShouldNotContain(c => c.Kind == Investigator.AllowanceKind);
    }

    [Fact]
    public async Task APressNamingALaterDaySaysSoAndRecordsNothing()
    {
        ReachBoundAndTakeItsChoice();

        var pressed = await Press(Commands(), new CardChoice { Label = "x", Verb = Verbs.AllowInvestigations, Target = Verbs.NodeTarget, Args = ["1", "2026-11-25"] });

        pressed.Ok.ShouldBeTrue(pressed.Error);
        pressed.Way.ShouldNotBeNull().ShouldContain("later day than today");
        _investigator.BoundToday.ShouldBe(1);
        _state.Cards().ShouldNotContain(c => c.Kind == Investigator.AllowanceKind);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("many")]
    public async Task AnAllowanceOfNoPositiveCountIsRefusedNamingTheForm(string more)
    {
        var pressed = await Press(Commands(), new CardChoice { Label = "x", Verb = Verbs.AllowInvestigations, Target = Verbs.NodeTarget, Args = [more] });

        pressed.Ok.ShouldBeFalse();
        pressed.Error.ShouldNotBeNull().ShouldContain("allow-investigations node <more>");
    }

    [Fact]
    public void TheAllowVerbIsThePersonsAlone() => Standing.YourOnlyVerbs.ShouldContain(Verbs.AllowInvestigations);

    [Fact]
    public void AStartTheGateHoldsLetsTheCardRingSayingSo()
    {
        _state.PutUsage(new UsageRow { ReadAt = Start, FiveHour = new UsageWindow { UsedPercent = 97, ResetsAt = Start.AddHours(2) } });

        var card = RingBound();

        _workers.Started.ShouldBeEmpty();
        var rung = Card(card.Id);
        rung.Bin.ShouldBe(CardBin.Ring);
        rung.Detail.ShouldNotBeNull().ShouldContain("start gate");
        _state.Cards().Where(c => c.Kind == Investigator.GateKind).ShouldHaveSingleItem().Bin.ShouldBe(CardBin.Handled);
    }

    [Fact]
    public async Task AStartThatFailsRingsWhatItHeld()
    {
        _workers.Fail = new InvalidOperationException("claude refused");

        var card = RingBound();
        await _investigator.SettledAsync();

        Card(card.Id).Bin.ShouldBe(CardBin.Ring);
        Card(card.Id).Detail.ShouldNotBeNull().ShouldContain("claude refused");
        _investigator.Runs.ShouldBeEmpty();
    }

    [Fact]
    public void WithTheSwitchOffEveryRingIsAsBeforeAndNothingStarts()
    {
        Setting(NodeSettings.AutopilotKey, "off");

        var card = RingBound();
        _state.PutFlight(Flight("PIL1", TimeSpan.FromDays(4)));
        _state.RaiseCard(CardBin.ForYou, Digest.Kind, Verbs.NodeTarget, "Digest", "lines");
        _investigator.Look();

        Card(card.Id).Bin.ShouldBe(CardBin.Ring);
        _workers.Started.ShouldBeEmpty();
        _investigator.Holds("worker-idle", null).ShouldBeFalse();
        RingJudge.Wants("worker-idle").ShouldBeTrue();
    }

    [Fact]
    public async Task TurningTheSwitchOffMidRunRingsWhatItHeldAndEndsTheRun()
    {
        var card = RingBound();
        await _investigator.SettledAsync();

        Setting(NodeSettings.AutopilotKey, "off");
        _investigator.Look();

        Card(card.Id).Bin.ShouldBe(CardBin.Ring);
        _investigator.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARunReleasedWhileItsSessionStartsHasThatSessionStoppedOnceItIsUp()
    {
        // The launcher holds the start, as a slow claude start: the run is live, its session not up yet, so it has no job to stop.
        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workers.Hold = up.Task;
        var card = RingBound();
        _workers.Holding.ShouldBeTrue();
        _workers.Started.ShouldBeEmpty();
        Run().Job.ShouldBeNull();

        Setting(NodeSettings.AutopilotKey, "off");
        _investigator.Look();

        Card(card.Id).Bin.ShouldBe(CardBin.Ring);
        _investigator.Runs.ShouldBeEmpty();
        _workers.Stopped.ShouldBeEmpty("nothing is up to stop yet");

        up.SetResult();
        await _investigator.SettledAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("de1-investigate-pil1");
        var job = _workers.Stopped.ShouldHaveSingleItem();
        var stop = _workers.StopReasons.ShouldHaveSingleItem();
        stop.Job.ShouldBe(job);
        stop.Reason.ShouldStartWith(SessionEndReasons.Person);
        stop.Reason.ShouldContain("ended while its session started");
        _investigator.Runs.ShouldBeEmpty();
    }

    [Fact]
    public void TheInvestigatorsOwnRingsAndAsksOfThePersonAreNotHeldOrJudged()
    {
        _investigator.Holds(Investigator.RingKind, null).ShouldBeFalse();
        _investigator.Holds(Investigator.BoundKind, null).ShouldBeFalse();
        _investigator.Holds(CardKinds.AssistantAsk, null).ShouldBeFalse();
        RingJudge.Wants(Investigator.RingKind).ShouldBeFalse();
        RingJudge.Wants(Investigator.BoundKind).ShouldBeFalse();
    }

    private static CommandRequest From(string verb, string target, string[] args, string? why = null) =>
        new() { Verb = verb, Target = target, Args = args, Who = "de1-investigate-pil1", Agent = true, Why = why };

    [Fact]
    public void AnInvestigatorHasItsOwnStandingThatIsNeverThePersons()
    {
        var standing = Standing.Of(From(Verbs.Raise, "node", ["handled", "x"]), _state, "de1-watchtower");
        standing.Kind.ShouldBe(StandingKind.Investigator);

        standing.Refusal(From(Verbs.Raise, "node", ["handled", "looked at j962"]), _state).ShouldBeNull();
        standing.Refusal(From(Verbs.Raise, "node", ["for-you", "a note"]), _state).ShouldBeNull();
        standing.Refusal(From(Verbs.Investigated, "PIL1", ["action", "job j962"]), _state).ShouldBeNull();
        standing.Refusal(From(Verbs.Raise, "node", ["ring", "help"]), _state).ShouldNotBeNull().ShouldContain(Verbs.Investigated);
        standing.Refusal(From(Verbs.Merge, "flight/PIL1", []), _state).ShouldNotBeNull();
        standing.Refusal(From(Verbs.Land, "flight/PIL1", []), _state).ShouldNotBeNull();
        standing.Refusal(From(Verbs.Set, "node", [NodeSettings.AutopilotInvestigationsKey, "50"]), _state).ShouldNotBeNull();
        standing.Refusal(From(Verbs.AnswerAsk, "watchtower", ["allow"]), _state).ShouldNotBeNull();
        standing.Refusal(From(Verbs.Answer, "card/c1", ["1"]), _state).ShouldNotBeNull();
        // Not lifted (the switch off), a goal verb is refused with the rest.
        standing.Refusal(From(Verbs.CreateIssue, "repo/pilot", ["t"], "job j962"), _state).ShouldNotBeNull();
        Standing.InvestigatorActs.ShouldContain(Verbs.CreateIssue);
        Standing.InvestigatorActs.ShouldContain(Verbs.CreateFlight);
        Standing.InvestigatorActs.ShouldNotContain(Verbs.Merge);
    }

    [Fact]
    public void ASessionRowWithAnotherRoleIsNotAnInvestigatorWhateverItsName()
    {
        _state.PutSession(new SessionRow
        {
            Id = "ad000000", SessionId = "ad000000-0000-4000-8000-000000000000", Name = "de1-investigate-pil1", Kind = SessionKind.Interactive, Cwd = "C:/x", Role = SessionRole.AdHoc,
            ContextTokens = 1, ContextWindow = 200_000, State = SessionState.Working, SpendWeighted = 0, StartedAt = Start,
        });

        Standing.Of(From(Verbs.Raise, "node", ["handled", "x"]), _state, "de1-watchtower").Kind.ShouldBe(StandingKind.Assistant);
    }

    // A node that restarted: a new Investigator over the same state and settings, as the next process builds one.
    private (Investigator Next, FakeWorkers Workers) Restarted()
    {
        var workers = new FakeWorkers();
        var next = new Investigator(_state, workers, _models, new StartGate(_state, _time), _failures, _time)
        {
            Machine = "DE1", DefaultFolder = "C:/watchtower", Pilot = "pilot", RepoOf = code => code == "PIL1" ? "C:/r/pilot" : null,
        };
        _state.Investigations = next;
        return (next, workers);
    }

    [Fact]
    public async Task AStartedRunLeavesAHandledLineThatASecondNodeReadsBack()
    {
        var task = _state.RaiseCard(CardBin.Handled, CardKinds.RepeatTask, "flight/PIL1", "Find the cause: pr-red happened twice", "[pair: c1 + c2]");
        _investigator.Look();
        await _investigator.SettledAsync();
        _state.Cards().Count(c => c.Kind == Investigator.StartKind).ShouldBe(1);
        _investigator.Begin(InvestigationTrigger.Stale, "PIL1", "flight/PIL1", ["also stale"], seen: "stale:PIL1:1").ShouldBe(InvestigationStart.Joined);
        _state.Cards().Single(c => c.Kind == Investigator.JoinKind).Detail.ShouldNotBeNull().ShouldContain("seen: stale:PIL1:1");

        var (next, workers) = Restarted();
        next.StartedToday.ShouldBe(1);
        next.Look();
        await next.SettledAsync();

        // The task was taken before the restart: it is not investigated a second time.
        workers.Started.ShouldBeEmpty();
        _state.Cards().Count(c => c.Kind == Investigator.StartKind).ShouldBe(1);
        task.Kind.ShouldBe(CardKinds.RepeatTask);
    }

    [Fact]
    public async Task TheDaysBoundSurvivesARestart()
    {
        Setting(NodeSettings.AutopilotInvestigationsKey, "1");
        RingBound("flight/PIL1/node");
        await _investigator.SettledAsync();

        var (next, workers) = Restarted();
        var held = _state.RaiseCard(CardBin.Ring, "worker-idle", "flight/PIL2/node", "PIL2's worker is idle", "idle (job j963)");

        await next.SettledAsync();
        workers.Started.ShouldBeEmpty();
        Card(held.Id).Bin.ShouldBe(CardBin.Ring);
    }

    [Fact]
    public async Task ACardHeldWhenTheNodeRestartedRingsAtTheNextNodesFirstLookSayingSo()
    {
        var card = RingBound();
        await _investigator.SettledAsync();
        Card(card.Id).Bin.ShouldBe(CardBin.Handled);
        Card(card.Id).Detail.ShouldNotBeNull().ShouldStartWith(Investigator.HeldLead);

        var (next, _) = Restarted();
        next.Look();

        var rung = Card(card.Id);
        rung.Bin.ShouldBe(CardBin.Ring);
        rung.Detail.ShouldNotBeNull().ShouldContain("the node restarted before an investigator decided it");
        rung.Detail.ShouldNotContain(Investigator.HeldLead);
    }

    [Fact]
    public async Task ACardOnAFlightTheOwnerHoldsIsStillFoundAsHeldAfterARestartAndRingsWithoutTheMarker()
    {
        _state.PutFlight(Flight("PIL1", TimeSpan.FromHours(1)) with { OnHold = new FlightOnHold { Reason = "waiting on the owner", Since = Start, By = "owner" } });
        var card = RingBound();
        await _investigator.SettledAsync();
        var held = Card(card.Id);
        held.Bin.ShouldBe(CardBin.Handled);
        held.Detail.ShouldNotBeNull().StartsWith(Investigator.HeldLead, StringComparison.Ordinal).ShouldBeFalse("the owner's hold words go in front");
        Investigator.IsHeld(held.Detail).ShouldBeTrue();

        var (next, _) = Restarted();
        next.Look();

        var rung = Card(card.Id);
        rung.Bin.ShouldBe(CardBin.Ring);
        rung.Detail.ShouldNotBeNull().ShouldContain("the node restarted before an investigator decided it");
        rung.Detail.ShouldNotContain(Investigator.HeldLead);
        rung.Detail.ShouldContain("job j962");
    }

    [Fact]
    public async Task AHeldCardWithALiveRunIsNotRungByTheNextLook()
    {
        var card = RingBound();
        await _investigator.SettledAsync();

        _investigator.Look();

        Card(card.Id).Bin.ShouldBe(CardBin.Handled);
    }

    // A session row for a run the node started, as the listing shows it.
    private SessionRow Row(string name, SessionState state = SessionState.Working, string id = "1a000000") => new()
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = "C:/x", Role = SessionRole.Investigator,
        ContextTokens = 1, ContextWindow = 200_000, State = state, SpendWeighted = 0, StartedAt = Start,
    };

    // A run live when the node went down: started, its session row live; returns the held card's id.
    private async Task<string> RunLiveAtRestart(string subject = "flight/PIL1/node")
    {
        var card = RingBound(subject);
        await _investigator.SettledAsync();
        _state.PutSession(Row(Run().Name));
        return card.Id;
    }

    [Fact]
    public async Task ARunLiveAtARestartIsAdoptedWithItsKeyTargetJobAndHeldCard()
    {
        var cardId = await RunLiveAtRestart();
        var (next, workers) = Restarted();

        var run = next.Runs.ShouldHaveSingleItem();
        run.Key.ShouldBe("PIL1");
        run.Target.ShouldBe("flight/PIL1");
        run.Name.ShouldBe("de1-investigate-pil1");
        run.Job.ShouldBe("1a000000");
        run.StartedAt.ShouldBe(Start);
        run.Triggers.ShouldBe([InvestigationTrigger.Ring]);
        run.Held.ShouldBe([cardId]);

        next.Look();
        Card(cardId).Bin.ShouldBe(CardBin.Handled);
        workers.Stopped.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAdoptedRunsInvestigatedOutcomeIsAcceptedByNameAndBySubject(bool byName)
    {
        var cardId = await RunLiveAtRestart();
        var (next, workers) = Restarted();

        var refused = next.Outcome(byName ? "de1-investigate-pil1" : "someone", "flight/PIL1", Investigator.ActionOutcome, "looked at job j962 and nothing needs the owner");

        refused.ShouldBeNull();
        _state.Cards().ShouldContain(c => c.Kind == Investigator.HandledKind && c.Subject == "flight/PIL1");
        _state.Decisions().ShouldContain(d => d.ByKind == Investigator.By);
        Card(cardId).Detail.ShouldNotBeNull().ShouldContain(Investigator.QuietPrefix);
        var stop = workers.StopReasons.ShouldHaveSingleItem();
        stop.Job.ShouldBe("1a000000");
        stop.By.ShouldBe("node");
        stop.Reason.ShouldStartWith(SessionEndReasons.Investigated);
    }

    [Fact]
    public async Task ACardKeyedRunAndTheDigestRunAreAdoptedToo()
    {
        var card = _state.RaiseCard(CardBin.Ring, "pr-red", "node", "something", "detail j1");
        await _investigator.SettledAsync();
        var cardRun = Run();
        cardRun.Key.ShouldBe(card.Id);
        _state.PutSession(Row(cardRun.Name, id: "1a000001"));
        _investigator.Begin(InvestigationTrigger.Digest, "digest", Verbs.NodeTarget, ["d"]);
        await _investigator.SettledAsync();
        _state.PutSession(Row(_investigator.NameOf("digest"), id: "1a000002"));

        var (next, _) = Restarted();

        next.Runs.Count.ShouldBe(2);
        next.Runs.Single(r => r.Key == "digest").Target.ShouldBe("node");
        next.Runs.Single(r => r.Key == card.Id).Job.ShouldBe("1a000001");
    }

    [Fact]
    public async Task AnAdoptedRunPastRunForIsReleasedAtTheFirstLook()
    {
        var cardId = await RunLiveAtRestart();
        var (next, workers) = Restarted();
        _time.Advance(next.RunFor + TimeSpan.FromMinutes(1));

        next.Look();

        next.Runs.ShouldBeEmpty();
        Card(cardId).Bin.ShouldBe(CardBin.Ring);
        workers.StopReasons.ShouldHaveSingleItem().Reason.ShouldStartWith(SessionEndReasons.InvestigatorTimedOut);
    }

    [Fact]
    public async Task ALiveSessionWhoseOutcomeWasInBeforeTheRestartIsStoppedOnceAndNotAdopted()
    {
        await RunLiveAtRestart();
        _investigator.Outcome("de1-investigate-pil1", "flight/PIL1", Investigator.ActionOutcome, "acted on job j962").ShouldBeNull();
        var (next, workers) = Restarted();

        next.Look();
        next.Look();

        next.Runs.ShouldBeEmpty();
        workers.StopReasons.ShouldHaveSingleItem().Reason.ShouldStartWith(SessionEndReasons.Investigated);
    }

    [Fact]
    public async Task ARunWhoseSessionEndedIsReleasedWithoutAStop()
    {
        var cardId = await RunLiveAtRestart();
        var (next, workers) = Restarted();
        next.Runs.ShouldHaveSingleItem();
        _state.PutSession(Row("de1-investigate-pil1", SessionState.Ended));

        next.Look();

        next.Runs.ShouldBeEmpty();
        Card(cardId).Bin.ShouldBe(CardBin.Ring);
        Card(cardId).Detail.ShouldNotBeNull().ShouldContain("its session ended without an outcome");
        workers.StopReasons.ShouldBeEmpty();
        _state.Cards().ShouldContain(c => c.Kind == Investigator.HandledKind);
    }

    [Fact]
    public async Task AFreshRunIsNotReleasedBecauseAnEarlierRunOfTheSameNameLeftAnEndedRow()
    {
        var card = RingBound();
        await _investigator.SettledAsync();
        var run = Run();
        _state.PutSession(Row(run.Name, SessionState.Ended, id: "0e000000"));
        run.Job.ShouldNotBe("0e000000");

        _investigator.Look();

        _investigator.Runs.ShouldHaveSingleItem();
        Card(card.Id).Bin.ShouldBe(CardBin.Handled);
        _state.Cards().ShouldNotContain(c => c.Kind == Investigator.HandledKind);
    }

    [Fact]
    public async Task ARunWhoseOwnRowEndedIsReleasedWithoutAStopWhateverEarlierRowsExist()
    {
        var card = RingBound();
        await _investigator.SettledAsync();
        var run = Run();
        _state.PutSession(Row(run.Name, SessionState.Ended, id: "0e000000"));
        _state.PutSession(Row(run.Name, SessionState.Ended, id: run.Job.ShouldNotBeNull()));

        _investigator.Look();

        _investigator.Runs.ShouldBeEmpty();
        Card(card.Id).Bin.ShouldBe(CardBin.Ring);
        _state.Cards().ShouldContain(c => c.Kind == Investigator.HandledKind);
    }

    [Fact]
    public async Task AStartLineWithNoLiveSessionIsNotAdoptedAndItsHeldCardRings()
    {
        var cardId = RingBound().Id;
        await _investigator.SettledAsync();
        var (next, _) = Restarted();

        next.Runs.ShouldBeEmpty();
        next.Look();

        Card(cardId).Bin.ShouldBe(CardBin.Ring);
    }

    [Fact]
    public async Task ASessionNamedLikeAnInvestigatorWithNoStartLineIsLeftAlone()
    {
        _state.PutSession(Row("de1-investigate-pil9"));
        var (next, workers) = Restarted();

        next.Look();

        next.Runs.ShouldBeEmpty();
        workers.Stopped.ShouldBeEmpty();
        await next.SettledAsync();
    }

    [Fact]
    public async Task ASessionThatShowedUpAfterTheFirstLookIsAdoptedAtALaterLook()
    {
        var cardId = RingBound().Id;
        await _investigator.SettledAsync();
        var (next, _) = Restarted();
        next.Look();
        Card(cardId).Bin.ShouldBe(CardBin.Ring);

        _state.PutSession(Row("de1-investigate-pil1"));
        next.Look();

        next.Runs.ShouldHaveSingleItem().Job.ShouldBe("1a000000");
    }
}
