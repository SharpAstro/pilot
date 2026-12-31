using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The phone on the stream watchtower (PIL1861): Remote Control is a control request the stream session writes once its print-mode process is
/// up (the flag does nothing there, probed on Claude Code 2.1.348: Fixtures/RemoteControl), the answer's link is the row's, a crash-resume and
/// a compaction keep it, a turn begun on the phone is counted as a turn not the node's, and the phone's message reads as the person's in the chat
/// and for <see cref="Watchtower.PersonsWord"/>. In memory, over the fake stream process and recorded wire; no claude runs.
/// </summary>
public sealed class WatchtowerRemoteControlTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    private const string Link = "https://claude.ai/code/session_01PLACEHOLDER0000000000";
    private const string Result = """{"type":"result","subtype":"success","is_error":false,"duration_ms":900,"session_id":"x"}""";

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-wtrc-" + Guid.NewGuid().ToString("N"));
    private readonly NodeOptions _options;
    private readonly WatchtowerStreamTests.FakeLauncher _launcher = new();
    private readonly TempProfile _profile = new();
    private readonly Watchtower _tower;

    public WatchtowerRemoteControlTests()
    {
        _options = new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1");
        _state = new NodeState(new InMemoryJournal(), _time);
        _tower = new Watchtower(_state, new FakeWorkers(), (command, _) => Task.FromResult(_state.Complete(command, null)), _options, _time)
        {
            Pilot = "pilot",
            Streams = _launcher,
            Error = new StringWriter(),
            Transcripts = new TranscriptBook(_profile.Profile),
        };
        _state.PutFlight(new FlightRow
        {
            Code = "TIA9", Repo = "tianwen", RepoPath = "/r", Issue = 9, Branch = "flight/tia9", Worktree = "/r/w", Base = "main",
            State = FlightState.Flying, CreatedAt = Start,
        });
        _state.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });
    }

    public void Dispose()
    {
        _profile.Dispose();
        if (Directory.Exists(_data))
        {
            TestDirs.DeleteTree(_data);
        }
    }

    // The recorded wire of the probe: the request, Claude Code's answer, and the refusal of a subtype it does not know.
    private static string[] Wire() =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RemoteControl", "remote-control-probe.jsonl"));

    // The control requests written to a process, as parsed.
    private static JsonElement[] Requests(WatchtowerStreamTests.FakeProcess process) =>
        [.. process.Lines.Select(l => JsonDocument.Parse(l).RootElement.Clone()).Where(r => r.GetProperty("type").GetString() == "control_request")];

    private static JsonElement RemoteControlRequest(WatchtowerStreamTests.FakeProcess process) =>
        Requests(process).Single(r => r.GetProperty("request").GetProperty("subtype").GetString() == "remote_control");

    // Claude Code's recorded success answer, with the request id the node wrote.
    private static string Granted(WatchtowerStreamTests.FakeProcess process) =>
        Wire()[1].Replace("\"rc1\"", $"\"{RemoteControlRequest(process).GetProperty("request_id").GetString()}\"");

    private static string Init(string id) => $$"""{"type":"system","subtype":"init","session_id":"{{id}}","model":"sonnet"}""";

    private SessionRow Row() => _tower.Current().ShouldNotBeNull();

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("timed out waiting for " + what);
            }
            await Task.Delay(5, Ct);
        }
    }

    private async Task UpWithLinkAsync()
    {
        await _tower.LookAsync(Ct);
        var process = _launcher.Process(0);
        process.Emit(Init(_launcher.SessionOf(0)));
        process.Emit(Granted(process));
        process.Emit(Result);
        await Until(() => _tower.Current() is { State: SessionState.Idle, RemoteControlUrl: not null }, "the watchtower to be idle with its link");
    }

    [Fact]
    public async Task TheStreamStartHasNoRemoteControlFlagAndWritesTheControlRequestUnderTheWatchtowersNameBeforeTheBrief()
    {
        await _tower.LookAsync(Ct);

        var (arguments, _, process) = _launcher.Started.ShouldHaveSingleItem();
        // The flag does nothing in print mode: it is not passed, the request is what asks.
        arguments.ShouldNotContain("--remote-control");
        // And it asked for Remote Control, so nothing turns it off (#2242).
        arguments.ShouldAllBe(a => !a.Contains("remoteControlAtStartup"));
        var lines = process.Lines;
        lines.Length.ShouldBe(2);
        var request = JsonDocument.Parse(lines[0]).RootElement;
        request.GetProperty("type").GetString().ShouldBe("control_request");
        request.GetProperty("request").GetProperty("subtype").GetString().ShouldBe("remote_control");
        request.GetProperty("request").GetProperty("enabled").GetBoolean().ShouldBeTrue();
        request.GetProperty("request").GetProperty("name").GetString().ShouldBe("du1-watchtower");
        // Then the brief, the only user message.
        JsonDocument.Parse(lines[1]).RootElement.TryGetProperty("message", out _).ShouldBeTrue();
        process.Said.ShouldHaveSingleItem();
        // The recorded request is the one the node writes, field for field.
        JsonDocument.Parse(Wire()[0]).RootElement.GetProperty("request").GetProperty("subtype").GetString().ShouldBe("remote_control");
    }

    [Fact]
    public async Task TheRowCarriesTheLinkClaudeCodeAnsweredWithFromTheRecordedWire()
    {
        await _tower.LookAsync(Ct);
        var process = _launcher.Process(0);
        process.Emit(Init(_launcher.SessionOf(0)));
        Row().RemoteControlUrl.ShouldBeNull();

        process.Emit(Granted(process));

        await Until(() => _tower.Current() is { RemoteControlUrl: not null }, "the link on the row");
        Row().RemoteControlUrl.ShouldBe(Link);
        _tower.CurrentStream().ShouldNotBeNull().RemoteControlUrl.ShouldBe(Link);
        // The session Claude Code lists under the same id is the node's own: the tracker leaves it out.
        _tower.OwnsSession(_launcher.SessionOf(0)).ShouldBeTrue();
        _state.Sessions().Count(s => s.Role == SessionRole.Watchtower).ShouldBe(1);
    }

    [Fact]
    public async Task ARefusedRequestLeavesTheRowWithNoLinkAndSaysWhy()
    {
        await _tower.LookAsync(Ct);
        var process = _launcher.Process(0);
        var id = RemoteControlRequest(process).GetProperty("request_id").GetString();
        process.Emit(Init(_launcher.SessionOf(0)));
        process.Emit(Wire()[3].Replace("\"rc2\"", $"\"{id}\""));

        var session = _tower.CurrentStream().ShouldNotBeNull();
        await Until(() => session.RemoteControlRefused is not null, "the refusal");
        session.RemoteControlRefused.ShouldNotBeNull().ShouldContain("Unsupported control request");
        session.RemoteControlUrl.ShouldBeNull();
        Row().RemoteControlUrl.ShouldBeNull();
    }

    [Fact]
    public async Task ACrashResumeAsksAgainOnTheNewProcessAndTheRowCarriesTheNewLink()
    {
        await UpWithLinkAsync();
        _time.Advance(TimeSpan.FromMinutes(40));

        _launcher.Process(0).Exit(1, "socket hang up");
        await Until(() => Row().State == SessionState.Failed, "the exit to show on its row");
        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        _launcher.Started[1].Arguments.ShouldContain("--resume");
        _launcher.Started[1].Arguments.ShouldNotContain("--remote-control");
        _launcher.Started[1].Arguments.ShouldAllBe(a => !a.Contains("remoteControlAtStartup"));
        var again = _launcher.Process(1);
        RemoteControlRequest(again).GetProperty("request").GetProperty("name").GetString().ShouldBe("du1-watchtower");
        again.Emit(Init(_launcher.SessionOf(1)));
        again.Emit(Granted(again).Replace("PLACEHOLDER0000000000", "PLACEHOLDER1111111111"));
        await Until(() => _tower.Current() is { RemoteControlUrl: { } url } && url.Contains("1111111111"), "the resumed process's link");
        Row().State.ShouldBe(SessionState.Idle);
    }

    [Fact]
    public async Task ACompactionKeepsTheLinkAsItIsATurnOfTheSameProcess()
    {
        await UpWithLinkAsync();
        var before = Row().RemoteControlUrl;
        _time.Advance(TimeSpan.FromMinutes(1));

        await _tower.SendAsync(Row(), "/compact keep the flights", compact: true, Ct);

        const string After = "11111111-2222-4333-8444-555555555555";
        _launcher.Process(0).Emit(Init(After));
        await Until(() => Row().SessionId == After, "the row to carry the compaction's session id");
        _launcher.Process(0).Emit(Result);
        await Until(() => _tower.Generations().Count == 2, "the compaction to be a generation");

        Row().RemoteControlUrl.ShouldBe(before);
        _launcher.Started.ShouldHaveSingleItem();
        Requests(_launcher.Process(0)).Count(r => r.GetProperty("request").GetProperty("subtype").GetString() == "remote_control").ShouldBe(1);
    }

    // Which account Claude Code's file names, and which the node's figures of the last minute do.
    private AccountRow? _login;

    private void SignIn(string email, string organization = "Example", bool seen = true)
    {
        _login = new AccountRow { Email = email, Organization = organization };
        _tower.Account = () => _login;
        if (seen)
        {
            _state.PutUsage(new UsageRow { Account = _login, ReadAt = _time.GetUtcNow() });
        }
    }

    [Theory]
    [InlineData("ada@example.org", "Another")]
    [InlineData("bob@example.org", "Example")]
    public async Task SignedInToAnotherClaudeAccountItGetsANewLinkAtItsNextIdleAndItsConversationGoesOn(string email, string organization)
    {
        SignIn("ada@example.org");
        await UpWithLinkAsync();
        var session = Row().SessionId;

        SignIn(email, organization);
        await _tower.LookAsync(Ct);

        // The old link opens nothing any more, and is gone before there is a new one.
        Row().RemoteControlUrl.ShouldBeNull();
        _launcher.Started.Count.ShouldBe(2);
        var arguments = _launcher.Started[1].Arguments;
        arguments[arguments.ToList().IndexOf("--resume") + 1].ShouldBe(session);
        var again = _launcher.Process(1);
        // It costs no turn.
        again.Said.ShouldBeEmpty();
        again.Emit(Granted(again).Replace("PLACEHOLDER0000000000", "PLACEHOLDER1111111111"));
        await Until(() => _tower.Current() is { RemoteControlUrl: { } url } && url.Contains("1111111111"), "the new account's link");
        (Row().SessionId, _state.Sessions().Count(s => s.Role == SessionRole.Watchtower)).ShouldBe((session, 1));

        // And that is that.
        await _tower.LookAsync(Ct);
        _launcher.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task InATurnItsOldLinkIsGoneAndItIsNotRestarted()
    {
        SignIn("ada@example.org");
        await UpWithLinkAsync();
        await _tower.CurrentStream().ShouldNotBeNull().SendAsync("a long job", Ct);
        await Until(() => Row().State == SessionState.Working, "the turn");

        SignIn("bob@example.org");
        await _tower.LookAsync(Ct);

        (_launcher.Started.Count, Row().RemoteControlUrl).ShouldBe((1, null));
        _launcher.Process(0).Emit(Result);
        await Until(() => Row().State == SessionState.Idle, "the turn's end");
        await _tower.LookAsync(Ct);
        _launcher.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task SignedInToTheFirstAccountAgainBeforeItsNextIdleItHasItsLinkBackAndIsNotRestarted()
    {
        SignIn("ada@example.org");
        await UpWithLinkAsync();
        await _tower.CurrentStream().ShouldNotBeNull().SendAsync("a long job", Ct);
        await Until(() => Row().State == SessionState.Working, "the turn");
        SignIn("bob@example.org");
        await _tower.LookAsync(Ct);
        Row().RemoteControlUrl.ShouldBeNull();

        // Figures that a session of the first account wrote late are no sign-in.
        _state.PutUsage(new UsageRow { Account = new AccountRow { Email = "ada@example.org", Organization = "Example" }, ReadAt = _time.GetUtcNow() });
        await _tower.LookAsync(Ct);
        Row().RemoteControlUrl.ShouldBeNull();

        SignIn("ada@example.org");
        await _tower.LookAsync(Ct);
        Row().RemoteControlUrl.ShouldBe(Link);
        _launcher.Process(0).Emit(Result);
        await Until(() => Row().State == SessionState.Idle, "the turn's end");
        await _tower.LookAsync(Ct);

        (_launcher.Started.Count, Row().RemoteControlUrl).ShouldBe((1, Link));
    }

    [Fact]
    public async Task WithNothingToWatchItGetsANewLinkToo()
    {
        SignIn("ada@example.org");
        await UpWithLinkAsync();
        _state.PutFlight(_state.Flights().ShouldHaveSingleItem() with { State = FlightState.Landed });
        _tower.Keeping().ShouldBeNull();
        await _tower.LookAsync(Ct);
        _launcher.Started.Count.ShouldBe(1);

        SignIn("bob@example.org");
        await _tower.LookAsync(Ct);

        (_launcher.Started.Count, Row().RemoteControlUrl).ShouldBe((2, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStartThatFailsForTheNewLinkIsTriedAgainOnTheSameSession(bool quiet)
    {
        SignIn("ada@example.org");
        await UpWithLinkAsync();
        var session = Row().SessionId;
        if (quiet)
        {
            _state.PutFlight(_state.Flights().ShouldHaveSingleItem() with { State = FlightState.Landed });
        }

        SignIn("bob@example.org");
        _launcher.Fail = new IOException("claude is not there");
        await _tower.LookAsync(Ct);
        Row().State.ShouldBe(SessionState.Ended);
        _state.Cards(openOnly: true).ShouldHaveSingleItem().Title.ShouldContain("new Claude account");

        // Not before the retry time, and no fresh one in its place.
        _launcher.Fail = null;
        await _tower.LookAsync(Ct);
        _launcher.Started.Count.ShouldBe(1);

        _time.Advance(_tower.RetryAfter);
        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        var arguments = _launcher.Started[1].Arguments;
        arguments[arguments.ToList().IndexOf("--resume") + 1].ShouldBe(session);
        _launcher.Process(1).Said.ShouldBeEmpty();
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task WhileTheMachineIsMadeReadyToRebootTheRestartWaits()
    {
        SignIn("ada@example.org");
        await UpWithLinkAsync();
        var hold = new RebootHold();
        _tower.Gate = new StartGate(_state, _time) { Reboot = hold };
        hold.Set(_time.GetUtcNow());

        SignIn("bob@example.org");
        await _tower.LookAsync(Ct);
        (_launcher.Started.Count, Row().RemoteControlUrl).ShouldBe((1, null));

        hold.Set(null);
        await _tower.LookAsync(Ct);
        _launcher.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task TheSameAccountOrNoneOnRecordChangesNothing()
    {
        SignIn("ada@example.org");
        await UpWithLinkAsync();

        // Read again, written another way; signed out for now; and figures that a session of the old account wrote late.
        SignIn("Ada@Example.org");
        await _tower.LookAsync(Ct);
        SignIn("bob@example.org");
        _login = null;
        await _tower.LookAsync(Ct);
        SignIn("ada@example.org", seen: false);
        await _tower.LookAsync(Ct);

        (_launcher.Started.Count, Row().RemoteControlUrl).ShouldBe((1, Link));
    }

    [Fact]
    public async Task ATurnBegunOnThePhoneIsATurnNotTheNodesAndLeavesTheQueueAndTimingsRight()
    {
        await UpWithLinkAsync();
        var session = _tower.CurrentStream().ShouldNotBeNull();
        var process = _launcher.Process(0);
        session.Working.ShouldBeFalse();

        // Output with no message of the node's on stdin: the person typed it on the phone.
        process.Emit("""{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"on it"}],"usage":{"input_tokens":5,"cache_read_input_tokens":100,"output_tokens":3}}}""");
        await Until(() => session.Working, "the phone's turn to be adopted");
        await Until(() => Row().State == SessionState.Working, "the row to show the phone's turn");
        session.Queued.ShouldBeEmpty();
        session.ReadAtNextStep.ShouldBeEmpty();
        process.Said.Length.ShouldBe(1);

        process.Emit(Result);
        await Until(() => !session.Working, "the phone's turn to end");
        await Until(() => Row().State == SessionState.Idle, "the row to go idle");

        var timing = session.Timings.Last();
        timing.NotTheNodes.ShouldBeTrue();
        timing.IsError.ShouldBeFalse();
        session.Timings.Count.ShouldBe(2);
        session.ReadAtNextStep.ShouldBeEmpty();
        Row().State.ShouldBe(SessionState.Idle);
        // The chat's answer times are of the turns the node saw begin: the start's alone, the phone's has no known wait for its first word.
        var shown = new WatchtowerChat(_tower, new TranscriptBook(_profile.Profile)).Page(-1).Timings.ShouldNotBeNull().ShouldHaveSingleItem();
        shown.StartedAt.ShouldBe(session.Timings[0].StartedAt);
    }

    [Fact]
    public async Task APhoneTurnBegunByPartialWordsIsCountedTheSameAndANodeSendsTurnIsStillTheNodes()
    {
        await UpWithLinkAsync();
        var session = _tower.CurrentStream().ShouldNotBeNull();
        var process = _launcher.Process(0);

        process.Emit("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"hi"}}}""");
        await Until(() => session.Working, "the phone's turn");
        process.Emit(Result);
        await Until(() => !session.Working, "its end");
        session.Timings.Last().NotTheNodes.ShouldBeTrue();
        // Its words came at once by the node's clock: no "first word 0 ms" may reach the chat.
        var chat = new WatchtowerChat(_tower, new TranscriptBook(_profile.Profile));
        chat.Page(-1).Timings.ShouldNotBeNull().ShouldAllBe(t => t.FirstWordMs != 0);
        chat.Page(-1).Timings.ShouldNotBeNull().Length.ShouldBe(1);

        await session.SendAsync("a say from the node", Ct);
        process.Emit(Result);
        await Until(() => session.Timings.Count == 3, "the node's turn to end");
        session.Timings.Last().NotTheNodes.ShouldBeFalse();
        chat.Page(-1).Timings.ShouldNotBeNull().Length.ShouldBe(2);
    }

    private static string Brief(string text) =>
        JsonSerializer.Serialize(new { type = "user", timestamp = "2026-12-16T08:59:00Z", message = new { role = "user", content = text }, origin = new { kind = "human" }, promptSource = "typed", turnOrigin = "human" });

    private static string Typed(string text) =>
        JsonSerializer.Serialize(new { type = "user", timestamp = "2026-12-16T09:05:00Z", message = new { role = "user", content = text }, origin = new { kind = "human" }, promptSource = "typed", turnOrigin = "human" });

    private const string Words = "yes please allow it and go ahead";

    private void PhoneMessage(string session)
    {
        _profile.Append(_profile.TranscriptPath(session), Brief("You are du1-watchtower"), Typed(Words), """{"type":"assistant","timestamp":"2026-12-16T09:05:01Z","message":{"role":"assistant","content":[{"type":"text","text":"on it"}]}}""");
    }

    [Fact]
    public async Task AMessageTypedOnThePhoneShowsInTheChatAsThePersonsAndCountsForPersonsWord()
    {
        await UpWithLinkAsync();
        var session = _launcher.SessionOf(0);
        PhoneMessage(session);
        // Its turn is running: output with no message of the node's on stdin.
        _launcher.Process(0).Emit("""{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"on it"}]}}""");
        await Until(() => Row().State == SessionState.Working, "the phone's turn to run");

        var chat = new WatchtowerChat(_tower, new TranscriptBook(_profile.Profile));
        // The brief the node began with is a user line too; the phone's is the one with its words.
        var phones = chat.Page(-1).Entries.Where(e => e.Kind == TranscriptKind.User && e.Text == Words).ToArray();
        var said = phones.ShouldHaveSingleItem();
        said.Text.ShouldBe(Words);
        said.Note.ShouldBeFalse();
        said.From.ShouldBeNull();

        var word = _tower.PersonsWord(new CommandRequest { Verb = Verbs.Answer, Target = "node", Args = ["Allow"], Who = "du1-watchtower", Why = "please allow it" });
        word.ShouldBe("please allow it");
        // A reason that does not quote it is no word of theirs.
        _tower.PersonsWord(new CommandRequest { Verb = Verbs.Answer, Target = "node", Args = ["Allow"], Who = "du1-watchtower", Why = "the lookout decided alone" }).ShouldBeNull();
    }
}
