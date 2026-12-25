using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Run anyway (#224): the overrule of a script the review refused or could not review, on fakes (a fake reviewer, a fake job launcher, a fake
/// delivery), so no claude and no real process starts and nothing waits on a wall clock. Who may press it is #208's rule: the person's press runs it,
/// an assistant's waits on a confirm card unless autopilot is on, and the watchtower, an investigator and a flight's session are refused.
/// </summary>
public sealed class RunAnywayTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Delete = "git branch -D old-branch";
    private const string Assistant = "pilot-33";
    private const string SessionId = "aa000000";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2anyway-" + Guid.NewGuid().ToString("N")[..8]);
    private NodeHarness? _node;

    private NodeHarness Node => _node ?? throw new InvalidOperationException("the node is started by InitializeAsync");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _node = await NodeHarness.StartAsync(Ct);
        var runner = Node.App.Services.GetRequiredService<JobRunner>();
        runner.Launcher = new FakeJobLauncher(TimeProvider.System);
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Node.Reviewer.Decide = r => FakeScriptReviewer.Refuse(r, 1, "git branch -D has no '# evidence:' and no guard before it");
        Node.State.PutSession(new SessionRow
        {
            Id = SessionId, SessionId = SessionId + "-0000-4000-8000-000000000000", Name = Assistant, Kind = SessionKind.Interactive, Role = SessionRole.Pilot, Cwd = _root,
            ContextTokens = 1_000, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UnixEpoch,
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_node is { } node)
        {
            await node.DisposeAsync();
        }
        TestDirs.DeleteTree(_root);
    }

    private Task<CommandResult> Send(CommandRequest command) => Node.App.Services.GetRequiredService<NodeCommands>().RunAsync(command, Ct);

    private static CommandRequest Command(string verb, string target, string who, bool agent, params string[] args) =>
        new() { Verb = verb, Target = target, Args = args, Who = who, Agent = agent };

    /// <summary>The refused run: the assistant's own session hands <see cref="Delete"/> over and the review refuses it, so its card stands open.</summary>
    private async Task<CardRow> RefusedAsync()
    {
        var refused = await Send(Command(Verbs.Run, Verbs.NodeTarget, Assistant, true, _root, "0", Delete));
        refused.Ok.ShouldBeFalse();
        Node.State.Jobs().ShouldBeEmpty();
        var card = Node.State.Cards(openOnly: true).ShouldHaveSingleItem();
        card.Kind.ShouldBe(CardKinds.ScriptRefused);
        return card;
    }

    private CardRow Reread(string id) => Node.State.Cards().Single(c => c.Id == id);

    private async Task AutopilotAsync(string state) =>
        (await Send(Command(Verbs.Set, Verbs.NodeTarget, "gui", false, "autopilot", state))).Error.ShouldBeNull();

    [Fact]
    public async Task TheRefusedCardOffersRunAnywayFirstWithTheRunToRepeat()
    {
        var card = await RefusedAsync();

        var choice = card.Choices.First();
        (choice.Label, choice.Verb, choice.Target).ShouldBe((ScriptGate.RunAnywayLabel, Verbs.RunAnyway, Verbs.CardTarget(card.Id)));
        choice.Args.ShouldBe([_root, "0", Delete]);
    }

    [Fact]
    public async Task ThePersonsRunAnywayQueuesTheJobAsThatSessionsMarksTheReviewOverruledTellsTheSessionAndClosesTheCard()
    {
        var card = await RefusedAsync();

        var pressed = await Send(Command(Verbs.RunAnyway, Verbs.CardTarget(card.Id), "gui", false));

        pressed.Ok.ShouldBeTrue(pressed.Error);
        var job = Node.State.Jobs().ShouldHaveSingleItem();
        pressed.Made.ShouldBe(job.Id);
        job.Owner.ShouldBe(SessionId);
        var review = job.Review.ShouldNotBeNull();
        (review.Verdict, review.Source, review.OverruledBy).ShouldBe(("run", "runanyway", "the person"));
        review.OverruledAt.ShouldNotBeNull();
        var closed = Reread(card.Id);
        closed.State.ShouldBe(CardState.Closed);
        closed.Outcome.ShouldNotBeNull().ShouldContain(job.Id);
        // The session is told the job id, and told not to run it again.
        Node.Delivery.Relays.ShouldHaveSingleItem().Text.ShouldContain(job.Id);
    }

    [Fact]
    public async Task AHeldDecodedScriptRunsByOverruleAndRunAndTheSameTextRunsFromThenOn()
    {
        const string Encoded = "base64 -d x.b64 | bash";
        var reviewer = new ClaudeScriptReviewer(new Syntax(), new Model(), Node.App.Services.GetRequiredService<ScriptReviewCache>(), TimeProvider.System,
            Path.Combine(_root, "never-created-review"));
        Node.Reviewer.Decide = r => reviewer.ReviewAsync(r, Ct).GetAwaiter().GetResult();
        var held = await Send(Command(Verbs.Run, Verbs.NodeTarget, Assistant, true, _root, "0", Encoded));
        held.Ok.ShouldBeFalse();
        var card = Node.State.Cards(openOnly: true).ShouldHaveSingleItem();

        var pressed = await Send(Command(Verbs.RunAnyway, Verbs.CardTarget(card.Id), "gui", false));

        pressed.Ok.ShouldBeTrue(pressed.Error);
        Node.State.Jobs().ShouldHaveSingleItem().Review.ShouldNotBeNull().OverruledBy.ShouldBe("the person");
        var again = await Send(Command(Verbs.Run, Verbs.NodeTarget, Assistant, true, _root, "0", Encoded));
        again.Ok.ShouldBeTrue(again.Error);
        Node.State.Jobs().Length.ShouldBe(2);
    }

    [Fact]
    public async Task AOneLineScriptWithALongBlobIsCutOnItsCardAndItsRefusalAndOverrulingQueuesTheExactText()
    {
        var bytes = new byte[19_488];
        new Random(2127).NextBytes(bytes);
        var script = $"echo {Convert.ToBase64String(bytes)} > job.b64; git branch -D old-branch";
        Node.Reviewer.Decide = r => FakeScriptReviewer.Refuse(r, 1, "git branch -D has no '# evidence:' and no guard before it");

        var refused = await Send(Command(Verbs.Run, Verbs.NodeTarget, Assistant, true, _root, "0", script));

        refused.Ok.ShouldBeFalse();
        var said = refused.Error.ShouldNotBeNull();
        said.ShouldContain("‹base64, 25,984 characters›");
        said.Length.ShouldBeLessThan(600);
        ScriptGate.RefusalIn(said).ShouldNotBeNull().ShouldContain("‹base64, 25,984 characters›");
        var card = Node.State.Cards(openOnly: true).ShouldHaveSingleItem();
        var detail = card.Detail.ShouldNotBeNull();
        detail[..detail.IndexOf("\n\nScript:\n", StringComparison.Ordinal)].Length.ShouldBeLessThan(600);
        detail.ShouldContain("‹base64, 25,984 characters›");
        var kept = ScriptGate.RequestOf(detail).ShouldNotBeNull().Script;
        kept.ShouldBe(Node.Reviewer.Calls.ShouldHaveSingleItem().Script);
        kept.ShouldContain(script);

        var pressed = await Send(Command(Verbs.RunAnyway, Verbs.CardTarget(card.Id), "gui", false));

        pressed.Ok.ShouldBeTrue(pressed.Error);
        card.Choices.First().Args.ShouldBe([_root, "0", script]);
        Node.State.Jobs().ShouldHaveSingleItem().Command.ShouldContain(script);
    }

    private sealed class Syntax : IShellSyntax
    {
        public Task<SyntaxResult> CheckAsync(string script, string shell, CancellationToken cancellationToken) => Task.FromResult(new SyntaxResult(true, 0, null));
    }

    // The held script never reaches the model.
    private sealed class Model : IScriptModel
    {
        public Task<ClaudeRun> RunAsync(IReadOnlyList<string> args, string prompt, string cwd, TimeSpan timeout, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("no model call was expected");
    }

    [Fact]
    public async Task OverruleOfAScriptFilesCardRunsThatTextAndItsJobsRowNamesTheFile()
    {
        var path = Path.Combine(_root, "wipe.ps1");
        File.WriteAllText(path, "Remove-Item -Recurse bin\n");
        const string Line = "pwsh -File wipe.ps1";
        (await Send(Command(Verbs.Run, Verbs.NodeTarget, Assistant, true, _root, "0", Line))).Ok.ShouldBeFalse();
        var card = Node.State.Cards(openOnly: true).ShouldHaveSingleItem();

        var pressed = await Send(Command(Verbs.RunAnyway, Verbs.CardTarget(card.Id), "gui", false));

        pressed.Ok.ShouldBeTrue(pressed.Error);
        var review = Node.State.Jobs().ShouldHaveSingleItem().Review.ShouldNotBeNull();
        review.OverruledBy.ShouldBe("the person");
        review.Files.ShouldNotBeNull().ShouldHaveSingleItem().Path.ShouldBe(path);
        Node.Reviewer.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AnOverruledConditionKeepsTheJobsRowOverruledWhenTheLinesFileIsReviewed()
    {
        File.WriteAllText(Path.Combine(_root, "train.ps1"), "exit 0\n");
        Node.Reviewer.Decide = r => r.Script == Delete ? FakeScriptReviewer.Refuse(r, 1, "git branch -D has no guard") : FakeScriptReviewer.Run(r);
        (await Send(Command(Verbs.Run, Verbs.NodeTarget, Assistant, true, Verbs.KeepArg, Verbs.RestartIfArg, Delete, _root, "0", "pwsh -File train.ps1"))).Ok.ShouldBeFalse();
        var card = Node.State.Cards(openOnly: true).ShouldHaveSingleItem();

        var pressed = await Send(Command(Verbs.RunAnyway, Verbs.CardTarget(card.Id), "gui", false));

        pressed.Ok.ShouldBeTrue(pressed.Error);
        var review = Node.State.Jobs().ShouldHaveSingleItem().Review.ShouldNotBeNull();
        review.OverruledBy.ShouldBe("the person");
        review.Files.ShouldNotBeNull().ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("Remove-Item -Recurse obj\n")]
    [InlineData(null)]
    public async Task OverruleAfterTheFileChangedIsRefusedAndTheCardStaysOpen(string? now)
    {
        var path = Path.Combine(_root, "wipe.ps1");
        File.WriteAllText(path, "Remove-Item -Recurse bin\n");
        (await Send(Command(Verbs.Run, Verbs.NodeTarget, Assistant, true, _root, "0", "pwsh -File wipe.ps1"))).Ok.ShouldBeFalse();
        var card = Node.State.Cards(openOnly: true).ShouldHaveSingleItem();
        if (now is null)
        {
            File.Delete(path);
        }
        else
        {
            File.WriteAllText(path, now);
        }

        var pressed = await Send(Command(Verbs.RunAnyway, Verbs.CardTarget(card.Id), "gui", false));

        pressed.Ok.ShouldBeFalse();
        pressed.Error.ShouldNotBeNull().ShouldContain("the file changed since this card: the session hands it over again");
        Node.State.Jobs().ShouldBeEmpty();
        Reread(card.Id).State.ShouldBe(CardState.Open);
    }

    [Fact]
    public async Task APressAnswerOfTheCardChoiceByThePersonRunsItToo()
    {
        var card = await RefusedAsync();

        var answered = await Send(Command(Verbs.Answer, Verbs.CardTarget(card.Id), "gui", false, ScriptGate.RunAnywayLabel));

        answered.Ok.ShouldBeTrue(answered.Error);
        Node.State.Jobs().ShouldHaveSingleItem().Review.ShouldNotBeNull().OverruledBy.ShouldBe("the person");
        Reread(card.Id).State.ShouldBe(CardState.Closed);
    }

    [Fact]
    public async Task AnAssistantsPressWithAutopilotOffRaisesTheAssistantAskCardAndRunsNothingUntilAllow()
    {
        var card = await RefusedAsync();

        var asked = await Send(Command(Verbs.RunAnyway, Verbs.CardTarget(card.Id), Assistant, true));

        asked.Ok.ShouldBeFalse();
        asked.Error.ShouldNotBeNull().ShouldContain("waits on their card");
        Node.State.Jobs().ShouldBeEmpty();
        var ask = Node.State.Cards(openOnly: true).Single(c => c.Kind == CardKinds.AssistantAsk);
        (ask.Bin, ask.AskedBy).ShouldBe((CardBin.ForYou, Assistant));
        ask.Choices.First().Verb.ShouldBe(Verbs.RunAnyway);
        Reread(card.Id).State.ShouldBe(CardState.Open);

        var allowed = await Send(Command(Verbs.Answer, Verbs.CardTarget(ask.Id), "gui", false, ask.Choices.First().Label));

        allowed.Ok.ShouldBeTrue(allowed.Error);
        Node.State.Jobs().ShouldHaveSingleItem().Review.ShouldNotBeNull().OverruledBy.ShouldBe("the person");
        Reread(card.Id).State.ShouldBe(CardState.Closed);
    }

    [Fact]
    public async Task AnAssistantsPressWithAutopilotOnRunsAtOnceWithAHandledCard()
    {
        var card = await RefusedAsync();
        await AutopilotAsync("on");

        var pressed = await Send(Command(Verbs.RunAnyway, Verbs.CardTarget(card.Id), Assistant, true));

        pressed.Ok.ShouldBeTrue(pressed.Error);
        var job = Node.State.Jobs().ShouldHaveSingleItem();
        job.Review.ShouldNotBeNull().OverruledBy.ShouldBe($"{Assistant} (autopilot)");
        Node.State.Cards().ShouldNotContain(c => c.Kind == CardKinds.AssistantAsk);
        var handled = Node.State.Cards().Single(c => c.Kind == CardKinds.NodeRan);
        (handled.Bin, handled.AskedBy).ShouldBe((CardBin.Handled, Assistant));
        Reread(card.Id).State.ShouldBe(CardState.Closed);
    }

    [Fact]
    public async Task TheWatchtowersAndAFlightSessionsPressesAreRefusedAndTheCardStaysOpen()
    {
        var card = await RefusedAsync();
        var lookout = $"{Node.Options.Machine.ToLowerInvariant()}-watchtower";
        Node.State.PutSession(new SessionRow
        {
            Id = "bb000000", SessionId = "bb000000-0000-4000-8000-000000000000", Name = "du1-tia1-parser", Kind = SessionKind.Background, Cwd = _root,
            Role = SessionRole.Worker, Flight = "TIA1", ContextTokens = 1_000, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0,
            StartedAt = DateTimeOffset.UnixEpoch,
        });

        foreach (var (who, agent) in new[] { (lookout, false), (lookout, true), ("du1-tia1-parser", true) })
        {
            var direct = await Send(Command(Verbs.RunAnyway, Verbs.CardTarget(card.Id), who, agent));
            direct.Ok.ShouldBeFalse();
            direct.Error.ShouldNotBeNull().ShouldContain("the person's");
            var answered = await Send(Command(Verbs.Answer, Verbs.CardTarget(card.Id), who, agent, ScriptGate.RunAnywayLabel));
            answered.Ok.ShouldBeFalse();
        }

        Node.State.Jobs().ShouldBeEmpty();
        Reread(card.Id).State.ShouldBe(CardState.Open);
        Node.State.Cards(openOnly: true).ShouldNotContain(c => c.Kind == CardKinds.AssistantAsk);
    }

    [Fact]
    public async Task ARunAnywayOnACardWhoseSessionEndedSaysSoAndRunsNothing()
    {
        var card = await RefusedAsync();
        Node.State.PutSession(Node.State.Sessions().Single(s => s.Id == SessionId) with { State = SessionState.Ended });

        var pressed = await Send(Command(Verbs.RunAnyway, Verbs.CardTarget(card.Id), "gui", false));

        pressed.Ok.ShouldBeFalse();
        pressed.Error.ShouldNotBeNull().ShouldContain("has ended, so nothing was run");
        Node.State.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task AfterAnOverruleTheSameScriptRunsWithNoReviewCallAndADifferentOneIsStillReviewed()
    {
        var card = await RefusedAsync();
        (await Send(Command(Verbs.RunAnyway, Verbs.CardTarget(card.Id), "gui", false))).Ok.ShouldBeTrue();
        var calls = Node.Reviewer.Calls.Count;

        var again = await Send(Command(Verbs.Run, Verbs.NodeTarget, Assistant, true, _root, "0", Delete));

        again.Ok.ShouldBeTrue(again.Error);
        Node.Reviewer.Calls.Count.ShouldBe(calls);
        Node.State.Jobs().Length.ShouldBe(2);
        Node.State.Jobs().ShouldAllBe(j => j.Review != null && j.Review.OverruledBy == "the person");

        (await Send(Command(Verbs.Run, Verbs.NodeTarget, Assistant, true, _root, "0", "git branch -D other-branch"))).Ok.ShouldBeFalse();
        Node.Reviewer.Calls.Count.ShouldBe(calls + 1);
    }

    [Fact]
    public async Task ARunAnywayOnAnUnreviewedSessionCardOverrulesItTheSameWay()
    {
        Node.Reviewer.Decide = r => FakeScriptReviewer.Unreviewed(r, "claude did not answer within 60 seconds");
        (await Send(Command(Verbs.Run, Verbs.NodeTarget, Assistant, true, _root, "0", "echo hi"))).Ok.ShouldBeFalse();
        var card = Node.State.Cards(openOnly: true).ShouldHaveSingleItem();
        card.Kind.ShouldBe(CardKinds.ScriptUnreviewed);
        card.Choices.Select(c => c.Verb).ShouldBe([Verbs.RunAnyway, Verbs.Dismiss], ignoreOrder: true);

        var pressed = await Send(Command(Verbs.RunAnyway, Verbs.CardTarget(card.Id), "gui", false));

        pressed.Ok.ShouldBeTrue(pressed.Error);
        Node.State.Jobs().ShouldHaveSingleItem().Review.ShouldNotBeNull().OverruledBy.ShouldBe("the person");
    }
}

/// <summary>A leg check's Run anyway (#224): the leg's finish runs again, its check now runs, and the leg goes on.</summary>
public sealed class RunAnywayTestsOnALeg : LegCommanderTestsBase
{
    [Fact]
    public async Task ALegChecksRunAnywayRunsTheCheckAgainAndTheLegGoesOn()
    {
        var flight = await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        await Leg(Verbs.Check, "flight/TIA1/parser", "1");
        await Leg(Verbs.Check, "flight/TIA1/parser", "2");
        var reviewer = new FakeScriptReviewer { Decide = r => FakeScriptReviewer.Unreviewed(r, "claude is not installed") };
        var cache = new ScriptReviewCache(null);
        var reviewed = new LegCommander(_state, _workers, new ReviewedCheckRunner(_checks, new ScriptGate(_state, reviewer, cache)), _github, _git, new Planes(_git), _flights,
            new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1"), TimeProvider.System);
        var held = await reviewed.RunAsync(new CommandRequest { Verb = Verbs.FinishLeg, Target = "flight/TIA1/parser", Args = ["done", "parser in"], Who = "tests" }, Ct);
        held.Ok.ShouldBeFalse();
        _checks.Runs.ShouldBeEmpty();
        var card = _state.Cards(openOnly: true).Single(c => c.Kind == CardKinds.ScriptUnreviewed);
        card.Choices.Select(c => c.Verb).ShouldContain(Verbs.RunAnyway);
        var services = new ServiceCollection().AddSingleton(reviewed).BuildServiceProvider();
        var overrule = new ScriptOverrule(_state, cache, TimeProvider.System, services);

        var pressed = await overrule.RunAsync(new CommandRequest { Verb = Verbs.RunAnyway, Target = Verbs.CardTarget(card.Id), Who = "gui" }, Ct);

        pressed.Ok.ShouldBeTrue(pressed.Error);
        _checks.Runs.ShouldNotBeEmpty();
        _state.Cards().Single(c => c.Id == card.Id).State.ShouldBe(CardState.Closed);
        _state.Legs(flight.Code).Single(l => l.Name == "parser").State.ShouldNotBe(LegState.Flying);
    }
}
