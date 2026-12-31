using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Designs;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The held <c>PermissionRequest</c> hook (pilot #2243): what each answer says to Claude Code, every way an ask ends, and who is
/// answered at once. In memory: a <see cref="DefaultHttpContext"/>, a clock the test moves, no port and no process.
/// </summary>
public sealed class SessionAsksTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Session = AgentRows.SessionA;
    private const string Persons = AgentRows.SessionB;
    private const string Tower = AgentRows.SessionC;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2sa-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly TimerTime _time = new(new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero));
    private readonly NodeState _state;
    private readonly TempProfile _profile = new();
    private readonly HookBook _book = new();
    private readonly SessionAsks _asks;
    private readonly HookHttp _http;
    private readonly List<SessionAskChange> _changes = [];

    public SessionAsksTests()
    {
        var data = Path.Combine(_root, "data");
        Directory.CreateDirectory(data);
        SessionRoster.Mark(SessionRoster.FileIn(data), Session);
        SessionRoster.Mark(SessionRoster.FileIn(data), Tower);
        _state = new NodeState(new InMemoryJournal(), _time);
        _asks = new SessionAsks(_book, _time) { IsWatchtower = id => id == Tower };
        _asks.Changed += _changes.Add;
        var options = new NodeOptions(Path.Combine(_root, "node.sock"), data);
        var tracker = new SessionTracker(_state, new FakeClaudeAgents(), _profile.Options(), () => false, _time, NullLogger<SessionTracker>.Instance);
        _http = new HookHttp(options, _book, new StopGate(_state, new Planes(new FakeRepoGit(_root)), _time), new PermissionGate(_state),
            new DesignerGuard(_state, new DesignStore(Path.Combine(data, "designs"))), tracker, _time, _asks, new ShellLines(_time), NullLogger<HookHttp>.Instance, FakePlaces.Linux);
    }

    public void Dispose()
    {
        _profile.Dispose();
        TestDirs.DeleteTree(_root);
    }

    private static string Hook(string name, string session = Session, string extra = "") =>
        $$"""{"session_id":"{{session}}","hook_event_name":"{{name}}","cwd":"/work"{{extra}}}""";

    private static string Bash(string command = "rm -rf $X", string session = Session, string extra = "") =>
        Hook("PermissionRequest", session, $",\"tool_name\":\"Bash\",\"tool_input\":{{\"command\":\"{command}\"}}{extra}");

    private static string Question => Hook("PermissionRequest", extra:
        ",\"tool_name\":\"AskUserQuestion\",\"tool_input\":{\"questions\":[{\"question\":\"Which way?\",\"header\":\"Way\",\"options\":[{\"label\":\"Left\"},{\"label\":\"Right\"}]}]}");

    private async Task<(int Status, string Body)> Send(string body, CancellationToken closed)
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Request.Method = "POST";
        context.Request.Path = NodeWire.HooksRoute;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Response.Body = new MemoryStream();
        var answer = await _http.AnswerAsync(context, closed);
        await answer.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync(Ct));
    }

    private Task<(int Status, string Body)> Post(string body) => Send(body, Ct);

    private string? Answer(string askId, params string[] words)
    {
        var (read, error) = AskWords.Read([askId, .. words], "allow, deny or answer");
        error.ShouldBeNull();
        return _asks.Answer([Session], askId, read.ShouldNotBeNull().Answer);
    }

    private static JsonNode Decision(string body) => JsonNode.Parse(body).ShouldNotBeNull()["hookSpecificOutput"].ShouldNotBeNull()["decision"].ShouldNotBeNull();

    private static ClaudeAgentRow Listed(string? status, int? pid = 4, string session = Session) =>
        new(session[..8], session, pid, "/work", "background", "w", status, "working", null, null);

    private void LookTwice(params ClaudeAgentRow[] listed)
    {
        _asks.Looked(_time.GetUtcNow(), listed);
        _asks.Looked(_time.GetUtcNow(), listed);
    }

    [Fact]
    public async Task AnAllowedCallIsAnsweredWithAllowAndTheSessionReadsAsWorkingAtOnce()
    {
        var held = Post(Bash());
        held.IsCompleted.ShouldBeFalse();
        var ask = _asks.Pending().ShouldHaveSingleItem();
        ask.Tool.ShouldBe("Bash");
        ask.Input.GetProperty("command").GetString().ShouldBe("rm -rf $X");
        _book.Of(Session).ShouldNotBeNull().State.ShouldBe(SessionState.Waiting);

        Answer(ask.Id, "allow").ShouldBeNull();

        var (status, body) = await held;
        status.ShouldBe(StatusCodes.Status200OK);
        Decision(body)["behavior"].ShouldNotBeNull().GetValue<string>().ShouldBe("allow");
        _book.Of(Session).ShouldNotBeNull().State.ShouldBe(SessionState.Working);
        _changes.Select(c => c.End).ShouldBe([null, SessionAskEnd.Answered]);
    }

    [Fact]
    public async Task ADenyCarriesTheWordsAndASecondAnswerIsRefused()
    {
        var held = Post(Bash());
        var ask = _asks.Pending().ShouldHaveSingleItem();

        Answer(ask.Id, "deny", "not", "that", "folder").ShouldBeNull();
        Answer(ask.Id, "allow").ShouldNotBeNull().ShouldContain("answered already");

        var decision = Decision((await held).Body);
        decision["behavior"].ShouldNotBeNull().GetValue<string>().ShouldBe("deny");
        decision["message"].ShouldNotBeNull().GetValue<string>().ShouldBe("not that folder");
    }

    [Fact]
    public async Task AQuestionIsAnsweredInItsOwnInputsFieldsAndNeedsEveryAnswer()
    {
        var held = Post(Question);
        var ask = _asks.Pending().ShouldHaveSingleItem();
        ask.Questions.ShouldNotBeNull().ShouldHaveSingleItem().Question.ShouldBe("Which way?");

        Answer(ask.Id, "allow").ShouldNotBeNull().ShouldContain("is a question");
        Answer(ask.Id, "answer", "{\"Other?\":\"Left\"}").ShouldNotBeNull().ShouldContain("Which way?");
        Answer(ask.Id, "answer", "{\"Which way?\":\"Left\"}").ShouldBeNull();

        var decision = Decision((await held).Body);
        decision["behavior"].ShouldNotBeNull().GetValue<string>().ShouldBe("allow");
        var input = decision["updatedInput"].ShouldNotBeNull();
        input["answers"].ShouldNotBeNull()["Which way?"].ShouldNotBeNull().GetValue<string>().ShouldBe("Left");
        input["questions"].ShouldNotBeNull().AsArray().Count.ShouldBe(1);
    }

    [Fact]
    public async Task ACallIsNotAnsweredLikeAQuestion()
    {
        var held = Post(Bash());
        var ask = _asks.Pending().ShouldHaveSingleItem();

        Answer(ask.Id, "answer", "{\"q\":\"a\"}").ShouldNotBeNull().ShouldContain("not a question");

        _asks.Pending().ShouldHaveSingleItem();
        _asks.Stop();
        await held;
    }

    [Fact]
    public async Task AnAskOfAnotherSessionIsNotAnswered()
    {
        var held = Post(Bash());
        var ask = _asks.Pending().ShouldHaveSingleItem();

        _asks.Answer([Persons], ask.Id, AskAnswer.Allowed).ShouldNotBeNull().ShouldContain("not waiting on this session");

        held.IsCompleted.ShouldBeFalse();
        _asks.Stop();
        await held;
    }

    [Fact]
    public async Task TwoAsksAreOpenAtOnceAndTheSessionWaitsUntilBothAreAnswered()
    {
        var first = Post(Bash("one"));
        var second = Post(Bash("two", extra: ",\"agent_id\":\"sub-1\""));
        var third = Post(Bash("three"));
        var asks = _asks.Pending();
        asks.Count.ShouldBe(3);
        asks.Single(a => a.AgentId is not null).Input.GetProperty("command").GetString().ShouldBe("two");

        Answer(asks.Single(a => a.Input.GetProperty("command").GetString() == "three").Id, "allow").ShouldBeNull();
        var waits = _book.Of(Session).ShouldNotBeNull();
        waits.State.ShouldBe(SessionState.Waiting);
        waits.Asking.ShouldNotBeNull().ShouldContain("one");
        await third;
        first.IsCompleted.ShouldBeFalse();
        second.IsCompleted.ShouldBeFalse();

        Answer(asks.Single(a => a.Input.GetProperty("command").GetString() == "one").Id, "deny").ShouldBeNull();
        _book.Of(Session).ShouldNotBeNull().State.ShouldBe(SessionState.Working);
        Decision((await first).Body)["behavior"].ShouldNotBeNull().GetValue<string>().ShouldBe("deny");
        _asks.Stop();
        (await second).Status.ShouldBe(StatusCodes.Status204NoContent);
    }

    [Fact]
    public async Task APersonsSessionAndTheWatchtowerAreAnsweredAtOnce()
    {
        (await Post(Bash(session: Persons))).Status.ShouldBe(StatusCodes.Status204NoContent);
        (await Post(Bash(session: Tower))).Status.ShouldBe(StatusCodes.Status204NoContent);
        _asks.Pending().ShouldBeEmpty();
        _book.Of(Persons).ShouldNotBeNull().State.ShouldBe(SessionState.Waiting);
    }

    [Theory]
    [InlineData("Stop")]
    [InlineData("StopFailure")]
    [InlineData("UserPromptSubmit")]
    [InlineData("SessionStart")]
    [InlineData("SessionEnd")]
    public async Task AHookThatSaysTheTurnWentOnEndsTheAskWithoutADecision(string name)
    {
        var held = Post(Bash());
        var other = Post(Hook(name, Persons));
        held.IsCompleted.ShouldBeFalse();
        await other;

        await Post(Hook(name));

        (await held).Status.ShouldBe(StatusCodes.Status204NoContent);
        _changes[^1].End.ShouldBe(SessionAskEnd.Hook);
    }

    [Fact]
    public async Task ACallBesideTheAskAndASubagentsOwnHooksEndNothing()
    {
        var held = Post(Bash());

        await Post(Hook("PreToolUse", extra: ",\"tool_name\":\"Read\""));
        await Post(Hook("Stop", extra: ",\"agent_id\":\"sub-1\""));

        held.IsCompleted.ShouldBeFalse();
        _asks.Stop();
        await held;
    }

    [Theory]
    [InlineData("busy", 4)]
    [InlineData("idle", 4)]
    [InlineData("shell", 4)]
    [InlineData("waiting", null)]
    public async Task TwoLooksThatFindItNotWaitingEndTheAsk(string status, int? pid)
    {
        var held = Post(Bash());
        _time.Advance(SessionAsks.Settles);

        _asks.Looked(_time.GetUtcNow(), [Listed(status, pid)]);
        held.IsCompleted.ShouldBeFalse();
        _asks.Looked(_time.GetUtcNow(), [Listed(status, pid)]);

        (await held).Status.ShouldBe(StatusCodes.Status204NoContent);
        _changes[^1].End.ShouldBe(SessionAskEnd.GoneOn);
    }

    [Fact]
    public async Task ASessionThatIsNoLongerListedEndsItsAskAtTheSecondLook()
    {
        var held = Post(Bash());
        _time.Advance(SessionAsks.Settles);

        LookTwice();

        (await held).Status.ShouldBe(StatusCodes.Status204NoContent);
    }

    [Fact]
    public async Task AWaitingLookStartsTheCountAgainAndAnEarlyOrStatuslessLookSaysNothing()
    {
        var held = Post(Bash());

        // Before the look can tell.
        LookTwice(Listed("busy"));
        _time.Advance(SessionAsks.Settles);
        LookTwice(Listed(status: null));
        _asks.Looked(_time.GetUtcNow(), [Listed("busy")]);
        _asks.Looked(_time.GetUtcNow(), [Listed("waiting")]);
        _asks.Looked(_time.GetUtcNow(), [Listed("busy")]);

        held.IsCompleted.ShouldBeFalse();
        _asks.Looked(_time.GetUtcNow(), [Listed("busy")]);
        await held;
    }

    [Fact]
    public async Task AClosedRequestEndsItsAsk()
    {
        using var closed = new CancellationTokenSource();
        var held = Send(Bash(), closed.Token);
        var ask = _asks.Pending().ShouldHaveSingleItem();

        await closed.CancelAsync();

        (await held).Status.ShouldBe(StatusCodes.Status204NoContent);
        Answer(ask.Id, "allow").ShouldNotBeNull().ShouldContain("closed the request");
    }

    [Fact]
    public async Task AnAskIsHeldNoLongerThanTheNodesBoundWhichIsUnderTheHooksTimeout()
    {
        SessionAsks.Bound.ShouldBeLessThan(SessionAsks.HookTimeout);
        var held = Post(Bash());

        _time.Advance(SessionAsks.Bound - TimeSpan.FromSeconds(1));
        held.IsCompleted.ShouldBeFalse();
        _time.Advance(TimeSpan.FromSeconds(1));

        (await held).Status.ShouldBe(StatusCodes.Status204NoContent);
        _changes[^1].End.ShouldBe(SessionAskEnd.Bound);
    }

    [Fact]
    public async Task AStoppingNodeAnswersEveryHeldRequestAndHoldsNoMore()
    {
        var first = Post(Bash("one"));
        var second = Post(Bash("two"));

        _asks.Stop();

        (await first).Status.ShouldBe(StatusCodes.Status204NoContent);
        (await second).Status.ShouldBe(StatusCodes.Status204NoContent);
        (await Post(Bash("three"))).Status.ShouldBe(StatusCodes.Status204NoContent);
        _asks.Pending().ShouldBeEmpty();
    }

    private string StoreFile => SessionAsks.FileIn(Path.Combine(_root, "data"));

    [Fact]
    public async Task TheStoreKeepsOpenAsksAndThoseThatEndedUnansweredForHalfAnHour()
    {
        var asks = new SessionAsks(_book, _time, StoreFile);
        var open = asks.HoldAsync(JsonDocument.Parse(Bash("one")).RootElement.Clone(), Ct);
        var over = asks.HoldAsync(JsonDocument.Parse(Bash("two")).RootElement.Clone(), Ct);
        var answered = asks.HoldAsync(JsonDocument.Parse(Bash("three")).RootElement.Clone(), Ct);
        var pending = asks.Pending();
        asks.Answer([Session], pending[2].Id, AskAnswer.Allowed).ShouldBeNull();
        await answered;
        asks.Heard(Session, "Stop");
        await over;
        await open;

        var restarted = new SessionAsks(_book, _time, StoreFile);

        restarted.Late(pending[1].Id).ShouldNotBeNull().ShouldSatisfyAllConditions(
            l => l.MayStand.ShouldBeFalse(),
            l => l.Ask.Input.GetRawText().ShouldBe(pending[1].Input.GetRawText()),
            l => l.Ask.SessionId.ShouldBe(Session));
        restarted.Late(pending[2].Id).ShouldBeNull();
        _time.Advance(SessionAsks.LateWindow + TimeSpan.FromSeconds(1));
        restarted.Late(pending[1].Id).ShouldBeNull();
    }

    [Fact]
    public async Task AnAskHeldWhenTheNodeStoppedMayStillStandAndDoesNotExpire()
    {
        var asks = new SessionAsks(_book, _time, StoreFile);
        var held = asks.HoldAsync(JsonDocument.Parse(Bash()).RootElement.Clone(), Ct);
        var id = asks.Pending()[0].Id;
        asks.Stop();
        await held;
        _time.Advance(TimeSpan.FromHours(3));

        new SessionAsks(_book, _time, StoreFile).Late(id).ShouldNotBeNull().MayStand.ShouldBeTrue();
    }

    [Fact]
    public void ABrokenOrPartialStoreIsAnEmptyOne()
    {
        File.WriteAllText(StoreFile, """[{"id":"a"},{"id":"b","session":"s","tool":"Bash"}]""");
        new SessionAsks(_book, _time, StoreFile).Late("b").ShouldBeNull();

        File.WriteAllText(StoreFile, "not json");
        var said = new StringWriter();
        new SessionAsks(_book, _time, StoreFile, said).Late("a").ShouldBeNull();
        said.ToString().ShouldContain("could not read");
    }

    [Fact]
    public async Task ALateAllowIsAnsweredBeforeTheHookIsHeldOnceAndOnlyForTheSameCall()
    {
        var first = Post(Bash("one"));
        var ask = _asks.Pending().ShouldHaveSingleItem();
        _asks.Heard(Session, "Stop");
        await first;
        _asks.Grant(ask, [Session]);

        var other = Post(Bash("two"));
        _asks.Pending().ShouldHaveSingleItem().Input.GetProperty("command").GetString().ShouldBe("two");

        var (status, body) = await Post(Bash("one"));
        status.ShouldBe(StatusCodes.Status200OK);
        Decision(body)["behavior"].ShouldNotBeNull().GetValue<string>().ShouldBe("allow");
        _book.Of(Session).ShouldNotBeNull();

        var again = Post(Bash("one"));
        _asks.Pending().Count.ShouldBe(2);
        _asks.Stop();
        await Task.WhenAll(other, again);
    }

    [Fact]
    public void ALateAllowIsGoneAfterTheWindow()
    {
        var ask = new SessionAsk("x", Session, null, "Bash", JsonDocument.Parse("""{"command":"one"}""").RootElement.Clone(), null, _time.GetUtcNow());
        _asks.Grant(ask, [Session]);
        _time.Advance(SessionAsks.LateWindow + TimeSpan.FromSeconds(1));

        _asks.TakeGrant(JsonDocument.Parse(Bash("one")).RootElement).ShouldBeNull();
    }

    [Theory]
    [InlineData("some-worker", true)]
    [InlineData("du1-watchtower", false)]
    public void NoSessionAnswersASessionsAsk(string who, bool agent)
    {
        var command = new CommandRequest { Verb = Verbs.AnswerAsk, Target = $"{Verbs.SessionTargetPrefix}a1b2c3d4", Args = ["x", "allow"], Who = who, Agent = agent };

        Standing.Of(command, _state, "du1-watchtower").Refusal(command, _state).ShouldBe(Standing.SessionAskIsThePersons);
    }

    [Fact]
    public void ThePersonAndAPersonAtAnotherNodeMayAnswer()
    {
        var command = new CommandRequest { Verb = Verbs.AnswerAsk, Target = $"{Verbs.SessionTargetPrefix}a1b2c3d4", Args = ["x", "allow"], Who = "gui" };

        Standing.Of(command, _state, "du1-watchtower").Refusal(command, _state).ShouldBeNull();
        Standing.Of(command with { Grant = "g" }, _state, "du1-watchtower").Refusal(command, _state).ShouldBeNull();
    }

    [Theory]
    [InlineData("PermissionRequest", true)]
    [InlineData("Stop", false)]
    [InlineData("PreToolUse", false)]
    public void TheHookCommandWaitsForAPermissionRequestAsLongAsTheHookMayRun(string name, bool held) =>
        HookCommands.WaitFor(Encoding.UTF8.GetBytes(Hook(name)), TimeSpan.FromSeconds(2)).ShouldBe(held ? SessionAsks.HookTimeout : TimeSpan.FromSeconds(2));

    [Fact]
    public void TheCommandFormEntryOfAPermissionRequestAloneMayRunForTheHold()
    {
        var installed = JsonNode.Parse(HookCommands.Install("", "/opt/pilot-node", null)).ShouldNotBeNull()["hooks"].ShouldNotBeNull();

        foreach (var name in HookCommands.Events)
        {
            installed[name].ShouldNotBeNull()[0].ShouldNotBeNull()["hooks"].ShouldNotBeNull()[0].ShouldNotBeNull()["timeout"].ShouldNotBeNull().GetValue<int>()
                .ShouldBe(name == "PermissionRequest" ? (int)SessionAsks.HookTimeout.TotalSeconds : 10);
        }
    }
}
