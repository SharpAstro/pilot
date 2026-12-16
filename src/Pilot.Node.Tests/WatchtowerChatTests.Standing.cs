using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The chat's reading of a standing run (#1858): its note and turn carry the job, the quiet marker is never shown as words, and the page lists the schedules.</summary>
public sealed partial class WatchtowerChatTests
{
    private const string RunMessage = "[node] [standing job sj1, every 1h] sweep the flights\\n" + "If nothing needs the person, reply with exactly <nothing-new/> and nothing else.";

    private static string ToolResultLine(string id) =>
        $$$"""{"type":"user","timestamp":"2026-10-20T09:00:00Z","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"{{{id}}}","content":"ok"}]}}""";

    private static string ToolUseLine(string id) =>
        $$$"""{"type":"assistant","timestamp":"2026-10-20T09:00:00Z","message":{"role":"assistant","content":[{"type":"tool_use","id":"{{{id}}}","name":"Bash","input":{"command":"pilot status"}}]}}""";

    private void Transcript(params string[] lines)
    {
        Row("job00001", First, SessionState.Idle);
        _profile.Append(_profile.TranscriptPath(First), lines);
    }

    [Fact]
    public void AStandingRunsMessageIsANoteCarryingItsJobAndSoAreTheEntriesOfItsTurnIncludingToolResultsUpToTheNextPrompt()
    {
        Transcript(
            Said("user", RunMessage),
            ToolUseLine("t1"),
            ToolResultLine("t1"),
            Said("assistant", "TIA9 is held: it needs you."),
            Said("user", "thanks"),
            Said("assistant", "You're welcome."));

        var entries = _chat.Page(-1).Entries;

        entries[0].ShouldSatisfyAllConditions(
            e => e.Note.ShouldBeTrue(),
            e => e.Job.ShouldBe("sj1"),
            e => e.Text.ShouldStartWith("[standing job sj1, every 1h] sweep the flights"));
        entries.Take(4).Select(e => e.Job).ShouldAllBe(j => j == "sj1");
        entries[1].Kind.ShouldBe(TranscriptKind.ToolUse);
        entries[2].Kind.ShouldBe(TranscriptKind.ToolResult);
        // The person's next prompt ends the run's turn.
        entries[4].Job.ShouldBeNull();
        entries[5].Job.ShouldBeNull();
    }

    [Fact]
    public void AReplyThatIsOnlyTheMarkerIsKeptAsAnEntryWithNoWordsMarkedQuiet()
    {
        Transcript(Said("user", RunMessage), Said("assistant", "<nothing-new/>"));

        var reply = _chat.Page(-1).Entries[1];

        reply.ShouldSatisfyAllConditions(
            e => e.Kind.ShouldBe(TranscriptKind.Assistant),
            e => e.Text.ShouldBe(""),
            e => e.Quiet.ShouldBe(true),
            e => e.Job.ShouldBe("sj1"));
    }

    [Fact]
    public void AReplyWithWordsBeyondTheMarkerIsShownWholeAsTheReportWithoutTheMarker()
    {
        Transcript(Said("user", RunMessage), Said("assistant", "TIA9 needs you: its review asked for changes. <nothing-new/>"));

        var reply = _chat.Page(-1).Entries[1];

        reply.Text.ShouldBe("TIA9 needs you: its review asked for changes.");
        reply.Quiet.ShouldBeNull();
        reply.Job.ShouldBe("sj1");
    }

    [Fact]
    public void AMarkerOutsideAStandingRunIsNotSpecial()
    {
        Transcript(Said("user", "what does the marker look like"), Said("assistant", "<nothing-new/>"));

        var reply = _chat.Page(-1).Entries[1];

        (reply.Job, reply.Quiet, reply.Text).ShouldBe((null, null, "<nothing-new/>"));
    }

    [Fact]
    public async Task TheStreamsPartialOfAQuietReplyIsNullAndAReplyWithWordsKeepsThem()
    {
        var process = await StreamIdleAsync();
        var chat = StreamChat();
        await SayAsync("s1", RunMessage);
        // The marker comes in pieces, and none of them is ever shown.
        var written = "";
        foreach (var piece in new[] { "<", "nothing", "-new", "/>" })
        {
            written += piece;
            process.Emit(Delta(piece));
            await UntilAsync(() => _tower.CurrentStream() is { } s && s.PartialText == written, $"the marker as far as {written}");
            chat.Page(-1).Partial.ShouldBeNull(written);
        }

        process.Emit(ResultLine);
        await UntilAsync(() => _tower.CurrentStream() is { Working: false }, "the turn's end");
        await SayAsync("s2", RunMessage);
        process.Emit(Delta("TIA9 needs you."));
        await UntilAsync(() => chat.Page(-1).Partial == "TIA9 needs you.", "its words");
    }

    [Fact]
    public async Task ThePageListsEachLiveJobWithItsNextRunAndLastOutcomeAndIsNullWithNone()
    {
        var jobs = new StandingJobs(StandingJobs.FileIn(_data), _time);
        _tower.Schedules = jobs;
        _chat.Page(-1).Schedules.ShouldBeNull();

        jobs.Add("1h", "sweep the flights", "gui").Id.ShouldBe("sj1");
        jobs.Add("30m", "check the cards", "gui").Id.ShouldBe("sj2");
        jobs.Stop("sj2").Id.ShouldBe("sj2");
        _time.Advance(TimeSpan.FromHours(1));
        jobs.Fingerprint = () => "a";
        jobs.Look();
        jobs.Said(jobs.Pending);
        jobs.Ended("sj1", StandingJobs.NothingNewOutcome);

        var schedule = _chat.Page(-1).Schedules.ShouldNotBeNull().ShouldHaveSingleItem();

        schedule.ShouldSatisfyAllConditions(
            s => s.Id.ShouldBe("sj1"),
            s => s.Every.ShouldBe("1h"),
            s => s.Text.ShouldBe("sweep the flights"),
            s => s.NextAt.ShouldBe(Start.AddHours(2)),
            s => s.LastAt.ShouldBe(Start.AddHours(1)),
            s => s.LastOutcome.ShouldBe(StandingJobs.NothingNewOutcome));

        jobs.Stop("sj1");
        _chat.Page(-1).Schedules.ShouldBeNull();
        await Task.CompletedTask;
    }

    [Fact]
    public async Task AJobAddedOrStoppedNeverChangesTheBriefFingerprintSoTheLiveWatchtowerIsNotReplaced()
    {
        var jobs = new StandingJobs(StandingJobs.FileIn(_data), _time);
        _tower.Schedules = jobs;
        var before = _tower.BriefFingerprint();

        jobs.Add("1h", "sweep", "gui");
        _tower.BriefFingerprint().ShouldBe(before);
        jobs.Stop("sj1");
        _tower.BriefFingerprint().ShouldBe(before);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task TheTurnThatAnswersARunRecordsItsOutcomeFromTheStreamsTurnEnd()
    {
        var process = await StreamIdleAsync();
        var jobs = new StandingJobs(StandingJobs.FileIn(_data), _time) { Fingerprint = () => "a" };
        _tower.Schedules = jobs;
        jobs.Add("1h", "sweep the flights", "gui").Id.ShouldBe("sj1");

        // Quiet: the turn's words are only the marker.
        _time.Advance(TimeSpan.FromHours(1));
        jobs.Look();
        await _tower.LookAsync(Ct);
        // This tower's command delegate only completes the say, so the message is delivered to the fake process the way the node would.
        await SayAsync("s1", StandingJobs.RunMessage("sj1", TimeSpan.FromHours(1), "sweep the flights"));
        await UntilAsync(() => _tower.CurrentStream() is { Working: true }, "the run's turn");
        jobs.Standing().Single().LastOutcome.ShouldBe(StandingJobs.SaidOutcome);
        process.Emit(Delta("<nothing-new/>"));
        await UntilAsync(() => _tower.CurrentStream() is { } s && s.PartialText.Contains("nothing-new", StringComparison.Ordinal), "the marker");
        process.Emit(ResultLine);
        await UntilAsync(() => jobs.Standing().Single().LastOutcome == StandingJobs.NothingNewOutcome, "the quiet outcome");

        // With words: reported.
        _time.Advance(TimeSpan.FromHours(1));
        jobs.Fingerprint = () => "b";
        jobs.Look();
        await RowIdleAsync();
        await _tower.LookAsync(Ct);
        await SayAsync("s2", StandingJobs.RunMessage("sj1", TimeSpan.FromHours(1), "sweep the flights"));
        await UntilAsync(() => _tower.CurrentStream() is { Working: true }, "the second run's turn");
        process.Emit(Delta("TIA9 needs you."));
        await UntilAsync(() => _tower.CurrentStream() is { } s && s.PartialText.Contains("TIA9", StringComparison.Ordinal), "its words");
        process.Emit(ResultLine);
        await UntilAsync(() => jobs.Standing().Single().LastOutcome == StandingJobs.ReportedOutcome, "the reported outcome");
    }

    // A look says a run by the row, which follows the stream a moment after its turn ends: waiting on the stream alone races it.
    private Task RowIdleAsync() => UntilAsync(() => _tower.CurrentStream() is { Working: false } && _tower.Current() is { State: SessionState.Idle }, "its row to be idle");

    // Says the due run as the node would: the look marks it said, and its message reaches the fake process.
    private async Task SayRunAsync(StandingJobs jobs, string sendId, string job, string text)
    {
        await RowIdleAsync();
        await _tower.LookAsync(Ct);
        jobs.Standing().Single(j => j.Id == job).LastOutcome.ShouldBe(StandingJobs.SaidOutcome);
        await SayAsync(sendId, StandingJobs.RunMessage(job, TimeSpan.FromHours(1), text));
        await UntilAsync(() => _tower.CurrentStream() is { Working: true }, $"the turn of {job}");
    }

    [Fact]
    public async Task TwoJobsDueTogetherEachRecordTheOutcomeOfTheirOwnTurn()
    {
        var process = await StreamIdleAsync();
        var jobs = new StandingJobs(StandingJobs.FileIn(_data), _time) { Fingerprint = () => "a" };
        _tower.Schedules = jobs;
        jobs.Add("1h", "sweep the flights", "gui").Id.ShouldBe("sj1");
        jobs.Add("1h", "check the queue", "gui").Id.ShouldBe("sj2");
        _time.Advance(TimeSpan.FromHours(1));
        jobs.Look();

        await SayRunAsync(jobs, "s1", "sj1", "sweep the flights");
        process.Emit(Delta("TIA9 needs you."));
        process.Emit(ResultLine);
        await UntilAsync(() => jobs.Standing()[0].LastOutcome == StandingJobs.ReportedOutcome, "the first run's outcome");
        jobs.Standing()[1].LastOutcome.ShouldBeNull();

        await SayRunAsync(jobs, "s2", "sj2", "check the queue");
        process.Emit(Delta("<nothing-new/>"));
        process.Emit(ResultLine);
        await UntilAsync(() => jobs.Standing()[1].LastOutcome == StandingJobs.NothingNewOutcome, "the second run's outcome");
        jobs.Standing()[0].LastOutcome.ShouldBe(StandingJobs.ReportedOutcome);
    }

    [Fact]
    public async Task ARunWhoseTurnEndsInAnErrorIsRecordedAsFailedNotAsReported()
    {
        var process = await StreamIdleAsync();
        var jobs = new StandingJobs(StandingJobs.FileIn(_data), _time) { Fingerprint = () => "a" };
        _tower.Schedules = jobs;
        jobs.Add("1h", "sweep the flights", "gui").Id.ShouldBe("sj1");
        _time.Advance(TimeSpan.FromHours(1));
        jobs.Look();

        await SayRunAsync(jobs, "s1", "sj1", "sweep the flights");
        process.Emit(ResultLine.Replace("\"is_error\":false", "\"is_error\":true", StringComparison.Ordinal));
        await UntilAsync(() => jobs.Standing().Single().LastOutcome == StandingJobs.FailedOutcome, "the failed outcome");
    }
}
