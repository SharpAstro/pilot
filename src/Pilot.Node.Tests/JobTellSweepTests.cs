using System.Collections.Concurrent;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The JobRunner's periodic pass tells every ended, owned, untold row once (#700).</summary>
public sealed class JobTellSweepTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateTempSubdirectory("tell-sweep-").FullName;
    private readonly NodeState _state = new NodeState(new InMemoryJournal(), TimeProvider.System);
    private readonly ConcurrentQueue<CommandRequest> _said = new();
    private readonly JobRunner _jobs;
    private bool _refuse;
    private string _refusal = "refused";
    private int _throwTimes;

    public JobTellSweepTests()
    {
        _jobs = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), TimeProvider.System)
        {
            PumpEvery = TimeSpan.FromMilliseconds(50),
            Say = (command, _) =>
            {
                _said.Enqueue(command);
                if (_throwTimes > 0)
                {
                    _throwTimes--;
                    throw new InvalidOperationException("the say blew up");
                }
                return Task.FromResult(_refuse ? _state.Complete(command, _refusal) : _state.Complete(command, null));
            },
        };
    }

    public void Dispose()
    {
        _jobs.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        try
        {
            TestDirs.DeleteTree(_root);
        }
        catch (IOException)
        {
        }
    }

    private void Seed(string id, JobKind kind = JobKind.Run, string? owner = "w0000001") =>
        _state.PutJob(new JobRow
        {
            Id = id, Command = "echo hi", Cwd = _root, Owner = owner, Kind = kind, State = JobState.Succeeded, ExitCode = 0,
            LogPath = Path.Combine(_root, id + ".log"), Timeout = TimeSpan.FromMinutes(1),
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2), EndedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        });

    /// <summary>A live session row for <paramref name="id"/>, so a refused say is a refusal of a session the node knows.</summary>
    private void Live(string id) =>
        _state.PutSession(new SessionRow
        {
            Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = "de1-tell-" + id, Kind = SessionKind.Background, Cwd = _root,
            Role = SessionRole.Worker, Flight = "TELL1", Leg = "one", ContextTokens = 0, ContextWindow = 200_000, SpendWeighted = 0, State = SessionState.Idle,
            LastResponseAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
        });

    private async Task<JobRow> Until(string id, Func<JobRow, bool> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (_state.Jobs().Single(j => j.Id == id) is var row && condition(row))
            {
                return row;
            }
            await Task.Delay(50, Ct);
        }
        throw new TimeoutException(id);
    }

    [Fact]
    public async Task AnEndedUntoldRowIsToldByTheSweepOnceAndNotAgain()
    {
        Seed("j1");
        Seed("j2", JobKind.Check);
        Seed("j3", owner: null);
        await _jobs.StartAsync(CancellationToken.None);

        await Until("j1", j => j.Told);
        await Task.Delay(400, Ct);

        _said.Count.ShouldBe(1);
        _state.Jobs().Single(j => j.Id == "j2").Told.ShouldBeFalse();
        _state.Jobs().Single(j => j.Id == "j3").Told.ShouldBeFalse();
    }

    [Fact]
    public async Task ARefusingOwnerRingsOneCardAcrossSeveralTicks()
    {
        _refuse = true;
        Live("w0000001");
        Seed("j1");
        await _jobs.StartAsync(CancellationToken.None);

        await Task.Delay(600, Ct);

        _said.Count.ShouldBe(1);
        var card = _state.Cards(openOnly: true).ShouldHaveSingleItem();
        (card.Kind, card.Subject).ShouldBe((JobRunner.UntoldKind, Verbs.JobTarget("j1")));
        _state.Jobs().Single(j => j.Id == "j1").Told.ShouldBeFalse();
    }

    [Fact]
    public async Task ALiveOwnerWhoseFolderIsGoneIsMarkedToldGoneAndRingsNothing()
    {
        // #1395: nobody can be resumed in a folder that is gone, so the refusal is final, as for an owner with no row.
        _refuse = true;
        _refusal = SessionMessenger.FolderGone("w0000001", @"C:\gone\plane");
        Live("w0000001");
        Seed("j1");
        await _jobs.StartAsync(CancellationToken.None);

        await Until("j1", j => j.Told);
        await Task.Delay(600, Ct);

        _said.Count.ShouldBe(1);
        _state.Jobs().Single(j => j.Id == "j1").ToldWay.ShouldBe("gone");
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task AFolderGoneRefusalClosesAnEarlierCouldNotBeToldCard()
    {
        _refuse = true;
        Live("w0000001");
        Seed("j1");
        _state.RaiseCard(CardBin.Ring, JobRunner.UntoldKind, Verbs.JobTarget("j1"), "Job j1 ended and its owner could not be told");
        _refusal = SessionMessenger.FolderGone("w0000001", @"C:\gone\plane");
        await _jobs.StartAsync(CancellationToken.None);

        await Until("j1", j => j.Told);
        await Task.Delay(300, Ct);

        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    private const string SavedStateRefusal =
        "claude --bg --resume failed (1): Starting background service...\nCan't restart this session — its saved state is missing";

    [Fact]
    public async Task ASavedStateMissingRefusalIsMarkedToldGoneAndRingsNothing()
    {
        // #1766: Claude Code cannot resume a session whose saved state is missing, so the refusal is final.
        _refuse = true;
        _refusal = SavedStateRefusal;
        Live("w0000001");
        Seed("j1");
        await _jobs.StartAsync(CancellationToken.None);

        await Until("j1", j => j.Told);
        await Task.Delay(600, Ct);

        _said.Count.ShouldBe(1);
        _state.Jobs().Single(j => j.Id == "j1").ToldWay.ShouldBe("gone");
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task ASavedStateMissingRefusalClosesAnEarlierCouldNotBeToldCard()
    {
        _refuse = true;
        Live("w0000001");
        Seed("j1");
        _state.RaiseCard(CardBin.Ring, JobRunner.UntoldKind, Verbs.JobTarget("j1"), "Job j1 ended and its owner could not be told");
        _refusal = SavedStateRefusal;
        await _jobs.StartAsync(CancellationToken.None);

        await Until("j1", j => j.Told);
        await Task.Delay(300, Ct);

        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public void OnlyTheSavedStateMissingWordingIsRecognised()
    {
        SessionMessenger.IsSavedStateMissing(SavedStateRefusal).ShouldBeTrue();
        SessionMessenger.IsSavedStateMissing("Can't restart this session — its saved state is missing").ShouldBeTrue();
        SessionMessenger.IsSavedStateMissing("claude --bg --resume failed (1): something else").ShouldBeFalse();
        SessionMessenger.IsSavedStateMissing(SessionMessenger.FolderGone("w1", "/x")).ShouldBeFalse();
        SessionMessenger.IsSavedStateMissing(null).ShouldBeFalse();
    }

    [Fact]
    public void OnlyTheFolderGoneWordingIsRecognised()
    {
        SessionMessenger.IsFolderGone(SessionMessenger.FolderGone("w1", "/x")).ShouldBeTrue();
        SessionMessenger.IsFolderGone("refused").ShouldBeFalse();
        SessionMessenger.IsFolderGone(null).ShouldBeFalse();
    }

    [Fact]
    public async Task ASayThatThrowsOnceRingsOnceAndIsToldByALaterSweep()
    {
        _throwTimes = 1;
        Seed("j1");
        await _jobs.StartAsync(CancellationToken.None);

        await Until("j1", j => j.Told);
        await Task.Delay(300, Ct);

        _said.Count.ShouldBe(2);
        // The card the throw rang is closed by the later tell: it would say "could not be told" of a job that was.
        _state.Cards().ShouldHaveSingleItem().Kind.ShouldBe(JobRunner.UntoldKind);
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOwnerTheNodeHasNoRowForWhoseSayIsRefusedIsMarkedToldAndRingsNothing()
    {
        // As the real messenger does for a session long gone: "There is no session ...".
        _refuse = true;
        Seed("j1", owner: "w0000099");
        await _jobs.StartAsync(CancellationToken.None);

        await Until("j1", j => j.Told);
        await Task.Delay(300, Ct);

        _said.Count.ShouldBe(1);
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOwnerTheLedgerShowsEndedIsMarkedToldWithoutASay()
    {
        var ledger = new Pilot.Node.Sessions.SessionLedger(Path.Combine(_root, "ledger.json"));
        ledger.Started("w0000077", "de1-tell-gone", new Pilot.Node.Sessions.SessionRoleInfo(SessionRole.Worker, "TELL1", "one", null), SessionStartReasons.LegLaunch, "opus");
        ledger.Stopped(["w0000077"], SessionEndReasons.Finished, "claude");
        _jobs.Ledger = ledger;
        Seed("j1", owner: "w0000077");

        (await _jobs.TellUntoldOf(["w0000077"], Ct)).ShouldBeTrue();

        _said.ShouldBeEmpty();
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task TellUntoldOfTellsOnlyTheNamedOwnersJobs()
    {
        Seed("j1", owner: "w0000001");
        Seed("j2", owner: "w0000002");

        (await _jobs.TellUntoldOf(["w0000002"], Ct)).ShouldBeTrue();

        _state.Jobs().Single(j => j.Id == "j2").Told.ShouldBeTrue();
        _state.Jobs().Single(j => j.Id == "j1").Told.ShouldBeFalse();
        (await _jobs.TellUntoldOf(["w0000002"], Ct)).ShouldBeFalse();
    }
}
