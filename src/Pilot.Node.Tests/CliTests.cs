using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The <c>pilot</c> CLI against a real node: one direct flight flown from it alone, and its refusals.</summary>
public sealed partial class CliTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2c-" + Guid.NewGuid().ToString("N")[..8]);
    private NodeHarness? _nodeOrNull;
    private NodeHarness _node { get => _nodeOrNull ?? throw new InvalidOperationException("_node is not set: InitializeAsync has not run"); set => _nodeOrNull = value; }
    private SeededRepos? _reposOrNull;
    private SeededRepos _repos { get => _reposOrNull ?? throw new InvalidOperationException("_repos is not set: InitializeAsync has not run"); set => _reposOrNull = value; }

    private string Repo => Path.Combine(_root, "tianwen");

    [Fact]
    public void PilotNodesPrintsAWatchtowerLineMarkedWhenChurning()
    {
        var now = new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);
        var calm = new WatchtowerHealth { State = SessionState.Idle, Id = "3a1b2c3d4e", StartedAt = now.AddHours(-2), ContextTokens = 41_000, ContextWindow = 200_000, StartsLast24h = 3 };

        NodeTargets.WatchtowerLine(calm, now).ShouldBe("watchtower idle · 3a1b2c3d · 2 h · 41k/200k · 3 started in 24 h");
        NodeTargets.WatchtowerLine(calm with { Churning = true, LastEndedBecause = "process gone" }, now)
            .ShouldEndWith("last ended: process gone  " + WatchtowerWords.ChurningMark);
        NodeTargets.WatchtowerLine(null, now).ShouldBe("no watchtower kept");
    }

    [Fact]
    public async Task PilotNodesStillListsAPeerThatDoesNotAnswer()
    {
        // Nothing listens on port 1.
        (await NodeTargets.WatchtowerLineAsync("127.0.0.1:1", TimeSpan.FromSeconds(1), Ct)).ShouldBe("watchtower: not reached (the node did not answer)");
    }

    [Fact]
    public async Task PilotScheduleKeepsAStandingJobSchedulesListsItAndScheduleStopEndsIt()
    {
        // A node with no watchtower keeps no standing job: refused, with the reason.
        var (refused, refusedOut, refusedError) = await Pilot(_root, "schedule", "1h", "sweep");
        refused.ShouldNotBe(0);
        (refusedOut + refusedError).ShouldContain("--no-watchtower");

        await using var node = await NodeHarness.StartAsync(Ct, watchtower: true);
        async Task<(int Exit, string Output, string Error)> Run(params string[] args)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var exit = await PilotCommand.RunAsync(["--node-socket", node.SocketPath, .. args], _root, output, error, Ct);
            return (exit, output.ToString(), error.ToString());
        }

        var (added, addedOut, addedError) = await Run("schedule", "1h", "sweep", "the", "flights");
        added.ShouldBe(0, addedOut + addedError);
        addedOut.ShouldContain("sj1");

        var (_, listed, _) = await Run("schedules");
        listed.ShouldContain("sj1");
        listed.ShouldContain("every 1h");
        listed.ShouldContain("sweep the flights");

        (await Run("schedule", "5m", "too often")).Exit.ShouldNotBe(0);

        var (stopped, stoppedOut, stoppedError) = await Run("schedule", "stop", "sj1");
        stopped.ShouldBe(0, stoppedOut + stoppedError);
        stoppedOut.ShouldContain("sj1");
        (await Run("schedules")).Output.ShouldNotContain("sj1");
        (await Run("schedule", "stop", "sj1")).Exit.ShouldNotBe(0);
    }

    public async ValueTask InitializeAsync()
    {
        // A repo with a bare origin, so a flight's push has somewhere to go: the same seed, laid on the in-memory git (#952), which the node runs on too.
        _repos = new SeededRepos(_root);
        SeedRepo.MakeOn(_repos, _root);
        _node = await NodeHarness.StartAsync(Ct, git: _repos.Git);
    }

    public async ValueTask DisposeAsync()
    {
        await _node.DisposeAsync();
        _repos.Dispose();
    }

    private string Git(string cwd, params string[] args) => _repos.Run(cwd, args);

    private async Task<(int Exit, string Output, string Error)> Pilot(string cwd, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, .. args], cwd, output, error, Ct);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task Ok(string cwd, params string[] args)
    {
        var (exit, output, error) = await Pilot(cwd, args);
        exit.ShouldBe(0, $"pilot {string.Join(' ', args)}: {output}{error}");
    }

    private async Task<(int Exit, string Output)> Logs(string folder, params string[] args)
    {
        var before = RollingLog.FolderOverride;
        RollingLog.FolderOverride = folder;
        try
        {
            var (exit, output, _) = await Pilot(_root, ["logs", .. args]);
            return (exit, output);
        }
        finally
        {
            RollingLog.FolderOverride = before;
        }
    }

    private string Own => _node.Options.Machine;

    private static string LogFolder(string root, string name = "logs") => Path.Combine(root, name);

    private static void Seed(string folder, string file, int from, int count)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllLines(Path.Combine(folder, file), Enumerable.Range(from, count).Select(i => $"2026-10-28 10:00:00.000 line {i}"));
    }

    [Fact]
    public async Task PilotLogsPrintsBothLogsUnderTheirPathsAndOneWhenNamed()
    {
        var folder = LogFolder(_root);
        Seed(folder, "gui.log", 1, 3);
        Seed(folder, "node.log", 1, 2);

        var (exit, both) = await Logs(folder);
        exit.ShouldBe(0);
        both.ShouldContain($"== {Own} gui: {Path.Combine(folder, "gui.log")} ==");
        both.ShouldContain($"== {Own} node: {Path.Combine(folder, "node.log")} ==");
        both.ShouldContain("line 3");

        var (_, gui) = await Logs(folder, "gui");
        gui.ShouldContain($"== {Own} gui:");
        gui.ShouldNotContain($"{Own} node:");
        var (_, node) = await Logs(folder, "node");
        node.ShouldContain($"== {Own} node:");
        node.ShouldNotContain($"{Own} gui:");
    }

    [Fact]
    public async Task PilotLogsTailTakesTheLastLinesAndReachesIntoTheRolledFile()
    {
        var folder = LogFolder(_root);
        Seed(folder, "gui.log", 6, 6);
        Seed(folder, "gui.1.log", 1, 5);

        var (_, last) = await Logs(folder, "gui", "--tail", "2");
        last.ShouldContain("line 11");
        last.ShouldContain("line 10");
        last.ShouldNotContain("line 9");

        var (_, reaching) = await Logs(folder, "gui", "--tail", "7");
        var lines = reaching.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(l => l.TrimEnd('\r')).ToArray();
        lines.Length.ShouldBe(7);
        lines[0].ShouldEndWith("line 5");
        lines[^1].ShouldEndWith("line 11");

        // Within the current file the rolled one is not read.
        (await Logs(folder, "gui", "--tail", "6")).Output.ShouldNotContain("line 5");
    }

    [Fact]
    public async Task PilotLogsSaysAMissingLogAndExitsZero()
    {
        var folder = LogFolder(_root, "no-logs");
        var (exit, output) = await Logs(folder, "gui");
        exit.ShouldBe(0);
        output.ShouldContain($"no gui log yet on {Own} at {Path.Combine(folder, "gui.log")}");

        Seed(folder, "node.log", 1, 1);
        var (both, text) = await Logs(folder);
        both.ShouldBe(0);
        text.ShouldContain($"no gui log yet on {Own} at");
        text.ShouldContain($"== {Own} node:");
    }

    [Fact]
    public async Task TheSessionsListShowsTheNodesCodeBeforeANameWithoutAMachinePrefix()
    {
        var code = _node.Options.Machine.ToLowerInvariant();
        SessionRow Row(string id, string name) => new()
        {
            Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = _root,
            Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        };
        _node.State.PutSession(Row("a1b2c3d4", "stargazer"));
        _node.State.PutSession(Row("b2c3d4e5", "zz9-other-worker"));

        var (exit, output, error) = await Pilot(_root, "sessions");

        exit.ShouldBe(0, error);
        output.ShouldContain($"a1b2c3d4  {code}-stargazer  ");
        output.ShouldContain("b2c3d4e5  zz9-other-worker  ");
        output.ShouldNotContain($"{code}-zz9");
    }

    [Fact]
    public void TheSessionsTextLeavesAPrefixedNameAsItIsAndAnUnprefixedOneAsItIsWithoutACode()
    {
        SessionRow Row(string name) => new()
        {
            Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = "/r",
            Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 1, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        };

        PilotCommand.Sessions([Row("stargazer")], "SE1").ShouldStartWith("a1b2c3d4  se1-stargazer  ");
        PilotCommand.Sessions([Row("de1-stargazer")], "SE1").ShouldStartWith("a1b2c3d4  de1-stargazer  ");
        PilotCommand.Sessions([Row("stargazer")]).ShouldStartWith("a1b2c3d4  stargazer  ");
    }

    [Fact]
    public async Task ADirectFlightIsFlownFromTheCliAloneUpToItsLanding()
    {
        // The controller, in the repo: a flight and its one leg.
        await Ok(Repo, "flight", "create", "1611", "Planets", "on", "the", "GPU");
        // The create started the flight's planner; this test flies the leg itself, so the planner's start is set aside.
        await _node.PlannedAsync();
        _node.Workers.Started.ShouldHaveSingleItem().Name.ShouldEndWith("-tia1611-plan");
        _node.Workers.Started.Clear();
        var flight = _node.State.Flights().Single();
        flight.Code.ShouldBe("TIA1611");
        await Ok(_root, "leg", "plan", "TIA1611", "gpu", "--goal", "Draw the planets on the GPU", "--done-when", "The capture shows them",
            "--check", "dotnet test --filter A", "--budget", "4000000", "--item", "Write the shader", "--item", "Capture it");
        await Ok(_root, "leg", "start", "TIA1611", "gpu");
        var worker = _node.Workers.Started.Single();
        worker.Brief.ShouldContain("check <step number>");
        worker.Brief.ShouldContain("leg finish done");

        // The worker, in its plane: it ticks its own steps, records an artifact and finishes, naming no leg.
        var plane = Path.Combine(flight.Worktree, "src");
        Directory.CreateDirectory(plane);
        File.WriteAllText(Path.Combine(plane, "shader.glsl"), "void main() {}\n");
        File.WriteAllBytes(Path.Combine(plane, "capture.png"), [0x89, 0x50, 0x4E, 0x47]);
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "The planet shader");
        await Ok(plane, "check", "1");
        await Ok(plane, "check", "capture");
        await Ok(plane, "artifact", "capture.png", "The planets");
        await Ok(plane, "leg", "finish", "done", "shader in, capture taken");

        var leg = _node.State.Legs("TIA1611").Single();
        leg.State.ShouldBe(LegState.Done);
        leg.Artifacts.ShouldHaveSingleItem().Location.ShouldBe(Path.Combine(plane, "capture.png"));
        Path.GetFullPath(_node.Checks.Runs.Single().Cwd).ShouldBe(Path.GetFullPath(flight.Worktree));
        // Finished by its own worker: left to say its report, stopped only after a grace.
        _node.Workers.Stopped.ShouldBeEmpty();
        // The black box says the worker ticked them; the node holds it open, so it is read shared.
        using (var box = new StreamReader(new FileStream(Path.Combine(_node.Options.DataFolder, "store", FileJournal.BlackBoxFile), FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
        {
            var checks = box.ReadToEnd().Split('\n').Where(l => l.Contains("\"verb\":\"check\"", StringComparison.Ordinal)).ToList();
            checks.Count.ShouldBe(2);
            checks.ShouldAllBe(l => l.Contains($"\"who\":\"{leg.Worker}\"", StringComparison.Ordinal));
        }

        // The controller: the PR, pushed for real, then the merge on the head reviewed, and the flight lands.
        await Ok(_root, "flight", "pr", "TIA1611");
        Git(Repo, "ls-remote", "origin", "flight/tia1611").ShouldNotBeEmpty();
        var created = _node.GitHub.Created.Single();
        (created.Branch, created.Base, created.Title).ShouldBe(("flight/tia1611", "main", "TIA1611: Planets on the GPU"));
        created.Body.ShouldContain("Closes #1611.");
        created.Body.ShouldContain("**gpu**: Draw the planets on the GPU");
        _node.State.Flights().Single().PullRequest.ShouldBe(71);
        // GitHub shows the head that was pushed, which the reviewer reads.
        var pushed = Git(plane, "rev-parse", "HEAD").Trim();
        _node.GitHub.Pr = _node.GitHub.PrOrThrow with { Head = pushed };

        // The PR opened a fresh reviewer in the plane; its pass, from there, offers the merge.
        var reviewer = _node.Workers.Started.Last();
        (reviewer.Name, reviewer.Plane).ShouldBe(("se1-tia1611-review".Replace("se1", _node.Options.Machine.ToLowerInvariant()), "tia1611"));
        reviewer.Brief.ShouldContain("Done when: The capture shows them");
        (await Pilot(_root, "cards")).Output.ShouldNotContain("ready to merge");
        await Ok(plane, "review", "pass", "the capture shows the planets; dotnet test passes");
        _node.State.Flights().Single().Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);

        // The PR is ready: a quiet For-you card with the merge on the head it was opened at (the node merges it at its next look);
        // answering it first merges and lands the flight.
        // Repo setup at the create raised its Handled cards first, so the card is found by kind, not by a fixed number.
        var ring = _node.State.Cards().Single(c => c.Kind == "pr-ready").Id;
        var (_, cards, _) = await Pilot(_root, "cards");
        cards.ShouldContain($"{ring}  for you  TIA1611's PR #71 is ready to merge");
        cards.ShouldContain($"1. Merge the PR: pilot answer {ring} 1");
        var (_, cardsMarkdown, _) = await Pilot(_root, "cards", "--output-format", "markdown");
        cardsMarkdown.ShouldContain($"## {ring} · for you · TIA1611's PR #71 is ready to merge");
        cardsMarkdown.ShouldContain($"`pilot answer {ring} 1`");
        (await Pilot(_root, "cards", "--output-format", "rich")).Output.ShouldBe(cardsMarkdown);
        (await Pilot(_root, "cards", "--output-format", "auto")).Output.ShouldBe(cards);
        await Ok(_root, "answer", ring, "1");
        // By rebase, the node's default merge method, so every commit's subject reaches main (tianwen#1783 was squashed).
        _node.GitHub.Merged.ShouldBe([(71, pushed, "rebase")]);
        _node.State.Flights().Single().State.ShouldBe(FlightState.Landed);
        var after = _node.State.Cards();
        after.Single(c => c.Id == ring).Outcome.ShouldBe(LegCommander.MergeLabel);
        after.Single(c => c.Kind == "landed").Bin.ShouldBe(CardBin.Handled);

        // Landed, it leaves status, which says how many it left out; --all shows it with its legs.
        var (_, inTheAir, _) = await Pilot(_root, "status");
        // The admission line names the Opus sessions counted; the test node's fake reviewer never ends, so it is not a flight in the air.
        inTheAir = string.Join('\n', inTheAir.Split('\n').Where(l => !l.StartsWith("Opus ", StringComparison.Ordinal)));
        inTheAir.ShouldNotContain("TIA1611");
        inTheAir.ShouldContain("No flights in the air.");
        inTheAir.ShouldContain("1 landed flight not shown: pilot status --all");
        (await Pilot(_root, "status", "--output-format", "markdown")).Output.ShouldContain("_1 landed flight not shown: `pilot status --all`_");
        var (_, status, _) = await Pilot(_root, "status", "--all");
        status.ShouldContain("TIA1611  Planets on the GPU  (tianwen #1611, landed)");
        status.ShouldContain("1. gpu: done, 2/2 steps");
        status.ShouldContain("artifact The planets:");
        status.ShouldNotContain("not shown");
        (await Pilot(_root, "status", "--all", "--output-format", "markdown")).Output.ShouldContain("### TIA1611 · Planets on the GPU");
    }

    [Fact]
    public async Task OutsideAPlaneALegMustBeNamedAndAPlaneWithoutAFlyingLegSaysSo()
    {
        await Ok(Repo, "flight", "create", "7");
        var plane = _node.State.Flights().Single().Worktree;

        var outside = await Pilot(_root, "check", "1");
        (outside.Exit, outside.Error).ShouldBe((2, "pilot: this folder is in no flight's plane; name the leg with --leg <code>/<leg>" + Environment.NewLine));

        var outsideWait = await Pilot(_root, "leg", "wait", "--for-file", "x.flag");
        (outsideWait.Exit, outsideWait.Error).ShouldBe((2, "pilot: this folder is in no flight's plane; name the leg with --leg <code>/<leg>" + Environment.NewLine));

        var idle = await Pilot(plane, "leg", "finish", "done");
        idle.Error.ShouldContain("TIA7 has no leg flying");

        await Ok(_root, "leg", "plan", "TIA7", "one", "--goal", "Do the work", "--done-when", "Its check passes", "--item", "a step");
        (await Pilot(_root, "check", "1", "--leg", "TIA7/one")).Exit.ShouldBe(0);
        _node.State.Legs("TIA7").Single().Checklist.Single().Done.ShouldBeTrue();
    }

    [Fact]
    public async Task PilotJobsNamesTheJobHoldingTheQueueOnlyWhileAJobWaits()
    {
        JobRow Job(string id, JobState state) => new()
        {
            Id = id, Command = "dotnet test", Cwd = _root, Owner = "a1b2c3d4", OwnerName = "se1-tia1-parser", State = state,
            LogPath = Path.Combine(_root, id + ".log"), Timeout = TimeSpan.FromHours(1), StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        };
        // Recovery runs in the background and fails any Running or Queued row it finds as left behind: let it finish first.
        await _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>().Recovered.WaitAsync(TimeSpan.FromSeconds(120), Ct); // budget: a saturated machine starts git, pwsh and the launch late; only a failing test waits it out (#743)
        _node.State.PutJob(Job("j1", JobState.Running));

        (await Pilot(_root, "jobs")).Output.ShouldNotContain("holds the queue");

        _node.State.PutJob(Job("j2", JobState.Queued));
        (await Pilot(_root, "jobs")).Output.ShouldContain("j1 holds the queue (se1-tia1-parser), held for 5m");
    }

    [Fact]
    public async Task PilotMergesPrintsTheOpenEntriesFirstPerRepoByPlaceThenTheEndedNewestFirstAtMostThirty()
    {
        var empty = await Pilot(_root, "merges");
        (empty.Exit, empty.Output).ShouldBe((0, "No merges.\n"));

        var at = DateTimeOffset.UtcNow.AddHours(-1);
        MergeRow Row(string flight, string repo, int pr, MergeEntryState state, int? place, string why, int minutes) => new()
        {
            Flight = flight, Repo = repo, Pr = pr, Head = $"{pr:x4}aaaabbbbcccc", Method = "rebase", State = state, Why = why, Place = place,
            AddedAt = at.AddMinutes(minutes), ChangedAt = at.AddMinutes(minutes + 1),
        };
        // Merging rows: open, and left alone by the node's own look, which no command drives here.
        _node.State.PutMerge(Row("TIA1", "tianwen", 61, MergeEntryState.Merged, null, "merged: the flight lands", 1));
        _node.State.PutMerge(Row("TIA2", "tianwen", 62, MergeEntryState.Merging, 2, "in the merge queue", 2));
        _node.State.PutMerge(Row("TIA3", "tianwen", 63, MergeEntryState.Merging, 1, "in the merge queue", 3));
        _node.State.PutMerge(Row("MOO4", "moons", 64, MergeEntryState.Merging, 1, "merging #64 (rebase)", 4));
        _node.State.PutMerge(Row("TIA5", "tianwen", 65, MergeEntryState.Dropped, null, "check build failed on 0041aaaa", 5));

        var (exit, output, _) = await Pilot(_root, "merges");

        exit.ShouldBe(0);
        output.ShouldBe(
            // A why that opens with the state's word stands for it (#1802): never "merging  · merging #64".
            "MOO4  #64  moons  1  0040aaaab  merging #64 (rebase)\n" +
            "TIA3  #63  tianwen  1  003faaaab  merging  · in the merge queue\n" +
            "TIA2  #62  tianwen  2  003eaaaab  merging  · in the merge queue\n" +
            "TIA5  #65  tianwen  -  0041aaaab  dropped  · check build failed on 0041aaaa\n" +
            "TIA1  #61  tianwen  -  003daaaab  merged: the flight lands\n");

        // Thirty rows at most: the open ones first, the oldest ended ones left out.
        for (var i = 0; i < 30; i++)
        {
            _node.State.PutMerge(Row($"OLD{i}", "tianwen", 100 + i, MergeEntryState.Dropped, null, "old", -60 + i));
        }
        var lines = (await Pilot(_root, "merges")).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(30);
        lines.Take(3).ShouldAllBe(l => l.Contains("  merging ", StringComparison.Ordinal));
        lines[3].ShouldStartWith("TIA5  ");
        lines.ShouldNotContain(l => l.StartsWith("OLD0  ", StringComparison.Ordinal));
    }

    // The node's only job once it holds, waited for as the state changes (no timer): the three job tests below run it on an in-memory
    // launcher (#933), so what starts and ends is the fake's, and a test of the CLI starts no real shell.
    private async Task<JobRow> TheJobUntil(Func<JobRow, bool> condition, string what)
    {
        var (changes, subscription) = StateChanges.Watch(_node.State);
        using (subscription)
        {
            JobRow? found = null;
            await changes.UntilAsync(() => _node.State.Jobs().SingleOrDefault() is { } job && condition(found = job), TimeSpan.FromSeconds(25), Ct, what);
            return found.ShouldNotBeNull();
        }
    }

    private FakeJobLauncher FakeJobs(Pilot.Node.Flights.JobRunner runner)
    {
        var launcher = new FakeJobLauncher(TimeProvider.System);
        runner.Launcher = launcher;
        return launcher;
    }

    [Fact]
    public async Task PilotRunAloneSendsTheExclusiveFlagAndTheJobIsABenchJob()
    {
        var runner = _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        FakeJobs(runner);
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        // The machine running the suite is not quiet: the test is about the flag, not the CPU.
        runner.BenchQuietCpu = 100;
        await Ok(_root, "run", "--alone", "--", "echo benched");
        // Let it end before the folder goes, or its log is still held.
        var job = await TheJobUntil(j => j.EndedAt is not null, "the bench job did not end");
        job.Kind.ShouldBe(JobKind.Bench);
        job.Local.ShouldBeFalse();
        global::Pilot.Commands.PilotCommand.JobLine(job).ShouldContain("bench");
    }

    [Fact]
    public void ASleptJobsLineSaysSlept()
    {
        var job = new JobRow
        {
            Id = "j7", Command = "echo hi", Cwd = "/r", State = JobState.Succeeded, LogPath = "/l", Timeout = TimeSpan.FromHours(1),
            StartedAt = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero), EndedAt = new DateTimeOffset(2026, 12, 20, 11, 13, 0, TimeSpan.Zero),
            SleptFor = TimeSpan.FromHours(2),
        };
        global::Pilot.Commands.PilotCommand.JobLine(job).ShouldContain("13m 0s (slept 2h 0m)");
    }

    /// <summary>--local after --alone reaches the node and stays on the job's row, so a later leg that sends a bench to a cloud VM can route on it (#823).</summary>
    [Fact]
    public async Task PilotRunAloneLocalSendsTheLocalFlagAndTheBenchJobKeepsItOnItsRow()
    {
        var runner = _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        FakeJobs(runner);
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        runner.BenchQuietCpu = 100;

        await Ok(_root, "run", "--alone", "--local", "--", "echo benched");

        for (var i = 0; _node.State.Jobs().Single().EndedAt is null; i++)
        {
            i.ShouldBeLessThan(300, "the bench job did not end");
            await Task.Delay(100, Ct);
        }
        var job = _node.State.Jobs().Single();
        (job.Kind, job.Local, job.Command).ShouldBe((JobKind.Bench, true, "echo benched"));
    }

    /// <summary>--gui reaches the node (the CLI sends <see cref="Verbs.GuiArg"/>, and the MCP run tool builds its call from the same command tree) and marks the job's row.</summary>
    [Fact]
    public async Task PilotRunGuiSendsTheGuiFlagAndTheJobRowIsMarkedGui()
    {
        var runner = _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        FakeJobs(runner);
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        runner.DesktopProbe = () => null;

        await Ok(_root, "run", "--gui", "--", "echo windowed");

        var job = await TheJobUntil(j => j.EndedAt is not null, "the GUI job did not end");
        job.Gui.ShouldBe(true);
        job.Command.ShouldBe("echo windowed");
    }

    /// <summary>PIL653: --keep reaches the node (<see cref="Verbs.KeepArg"/>), marks the row kept with a 24 h timeout, and the listing says so; --alone and --gui are refused with it.</summary>
    [Fact]
    public async Task PilotRunKeepMakesAKeptJobWithTheKeptTimeoutAndRefusesAloneAndGui()
    {
        var runner = _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        FakeJobs(runner);
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await Ok(_root, "run", "--keep", "--", "echo overnight");

        var job = await TheJobUntil(j => j.EndedAt is not null, "the kept job did not end");
        job.Kept.ShouldNotBeNull();
        job.Timeout.ShouldBe(TimeSpan.FromHours(24));
        PilotCommand.JobLine(job).ShouldContain("kept");

        var (aloneExit, _, aloneError) = await Pilot(_root, "run", "--keep", "--alone", "--", "echo x");
        aloneExit.ShouldNotBe(0);
        aloneError.ShouldContain("--keep");
        var (guiExit, _, guiError) = await Pilot(_root, "run", "--keep", "--gui", "--", "echo x");
        guiExit.ShouldNotBe(0);
        guiError.ShouldContain("--keep");
    }

    /// <summary>PIL653: <c>pilot job &lt;id&gt; stop</c> asks a running kept job to stop, and <c>follow</c> from a terminal is refused (no session to wake) and from nowhere for a missing job.</summary>
    [Fact]
    public async Task PilotJobStopAsksAKeptJobToStopAndFollowIsRefusedFromATerminal()
    {
        var runner = _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        FakeJobs(runner);
        runner.MinFreeMemory = 0;
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(120), Ct); // budget: a saturated machine starts git, pwsh and the launch late; only a failing test waits it out (#743)
        await Ok(_root, "run", "--keep", "--restart-if", "true", "--wake-when", "^done:", "--", "sleep 30; echo slept");
        var id = (await TheJobUntil(j => j.State == JobState.Running, "the job did not start")).Id;

        var (followExit, followOutput, _) = await Pilot(_root, "job", id, "follow");
        var (stopExit, stopOutput, stopError) = await Pilot(_root, "job", id, "stop");
        var (showExit, showOutput, _) = await Pilot(_root, "job", id);

        followExit.ShouldBe(1);
        followOutput.ShouldContain("a terminal has no session to wake");
        stopExit.ShouldBe(0, $"{stopOutput}{stopError}");
        stopOutput.ShouldContain($"asked job {id} to stop");
        showExit.ShouldBe(0);
        showOutput.ShouldContain("stop asked by");
        showOutput.ShouldContain("wakes when the last line of");
        showOutput.ShouldContain("follower: none");
        (await Pilot(_root, "run", "--wake-when", "^done:", "--", "echo x")).Error.ShouldContain("--keep");
        (await Pilot(_root, "run", "--keep", "--wake-when", "(", "--", "echo x")).Output.ShouldContain("regular expression");
    }

    /// <summary>PIL653: a node below wire 38 would take --keep for the folder, so the CLI refuses it in words before sending.</summary>
    [Fact]
    public void KeepIsRefusedAgainstANodeBelowWire38()
    {
        var node = new NodeInfo
        {
            WireVersion = 37, Version = "2.1.1", MachineName = "M", MachinePrefix = "M", ProcessId = 1, StartedAt = DateTimeOffset.UnixEpoch, DataFolder = "d", SocketPath = "s", Stream = "x",
        };
        KeptJobWire.WireProblem(node).ShouldNotBeNull().ShouldContain("38");
        KeptJobWire.WireProblem(node with { WireVersion = 38 }).ShouldBeNull();
    }

    /// <summary>PIL1853: a node below wire 41 would take --after=... for title words, so the CLI refuses it in words before sending.</summary>
    [Fact]
    public void AfterIsRefusedAgainstANodeBelowWire41()
    {
        var node = new NodeInfo
        {
            WireVersion = 40, Version = "2.1.1", MachineName = "M", MachinePrefix = "M", ProcessId = 1, StartedAt = DateTimeOffset.UnixEpoch, DataFolder = "d", SocketPath = "s", Stream = "x",
        };
        AfterFlagWire.WireProblem(node).ShouldNotBeNull().ShouldContain("41");
        AfterFlagWire.WireProblem(node with { WireVersion = 41 }).ShouldBeNull();
        NodeWire.Version.ShouldBeGreaterThanOrEqualTo(AfterFlagWire.MinWire);
    }

    /// <summary>PIL1853: flight create --after sends the code among create-flight's args, and the flight is made held on the first.</summary>
    [Fact]
    public async Task FlightCreateAfterMakesTheFlightHeldOnTheFirst()
    {
        await Ok(Repo, "flight", "create", "1611", "Planets", "on", "the", "GPU");
        await _node.PlannedAsync();
        _node.Workers.Started.Clear();

        await Ok(Repo, "flight", "create", "1612", "Fonts", "--after", "TIA1611");

        var second = _node.State.Flights().Single(f => f.Code == "TIA1612");
        second.State.ShouldBe(FlightState.Held);
        second.Connections.ShouldBe(["TIA1611"]);
        second.Title.ShouldBe("Fonts");
    }

    /// <summary>PIL1088 (#1088): --cwd is relative to the caller's folder, and the job's row and 'pilot job' show where it runs.</summary>
    [Fact]
    public async Task PilotRunCwdRunsTheJobInTheNamedSubfolderOfTheCallersFolder()
    {
        var runner = _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        FakeJobs(runner);
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var chess = Path.Combine(_root, "chess");
        Directory.CreateDirectory(chess);

        await Ok(_root, "run", "--cwd", "chess", "--", "echo chess");

        var job = await TheJobUntil(j => j.EndedAt is not null, "the job did not end");
        job.Cwd.ShouldBe(chess);
        (await Pilot(_root, "job", job.Id)).Output.ShouldContain($"in {chess}");
    }

    /// <summary>The node's own endpoint runs commands in the node process: the session to wake is the given session id (the row's), never the process environment's.</summary>
    [Fact]
    public async Task PilotRunOwnsTheJobBySessionIdTheHostGaveNotByTheProcessEnvironment()
    {
        var runner = _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        FakeJobs(runner);
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        _node.State.PutSession(new SessionRow
        {
            Id = "c3d4e5f6", SessionId = "c3d4e5f6-0000-4000-8000-000000000000", Name = "hosted", Kind = SessionKind.Background, Cwd = _root,
            Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });
        var output = new StringWriter();

        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, "run", "--", "echo hosted"], _root, output, new StringWriter(), Ct, sessionId: "c3d4e5f6-0000-4000-8000-000000000000");

        exit.ShouldBe(0, output.ToString());
        var job = await TheJobUntil(j => j.EndedAt is not null, "the job did not end");
        job.Owner.ShouldBe("c3d4e5f6");
    }

    /// <summary>
    /// pilot #1996: a resume moved the row to a new session id while its process ran on under the old one, which its tools still carry. Its
    /// <c>pilot run</c> is still its own: the job is owned by the row, not made "for a terminal", and its end is told to the row.
    /// </summary>
    [Fact]
    public async Task PilotRunUnderTheIdAResumeLeftBehindIsOwnedByTheRowAndItsEndToldToIt()
    {
        var runner = _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        FakeJobs(runner);
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var told = new System.Collections.Concurrent.ConcurrentQueue<CommandRequest>();
        runner.Say = (command, _) =>
        {
            told.Enqueue(command);
            return Task.FromResult(_node.State.Complete(command, null, way: SayWays.Relayed));
        };
        const string old = "01866cc0-1613-42e3-821c-eedbb68fd3df";
        _node.State.PutSession(new SessionRow
        {
            Id = "01866cc0", SessionId = "6c851eae-eda5-4539-ba8e-7ac08e6ff24c", EarlierSessionIds = [old], Name = "de1-con154-edge-mix", Kind = SessionKind.Background,
            Cwd = _root, Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });
        var output = new StringWriter();

        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, "run", "--", "echo resumed"], _root, output, new StringWriter(), Ct, sessionId: old);

        exit.ShouldBe(0, output.ToString());
        var job = await TheJobUntil(j => j.EndedAt is not null, "the job did not end");
        job.Owner.ShouldBe("01866cc0", "the row whose earlier id the caller runs under owns the job");
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (told.IsEmpty && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50, Ct);
        }
        told.ShouldContain(c => c.Target == Verbs.SessionTarget("01866cc0"), "the job's end is told to the row");
    }

    [Fact]
    public async Task PilotRunCwdOfAMissingFolderIsRefusedNamingTheResolvedPathAndQueuesNothing()
    {
        var (exit, output, error) = await Pilot(_root, "run", "--cwd", "nowhere", "--", "echo x");

        exit.ShouldNotBe(0);
        $"{output}{error}".ShouldContain(Path.Combine(_root, "nowhere"));
        _node.State.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task PilotRunCwdInsideAPlaneStaysInThePlane()
    {
        var runner = _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        FakeJobs(runner);
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var plane = Path.Combine(_root, "plane", "deep");
        var src = Path.Combine(plane, "src");
        Directory.CreateDirectory(src);
        _node.State.PutFlight(new FlightRow
        {
            Code = "PIL1088", Repo = "o/r", RepoPath = "r", Issue = 1, Branch = "flight/pil1088", Worktree = plane, Base = "main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        });

        var (exit, output, error) = await Pilot(plane, "run", "--cwd", Path.Combine("..", ".."), "--", "echo x");
        exit.ShouldNotBe(0);
        $"{output}{error}".ShouldContain("the job runs in the plane of PIL1088");
        _node.State.Jobs().ShouldBeEmpty();

        await Ok(plane, "run", "--cwd", "src", "--", "echo x");
        (await TheJobUntil(j => j.EndedAt is not null, "the job did not end")).Cwd.ShouldBe(src);
    }

    [Fact]
    public async Task PilotRunGuiWithAloneIsAUsageErrorAndStartsNothing()
    {
        var (exit, output, error) = await Pilot(_root, "run", "--gui", "--alone", "--", "echo", "x");

        exit.ShouldNotBe(0);
        $"{output}{error}".ShouldContain("--gui is for a job with a window");
        _node.State.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task PilotRunLocalWithoutAloneIsAUsageErrorAndStartsNothing()
    {
        var (exit, output, error) = await Pilot(_root, "run", "--local", "--", "echo", "x");

        exit.ShouldNotBe(0);
        $"{output}{error}".ShouldContain("--local is for a benchmark: use it with --alone");
        _node.State.Jobs().ShouldBeEmpty();
    }

    /// <summary>The node refuses a --local that is not after --alone too (a client of its own could send one).</summary>
    [Fact]
    public async Task TheNodeRefusesALocalRunThatIsNotAlone()
    {
        var sent = await _node.Client.SendAsync(new CommandRequest { Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = [Verbs.LocalArg, _root, "0", "echo", "x"], Who = "tests" }, Ct);

        sent.Response.ShouldNotBeNull().Error.ShouldBe("--local is for a benchmark: use it with --alone");
        _node.State.Jobs().ShouldBeEmpty();
    }

    /// <summary>pilot bench --local queues a local bench job; without it the job is the same but for the flag (#823).</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task PilotBenchLocalReachesTheNodeAsALocalBenchAndWithoutItTheBenchIsNot()
    {
        var runner = _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        runner.BenchQuietCpu = 100;
        // A bench names a repo the node knows, and it knows one by a flight made in it.
        await Ok(Repo, "flight", "create", "1611", "Planets", "on", "the", "GPU");
        await _node.PlannedAsync();

        var benchRun = _node.App.Services.GetRequiredService<Pilot.Node.Flights.BenchRun>();
        var first = await BenchRemoved(benchRun, [], "--ref", "HEAD", "--", "echo", "benched");
        await BenchRemoved(benchRun, [first], "--ref", "HEAD", "--local", "--", "echo", "benched");

        var benches = _node.State.Jobs().Where(j => j.Kind == JobKind.Bench).OrderBy(j => j.StartedAt).ToArray();
        benches.Select(j => j.Local).ShouldBe([false, true]);
        benches.Select(j => j.State).ShouldBe([JobState.Succeeded, JobState.Succeeded]);
        // The worktrees go after the card: the folder is not left behind for the next test.
        Directory.Exists(Path.Combine(Repo, ".claude", "worktrees", "b1")).ShouldBeFalse("bench worktree b1 is still there");
        Directory.Exists(Path.Combine(Repo, ".claude", "worktrees", "b2")).ShouldBeFalse("bench worktree b2 is still there");
    }

    // Queues a bench and awaits the node's own signal that it ended and its worktrees are removed (no folder or job-state poll);
    // a worktree still there fails the test with the reason the node gives. The wait is generous because a bench is a git
    // worktree and a shell on a machine that may be busy.
    private async Task<string> BenchRemoved(Pilot.Node.Flights.BenchRun benchRun, string[] known, params string[] args)
    {
        await Ok(_root, ["bench", "tianwen", .. args]);
        var jobId = _node.State.Jobs().Single(j => j.Kind == JobKind.Bench && !known.Contains(j.Id)).Id;
        var removals = await benchRun.WorktreesRemoved(jobId).WaitAsync(TimeSpan.FromSeconds(90), Ct); // budget: the bench's real pwsh and git run on a loaded machine; 90 s is the bound the old job-state poll had, not a raise
        var held = removals.Where(r => r.Why is not null).Select(r => $"{r.Worktree}: {r.Why}").ToArray();
        held.ShouldBeEmpty($"bench {jobId} left worktrees behind: {string.Join("; ", held)}");
        return jobId;
    }

    [Theory]
    [InlineData("--ref", "main", "--baseline", "main")]
    [InlineData("--baseline", "main")]
    [InlineData("--candidate", "main")]
    [InlineData("--fetch", "true")]
    public async Task PilotBenchWithBothOrNeitherOfARefAndAPairIsAUsageError(params string[] flags)
    {
        var (exit, output, error) = await Pilot(_root, ["bench", "tianwen", .. flags, "--", "echo", "x"]);

        exit.ShouldNotBe(0);
        $"{output}{error}".ShouldContain("bench takes one --ref, or a --baseline and a --candidate together");
        _node.State.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task PilotJobCancelForceSendsCancelJobWithForceAndTheJobEndsForced()
    {
        var runner = _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        FakeJobs(runner);
        runner.MinFreeMemory = 0;
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(120), Ct); // budget: a saturated machine starts git, pwsh and the launch late; only a failing test waits it out (#743)
        // Not a bare sleep, which the node refuses: the echo makes it a job.
        await Ok(_root, "run", "--", "sleep 30; echo slept");
        var id = (await TheJobUntil(j => j.State == JobState.Running, "the job did not start")).Id;

        var (exit, output, error) = await Pilot(_root, "job", id, "cancel", "--force");

        exit.ShouldBe(0, $"{output}{error}");
        var ended = await TheJobUntil(j => j.EndedAt is not null, "the job did not end");
        ended.State.ShouldBe(JobState.Cancelled);
        ended.Error.ShouldNotBeNull().ShouldStartWith("cancelled (forced) by ");
    }

    [Fact]
    public async Task PilotJobCancelWithoutForceIsAPlainCancel()
    {
        var runner = _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        FakeJobs(runner);
        runner.MinFreeMemory = 0;
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(120), Ct); // budget: a saturated machine starts git, pwsh and the launch late; only a failing test waits it out (#743)
        await Ok(_root, "run", "--", "sleep 30; echo slept");
        var id = (await TheJobUntil(j => j.State == JobState.Running, "the job did not start")).Id;

        await Ok(_root, "job", id, "cancel");
        var ended = await TheJobUntil(j => j.EndedAt is not null, "the job did not end");

        ended.Error.ShouldStartWith("cancelled by ");
    }

    [Fact]
    public async Task APausedJobReadsPausedWithItsTimeInJobsAndJob()
    {
        await _node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>().Recovered.WaitAsync(TimeSpan.FromSeconds(120), Ct); // budget: a saturated machine starts git, pwsh and the launch late; only a failing test waits it out (#743)
        _node.State.PutJob(new JobRow
        {
            Id = "j1", Command = "dotnet test", Cwd = _root, Owner = "a1b2c3d4", OwnerName = "se1-tia1-parser", State = JobState.Running,
            LogPath = Path.Combine(_root, "j1.log"), Timeout = TimeSpan.FromHours(1), StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            PausedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        });

        var jobs = await Pilot(_root, "jobs");
        jobs.Output.ShouldContain("j1  paused since ");
        jobs.Output.ShouldNotContain("running");
        (await Pilot(_root, "job", "j1")).Output.ShouldContain("j1  paused since ");
    }

    [Fact]
    public async Task JobPauseSendsTheReasonGivenWithWhy()
    {
        const string Why = "waits for the GPU; resume once the training job ends";

        await Pilot(_root, "job", "j1", "pause", "--why", Why);

        _node.Sent.All.Single(c => c.Verb == Verbs.PauseJob).Why.ShouldBe(Why);
    }

    [Fact]
    public async Task Leg_finish_accepts_verified_and_the_node_refuses_it_on_a_leg_that_is_not_failed()
    {
        var plane = await FlightWithAValidatorFlying("1612");

        var (exit, output, error) = await Pilot(plane, "leg", "finish", "verified", "--leg", "TIA1612/render");

        exit.ShouldNotBe(0);
        (output + error).ShouldContain("only a failed leg is verified done");
    }

    /// <summary>A flight whose first leg is done and whose second, render, has started: its validator is flying.</summary>
    private async Task<string> FlightWithAValidatorFlying(string number)
    {
        await Ok(Repo, "flight", "create", number);
        // The create starts the flight's planner off the reply; wait for it, or its start can land after the Clear below.
        await _node.PlannedAsync();
        var flight = _node.State.Flights().Single();
        await Ok(_root, "leg", "plan", flight.Code, "parser", "--goal", "Parse", "--done-when", "It parses");
        await Ok(_root, "leg", "plan", flight.Code, "render", "--goal", "Draw", "--done-when", "It draws", "--item", "Draw it");
        await Ok(_root, "leg", "start", flight.Code, "parser");
        _node.Workers.Started.Clear();
        // The node advances by itself: render has an earlier leg, so its validator starts, not its worker.
        await Ok(flight.Worktree, "leg", "finish", "done", "parsed");
        var validator = _node.Workers.Started.ShouldHaveSingleItem();
        validator.Brief.ShouldContain("leg validate go");
        validator.Brief.ShouldContain("leg validate no-go");
        return flight.Worktree;
    }

    [Fact]
    public async Task AValidatorAnsweringGoFromThePlaneStartsTheLegsWorker()
    {
        var plane = await FlightWithAValidatorFlying("8");

        await Ok(plane, "leg", "validate", "go", "files", "and", "types", "all", "there");

        var render = _node.State.Legs("TIA8").Single(l => l.Name == "render");
        (render.State, render.Validation).ShouldBe((LegState.Flying, LegValidation.Go));
        _node.Workers.Started.Count.ShouldBe(2);
        _node.Workers.Started.Last().Name.ShouldEndWith("-tia8-render");
        render.Worker.ShouldBe(_node.Workers.Started.Last().Name);
    }

    [Fact]
    public async Task AValidatorAnsweringNoGoFromThePlaneRingsAndTheLegStaysPlanned()
    {
        var plane = await FlightWithAValidatorFlying("9");

        await Ok(plane, "leg", "validate", "no-go", "Planet.cs is gone");

        var render = _node.State.Legs("TIA9").Single(l => l.Name == "render");
        (render.State, render.Validation).ShouldBe((LegState.Planned, LegValidation.NoGo));
        _node.Workers.Started.Count.ShouldBe(1);
        var card = _node.State.Cards(openOnly: true).Single(c => c.Kind == LegCommander.NoGoKind);
        (card.Bin, card.Detail).ShouldBe((CardBin.Ring, "Planet.cs is gone"));

        // Named, not by the folder, and refused when nothing is waiting.
        var again = await Pilot(plane, "leg", "validate", "go", "--leg", "TIA9/render");
        again.Exit.ShouldBe(1);
    }

    /// <summary>Pilot #1839: <c>leg plan ... --replaces &lt;old&gt;</c> sends <c>replaces=&lt;old&gt;</c>, so the node swaps the planned leg in one command.</summary>
    [Fact]
    public async Task LegPlanReplacesSendsReplacesAndSwapsThePlannedLeg()
    {
        await Ok(Repo, "flight", "create", "1611", "Planets", "on", "the", "GPU");
        await _node.PlannedAsync();
        await Ok(_root, "leg", "plan", "TIA1611", "gpu", "--goal", "Draw the planets", "--done-when", "The capture shows them");

        await Ok(_root, "leg", "plan", "TIA1611", "gpu2", "--replaces", "gpu", "--goal", "Draw them on the GPU", "--done-when", "The capture shows them");

        _node.State.Legs("TIA1611").Select(l => (l.Name, l.Order)).ShouldBe([("gpu2", 1)]);
        (await Pilot(Repo, "leg", "plan", "--help")).Output.ShouldContain("--replaces");
        (await Pilot(Repo, "leg", "plan", "--help")).Output.ShouldContain("rewrites it in place");
    }

    /// <summary>Pilot #1839: <c>flight plan --correct &lt;leg&gt;</c> sends <c>correct=&lt;leg&gt;</c>: the node refuses a leg it does not have, naming it.</summary>
    [Fact]
    public async Task FlightPlanCorrectSendsCorrectAndTheNodeRefusesAnUnknownLeg()
    {
        await Ok(Repo, "flight", "create", "1611", "Planets", "on", "the", "GPU");
        await _node.PlannedAsync();

        var (exit, output, error) = await Pilot(Repo, "flight", "plan", "TIA1611", "--correct", "gpu");

        exit.ShouldBe(1);
        (output + error).ShouldContain("TIA1611 has no leg gpu to correct");
        (await Pilot(Repo, "flight", "plan", "--help")).Output.ShouldContain("--correct");
    }

    /// <summary><c>issue priority</c> reaches the node as <see cref="Verbs.SetPriority"/> on the issue, with its level: the test repo is not on GitHub, so the node refuses, and the refusal names the verb and the issue.</summary>
    [Fact]
    public async Task IssuePriorityIsSentToTheNodeAsSetPriorityOnTheIssue()
    {
        var (exit, output, error) = await Pilot(Repo, "issue", "priority", "#12", "high");

        exit.ShouldBe(1);
        (output + error).ShouldContain("refused: set-priority issue/");
        (output + error).ShouldContain("tianwen/#12");
        (await Pilot(Repo, "issue", "priority", "--help")).Output.ShouldContain("none to clear it");
        (await Pilot(Repo, "issue", "priority", "nonsense", "high")).Exit.ShouldNotBe(0);
    }

    /// <summary>The node under test is not a pilot-node, so it refuses: the refusal shows <c>node restart</c> reached the node as <see cref="Verbs.RestartNode"/>, why words and all.</summary>
    [Fact]
    public async Task NodeRestartIsSentToTheNodeWhichRefusesWhenItIsNotAPilotNode()
    {
        var (exit, output, _) = await Pilot(_root, "node", "restart", "the", "settings", "changed");

        exit.ShouldBe(1);
        output.ShouldContain("is not pilot-node, so it cannot start a successor of itself");
        _node.State.Cards().ShouldNotContain(c => c.Kind == "restart");
        (await Pilot(_root, "node")).Exit.ShouldBe(2);
        var help = await Pilot(_root, "node", "restart", "--help");
        help.Output.ShouldContain("carry on");
        help.Output.ShouldContain("--why");
    }

    [Fact]
    public async Task ARefusalSaysWhyAndUsageAndAMissingNodeHaveTheirOwnExitCodes()
    {
        var refused = await Pilot(_root, "flight", "land", "TIA9");
        (refused.Exit, refused.Output.Trim()).ShouldBe((1, "refused: land flight/TIA9: There is no flight TIA9"));

        (await Pilot(_root, "flight", "launch")).Exit.ShouldBe(2);
        (await Pilot(_root)).Exit.ShouldBe(2);

        var output = new StringWriter();
        var error = new StringWriter();
        var gone = await PilotCommand.RunAsync(["--node-socket", Path.Combine(_root, "none.sock"), "status"], _root, output, error, Ct, nodeWait: TimeSpan.Zero);
        gone.ShouldBe(3);
        error.ToString().ShouldContain("no node answers");
    }

    /// <summary>A budget that ends before any node comes still says "no node answers" and exits 3, after waiting for it (and saying so on stderr).
    /// The wait runs on NodeWaitTests' jumping clock, so the default minute's backoff takes no wall-clock time.</summary>
    [Fact]
    public async Task ABudgetThatEndsWithNoNodeStillSaysNoNodeAnswersAndExits3()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var clock = new NodeWaitTests.JumpingClock();

        var exit = await PilotCommand.InvokeAsync(["--node-socket", Path.Combine(_root, "none.sock"), "status"], _root, output, error, "cli", bySession: true, console: false, Ct,
            nodeWait: NodeWait.DefaultBudget, nodeClock: clock);

        exit.ShouldBe(3);
        clock.Elapsed.ShouldBeGreaterThan(TimeSpan.FromSeconds(50));
        clock.Elapsed.ShouldBeLessThanOrEqualTo(NodeWait.DefaultBudget);
        error.ToString().ShouldContain("waiting for it");
        error.ToString().ShouldContain("no node answers on");
        error.ToString().ShouldContain("start it with pilot-gui or pilot-node");
    }

    /// <summary>A GO sent while the node is restarting (#1470) is filed once the successor is up: the command waits for the refused connect, reuses its request id, and the leg reads Go on the successor.</summary>
    [Fact]
    public async Task AValidatorsGoSentWhileTheNodeIsDownIsFiledOnceTheSuccessorIsUp()
    {
        var plane = await FlightWithAValidatorFlying("1470");
        var folder = _node.Folder;
        var socket = _node.SocketPath;
        await _node.StopKeepingFolderAsync();

        // The command is gated on the successor, not raced against it (#1825): SocketsHttpHandler's HTTP/1.1 pool opens a new connection off the
        // caller (HttpConnectionPool's connection injection yields to the thread pool first), so InvokeAsync hands back its task before any connect,
        // and a successor started right after could bind first and the command would never wait. The sink fires on the refusal and holds until the successor is up.
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var successorUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new List<string>();
        async Task Waiting(string line)
        {
            lock (lines)
            {
                lines.Add(line);
            }
            refused.TrySetResult();
            await successorUp.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        }

        var output = new StringWriter();
        var error = new StringWriter();
        var sending = PilotCommand.InvokeAsync(["--node-socket", socket, "leg", "validate", "go", "--leg", "TIA1470/render", "files", "and", "types", "all", "there"],
            plane, output, error, "cli", bySession: true, console: false, Ct, nodeClock: new NodeWaitTests.JumpingClock(), waiting: Waiting);

        await refused.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct).ShouldNotThrowAsync("the command never said it was waiting for the node");
        _node = await NodeHarness.StartAsync(Ct, git: _repos.Git, folder: folder);
        successorUp.SetResult();

        var exit = await sending.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        exit.ShouldBe(0, output.ToString() + error);
        lock (lines)
        {
            lines.ShouldContain(l => l.Contains("waiting for it"));
        }
        _node.State.Legs("TIA1470").Single(l => l.Name == "render").Validation.ShouldBe(LegValidation.Go);
    }

    /// <summary><c>flight adopt &lt;code&gt; --from &lt;node&gt;</c> reaches the node as <see cref="Verbs.AdoptFlight"/> on the flight, naming the node: the test node is in no fleet with ZZ9, so it refuses and says so; without --from it is a usage error.</summary>
    [Fact]
    public async Task FlightAdoptIsSentToTheNodeAsAdoptFlightNamingTheOldNode()
    {
        var (exit, output, error) = await Pilot(_root, "flight", "adopt", "TIA9", "--from", "ZZ9");

        exit.ShouldBe(1);
        (output + error).ShouldContain("refused: adopt-flight flight/TIA9: ");
        (output + error).ShouldContain("ZZ9 is not in ");
        (await Pilot(_root, "flight", "adopt", "TIA9")).Exit.ShouldNotBe(0);
        (await Pilot(_root, "flight", "adopt", "--help")).Output.ShouldContain("--from");
    }

    [Fact]
    public async Task TheWatchtowersCommandsAreSpelledAndItsCardsRaised()
    {
        await Ok(_root, "ring", "flight/TIA1", "TIA1 forks", "--detail", "SQLite or JSON");
        await Ok(_root, "flag", "node", "A quiet note");
        await Ok(_root, "handled", "node", "Went around TIA1/parser");

        _node.State.Cards().Select(c => (c.Bin, c.Title)).ShouldBe(
            [(CardBin.Handled, "Went around TIA1/parser"), (CardBin.ForYou, "A quiet note"), (CardBin.Ring, "TIA1 forks")]);
        var tell = await Pilot(_root, "tell", "hello");
        (tell.Exit, tell.Output.Trim()).ShouldBe((1, "refused: tell watchtower: this node keeps no watchtower (--no-watchtower)"));
    }

    [Fact]
    public async Task ChatNowReachesTheNodeAsChatNowAndItsRefusalSaysWhyNothingWasCancelled()
    {
        var now = await Pilot(_root, "chat", "now", "s1");
        (now.Exit, now.Output.Trim()).ShouldBe((1, "refused: chat-now watchtower: nothing is running: the watchtower is idle, so there is no turn to cancel and a message sent to it is answered at once"));

        var none = await Pilot(_root, "chat", "now");
        none.Exit.ShouldNotBe(0);
        _node.State.Cards().ShouldBeEmpty();
    }

    [Fact]
    public async Task ChatModelReachesTheNodeAsWatchtowerModelAndABadPairIsRefusedWithTheReason()
    {
        var bad = await Pilot(_root, "chat", "model", "opus-max");
        (bad.Exit, bad.Output.Trim()).ShouldBe((1, "refused: watchtower-model watchtower: watchtower-model never takes effort max: low, medium, high, xhigh or the bare model"));

        var switched = await Pilot(_root, "chat", "model", "opus-high");
        switched.Exit.ShouldBe(0, switched.Output);
        switched.Output.ShouldContain("watchtower-range saved as opus-high..");

        var none = await Pilot(_root, "chat", "model");
        none.Exit.ShouldNotBe(0);
    }

    [Fact]
    public void ACommandFromAClaudeSessionIsFromThatSessionByName()
    {
        var snapshot = new SnapshotEvent
        {
            Seq = 1,
            At = DateTimeOffset.UnixEpoch,
            Stream = "s",
            Notes = [],
            Sessions =
            [
                new SessionRow
                {
                    Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = "du1-watchtower", Kind = SessionKind.Background,
                    Cwd = "/w", Role = SessionRole.Watchtower, ContextTokens = 0, ContextWindow = 1, State = SessionState.Idle, SpendWeighted = 0,
                    StartedAt = DateTimeOffset.UnixEpoch,
                },
            ],
        };

        PilotCommand.Caller(snapshot, "A1B2C3D4-0000-4000-8000-000000000000").ShouldBe("du1-watchtower");
        PilotCommand.Caller(snapshot, "ffffffff-0000-4000-8000-000000000000").ShouldBe("cli");
        PilotCommand.Caller(snapshot, null).ShouldBe("cli");
    }

    [Fact]
    public void ACommandFromASessionIdTheNodeResumedPastIsStillThatSession()
    {
        var snapshot = new SnapshotEvent
        {
            Seq = 1,
            At = DateTimeOffset.UnixEpoch,
            Stream = "s",
            Notes = [],
            Sessions =
            [
                new SessionRow
                {
                    Id = "b1b2b3b4", SessionId = "b1b2b3b4-0000-4000-8000-000000000000", EarlierSessionIds = ["A1A2A3A4-0000-4000-8000-000000000000"],
                    Name = "du1-tia1-parser", Kind = SessionKind.Background, Cwd = "/w", Role = SessionRole.Worker, ContextTokens = 0, ContextWindow = 1,
                    State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UnixEpoch,
                },
            ],
        };

        PilotCommand.Caller(snapshot, "b1b2b3b4-0000-4000-8000-000000000000").ShouldBe("du1-tia1-parser");
        PilotCommand.Caller(snapshot, "a1a2a3a4-0000-4000-8000-000000000000").ShouldBe("du1-tia1-parser");
    }

    private static SnapshotEvent SnapshotWith(MachineRow? machine) => new()
    {
        Seq = 1, At = DateTimeOffset.UnixEpoch, Stream = "s", Notes = [], Sessions = [], Machine = machine,
    };

    private static MachineRow Machine(double cpu, long used, long total, MachineGpu? gpu = null) => new()
    {
        SampledAt = DateTimeOffset.UnixEpoch, CpuPercent = cpu, Cores = 8, MemoryUsed = used, MemoryTotal = total, Gpu = gpu,
    };

    [Fact]
    public void StatusSaysWhetherThisNodeRunsGuiJobsAndWhyNot()
    {
        // #1085: the node's CanRunGui and GuiReason (from JobRunner.GuiWhy) reach the status's gui line; an older node sends neither.
        PilotCommand.Status(SnapshotWith(null), canRunGui: true).ShouldContain("gui  this node can run GUI jobs (pilot run --gui)");
        PilotCommand.Status(SnapshotWith(null), canRunGui: false, guiReason: "the GUI lane is off (gui-slots is 0)")
            .ShouldContain("gui  this node cannot run GUI jobs: the GUI lane is off (gui-slots is 0)");
        PilotCommand.Status(SnapshotWith(null)).ShouldNotContain("gui  ");
        // A flight's own status is about the flight: no node line.
        PilotCommand.Status(SnapshotWith(null), code: "PIL1", canRunGui: true).ShouldNotContain("gui  ");
    }

    [Fact]
    public void StatusSaysTheMachineInALineWithItsGpu()
    {
        const long Gb = 1L << 30;
        var machine = Machine(34, 21 * Gb, 32 * Gb, new MachineGpu { Percent = 81, MemoryUsed = (long)(6.1 * Gb), MemoryTotal = 12 * Gb });

        machine.Line().ShouldBe("cpu 34% · gpu 81% (6.1/12 GB) · mem 21/32 GB");
        PilotCommand.Status(SnapshotWith(machine)).ShouldContain("machine  cpu 34% · gpu 81% (6.1/12 GB) · mem 21/32 GB");
        StatusMarkdown.Build(SnapshotWith(machine)).ShouldContain("- **machine** cpu 34% · gpu 81% (6.1/12 GB) · mem 21/32 GB");
    }

    [Fact]
    public void StatusSaysAHoldingFlightIsHoldingWithItsReason()
    {
        var flight = new FlightRow
        {
            Code = "TIA1", Repo = "o/r", RepoPath = "r", Issue = 1, Branch = "flight/tia1", Worktree = "w", Base = "main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
            Holding = new FlightHolding { Reason = "the watchtower is making the review's small fixes", Since = DateTimeOffset.UnixEpoch, By = "node" },
        };
        var snapshot = SnapshotWith(null) with { Flights = [flight] };

        PilotCommand.Status(snapshot).ShouldContain("At the gate · its plan is next, holding: the watchtower is making the review's small fixes");
        StatusMarkdown.Build(snapshot).ShouldContain("At the gate · its plan is next, holding: the watchtower is making the review's small fixes");
    }

    [Fact]
    public void StatusSaysAFlightStoppedByItsCiBudgetIsStoppedAndNamesTheCardNotTheHoldOfADoneLeg()
    {
        // pilot #1529: TIA2576 read "holding: the review-notes-2 leg is making the review's fixes" for a done leg while its pushes waited on TIA2576c7.
        var flight = new FlightRow
        {
            Code = "TIA2576", Repo = "o/r", RepoPath = "r", Issue = 2576, Branch = "flight/tia2576", Worktree = "w", Base = "main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
            Holding = new FlightHolding { Reason = "the review-notes-2 leg is making the review's fixes", Since = DateTimeOffset.UnixEpoch, By = "review-notes-2" },
            Ci = new FlightCi { CountedAt = DateTimeOffset.UnixEpoch, CappedWhy = "24.4 runner-hours of 8", CappedAt = DateTimeOffset.UnixEpoch },
        };
        var card = new CardRow
        {
            Id = "TIA2576c7", Bin = CardBin.Ring, Kind = CardKinds.CiCap, Subject = Verbs.FlightTarget("TIA2576"), Title = "TIA2576's CI spend passed its budget",
            State = CardState.Open, At = DateTimeOffset.UnixEpoch,
        };
        var snapshot = SnapshotWith(null) with { Flights = [flight], Cards = [card] };

        // #1891: the flight's line says its place, and a bracket never holds another, so the budget's figures follow a comma.
        foreach (var text in new[] { PilotCommand.Status(snapshot), StatusMarkdown.Build(snapshot) })
        {
            text.ShouldContain("stopped: CI, 24.4 runner-hours of 8");
            text.ShouldContain("card TIA2576c7: pushes wait for your answer");
        }
        PilotCommand.Status(snapshot).ShouldNotContain("is making the review's fixes");
        // Without the card (a client that has none to hand), the stop is still said.
        FlightWaiting.HoldingText(flight).ShouldBe("stopped: CI (24.4 runner-hours of 8): pushes wait for your answer");
    }

    [Fact]
    public void StatusSaysTheRedoAndModelOfALegsCurrentWorker()
    {
        var flight = new FlightRow
        {
            Code = "TIA1", Repo = "o/r", RepoPath = "r", Issue = 1, Branch = "flight/tia1", Worktree = "w", Base = "main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        };
        var leg = new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, GoArounds = 3, AttemptModel = "opus", AttemptEffort = "xhigh" };
        var snapshot = SnapshotWith(null) with { Flights = [flight], Legs = [leg] };

        PilotCommand.Status(snapshot).ShouldContain("go-around 3, redo 3, on Opus at xhigh");
        StatusMarkdown.Build(snapshot).ShouldContain("go-around 3, redo 3, on Opus at xhigh");
    }

    [Fact]
    public void StatusLeavesTheGpuOutOfTheMachineLineWhenTheNodeHasNone()
    {
        const long Gb = 1L << 30;
        var machine = Machine(7, 3 * Gb / 2, 16 * Gb);

        machine.Line().ShouldBe("cpu 7% · mem 1.5/16 GB");
        PilotCommand.Status(SnapshotWith(machine)).ShouldContain("machine  cpu 7% · mem 1.5/16 GB");
        StatusMarkdown.Build(SnapshotWith(machine)).ShouldContain("- **machine** cpu 7% · mem 1.5/16 GB");
        // A GPU whose memory the platform does not say still shows its share.
        Machine(7, Gb, 16 * Gb, new MachineGpu { Percent = 40 }).Line().ShouldBe("cpu 7% · gpu 40% · mem 1/16 GB");
    }

    [Fact]
    public void StatusPrintsNoMachineLineWhenTheSnapshotHasNoRow()
    {
        PilotCommand.Status(SnapshotWith(null)).ShouldNotContain("machine");
        StatusMarkdown.Build(SnapshotWith(null)).ShouldNotContain("machine");
    }

    [Fact]
    public async Task StatusWritesMarkdownForOutputFormatMarkdownAndPlainTextWhenNoHostCanRenderAuto()
    {
        // A leg start that outlasts the node's 90 s reply deadline on a loaded machine is answered queued, and the leg is not flying yet for the
        // check below: this test waits for the real answer.
        _node.App.Services.GetRequiredService<NodeCommands>().ReplyDeadline = TimeSpan.FromMinutes(10);
        await Ok(Repo, "flight", "create", "1611", "Planets", "on", "the", "GPU");
        var flight = _node.State.Flights().Single();
        await Ok(_root, "leg", "plan", "TIA1611", "gpu", "--goal", "Draw the planets", "--done-when", "The capture shows them", "--item", "Write the shader", "--item", "Capture it");
        await Ok(_root, "leg", "start", "TIA1611", "gpu");
        await Ok(flight.Worktree, "check", "1");
        File.WriteAllBytes(Path.Combine(flight.Worktree, "capture.png"), [0x89, 0x50, 0x4E, 0x47]);
        await Ok(flight.Worktree, "artifact", "capture.png", "The planets");

        var (_, markdown, _) = await Pilot(_root, "status", "--output-format", "markdown");
        markdown.ShouldContain("## Flights");
        markdown.ShouldContain("### TIA1611 · Planets on the GPU");
        markdown.ShouldContain("| 1 | gpu | flying | 1/2 |");
        // The node's copy is shown, not the plane's file, so it still renders once the plane's file is gone.
        var kept = _node.State.Flights().Single().Code;
        var copy = Directory.GetFiles(Path.Combine(Path.GetFullPath(_node.Options.DataFolder), "attachments", kept)).Single().Replace('\\', '/');
        markdown.ShouldContain($"![The planets]({copy})");
        markdown.ShouldNotContain(Path.Combine(flight.Worktree, "capture.png").Replace('\\', '/'));
        File.Delete(Path.Combine(flight.Worktree, "capture.png"));
        (await Pilot(_root, "status", "--output-format", "markdown")).Output.ShouldContain($"![The planets]({copy})");

        // pilot attachments lists the flight's copies with their paths, and every one with no argument.
        var (_, listed, _) = await Pilot(_root, "attachments", "TIA1611");
        listed.ShouldContain("TIA1611/gpu");
        listed.ShouldContain("The planets");
        listed.Replace('\\', '/').ShouldContain(copy);
        (await Pilot(_root, "attachments")).Output.ShouldBe(listed);
        (await Pilot(_root, "attachments", "TIA9999")).Output.ShouldBe("No attachments for TIA9999.\n");

        // The tests' host has no terminal, as the GUI's command bar and the MCP server have none: auto is plain, and rich the source.
        var (_, auto, _) = await Pilot(_root, "status");
        auto.ShouldContain("TIA1611  Planets on the GPU");
        auto.ShouldNotContain("##");
        (await Pilot(_root, "status", "--output-format", "rich")).Output.ShouldBe(markdown);
        (await Pilot(_root, "status", "--output-format", "plain")).Output.ShouldBe(auto);

        var (exit, _, error) = await Pilot(_root, "status", "--output-format", "html");
        exit.ShouldBe(2);
        error.ShouldContain("'html' not recognized");
    }

    [Fact]
    public async Task StatusHandsAutoAndRichToTheHostsRendererAndWritesPlainTextWhenItSettlesOnPlain()
    {
        // The same flight create as the sibling test: on a loaded machine it can outlast the node's 90 s reply deadline and be answered queued,
        // before the flight exists for the status below, so this test waits for the real answer too.
        _node.App.Services.GetRequiredService<NodeCommands>().ReplyDeadline = TimeSpan.FromMinutes(10);
        await Ok(Repo, "flight", "create", "1611", "Planets", "on", "the", "GPU");
        var asked = new List<string>();
        async Task<string> Run(bool renders, params string[] args)
        {
            var output = new StringWriter();
            await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, .. args], _root, output, new StringWriter(), Ct, rich: async (format, markdown, _, writer, _) =>
            {
                asked.Add(format);
                if (renders)
                {
                    await writer.WriteAsync("RENDERED " + (await markdown()).Split('\n')[0].TrimEnd('\r'));
                }
                return renders;
            });
            return output.ToString();
        }

        (await Run(renders: true, "status")).ShouldBe("RENDERED # pilot status");
        (await Run(renders: true, "status", "--output-format", "rich")).ShouldBe("RENDERED # pilot status");
        (await Run(renders: false, "status")).ShouldContain("TIA1611  Planets on the GPU");
        (await Run(renders: true, "status", "--output-format", "plain")).ShouldContain("TIA1611  Planets on the GPU");
        asked.ShouldBe(["auto", "rich", "auto"]);
    }

    [Theory]
    [InlineData("a|b", @"a\|b")]
    [InlineData("snake_case *x* [y] <z> `q`", @"snake\_case \*x\* \[y\] \<z\> \`q\`")]
    [InlineData("issue #12", "issue #12")]
    public void StatusMarkdownEscapesWhatMarkdownWouldActOn(string text, string escaped) =>
        Markdown.Text(text).ShouldBe(escaped);

    [Fact]
    public async Task CardsWriteMarkdownForOutputFormatMarkdownAndPlainTextWhenNoHostCanRenderAuto()
    {
        (await Pilot(_root, "cards", "--output-format", "markdown")).Output.ShouldBe("No open cards.\n");

        var snapshot = new SnapshotEvent { Seq = 1, At = DateTimeOffset.UnixEpoch, Stream = "s", Notes = [], Sessions = [], Cards =
        [
            new CardRow
            {
                Id = "c1", Bin = CardBin.ForYou, Kind = "landed", Subject = "flight/X1", Title = "older", At = DateTimeOffset.UnixEpoch,
                State = CardState.Open,
            },
            new CardRow
            {
                Id = "c2", Bin = CardBin.Ring, Kind = "pr-ready", Subject = "flight/X1", Title = "A|B is *ready*", Detail = "first\nsecond",
                Link = "https://example.com/pull/7", At = DateTimeOffset.UnixEpoch.AddHours(1), State = CardState.Open,
                Choices = [new CardChoice { Label = "Merge", Verb = "merge", Target = "flight/X1", Status = "passing" }],
            },
            new CardRow
            {
                Id = "c3", Bin = CardBin.ForYou, Kind = "landed", Subject = "flight/X0", Title = "done", At = DateTimeOffset.UnixEpoch,
                State = CardState.Closed, Outcome = "dismissed", ClosedBy = "cli",
            },
        ]};

        var markdown = CardsMarkdown.Build(snapshot);
        markdown.ShouldContain(@"## c2 · RING · A\|B is \*ready\*");
        markdown.ShouldContain("first\\\nsecond");
        markdown.ShouldContain("[https://example.com/pull/7](https://example.com/pull/7)");
        markdown.ShouldContain("1. Merge (checks passing): `pilot answer c2 1`");
        markdown.ShouldContain("or: `pilot dismiss c2`");
        markdown.IndexOf("## c2", StringComparison.Ordinal).ShouldBeLessThan(markdown.IndexOf("## c1", StringComparison.Ordinal));
        markdown.ShouldNotContain("c3");
        CardsMarkdown.Build(snapshot, all: true).ShouldContain("**closed**: dismissed, by cli");
        PilotCommand.Cards(snapshot).ShouldContain("c2  RING  A|B is *ready*");
    }

    [Fact]
    public void ReposWriteMarkdownWithTablesAndLeavePlainAsItWas()
    {
        RepoStatus[] rows =
        [
            new()
            {
                Name = "pilot", Path = "C:/r/pilot", Tracked = true, Flights = 2, DefaultBranch = "main", Branch = "main", Ahead = 1, Behind = 3,
                Worktrees = [new WorktreeStatus { Path = "C:/r/pilot/.claude/worktrees/x", Branch = "flight/X1", Flight = "X1", Dirty = true, Files = 2, Added = 5, Removed = 1 }],
                PullRequests =
                [
                    GhAnswers.OpenPullRequest(number: 7, title: "A|B is *ready*", head: "flight/X1", url: "https://example.com/pull/7", checks: "passing", labels: ["pilot node: SE1", "bug"]) with { Flight = "X1" },
                    GhAnswers.OpenPullRequest(number: 8, title: "wip", head: "wip", url: "https://example.com/pull/8", draft: true),
                ],
                Errors = ["gh offline"],
            },
            new() { Name = "other", Path = "C:/r/other", Branch = null },
        ];

        var markdown = ReposMarkdown.Build(rows, all: false);
        markdown.ShouldContain("## pilot");
        markdown.ShouldContain("main, clean, ahead 1, behind 3 of main, 2 flights");
        markdown.ShouldContain("| flight/X1 | X1 | dirty | 2 | +5 -1 |");
        markdown.ShouldContain(@"| [#7 A\|B is \*ready\*](https://example.com/pull/7) | flight/X1 | X1 | ready | passing | pilot node: SE1, bug |");
        markdown.ShouldContain("| [#8 wip](https://example.com/pull/8) | wip |  | draft |  |  |");
        markdown.ShouldContain("- gh offline");
        markdown.ShouldNotContain("other");
        ReposMarkdown.Build(rows, all: true).ShouldContain("(detached), clean, 0 flights, untracked");
        ReposMarkdown.Build([], all: false).ShouldBe(PilotCommand.Repos([], all: false));
        PilotCommand.Repos(rows, all: false).ShouldContain("PR #7 A|B is *ready*  flight/X1  X1  ready  checks passing  labels pilot node: SE1, bug");
        PilotCommand.Repos(rows, all: false).ShouldNotContain("draft  labels");
    }

    private static PullRequestsRow PeerReadRow(DateTimeOffset now) => new()
    {
        Orgs = ["SharpAstro"], ReadAt = now.AddMinutes(-2),
        PullRequests =
        [
            new PullRequestRow { Repo = "SharpAstro/pilot", Number = 7, Title = "Mine", Url = "https://github.com/SharpAstro/pilot/pull/7", Kind = PullRequestKind.Ready, Label = "Ready" },
            new PullRequestRow { Repo = "SharpAstro/tianwen", Number = 3, Title = "Theirs", Url = "https://github.com/SharpAstro/tianwen/pull/3", Kind = PullRequestKind.Ready, Label = "Ready" },
        ],
        RepoReads =
        [
            new PullRequestRepoRead("SharpAstro/pilot", now.AddSeconds(-20), "SE1"),
            new PullRequestRepoRead("SharpAstro/tianwen", now.AddMinutes(-2), "DE1"),
        ],
    };

    [Fact]
    public void PullRequestsSayWhichReposAPeerReadAndHowLongAgoInPlainAndMarkdownAndCountThemAtTheTop()
    {
        var now = new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
        var row = PeerReadRow(now);

        var plain = PullRequestsMarkdown.Plain(row, needsMe: false, now, "SE1").ReplaceLineEndings("\n");
        plain.ShouldContain("· read 2m ago · 1 repo read by DE1\n");
        plain.ShouldContain("  SharpAstro/tianwen  1  read by DE1 2 min ago\n");
        plain.ShouldContain("  SharpAstro/pilot  1\n");

        var markdown = PullRequestsMarkdown.Build(row, needsMe: false, now, "SE1").ReplaceLineEndings("\n");
        markdown.ShouldContain("1 repo read by DE1");
        markdown.ShouldContain("### [SharpAstro/tianwen](https://github.com/SharpAstro/tianwen) (1) · read by DE1 2 min ago\n");
        markdown.ShouldContain("(https://github.com/SharpAstro/pilot) (1)\n");

        // Without the node's name nothing is claimed.
        PullRequestsMarkdown.Plain(row, needsMe: false, now).ShouldNotContain("read by");
    }

    [Fact]
    public void StatusSaysWhichReposThisNodeReadAndWhichAPeerDid()
    {
        var snapshot = SnapshotWith(null) with { PullRequests = PeerReadRow(DateTimeOffset.UtcNow) };
        PilotCommand.Status(snapshot, thisNode: "SE1").ShouldContain("pr read  1 repo read here, 1 repo read by DE1 (2 min ago)");
        StatusMarkdown.Build(snapshot, thisNode: "SE1").ShouldContain("- **pr read** 1 repo read here, 1 repo read by DE1 (2 min ago)");
        PilotCommand.Status(SnapshotWith(null)).ShouldNotContain("pr read");
    }

    [Fact]
    public void PullRequestsPrintGroupedByRepoWithTheirLabelsAsPlainTextAndAsMarkdownTables()
    {
        var now = new DateTimeOffset(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);
        PullRequestRow Pr(string repo, int number, string title, PullRequestKind kind, string label, bool needsMe, int hoursAgo) => new()
        {
            Repo = repo, Number = number, Title = title, Url = $"https://github.com/{repo}/pull/{number}", Kind = kind, Label = label, NeedsMe = needsMe,
            Author = "sebgod", UpdatedAt = now.AddHours(-hoursAgo),
        };
        var row = new PullRequestsRow
        {
            Orgs = ["SharpAstro", "sebgod"], ReadAt = now.AddMinutes(-2),
            PullRequests =
            [
                Pr("SharpAstro/tianwen", 3, "A|B is *wip*", PullRequestKind.ChecksRunning, "Checks running 4/7", false, 30),
                Pr("SharpAstro/pilot", 7, "Ready one", PullRequestKind.Ready, "Ready", true, 3) with { Flight = "PIL7", Review = PullRequestReview.Passed, ReviewUrl = "https://github.com/SharpAstro/pilot/pull/7#issuecomment-1" },
                Pr("sebgod/mercury", 9, "Old", PullRequestKind.Conflicts, "Conflicts", true, 24 * 400),
            ],
            Errors = [new PullRequestsError { Org = "sebgod", Message = "gh offline" }],
        };

        var plain = PullRequestsMarkdown.Plain(row, needsMe: false, now).ReplaceLineEndings("\n");
        plain.ShouldContain("3 open · 1 ready · 1 checks running · 1 conflicts · read 2m ago");
        // An org line with its counts, its repos indented under it, their PRs under those.
        plain.ShouldContain("SharpAstro  2 open · 1 ready · 1 checks running\n  SharpAstro/pilot  1\n      #7 Ready one  Ready  PIL7  sebgod  review passed  updated 3h ago");
        plain.ShouldContain("      #3 A|B is *wip*  Checks running 4/7  sebgod  updated 1d ago");
        plain.ShouldContain("updated 400d ago");
        // The org that could not be read says so under its own line, with its PRs of the last read.
        plain.ShouldContain("sebgod  1 open · 1 conflicts\n  ! gh offline\n  sebgod/mercury  1\n");
        // The orgs, then their repos, by name, so a group never moves when a PR's state changes.
        new[] { "sebgod  1 open", "sebgod/mercury  1", "SharpAstro  2 open", "SharpAstro/pilot  1", "SharpAstro/tianwen  1" }.Select(l => plain.IndexOf(l, StringComparison.Ordinal)).ShouldBeInOrder();

        var needsMe = PullRequestsMarkdown.Plain(row, needsMe: true, now).ReplaceLineEndings("\n");
        needsMe.ShouldNotContain("tianwen");
        needsMe.ShouldContain("#9 Old");
        // The counts stay the whole org's, as the summary line's are the whole row's.
        needsMe.ShouldContain("SharpAstro  2 open · 1 ready · 1 checks running\n  SharpAstro/pilot  1\n");

        var markdown = PullRequestsMarkdown.Build(row, needsMe: false, now).ReplaceLineEndings("\n");
        markdown.ShouldContain("## [SharpAstro](https://github.com/SharpAstro) · 2 open · 1 ready · 1 checks running\n\n### [SharpAstro/pilot](https://github.com/SharpAstro/pilot) (1)");
        markdown.ShouldContain("## [sebgod](https://github.com/sebgod) · 1 open · 1 conflicts\n\n- gh offline\n\n### [sebgod/mercury]");
        markdown.ShouldContain("| Ready | [#7 Ready one](https://github.com/SharpAstro/pilot/pull/7) | PIL7 | sebgod | [passed](https://github.com/SharpAstro/pilot/pull/7#issuecomment-1) | 3h ago |");
        markdown.ShouldContain(@"[#3 A\|B is \*wip\*]");

        // The row's rate-limit note stays at the foot, on its own; an org with nothing to show still prints when its read failed.
        var limited = row with { Note = "Rate-limited by GitHub until 14:05; reading again then", Orgs = ["SharpAstro", "sebgod", "quiet"] };
        PullRequestsMarkdown.Plain(limited, needsMe: false, now).ReplaceLineEndings("\n").ShouldEndWith("quiet  0 open\n! Rate-limited by GitHub until 14:05; reading again then\n");
        PullRequestsMarkdown.Build(limited, needsMe: false, now).ReplaceLineEndings("\n").ShouldEndWith("## [quiet](https://github.com/quiet) · 0 open\n\n- Rate-limited by GitHub until 14:05; reading again then\n");
        // Nothing needs the person in an org that failed: its error is still said, and an org with nothing and no error is not.
        var failed = new PullRequestsRow { Orgs = ["SharpAstro", "sebgod"], ReadAt = now, PullRequests = [row.PullRequests[0]], Errors = row.Errors };
        PullRequestsMarkdown.Plain(failed, needsMe: true, now).ReplaceLineEndings("\n").ShouldBe("No pull requests need you in SharpAstro, sebgod.\n! sebgod: gh offline\n");

        PullRequestsMarkdown.Plain(null, needsMe: false, now).ShouldContain("pilot prs --refresh");
        PullRequestsMarkdown.Plain(new PullRequestsRow { Orgs = ["SharpAstro", "sebgod"], ReadAt = now }, needsMe: false, now).ShouldBe("No open pull requests in SharpAstro, sebgod.\n");
        PullRequestsMarkdown.Plain(new PullRequestsRow { Orgs = ["SharpAstro"], ReadAt = now, PullRequests = [row.PullRequests[0]] }, needsMe: true, now).ShouldBe("No pull requests need you in SharpAstro.\n");
    }

    [Fact]
    public void AReviewStillRunningReadsInProgressInTheListAndTheTable()
    {
        var now = new DateTimeOffset(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);
        var row = new PullRequestsRow
        {
            Orgs = ["SharpAstro"], ReadAt = now,
            PullRequests =
            [
                new PullRequestRow
                {
                    Repo = "SharpAstro/pilot", Number = 5, Title = "Running", Url = "https://github.com/SharpAstro/pilot/pull/5", Kind = PullRequestKind.Ready,
                    Label = "Ready", Author = "sebgod", UpdatedAt = now, Review = PullRequestReview.Reviewing,
                    ReviewUrl = "https://github.com/SharpAstro/pilot/pull/5#issuecomment-5",
                },
            ],
        };
        var plain = PullRequestsMarkdown.Plain(row, needsMe: false, now).ReplaceLineEndings("\n");
        var markdown = PullRequestsMarkdown.Build(row, needsMe: false, now).ReplaceLineEndings("\n");
        plain.ShouldContain("review in progress");
        plain.ShouldNotContain("review reviewing");
        markdown.ShouldContain("[in progress](https://github.com/SharpAstro/pilot/pull/5#issuecomment-5)");
        markdown.ShouldNotContain("reviewing");
    }

    [Fact]
    public void PullRequestsHintHowToFixAReviewThatAsksForChangesInBothOutputsAndNothingElse()
    {
        var now = new DateTimeOffset(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);
        PullRequestRow Pr(int number, string? flight, string? review) => new()
        {
            Repo = "SharpAstro/pilot", Number = number, Title = $"T{number}", Url = $"https://github.com/SharpAstro/pilot/pull/{number}", Kind = PullRequestKind.Ready,
            Label = "Ready", Author = "sebgod", UpdatedAt = now, Flight = flight, Review = review,
        };
        var row = new PullRequestsRow
        {
            Orgs = ["SharpAstro"], ReadAt = now,
            PullRequests = [Pr(1, null, PullRequestReview.Changes), Pr(2, "PIL2", PullRequestReview.Changes), Pr(3, null, PullRequestReview.Passed), Pr(4, "PIL4", null)],
        };
        var plain = PullRequestsMarkdown.Plain(row, needsMe: false, now).ReplaceLineEndings("\n");
        var markdown = PullRequestsMarkdown.Build(row, needsMe: false, now).ReplaceLineEndings("\n");
        foreach (var (output, prefix) in new[] { (plain, "          -> "), (markdown, "- #") })
        {
            output.ShouldContain("pilot review fix SharpAstro/pilot#1");
            output.ShouldContain("PIL2's review-changes card with Fix the review's findings");
            // Two hints, for the two rows whose review asks for changes; none for a passed or an unreviewed one.
            output.Split('\n').Count(l => l.Contains("review asks for changes")).ShouldBe(2);
            output.ShouldNotContain("#3: review");
            output.ShouldNotContain("PIL4's");
        }
        plain.ShouldContain("          -> review asks for changes: pilot review fix SharpAstro/pilot#1\n");
        markdown.ShouldContain("- #1: review asks for changes: pilot review fix SharpAstro/pilot#1\n- #2: ");
    }

    /// <summary>PIL1816: 'pilot job &lt;id&gt;' prints what Node.Lib reported held at the start, one line each.</summary>
    [Fact]
    public async Task PilotJobPrintsTheHeldLines()
    {
        _node.State.PutJob(new JobRow
        {
            Id = "j78", Command = "dotnet build", Cwd = _root, State = JobState.Succeeded, LogPath = Path.Combine(_root, "j78.log"), Timeout = TimeSpan.FromHours(1),
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-9), EndedAt = DateTimeOffset.UtcNow.AddMinutes(-8), ExitCode = 0,
            Held = ["priority: applied (the whole tree)", "scope: not available (no user bus)"],
        });

        var shown = (await Pilot(_root, "job", "j78")).Output;

        shown.ShouldContain("  held: priority: applied (the whole tree)");
        shown.ShouldContain("  held: scope: not available (no user bus)");
    }

    /// <summary>PIL1730: 'pilot job &lt;id&gt; log' prints a job's whole output through the node, with --grep and -C for matches with context.</summary>
    [Fact]
    public async Task PilotJobLogPrintsTheWholeLogAndGrepsItWithContext()
    {
        var log = Path.Combine(_root, "j77.log");
        File.WriteAllText(log, "restore\nbuild\nFailed Foo\ntrail\nmore\nmore2\nmore3\nFailed Bar\n");
        _node.State.PutJob(new JobRow
        {
            Id = "j77", Command = "dotnet test", Cwd = _root, State = JobState.Succeeded, LogPath = log, Timeout = TimeSpan.FromHours(1),
            StartedAt = DateTimeOffset.UtcNow.AddHours(-9), EndedAt = DateTimeOffset.UtcNow.AddHours(-8), ExitCode = 0,
        });

        var whole = await Pilot(_root, "job", "j77", "log");
        var grep = await Pilot(_root, "job", "j77", "log", "--grep", "Failed");
        var context = await Pilot(_root, "job", "j77", "log", "--grep", "Failed Foo", "-C", "1");
        var unknown = await Pilot(_root, "job", "j99", "log");
        var bad = await Pilot(_root, "job", "j77", "log", "--grep", "(");

        whole.Output.ReplaceLineEndings("\n").ShouldContain("restore\nbuild\nFailed Foo\n");
        grep.Output.ReplaceLineEndings("\n").ShouldContain("3: Failed Foo\n8: Failed Bar\n");
        grep.Output.ShouldNotContain("restore");
        context.Output.ReplaceLineEndings("\n").ShouldContain("2- build\n3: Failed Foo\n4- trail\n");
        unknown.Output.ShouldContain("There is no job j99");
        unknown.Exit.ShouldNotBe(0);
        bad.Output.ShouldContain("not a regular expression");
    }

    /// <summary>PIL1730: 'pilot job &lt;id&gt;' names the command that reads the log as the way to read it; the path stays only as a fact.</summary>
    [Fact]
    public async Task PilotJobNamesTheLogCommand()
    {
        var log = Path.Combine(_root, "j81.log");
        File.WriteAllText(log, "done\n");
        _node.State.PutJob(new JobRow
        {
            Id = "j81", Command = "dotnet test", Cwd = _root, State = JobState.Succeeded, LogPath = log, Timeout = TimeSpan.FromHours(1),
            StartedAt = DateTimeOffset.UtcNow.AddHours(-9), EndedAt = DateTimeOffset.UtcNow.AddHours(-8), ExitCode = 0,
        });

        var show = await Pilot(_root, "job", "j81");

        show.Output.ShouldContain("`pilot job j81 log` prints its whole output, and `pilot job j81 log --grep <pattern>` only its lines matching the pattern");
    }

    /// <summary>PIL1730 review: an empty or missing log says the job has no output yet, a grep with no match says so, and -C without --grep is refused with its reason.</summary>
    [Fact]
    public async Task PilotJobLogSaysWhenThereIsNothingToShowAndRefusesContextWithoutGrep()
    {
        var empty = Path.Combine(_root, "j78.log");
        File.WriteAllText(empty, "");
        var started = DateTimeOffset.UtcNow.AddMinutes(-1);
        _node.State.PutJob(new JobRow { Id = "j78", Command = "dotnet test", Cwd = _root, State = JobState.Succeeded, LogPath = empty, Timeout = TimeSpan.FromHours(1), StartedAt = started, EndedAt = started });
        _node.State.PutJob(new JobRow { Id = "j79", Command = "dotnet test", Cwd = _root, State = JobState.Cancelled, LogPath = Path.Combine(_root, "j79.log"), Timeout = TimeSpan.FromHours(1), StartedAt = started, EndedAt = started });
        var some = Path.Combine(_root, "j80.log");
        File.WriteAllText(some, "restore\nbuild\n");
        _node.State.PutJob(new JobRow { Id = "j80", Command = "dotnet test", Cwd = _root, State = JobState.Succeeded, LogPath = some, Timeout = TimeSpan.FromHours(1), StartedAt = started, EndedAt = started });

        var emptyLog = await Pilot(_root, "job", "j78", "log");
        var missingLog = await Pilot(_root, "job", "j79", "log");
        var noMatch = await Pilot(_root, "job", "j80", "log", "--grep", "Failed");
        var contextAlone = await Pilot(_root, "job", "j80", "log", "-C", "2");

        emptyLog.Output.ShouldContain("job j78 has no output yet");
        emptyLog.Exit.ShouldBe(0);
        missingLog.Output.ShouldContain("job j79 has no output yet");
        noMatch.Output.ShouldContain("no line of job j80's output matches Failed");
        contextAlone.Output.ShouldContain("refused: -C <n> needs --grep <pattern>");
        contextAlone.Exit.ShouldNotBe(0);
    }

    [Fact]
    public async Task SessionInterruptReachesTheNodeAsSessionInterruptAndItsRefusalSaysWhy()
    {
        var stop = await Pilot(_root, "session", "interrupt");
        (stop.Exit, stop.Output.Trim()).ShouldBe((1, "refused: session-interrupt watchtower: nothing is running: the watchtower is down or ended, or not a stream session, so there is no turn to stop"));

        var named = await Pilot(_root, "session", "interrupt", "nope");
        (named.Exit, named.Output.Trim()).ShouldBe((1, "refused: session-interrupt session/nope: session/nope is not a session the node knows: session-interrupt takes the watchtower or session/<id>"));
    }
}
