using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A ring the node can fix carries the fix (PIL191): the untrusted-folder cause card's Trust choice runs setup's trust fix for that exact folder and
/// starts the blocked starts again once the folder reads trusted. In memory: a fake launcher, a temp .claude.json, a fake window and a clock a test
/// holds; no real claude, no window and no wall-clock wait.
/// </summary>
public sealed class TrustFixTests : LegCommanderTestsBase
{
    private readonly string _claudeJson;
    private readonly List<(string Folder, string Title)> _windows = [];
    private readonly NodeOptions _options;
    private readonly NodeSetup _setup;

    public TrustFixTests()
    {
        _claudeJson = Path.Combine(_root, ".claude.json");
        Directory.CreateDirectory(_root);
        _options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1");
        _setup = new NodeSetup(_options, "pilot-node", Path.Combine(_root, ".claude"))
        {
            Trust = new ClaudeTrust(_claudeJson),
            OpenWindow = (folder, title) => { _windows.Add((folder, title)); return true; },
            IsRepoCheckout = folder => string.Equals(Path.TrimEndingDirectorySeparator(folder), Path.TrimEndingDirectorySeparator(Repo), StringComparison.OrdinalIgnoreCase),
        };
    }

    private static StartCauseException Untrusted(string folder) =>
        new(StartCauseKind.UntrustedFolder, folder, $"claude --bg did not start du1-x (1): Workspace not trusted. Run claude in {folder} once");

    private CardRow Cause() => _state.Cards(openOnly: true).Single(c => c.Kind == CardKinds.StartCause);

    private TrustFollowUp FollowUp(List<CommandRequest>? seen = null) =>
        new(_legs, (command, ct) => { seen?.Add(command); return _legs.RunAsync(command, ct); }, folder => _setup.Trusted(folder));

    // Two flights' planners, refused for the repo's folder: one cause card with two starts.
    private async Task TwoStartsBlocked()
    {
        foreach (var n in new[] { 1, 2 })
        {
            (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = [n.ToString(System.Globalization.CultureInfo.InvariantCulture), $"Flight {n}"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        }
        _workers.Fail = Untrusted(Repo);
        (await Leg(Verbs.PlanFlight, "flight/TIA1")).Ok.ShouldBeFalse();
        (await Leg(Verbs.PlanFlight, "flight/TIA2")).Ok.ShouldBeFalse();
        _workers.Fail = null;
    }

    private void WriteClaudeJson(bool trusted) =>
        File.WriteAllText(_claudeJson, trusted
            ? $$"""{ "projects": { "{{ClaudeTrust.Key(Repo)}}": { "hasTrustDialogAccepted": true } } }"""
            : """{ "projects": { } }""");

    [Fact]
    public async Task SetupTrustRecordsThatFoldersTrustAndNoFolderKeepsTheWatchtowerFolder()
    {
        WriteClaudeJson(trusted: false);

        (await _setup.FixAsync(NodeSetup.TrustKey, Ct, folder: Repo)).ShouldBeNull();
        _setup.Trusted(Repo).ShouldNotBeNull();
        _setup.Trusted(_options.WatchtowerFolder).ShouldBeNull();

        (await _setup.FixAsync(NodeSetup.TrustKey, Ct)).ShouldBeNull();
        _setup.Trusted(_options.WatchtowerFolder).ShouldNotBeNull();
        _windows.ShouldBeEmpty("the record could be written, so no window opens");
    }

    [Fact]
    public async Task SetupTrustRefusesAFolderTheNodeStartsNoSessionIn()
    {
        WriteClaudeJson(trusted: false);
        var stranger = Path.Combine(_root, "elsewhere");

        var refusal = await _setup.FixAsync(NodeSetup.TrustKey, Ct, folder: stranger);

        refusal.ShouldNotBeNull().ShouldContain("not a folder the node starts a session in");
        _setup.Trusted(stranger).ShouldBeNull();
        File.ReadAllText(_claudeJson).ShouldNotContain("elsewhere");
        // The review clone cache, and a clone under it, are folders the node starts sessions in.
        var clone = Path.Combine(_options.DataFolder, "clones", "owner", "name");
        (await _setup.FixAsync(NodeSetup.TrustKey, Ct, folder: clone)).ShouldBeNull();
        _setup.Trusted(clone).ShouldNotBeNull();
    }

    [Fact]
    public async Task TheUntrustedCauseCardOffersTrustFirstWithTheWholePath()
    {
        await TwoStartsBlocked();

        var card = Cause();
        var trust = card.Choices[0];
        (trust.Label, trust.Verb, trust.Target).ShouldBe(("Trust tianwen", Verbs.Setup, Verbs.NodeTarget));
        trust.Args.ShouldBe(["trust", Repo]);
        card.Choices.Skip(1).ShouldAllBe(c => c.Label.StartsWith("Start again: ", StringComparison.Ordinal));
        card.Summary.ShouldNotBeNull().ShouldContain("Trust tianwen");
        card.Title.ShouldContain(Repo);
        card.Detail.ShouldNotBeNull().ShouldContain(Repo);
        card.Detail.ShouldNotBeNull().ShouldContain("Press Trust tianwen");
        card.Detail.ShouldContain("run claude in that folder once");
    }

    [Fact]
    public async Task PressingTrustTrustsTheFolderStartsEveryListedStartAndTheCardClosesNamingThem()
    {
        await TwoStartsBlocked();
        WriteClaudeJson(trusted: false);
        var seen = new List<CommandRequest>();
        var follow = FollowUp(seen);
        var trust = Cause().Choices[0];

        // What the press runs: the choice's own setup command, then the follow-up on its answer.
        (await _setup.FixAsync(trust.Args[0], Ct, folder: trust.Args[1])).ShouldBeNull();
        await follow.AfterTrustAsync(trust.Args[1], Ct);
        foreach (var code in new[] { "TIA1", "TIA2" })
        {
            await _legs.WhenNotStartingAsync(code, TimeSpan.FromSeconds(30), Ct);
        }

        _workers.Started.Count.ShouldBe(2);
        seen.Select(c => (c.Verb, c.Who)).ShouldBe([(Verbs.PlanFlight, NodePress.Who), (Verbs.PlanFlight, NodePress.Who)]);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == CardKinds.StartCause);
        var closed = _state.Cards().Single(c => c.Kind == CardKinds.StartCause);
        closed.Outcome.ShouldNotBeNull().ShouldContain("du1-tia1-plan");
        closed.Outcome.ShouldContain("du1-tia2-plan");
    }

    [Fact]
    public async Task WhereOnlyTheWindowOpenedTheCardSaysSoAndALaterLookStartsTheStartsOnceTheFolderReadsTrustedNeverBefore()
    {
        await TwoStartsBlocked();
        // No record can be written (Claude Code's file is not there): the titled window opens instead.
        File.Exists(_claudeJson).ShouldBeFalse();
        var follow = FollowUp();
        var time = new ManualTime(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero));
        var press = new NodePress(_state, (command, ct) => _legs.RunAsync(command, ct), time) { Trust = follow };
        var trust = Cause().Choices[0];

        (await _setup.FixAsync(trust.Args[0], Ct, folder: trust.Args[1])).ShouldBeNull();
        _windows.ShouldHaveSingleItem().Folder.ShouldBe(Repo);
        await follow.AfterTrustAsync(Repo, Ct);

        var card = Cause();
        card.Detail.ShouldNotBeNull().ShouldContain("The trust window is open");
        card.Choices.Length.ShouldBe(3);
        _workers.Started.ShouldBeEmpty();

        // Looks before the folder reads trusted start nothing.
        time.Advance(TimeSpan.FromMinutes(5));
        await press.PressAsync(Ct);
        time.Advance(TimeSpan.FromMinutes(5));
        await press.PressAsync(Ct);
        _workers.Started.ShouldBeEmpty();

        // The person accepted the prompt: the next look starts each blocked start, and no look after it starts them again.
        WriteClaudeJson(trusted: true);
        time.Advance(TimeSpan.FromSeconds(30));
        await press.PressAsync(Ct);
        foreach (var code in new[] { "TIA1", "TIA2" })
        {
            await _legs.WhenNotStartingAsync(code, TimeSpan.FromSeconds(30), Ct);
        }
        _workers.Started.Count.ShouldBe(2);
        _state.Cards().Single(c => c.Kind == CardKinds.StartCause).State.ShouldBe(CardState.Closed);

        time.Advance(TimeSpan.FromSeconds(30));
        await press.PressAsync(Ct);
        _workers.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task TheWatchtowersTrustIsFollowedByItsRestartOnlyOnceTheFolderReadsTrusted()
    {
        var seen = new List<CommandRequest>();
        var follow = new TrustFollowUp(_legs, (command, _) => { seen.Add(command); return Task.FromResult(new CommandResult { Ok = true, Who = "tests", Verb = command.Verb, Target = command.Target, Seq = 0 }); }, folder => _setup.Trusted(folder));
        var watchtower = _options.WatchtowerFolder;

        WriteClaudeJson(trusted: false);
        await follow.AfterWatchtowerTrustAsync(watchtower, Ct);
        seen.ShouldBeEmpty();

        (await _setup.FixAsync(NodeSetup.TrustKey, Ct)).ShouldBeNull();
        await follow.AfterWatchtowerTrustAsync(watchtower, Ct);
        var restart = seen.ShouldHaveSingleItem();
        (restart.Verb, restart.Target).ShouldBe((Verbs.RestartWatchtower, Verbs.WatchtowerTarget));
    }

    [Fact]
    public async Task AfterANodeRestartTheOpenCauseCardKeepsItsLinesAddsTheNextStartAndTrustStartsEveryOne()
    {
        await TwoStartsBlocked();
        // A node restart: the card is stored, the commander's lines are not.
        var fresh = new LegCommander(_state, _workers, _checks, _github, _git, new Planes(_git), _flights,
            new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1"), _clock);

        // (b) The next blocked start is added to the card's lines, not replacing them.
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["3", "Flight 3"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        _workers.Fail = Untrusted(Repo);
        (await fresh.RunAsync(new CommandRequest { Verb = Verbs.PlanFlight, Target = "flight/TIA3", Who = "tests" }, Ct)).Ok.ShouldBeFalse();
        _workers.Fail = null;
        var card = Cause();
        card.Title.ShouldContain("3 starts wait");
        card.Choices.Count(c => c.Label.StartsWith("Start again: ", StringComparison.Ordinal)).ShouldBe(3);

        // (a) Trust starts all three, and (c) each that comes up drops its line until the card closes naming them.
        WriteClaudeJson(trusted: true);
        await new TrustFollowUp(fresh, (command, ct) => fresh.RunAsync(command, ct), folder => _setup.Trusted(folder)).AfterTrustAsync(Repo, Ct);
        foreach (var code in new[] { "TIA1", "TIA2", "TIA3" })
        {
            await fresh.WhenNotStartingAsync(code, TimeSpan.FromSeconds(30), Ct);
        }
        _workers.Started.Count.ShouldBe(3);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == CardKinds.StartCause);
        _state.Cards().Single(c => c.Kind == CardKinds.StartCause).Outcome.ShouldNotBeNull().ShouldContain("du1-tia3-plan");
    }

    [Fact]
    public async Task AfterANodeRestartAGoAroundAndAWorkerStartKeepTheirLinesAndTrustStartsEachOne()
    {
        // A planner, a worker's start and a go-around worker, each refused for the repo's folder: one card with three starts.
        foreach (var n in new[] { 1, 2, 3 })
        {
            (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = [n.ToString(System.Globalization.CultureInfo.InvariantCulture), $"Flight {n}"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        }
        (await Leg(Verbs.PlanLeg, "flight/TIA2", "name=parser", "goal=Do it", "done-when=It is done")).Ok.ShouldBeTrue();
        (await Leg(Verbs.PlanLeg, "flight/TIA3", "name=moons", "goal=Do it", "done-when=It is done")).Ok.ShouldBeTrue();
        _state.PutLeg(_state.Legs("TIA3").Single() with { State = LegState.Failed, FinishedAt = _clock.GetUtcNow() });
        _workers.Fail = Untrusted(Repo);
        (await Leg(Verbs.PlanFlight, "flight/TIA1")).Ok.ShouldBeFalse();
        (await Leg(Verbs.StartLeg, "flight/TIA2/parser")).Ok.ShouldBeFalse();
        await Leg(Verbs.GoAround, "flight/TIA3/moons", "the", "check", "failed");
        _workers.Fail = null;
        var before = Cause();
        before.Choices.Where(c => c.Verb != Verbs.Setup).Select(c => c.Verb).Order().ShouldBe([Verbs.GoAround, Verbs.PlanFlight, Verbs.StartLeg]);

        // A node restart: the card is stored, the commander's lines are not; a refreshed card keeps every line, the go-around's included.
        var fresh = new LegCommander(_state, _workers, _checks, _github, _git, new Planes(_git), _flights, _options, _clock);
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["4", "Flight 4"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        _workers.Fail = Untrusted(Repo);
        (await fresh.RunAsync(new CommandRequest { Verb = Verbs.PlanFlight, Target = "flight/TIA4", Who = "tests" }, Ct)).Ok.ShouldBeFalse();
        _workers.Fail = null;
        var card = Cause();
        card.Title.ShouldContain("4 starts wait");
        card.Choices.Where(c => c.Verb != Verbs.Setup).Select(c => c.Verb).Order().ShouldBe([Verbs.GoAround, Verbs.PlanFlight, Verbs.PlanFlight, Verbs.StartLeg]);

        WriteClaudeJson(trusted: true);
        await new TrustFollowUp(fresh, (command, ct) => fresh.RunAsync(command, ct), folder => _setup.Trusted(folder)).AfterTrustAsync(Repo, Ct);
        foreach (var code in new[] { "TIA1", "TIA2", "TIA3", "TIA4" })
        {
            await fresh.WhenNotStartingAsync(code, TimeSpan.FromSeconds(30), Ct);
        }
        _workers.Started.Select(w => w.Name).Order().ShouldBe(["du1-tia1-plan", "du1-tia2-parser", "du1-tia3-moons", "du1-tia4-plan"]);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == CardKinds.StartCause);
    }
}
