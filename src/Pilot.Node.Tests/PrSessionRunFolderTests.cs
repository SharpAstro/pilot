using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1933: a PR fixer's or reviewer's <c>pilot run</c> runs in its own worktree. Called from the repo's main checkout, a relative --cwd (or none) is
/// taken from the worktree, a full path into the main checkout is refused naming the worktree's, and the answer names the folder the job runs in.
/// On the in-memory node with a fake job launcher: no process, no wall-clock wait.
/// </summary>
public sealed class PrSessionRunFolderTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string SessionGuid = "a1b2c3d4-0000-4000-8000-000000000001";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2prf-" + Guid.NewGuid().ToString("N")[..8]);
    private NodeHarness? _nodeOrNull;
    private NodeHarness _node { get => _nodeOrNull ?? throw new InvalidOperationException("_node is not set: InitializeAsync has not run"); set => _nodeOrNull = value; }

    private string Clone => Path.Combine(_root, "clone");

    private string Worktree => Path.Combine(Clone, ".claude", "worktrees", "fix-r-1");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(Clone, "src"));
        Directory.CreateDirectory(Path.Combine(Worktree, "src"));
        _node = await NodeHarness.StartAsync(Ct);
        var runner = _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        runner.Launcher = new FakeJobLauncher(TimeProvider.System);
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _node.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private void Session(string name, SessionRole role) => _node.State.PutSession(new SessionRow
    {
        Id = "a1b2c3d4", SessionId = SessionGuid, Name = name, Kind = SessionKind.Background, Cwd = Clone, Role = role,
        ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
    });

    private void Review(string? fixer, string? fixWorktree, string reviewer, string worktree, PrReviewState state = PrReviewState.Reviewed) => _node.State.PutPrReview(new PrReviewRow
    {
        Repo = "o/r", Number = 1, Url = "https://github.com/o/r/pull/1", Base = "main", Head = "abcdef0", ClonePath = Clone, Worktree = worktree,
        Reviewer = reviewer, Fixer = fixer, FixWorktree = fixWorktree, State = state, StartedAt = DateTimeOffset.UtcNow,
    });

    private async Task<(int Exit, string Output)> Run(string from, params string[] args)
    {
        var output = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, "run", .. args, "--", "echo x"], from, output, output, Ct, sessionId: SessionGuid);
        return (exit, output.ToString());
    }

    private async Task<JobRow> TheJobEnded()
    {
        var (changes, subscription) = StateChanges.Watch(_node.State);
        using (subscription)
        {
            JobRow? found = null;
            await changes.UntilAsync(() => _node.State.Jobs().SingleOrDefault() is { } job && job.EndedAt is not null && (found = job) is not null, TimeSpan.FromSeconds(25), Ct, "the job did not end");
            return found.ShouldNotBeNull();
        }
    }

    private void Fixer() { Session("se1-fix-o-r-1", SessionRole.Fixer); Review("se1-fix-o-r-1", Worktree, "se1-review-o-r-1", Path.Combine(_root, "elsewhere")); }

    private void Reviewer() { Session("se1-review-o-r-1", SessionRole.Reviewer); Review(null, null, "se1-review-o-r-1", Worktree); }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACwdOfSrcRunsInTheWorktreesSrcFromTheMainCheckout(bool fixer)
    {
        if (fixer) { Fixer(); } else { Reviewer(); }

        var (exit, output) = await Run(Clone, "--cwd", "src");

        exit.ShouldBe(0, output);
        (await TheJobEnded()).Cwd.ShouldBe(Path.Combine(Worktree, "src"));
        output.ShouldContain($"in {Path.Combine(Worktree, "src")}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoCwdRunsInTheWorktreeFromTheMainCheckout(bool fixer)
    {
        if (fixer) { Fixer(); } else { Reviewer(); }

        var (exit, output) = await Run(Clone);

        exit.ShouldBe(0, output);
        (await TheJobEnded()).Cwd.ShouldBe(Worktree);
        output.ShouldContain($"in {Worktree}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFullPathIntoTheMainCheckoutIsRefusedNamingTheWorktreesFolderAndQueuesNothing(bool fixer)
    {
        if (fixer) { Fixer(); } else { Reviewer(); }

        var (exit, output) = await Run(Clone, "--cwd", Path.Combine(Clone, "src"));

        exit.ShouldNotBe(0);
        output.ShouldContain(Path.Combine(Worktree, "src"));
        output.ShouldContain("would not run the PR's change");
        _node.State.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASessionOfNoPrKeepsTheCallersFolder()
    {
        Session("se1-adhoc", SessionRole.AdHoc);
        Review("se1-fix-o-r-1", Worktree, "se1-review-o-r-1", Path.Combine(_root, "elsewhere"));

        var (exit, output) = await Run(Clone, "--cwd", "src");

        exit.ShouldBe(0, output);
        (await TheJobEnded()).Cwd.ShouldBe(Path.Combine(Clone, "src"));
    }

    [Fact]
    public async Task AClosedReviewHoldsNoSessionToItsWorktree()
    {
        Session("se1-fix-o-r-1", SessionRole.Fixer);
        Review("se1-fix-o-r-1", Worktree, "se1-review-o-r-1", Worktree, PrReviewState.Closed);

        var (exit, output) = await Run(Clone, "--cwd", "src");

        exit.ShouldBe(0, output);
        (await TheJobEnded()).Cwd.ShouldBe(Path.Combine(Clone, "src"));
    }
}
