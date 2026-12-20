using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A readiness checker that answers what the test set, or fails, and keeps what it was asked.</summary>
internal sealed class FakeIssueReadinessChecker : IIssueReadinessChecker
{
    public ReadinessAnswer Answer { get; set; } = new(true, ["one goal", "tests are nameable"]);

    public string? Fails { get; set; }

    public List<IdeaText> Asked { get; } = [];

    public Task<ReadinessAnswer> CheckAsync(IdeaText issue, string repoPath, CancellationToken cancellationToken)
    {
        Asked.Add(issue);
        return Fails is { } why ? throw new FlightException(why) : Task.FromResult(Answer);
    }
}

/// <summary>A milestone suggester that answers what the test set, or fails, and keeps what it was asked.</summary>
internal sealed class FakeMilestoneSuggester : IMilestoneSuggester
{
    public Func<SuggestItem[], SuggestAnswer>? Answer { get; set; }

    public string? Fails { get; set; }

    public List<SuggestItem[]> Asked { get; } = [];

    /// <summary>When set, a suggestion waits for it before it answers: the test holds Claude at work.</summary>
    public Task? Gate { get; set; }

    /// <summary>Completed when a suggestion has been asked for and waits at <see cref="Gate"/>.</summary>
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Released once for each suggestion asked for, so a test can wait for a second one too.</summary>
    public SemaphoreSlim Entries { get; } = new(0);

    public async Task<SuggestAnswer> SuggestAsync(SuggestItem[] items, MilestoneContext[] open, string repoPath, CancellationToken cancellationToken)
    {
        Asked.Add(items);
        Entered.TrySetResult();
        Entries.Release();
        if (Gate is { } gate)
        {
            await gate.WaitAsync(cancellationToken);
        }
        return Fails is { } why ? throw new FlightException(why) : Answer?.Invoke(items) ?? new SuggestAnswer([], []);
    }
}

/// <summary>A repo of the test's own with milestones and open issues on a fake GitHub, and the commander that checks and sorts them.</summary>
public abstract class IssueBoardFixture : IDisposable
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2r-" + Guid.NewGuid().ToString("N")[..8]);
    internal readonly NodeState State;
    private readonly SeededRepos _repos;
    internal readonly FakeGitHub GitHub = new();
    internal readonly FakeIssueReadinessChecker Checker = new();
    internal readonly FakeMilestoneSuggester Suggester = new();
    internal readonly FakeIssueSplitter Splitter = new();
    internal readonly IdeaCommander Commander;

    /// <summary>A board on a node whose state is kept in <paramref name="journal"/> (an in-memory one when none is given).</summary>
    protected IssueBoardFixture(INodeJournal? journal = null)
    {
        State = new NodeState(journal ?? new InMemoryJournal(), TimeProvider.System);
        _repos = new SeededRepos(_root);
        _repos.Seed("pilot", remoteUrl: "https://github.com/SharpAstro/pilot.git");
        Commander = CommanderOver(State);
        GitHub.AddMilestone(Repo, IdeaIds.Milestone, openIssues: 3);
        GitHub.AddMilestone(Repo, "v1", new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), "The GPU work", openIssues: 1);
        GitHub.AddMilestone(Repo, "v2");
        GitHub.AddIssue(Repo, "Ring shadows", IdeaIds.Milestone, body: "on the planet");
        GitHub.AddIssue(Repo, "Fix the GPU crash", "v1");
        GitHub.AddIssue(Repo, "Loose end", null);
        GitHub.AddIssue(Repo, "Ring glow", IdeaIds.Milestone);
        GitHub.AddIssue(Repo, "Cache sky maps", null);
        GitHub.AddIssue(Repo, "Ring moons", IdeaIds.Milestone);
        GitHub.AddIssue(Repo, "Shipped already", "v1", open: false);
    }

    /// <summary>A commander of its own over <paramref name="state"/>, on this board's repos, GitHub and fakes: what a restarted node builds over the state it reloaded.</summary>
    internal IdeaCommander CommanderOver(NodeState state)
    {
        var planes = _repos.Planes();
        var flights = new FlightCommander(state, planes, TimeProvider.System, github: GitHub);
        var catalog = new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root]));
        return new IdeaCommander(state, planes, catalog, GitHub, new FakeIdeaMerger(), new FakeIdeaTidier(), new FakeIdeaRepoChooser(), flights, TimeProvider.System, null, Checker, Suggester, Splitter);
    }

    protected string Repo => Path.Combine(_root, "pilot");

    public virtual void Dispose()
    {
        _repos.Dispose();
        GC.SuppressFinalize(this);
    }

    internal Task<CommandResult> Run(string verb, string target, params string[] args) =>
        Commander.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = "tests" }, Ct);

    internal string? MilestoneOf(int number) => GitHub.MilestoneIssuesOf[Path.TrimEndingDirectorySeparator(Path.GetFullPath(Repo))].Values.Single(i => i.Number == number).Milestone;
}

/// <summary>check-ready: Claude's judgement of an issue or idea, kept on its row with the reasons and the time, through a fake checker.</summary>
public sealed class IssueReadyTests : IssueBoardFixture
{
    private static string Issue(int number) => IssueIds.Target("pilot", number);

    [Fact]
    public async Task AReadyIssueKeepsReadyWithItsReasonsAndTimeOnItsRowAndWritesNothingToGitHub()
    {
        var before = DateTimeOffset.UtcNow;

        var result = await Run(Verbs.CheckReady, Issue(2));

        result.Ok.ShouldBeTrue(result.Error);
        var answer = result.Readiness.ShouldNotBeNull();
        (answer.Note, answer.Readiness.ShouldNotBeNull().Ready).ShouldBe((null, true));
        answer.Readiness.Reasons.ShouldBe(["one goal", "tests are nameable"]);
        var row = State.Issues().Single(i => i.Number == 2);
        row.Readiness.ShouldBe(answer.Readiness);
        row.Readiness.ShouldNotBeNull().CheckedAt.ShouldBeGreaterThanOrEqualTo(before);
        Checker.Asked.Single().Title.ShouldBe("Fix the GPU crash");
        GitHub.Moves.ShouldBeEmpty();
        GitHub.Edits.ShouldBeEmpty();
    }

    [Fact]
    public async Task ANotReadyIssueKeepsNotReadyWithTheReasonsAndAnIdeaCanBeCheckedByItsIdeaTarget()
    {
        Checker.Answer = new ReadinessAnswer(false, ["two goals in one issue", "no test can be named", "which GPU?"]);

        var result = await Run(Verbs.CheckReady, IdeaIds.Target("pilot", 1));

        result.Ok.ShouldBeTrue(result.Error);
        var row = State.Issues().Single(i => i.Number == 1);
        row.Readiness.ShouldNotBeNull().Ready.ShouldBeFalse();
        row.Readiness.Reasons.ShouldBe(["two goals in one issue", "no test can be named", "which GPU?"]);
        Checker.Asked.Single().ShouldBe(new IdeaText("Ring shadows", "on the planet"));
        State.Issues().Where(i => i.Number != 1).ShouldAllBe(i => i.Readiness == null);
    }

    [Fact]
    public async Task AnAnswerStaysOnTheRowThroughAReadOfTheRepoAndIsReplacedByTheNextCheck()
    {
        await Run(Verbs.CheckReady, Issue(3));
        var first = State.Issues().Single(i => i.Number == 3).Readiness.ShouldNotBeNull();

        // A move reads the board again: GitHub knows nothing of readiness, so the row keeps it.
        (await Run(Verbs.SetMilestone, Issue(3), "v2")).Ok.ShouldBeTrue();
        State.Issues().Single(i => i.Number == 3).Readiness.ShouldBe(first);

        Checker.Answer = new ReadinessAnswer(false, ["now there is an open question"]);
        await Run(Verbs.CheckReady, Issue(3));
        var second = State.Issues().Single(i => i.Number == 3).Readiness.ShouldNotBeNull();
        second.Ready.ShouldBeFalse();
        second.Reasons.ShouldBe(["now there is an open question"]);
        second.CheckedAt.ShouldBeGreaterThanOrEqualTo(first.CheckedAt);
    }

    [Fact]
    public async Task ClaudeFailingIsANoteAndLeavesTheRowAsItWas()
    {
        await Run(Verbs.CheckReady, Issue(2));
        var kept = State.Issues().Single(i => i.Number == 2).Readiness;
        Checker.Fails = "it timed out";

        var result = await Run(Verbs.CheckReady, Issue(2));

        result.Ok.ShouldBeTrue(result.Error);
        var answer = result.Readiness.ShouldNotBeNull();
        answer.Readiness.ShouldBeNull();
        answer.Note.ShouldNotBeNull().ShouldContain("it timed out");
        State.Issues().Single(i => i.Number == 2).Readiness.ShouldBe(kept);
    }

    [Fact]
    public async Task AClosedIssueAndAMissingOneAndAWrongTargetAreRefused()
    {
        (await Run(Verbs.CheckReady, Issue(7))).Error.ShouldNotBeNull().ShouldContain("closed");
        (await Run(Verbs.CheckReady, Issue(99))).Error.ShouldNotBeNull().ShouldContain("no issue #99");
        (await Run(Verbs.CheckReady, "flight/PIL1")).Error.ShouldNotBeNull().ShouldContain("issue target");
        Checker.Asked.ShouldBeEmpty();
    }

    [Fact]
    public void ThePromptLetsOneGoalTakeSeveralLegs()
    {
        var prompt = ClaudeIssueReadinessChecker.Prompt(new IdeaText("Grade frames", "three parts"));

        prompt.ShouldContain("a goal that takes several legs is fine");
        prompt.ShouldNotContain("fits a single leg");
    }

    [Fact]
    public void TheAnswerIsReadFromTheJsonInClaudesWords()
    {
        var fenced = ClaudeIssueReadinessChecker.Read("```json\n{\"ready\": false, \"reasons\": [\"too big\", \" \", \"no tests\"]}\n```").ShouldNotBeNull();
        fenced.Ready.ShouldBeFalse();
        fenced.Reasons.ShouldBe(["too big", "no tests"]);
        var bare = ClaudeIssueReadinessChecker.Read("""{"ready": true}""").ShouldNotBeNull();
        bare.Ready.ShouldBeTrue();
        bare.Reasons.ShouldBeEmpty();
        ClaudeIssueReadinessChecker.Read("""{"reasons": ["no verdict"]}""").ShouldBeNull();
        ClaudeIssueReadinessChecker.Read("""{"ready": "yes"}""").ShouldBeNull();
        ClaudeIssueReadinessChecker.Read("not json").ShouldBeNull();
        ClaudeIssueReadinessChecker.Read("{ broken").ShouldBeNull();
    }
}
