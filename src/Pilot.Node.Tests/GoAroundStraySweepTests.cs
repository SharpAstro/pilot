using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1737: a findings go-around on a done leg starts its worker before the record puts the leg Flying, so the leg still says Done
/// (past StrayGrace) with the old WorkerJob when the stray sweep first sees the new session. The sweep must leave it alone.
/// </summary>
public sealed class GoAroundStraySweepTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string PrHead = "cafe0000aaaabbbbccccdddd";
    private const string PrUrl = "https://github.com/x/tianwen/pull/63";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2s-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SeededRepos _repos;

    public GoAroundStraySweepTests() => _repos = new SeededRepos(_root);

    private string Repo => Path.Combine(_root, "tianwen");

    public void Dispose() => _repos.Dispose();

    [Fact]
    public async Task AFindingsGoAroundsNewWorkerOfADoneLegPastTheGraceIsNotEndedBetweenItsStartAndItsRecord()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _repos.Git);
        _repos.Seed("tianwen");
        _repos.Run(Repo, "branch", "flight/tia1");
        var finished = DateTimeOffset.UtcNow - TimeSpan.FromHours(2);
        node.State.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = Repo, Issue = 1, Branch = "flight/tia1", Worktree = Path.Combine(_root, "plane-TIA1"),
            Base = "main", State = FlightState.Flying, CreatedAt = finished, PullRequest = 63, PullRequestUrl = PrUrl,
            Review = new ReviewRow { State = ReviewState.Changes, Reviewer = "du1-tia1-review", StartedAt = finished },
        });
        node.State.PutLeg(new LegRow
        {
            Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done, WorkerJob = "old00000",
            StartedAt = finished, FinishedAt = finished,
        });
        node.GitHub.Pr = GhAnswers.PullRequestByBranch(number: 63, head: PrHead, url: PrUrl);
        var commander = node.App.Services.GetRequiredService<LegCommander>();
        var commands = new List<CommandRequest>();
        var watch = new LegWatch(node.State, (c, _) => { commands.Add(c); return Task.FromResult(node.State.Complete(c, null)); }, TimeProvider.System)
        {
            Ledger = new SessionLedger(null, TimeProvider.System),
            LegsStarting = commander.LegsStarting,
        };
        node.Workers.OnStartAsync = async job =>
        {
            // The new session shows in the listing; the go-around has not recorded it yet.
            node.State.PutSession(new SessionRow
            {
                Id = job, SessionId = job + "-0000-4000-8000-000000000000", Name = "de1-tia1-parser", Kind = SessionKind.Background, Cwd = "/work",
                Role = SessionRole.Worker, Flight = "TIA1", Leg = "parser", State = SessionState.Working, ContextTokens = 1000, ContextWindow = 200_000, SpendWeighted = 0,
                LastResponseAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow,
            });
            await watch.LookAsync(Ct);
        };

        var result = await node.Client.SendAsync(new CommandRequest
        {
            Verb = Verbs.GoAround, Target = Verbs.LegTarget("TIA1", "parser"), Args = ["the review asked for changes"], Who = "gui",
        }, Ct);
        result.Response.ShouldNotBeNull().Error.ShouldBeNull();
        await commander.WhenNotStartingAsync("TIA1", TimeSpan.FromMinutes(5), Ct);

        node.Workers.Started.ShouldHaveSingleItem();
        commands.Where(c => c.Verb == Verbs.EndSession).ShouldBeEmpty();
        var leg = node.State.Legs("TIA1").Single();
        leg.State.ShouldBe(LegState.Flying);
        leg.WorkerJob.ShouldNotBe("old00000");
        node.State.Sessions().Select(s => s.Id).ShouldContain(leg.WorkerJob.ShouldNotBeNull());
        node.State.Cards().Where(c => c.Kind is LegWatch.StraySession or LegWatch.DoneWorkerEnded).ShouldBeEmpty();
    }
}
