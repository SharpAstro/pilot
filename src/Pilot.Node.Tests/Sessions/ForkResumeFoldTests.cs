using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>
/// #1844: Claude Code migrated a person's own session (tianwen-c3, 489e5ebd) into its daemon as <c>--session-id 5e1e2a6f --fork-session
/// --resume 489e5ebd....jsonl</c>. The tracker gave the copy a row of its own, the old row read "its process went", and the stray sweep
/// rang the copy as a stranger with Stop it, which would have ended the person's live work. The only link is the process's command line.
/// </summary>
public sealed class ForkResumeFoldTests : IDisposable
{
    private const int PidA = 4242;
    private const int PidB = 5151;
    private const string Name = "tianwen-c3";
    private static readonly string CopyId = AgentRows.SessionB[..8];

    private readonly TempProfile _profile = new();
    private readonly NodeState _state;
    private readonly FakeClaudeAgents _agents = new();
    private readonly ManualTime _time = new(DateTimeOffset.Parse("2026-12-14T09:20:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly SessionLedger _ledger;
    private readonly SessionTracker _tracker;
    private readonly Dictionary<int, string> _lines = [];
    private readonly List<int> _reads = [];

    public ForkResumeFoldTests()
    {
        // A live process has a command line; the old session's names no --resume. A pid with no line here reads as a failed read.
        _lines[PidA] = $@"C:\Users\x\.local\bin\claude.exe --session-id {AgentRows.SessionA} --model opus";
        _state = new NodeState(new InMemoryJournal(), _time);
        _ledger = new SessionLedger(null, _time);
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, _time, NullLogger<SessionTracker>.Instance)
        {
            Launched = _ledger,
            CommandLineOf = pid =>
            {
                _reads.Add(pid);
                return _lines.GetValueOrDefault(pid);
            },
        };
    }

    public void Dispose() => _profile.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task PollAsync() => _tracker.PollAsync(Ct);

    private string TranscriptOf(string sessionId) => @$"C:\Users\x\.claude\projects\C--work-repo\{sessionId}.jsonl";

    private void ForkOf(string old, bool fork = true, string? name = null) =>
        _lines[PidB] = $@"C:\Users\x\.local\bin\claude.exe --session-id {AgentRows.SessionB}{(fork ? " --fork-session" : "")} --resume {name ?? TranscriptOf(old)} --model opus --effort xhigh --permission-mode auto";

    private async Task<SessionRow> FirstRowAsync()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, Name, "running", pid: PidA, status: "idle", startedAt: StartedMs));
        await PollAsync();
        var row = _state.Sessions().ShouldHaveSingleItem();
        _ledger.Adopt(row);
        return row;
    }

    // Started a minute ago: an ended session older than the tracker's retention is dropped from the listing, which would take the old row away.
    private long StartedMs => _time.GetUtcNow().AddMinutes(-1).ToUnixTimeMilliseconds();

    private string Listing(bool oldLive, string copyName = "Mono arm decision for planted-star remover") => AgentRows.List(
        oldLive ? AgentRows.Background(AgentRows.SessionA, Name, "running", pid: PidA, status: "idle", startedAt: StartedMs) : AgentRows.Background(AgentRows.SessionA, Name, "stopped", startedAt: StartedMs),
        AgentRows.Background(AgentRows.SessionB, copyName, "running", pid: PidB, status: "idle", startedAt: StartedMs));

    private async Task AssertFoldedAsync(SessionRow row)
    {
        var folded = _state.Sessions().ShouldHaveSingleItem();
        folded.Id.ShouldBe(row.Id);
        folded.SessionId.ShouldBe(AgentRows.SessionB);
        folded.EarlierSessionIds.ShouldNotBeNull().ShouldContain(AgentRows.SessionA);
        folded.State.ShouldNotBe(SessionState.Ended);
        folded.EndedBecause.ShouldBeNull();
        _tracker.LivePids().ShouldContain((row.Id, PidB));
        _ledger.Find([AgentRows.SessionB, row.Id, .. folded.EarlierSessionIds]).ShouldNotBeNull().JobId.ShouldBe(row.Id);
        _ledger.Find([AgentRows.SessionB, row.Id]).ShouldNotBeNull().Resumes.ShouldContain(r => r.Contains("outside the node"));

        // The sweep, past its grace, over the same state and ledger: nothing rings.
        var watch = new LegWatch(_state, (c, _) => Task.FromResult(_state.Complete(c, null)), _time) { Ledger = _ledger };
        _time.Advance(watch.StrangerGrace + TimeSpan.FromMinutes(5));
        await watch.LookAsync(Ct);
        await watch.LookAsync(Ct);
        _state.Cards().Where(c => c.Kind == LegWatch.StraySession).ShouldBeEmpty();
    }

    [Fact]
    public async Task AForkResumeOfTheOldTranscriptPathFoldsIntoTheOldRowAndRingsNoStray()
    {
        var row = await FirstRowAsync();
        ForkOf(AgentRows.SessionA);

        _agents.Json = Listing(oldLive: false);
        await PollAsync();
        await PollAsync();

        await AssertFoldedAsync(row);
    }

    [Fact]
    public async Task APersonsSessionWithNoLedgerEntryFoldsAndRingsNoStrayOnlyOneQuietCard()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, Name, "running", pid: PidA, status: "idle", startedAt: StartedMs));
        await PollAsync();
        var row = _state.Sessions().ShouldHaveSingleItem();
        _ledger.All().ShouldBeEmpty();
        // The person's own typed prompt is in the copy's transcript (a fork carries the history).
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionB),
            "{\"type\":\"user\",\"timestamp\":\"2026-12-14T09:00:00.000Z\",\"origin\":{\"kind\":\"human\"},\"promptSource\":\"typed\",\"message\":{\"role\":\"user\",\"content\":\"decide the mono arm question\"}}\n");
        ForkOf(AgentRows.SessionA);

        _agents.Json = Listing(oldLive: false);
        await PollAsync();
        await PollAsync();

        var folded = _state.Sessions().ShouldHaveSingleItem();
        folded.Id.ShouldBe(row.Id);
        folded.PersonPromptAt.ShouldNotBeNull();
        var watch = new LegWatch(_state, (c, _) => Task.FromResult(_state.Complete(c, null)), _time) { Ledger = _ledger };
        _time.Advance(watch.StrangerGrace + TimeSpan.FromMinutes(5));
        await watch.LookAsync(Ct);
        await watch.LookAsync(Ct);

        _state.Cards().Where(c => c.Kind == LegWatch.StraySession).ShouldBeEmpty();
        _state.Cards(openOnly: true).Where(c => c.Kind == LegWatch.PersonSession).ShouldHaveSingleItem().Choices.Select(c => c.Verb).ShouldBe([Verbs.Dismiss]);
    }

    [Fact]
    public async Task AResumeOfTheOldSessionIdWithoutForkSessionFoldsTheSameWay()
    {
        var row = await FirstRowAsync();
        ForkOf(AgentRows.SessionA, fork: false, name: AgentRows.SessionA);

        _agents.Json = Listing(oldLive: false);
        await PollAsync();

        await AssertFoldedAsync(row);
    }

    [Fact]
    public async Task AShortIdAndAQuotedPathAndAnEqualsFormAreReadToo()
    {
        SessionTracker.ResumedSessionOf($"claude.exe --resume {AgentRows.SessionA[..8]}").ShouldBe(AgentRows.SessionA[..8]);
        SessionTracker.ResumedSessionOf($"claude.exe --resume=\"{TranscriptOf(AgentRows.SessionA)}\" --model opus").ShouldBe(AgentRows.SessionA);
        SessionTracker.ResumedSessionOf($"claude.exe --resume=\"C:\\My Docs\\{AgentRows.SessionA}.jsonl\"").ShouldBe(AgentRows.SessionA);
        SessionTracker.ResumedSessionOf($"claude.exe --resume \"C:\\My Docs\\{AgentRows.SessionA}.jsonl\"").ShouldBe(AgentRows.SessionA);
        SessionTracker.ResumedSessionOf("claude.exe --resume my-title").ShouldBeNull();
        SessionTracker.ResumedSessionOf("claude.exe --resume-session-at 12345678").ShouldBeNull();
        SessionTracker.ResumedSessionOf("claude.exe --model opus").ShouldBeNull();
        SessionTracker.ResumedSessionOf(null).ShouldBeNull();

        var row = await FirstRowAsync();
        ForkOf(AgentRows.SessionA, name: AgentRows.SessionA[..8]);
        _agents.Json = Listing(oldLive: false);
        await PollAsync();

        await AssertFoldedAsync(row);
    }

    [Fact]
    public async Task ACopyListedWhileTheOldProcessIsStillThereHasItsOwnRowForNowAndFoldsOnceTheOldProcessGoes()
    {
        var row = await FirstRowAsync();
        ForkOf(AgentRows.SessionA);

        // Same name as the old row, so the same-name path would mark the old one "resumed as" the copy once it went.
        _agents.Json = Listing(oldLive: true, copyName: Name);
        await PollAsync();
        await PollAsync();
        _state.Sessions().Select(s => s.Id).Order().ShouldBe([row.Id, CopyId]);

        _agents.Json = Listing(oldLive: false, copyName: Name);
        await PollAsync();
        await PollAsync();

        _state.Sessions().ShouldNotContain(s => s.Id == CopyId);
        _state.Sessions().ShouldNotContain(s => s.EndedBecause != null && s.EndedBecause.StartsWith("resumed as", StringComparison.Ordinal));
        await AssertFoldedAsync(row);
    }

    [Fact]
    public async Task ARowUnderBeginResumeIsLeftToCompleteResume()
    {
        var row = await FirstRowAsync();
        ForkOf(AgentRows.SessionA);

        using (_tracker.BeginResume(row))
        {
            _agents.Json = Listing(oldLive: false);
            await PollAsync();
            await PollAsync();

            var rows = _state.Sessions();
            rows.Select(s => s.Id).Order().ShouldBe([row.Id, CopyId]);
            rows.Single(s => s.Id == row.Id).SessionId.ShouldBe(AgentRows.SessionA);
            rows.Single(s => s.Id == row.Id).EarlierSessionIds.ShouldBeNull();
        }
    }

    [Fact]
    public async Task ACommandLineNamingASessionNoRowKnowsLeavesTheCopyItsOwnRow()
    {
        var row = await FirstRowAsync();
        ForkOf("99999999-0000-4000-8000-000000000009");

        _agents.Json = Listing(oldLive: false);
        await PollAsync();
        await PollAsync();

        var rows = _state.Sessions();
        rows.Select(s => s.Id).Order().ShouldBe([row.Id, CopyId]);
        rows.Single(s => s.Id == CopyId).SessionId.ShouldBe(AgentRows.SessionB);
        rows.Single(s => s.Id == row.Id).EarlierSessionIds.ShouldBeNull();
    }

    [Fact]
    public async Task ARowTheNodeEndedIsNotBroughtBackByAPersonsFork()
    {
        var row = await FirstRowAsync();
        _ledger.Stopped([row.SessionId, row.Id], SessionEndReasons.Landed, "node");
        ForkOf(AgentRows.SessionA);

        _agents.Json = Listing(oldLive: false);
        await PollAsync();

        _state.Sessions().Select(s => s.Id).Order().ShouldBe([row.Id, CopyId]);
    }

    [Fact]
    public async Task AFirstReadThatGivesNothingIsTriedAgainAndTheForkStillFolds()
    {
        var row = await FirstRowAsync();

        // The copy's process is still starting: its command line reads as nothing, and the copy gets a row of its own for now.
        _agents.Json = Listing(oldLive: false);
        await PollAsync();
        _state.Sessions().ShouldContain(s => s.Id == CopyId);

        ForkOf(AgentRows.SessionA);
        await PollAsync();
        await PollAsync();

        await AssertFoldedAsync(row);
        _reads.Where(p => p == PidB).Count().ShouldBe(2);
    }

    [Fact]
    public async Task ACommandLineThatNeverReadsIsTriedOnlyABoundedNumberOfTimes()
    {
        await FirstRowAsync();

        _agents.Json = Listing(oldLive: false);
        for (var i = 0; i < SessionTracker.ResumeReadTries * 3; i++)
        {
            await PollAsync();
        }

        _reads.Where(p => p == PidB).Count().ShouldBe(SessionTracker.ResumeReadTries);
        _state.Sessions().ShouldContain(s => s.Id == CopyId);
    }

    [Fact]
    public async Task AFoldedRowForgottenAfterRetentionKeepsNoCommandLineAnswer()
    {
        var row = await FirstRowAsync();
        ForkOf(AgentRows.SessionA);
        _agents.Json = Listing(oldLive: false);
        await PollAsync();
        _tracker.ResumeAnswersKept.ShouldContain(AgentRows.SessionB);

        _agents.Json = AgentRows.List();
        await PollAsync();
        _time.Advance(_profile.Options().EndedRetention + TimeSpan.FromMinutes(1));
        await PollAsync();

        _state.Sessions().ShouldNotContain(s => s.Id == row.Id);
        _tracker.ResumeAnswersKept.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheCommandLineIsReadOncePerSessionIdAcrossPolls()
    {
        await FirstRowAsync();
        ForkOf(AgentRows.SessionA);

        _agents.Json = Listing(oldLive: true);
        for (var i = 0; i < 4; i++)
        {
            await PollAsync();
        }
        _agents.Json = Listing(oldLive: false);
        for (var i = 0; i < 4; i++)
        {
            await PollAsync();
        }

        _reads.Where(p => p == PidB).Count().ShouldBe(1);
        _reads.GroupBy(p => p).ShouldAllBe(g => g.Count() == 1);
    }
}
