using System.CommandLine;
using System.Text.Json;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary><c>pilot mcp</c>'s JSON-RPC loop, driven in memory: against a real node, and against none.</summary>
public sealed class McpTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test-client","version":"1.0"}}}""";

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node
    {
        get => _nodeOrNull ?? throw new InvalidOperationException("InitializeAsync has not run: _node is not set yet");
        set => _nodeOrNull = value;
    }

    public async ValueTask InitializeAsync() => _node = await NodeHarness.StartAsync(Ct);

    public async ValueTask DisposeAsync() => await _node.DisposeAsync();

    private McpServer Server() => new(_node.Folder, node: null, socket: _node.SocketPath);

    /// <summary>Feeds the lines to the server as its stdin and reads back what it wrote, a message a line.</summary>
    internal static async Task<JsonElement[]> Serve(McpServer server, params string[] lines)
    {
        var output = new StringWriter();
        await server.RunAsync(new StringReader(string.Join('\n', lines) + "\n"), output, Ct);
        return [.. output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone())];
    }

    internal static string Call(int id, string tool, string arguments) =>
        $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""";

    internal static (bool IsError, string Text) Result(JsonElement reply)
    {
        var result = reply.GetProperty("result");
        return (result.GetProperty("isError").GetBoolean(), result.GetProperty("content")[0].GetProperty("text").GetString().ShouldNotBeNull());
    }

    [Fact]
    public async Task JobPauseWithWhySendsTheReasonToTheNode()
    {
        await Serve(Server(), Initialize, Call(2, "job_pause", """{"job":"j1","why":"waits for the GPU"}"""));

        _node.Sent.All.Single(c => c.Verb == Verbs.PauseJob).Why.ShouldBe("waits for the GPU");
    }

    [Fact]
    public async Task InitializeAnswersWithTheProtocolAndANotificationGetsNoReply()
    {
        var server = Server();
        var replies = await Serve(server,
            Initialize,
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":"p","method":"ping"}""",
            """{"jsonrpc":"2.0","id":3,"method":"prompts/list"}""",
            "not json",
            """{"jsonrpc":"2.0","id":4,"method":"initialize","params":{"protocolVersion":"1999-01-01"}}""");

        replies.Length.ShouldBe(5);
        var init = replies[0];
        init.GetProperty("id").GetInt32().ShouldBe(1);
        var result = init.GetProperty("result");
        result.GetProperty("protocolVersion").GetString().ShouldBe("2025-06-18");
        result.GetProperty("serverInfo").GetProperty("name").GetString().ShouldBe("pilot");
        result.GetProperty("capabilities").TryGetProperty("tools", out _).ShouldBeTrue();
        result.GetProperty("capabilities").TryGetProperty("resources", out _).ShouldBeTrue();
        server.Who.ShouldBe("test-client");

        // The ping keeps its string id; an unknown method and a line that is no JSON are errors; a protocol it does not
        // speak is answered with the one it does.
        replies[1].GetProperty("id").GetString().ShouldBe("p");
        replies[1].GetProperty("result").EnumerateObject().ShouldBeEmpty();
        replies[2].GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32601);
        replies[3].GetProperty("id").ValueKind.ShouldBe(JsonValueKind.Null);
        replies[3].GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32700);
        replies[4].GetProperty("result").GetProperty("protocolVersion").GetString().ShouldBe(McpServer.Protocol);
    }

    [Fact]
    public async Task EveryCommandOfTheCliIsATool_ItsArgumentsAndOptionsItsSchema()
    {
        var replies = await Serve(Server(), Initialize, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var tools = replies[1].GetProperty("result").GetProperty("tools").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString().ShouldNotBeNull());

        // Every command with an action, walked from the CLI's own tree (the console host's, which alone has mcp).
        var expected = new List<string>();
        void Walk(Command command, string prefix)
        {
            foreach (var sub in command.Subcommands)
            {
                var name = prefix + sub.Name;
                if (sub.Action is not null && name != "mcp")
                {
                    expected.Add(name);
                }
                Walk(sub, name + "_");
            }
        }
        var root = PilotCommand.Build(_node.Folder, TextWriter.Null, TextWriter.Null, console: true);
        root.Subcommands.ShouldContain(c => c.Name == "mcp");
        Walk(root, "");
        tools.Keys.Order().ShouldBe(expected.Order());
        tools.Keys.ShouldContain("flight_review");
        tools.Keys.ShouldContain("flight_archive");
        tools.Keys.ShouldContain("design_new");
        tools.Keys.ShouldContain("design_brief");
        tools.Keys.ShouldContain("design_say");
        tools.Keys.ShouldContain("design_chat");
        tools.Keys.ShouldContain("design_draft");
        tools.Keys.ShouldContain("design_check");
        tools.Keys.ShouldContain("design_render");
        tools.Keys.ShouldContain("design_publish");
        tools.Keys.ShouldContain("design_show");
        tools.Keys.ShouldContain("design_terminals");
        tools.Keys.ShouldContain("designs");
        tools.Keys.ShouldContain("leg_go-around");
        tools.Keys.ShouldContain("leg_remove");
        tools.Keys.ShouldContain("leg_validate");
        tools.Keys.ShouldContain("job_cancel");
        tools.Keys.ShouldContain("job_pause");
        tools["job_pause"].GetProperty("inputSchema").GetProperty("properties").TryGetProperty("why", out _).ShouldBeTrue();
        tools.Keys.ShouldContain("job_stop");
        tools.Keys.ShouldContain("job_follow");
        tools.Keys.ShouldContain("job_resume");
        tools.Keys.ShouldContain("job_log");
        tools.Keys.ShouldNotContain("mcp");

        // session wait: the tool of the command that replaces polling pilot sessions, its options in the schema.
        var wait = tools["session_wait"].GetProperty("inputSchema").GetProperty("properties");
        wait.GetProperty("until").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).Order().ShouldBe(["blocked", "ended", "idle"]);
        wait.TryGetProperty("timeout", out _).ShouldBeTrue();

        var plan = tools["leg_plan"];
        plan.GetProperty("description").GetString().ShouldBe("Plan a leg at the end of the flight's order; planning a planned leg's name again rewrites it in place, and --replaces swaps another planned leg out (pilot leg plan)");
        var schema = plan.GetProperty("inputSchema");
        schema.GetProperty("type").GetString().ShouldBe("object");
        schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ShouldBe(["code", "name", "goal", "done-when"]);
        var properties = schema.GetProperty("properties");
        properties.GetProperty("item").GetProperty("type").GetString().ShouldBe("array");
        properties.GetProperty("check").GetProperty("description").GetString().ShouldBe("A command the node reruns in the plane before it takes the leg as done");
        properties.TryGetProperty("node-socket", out _).ShouldBeFalse();

        var merge = tools["flight_merge"].GetProperty("inputSchema").GetProperty("properties");
        merge.GetProperty("method").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).Order().ShouldBe(["merge", "rebase", "squash"]);
        merge.GetProperty("squash").GetProperty("type").GetString().ShouldBe("boolean");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ACallRunsTheCliHandlerAsTheClient_AndARefusalOrAUsageErrorIsAnErrorResult()
    {
        var replies = await Serve(Server(),
            Initialize,
            Call(2, "note", """{"text":["hello","from","mcp"]}"""),
            Call(3, "flight_review", """{"code":"TIA9"}"""),
            Call(4, "check", """{"step":"1"}"""),
            Call(5, "note", """{"words":"x"}"""),
            Call(6, "launch", "{}"),
            Call(7, "ring", """{"subject":"node","title":"A card from MCP","detail":"-x: a=b"}"""));

        Result(replies[1]).ShouldBe((false, "ok: note node"));
        var note = (await PilotCommand.SnapshotAsync(_node.Client, Ct)).Notes.ShouldHaveSingleItem();
        (note.Who, note.Text).ShouldBe(("test-client", "hello from mcp"));

        Result(replies[2]).ShouldBe((true, "refused: start-review flight/TIA9: There is no flight TIA9"));
        // Outside any plane a leg must be named: the CLI's usage error, as the tool's.
        Result(replies[3]).ShouldBe((true, "pilot: this folder is in no flight's plane; name the leg with --leg <code>/<leg>"));
        var unknown = Result(replies[4]);
        unknown.IsError.ShouldBeTrue();
        unknown.Text.ShouldStartWith("pilot: note takes no words");
        replies[5].GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32602);

        // An option's value that starts with a dash and holds a colon and an equals sign is still the value.
        Result(replies[6]).IsError.ShouldBeFalse();
        var card = _node.State.Cards().ShouldHaveSingleItem();
        (card.Bin, card.Title, card.Detail).ShouldBe((CardBin.Ring, "A card from MCP", "-x: a=b (from test-client)"));
    }

    [Fact]
    public async Task ChatNowIsATool_AndAnAssistantsCallRunsAtOnceWithNoCard()
    {
        var replies = await Serve(Server(), Initialize, Call(2, "chat_now", """{"send-id":"s1"}"""));

        // Cancelling the watchtower's turn is a your-only verb, and an assistant's your-only command runs at once (pilot #1271): an MCP
        // client is an assistant, so its call reaches the watchtower, idle here with no turn to cancel. Nothing waits on the person's card.
        var (isError, text) = Result(replies[1]);
        isError.ShouldBeTrue();
        text.ShouldStartWith("refused: chat-now watchtower: nothing is running");
        _node.State.Cards(openOnly: true).ShouldNotContain(c => c.Kind == CardKinds.AssistantAsk);
    }

    [Fact]
    public async Task ChatModelIsATool_AndAnAssistantsCallSwitchesTheWatchtowerAtOnceWithNoCard()
    {
        var replies = await Serve(Server(), Initialize, Call(2, "chat_model", """{"pair":"opus-high"}"""));

        // Switching the watchtower's model is a your-only verb, which an assistant's call runs at once, as chat-now's does.
        var (isError, text) = Result(replies[1]);
        isError.ShouldBeFalse(text);
        text.ShouldContain("watchtower-range saved as opus-high..");
        _node.State.Cards(openOnly: true).ShouldNotContain(c => c.Kind == CardKinds.AssistantAsk);
    }

    [Fact]
    public void EveryCommandThatOverridesAGateTakesTheWhyTheGateAsksFor()
    {
        // #926: flight create --anyway was refused for want of a --why it had no option for, and a --why typed anyway became title
        // words. Every command with --anyway takes --why, on the CLI and so as a tool parameter.
        var root = PilotCommand.Build(_node.Folder, TextWriter.Null, TextWriter.Null, console: true);
        var lacking = new List<string>();
        void Walk(Command command, string path)
        {
            foreach (var sub in command.Subcommands)
            {
                var name = $"{path} {sub.Name}".Trim();
                if (sub.Options.Any(o => o.Name == Verbs.AnywayFlag) && !sub.Options.Any(o => o.Name == "--why"))
                {
                    lacking.Add(name);
                }
                Walk(sub, name);
            }
        }
        Walk(root, "");
        lacking.ShouldBeEmpty();

        var tools = McpServer.Tools(PilotCommand.Build(_node.Folder, TextWriter.Null, TextWriter.Null));
        var (path, create) = tools["flight_create"];
        var parsed = root.Parse(McpServer.Spell(path, create, Arguments("""{"issue":"2027","anyway":true,"why":"DE1 is down since 11-08 04:40 (pilot nodes)"}""")));
        parsed.Errors.ShouldBeEmpty();
        parsed.GetValue<string>("--why").ShouldBe("DE1 is down since 11-08 04:40 (pilot nodes)");
        parsed.GetValue<string[]>("title").ShouldBeEmpty("the why is not taken as title words");
    }

    [Fact]
    public void ACallIsSpelledAsTheCliParsesIt_WordsThatLookLikeOptionsStayWords()
    {
        var root = PilotCommand.Build(_node.Folder, TextWriter.Null, TextWriter.Null);
        var tools = McpServer.Tools(root);
        var (path, command) = tools["leg_plan"];
        var arguments = Arguments("""{"code":"TIA1","name":"gpu","goal":"--goal: x=y","done-when":"done","item":["one","-two"],"budget":4000000}""");

        var spelled = McpServer.Spell(path, command, arguments);
        var parsed = root.Parse(spelled);

        parsed.Errors.ShouldBeEmpty();
        parsed.CommandResult.Command.Name.ShouldBe("plan");
        parsed.GetValue<string>("code").ShouldBe("TIA1");
        parsed.GetValue<string>("--goal").ShouldBe("--goal: x=y");
        parsed.GetValue<string[]>("--item").ShouldBe(["one", "-two"]);
        parsed.GetValue<string?>("--budget").ShouldBe("4000000");

        var (finishPath, finish) = tools["leg_finish"];
        var report = McpServer.Spell(finishPath, finish, Arguments("""{"outcome":"done","report":"-- all green --","leg":"TIA1/gpu","why":"the person said so"}"""));
        var finished = root.Parse(report);
        finished.Errors.ShouldBeEmpty();
        finished.GetValue<string[]>("report").ShouldBe(["-- all green --"]);
        finished.GetValue<string?>("--leg").ShouldBe("TIA1/gpu");
        finished.GetValue<string?>("--why").ShouldBe("the person said so");
    }

    [Fact]
    public async Task TheResourcesAreTheSnapshotsRowsAsJson()
    {
        await _node.Client.SendAsync(new CommandRequest { Verb = Verbs.Raise, Target = Verbs.NodeTarget, Args = ["for-you", "A quiet note"], Who = "cli" }, Ct);

        var replies = await Serve(Server(),
            Initialize,
            """{"jsonrpc":"2.0","id":2,"method":"resources/list"}""",
            """{"jsonrpc":"2.0","id":3,"method":"resources/read","params":{"uri":"pilot://cards"}}""",
            """{"jsonrpc":"2.0","id":4,"method":"resources/read","params":{"uri":"pilot://flights"}}""",
            """{"jsonrpc":"2.0","id":5,"method":"resources/read","params":{"uri":"pilot://nowhere"}}""");

        replies[1].GetProperty("result").GetProperty("resources").EnumerateArray().Select(r => r.GetProperty("uri").GetString())
            .ShouldBe(["pilot://flights", "pilot://legs", "pilot://cards", "pilot://sessions", "pilot://designs"]);

        var contents = replies[2].GetProperty("result").GetProperty("contents")[0];
        contents.GetProperty("mimeType").GetString().ShouldBe("application/json");
        var cards = JsonDocument.Parse(contents.GetProperty("text").GetString().ShouldNotBeNull()).RootElement.EnumerateArray()
            .Select(c => c.Deserialize(PilotJsonContext.Default.CardRow).ShouldNotBeNull()).ToList();
        (cards.ShouldHaveSingleItem().Bin, cards[0].Title).ShouldBe((CardBin.ForYou, "A quiet note"));

        replies[3].GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString().ShouldBe("[]");
        replies[4].GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32002);
    }

    [Fact]
    public async Task TheFlightsResourceCarriesAHoldingFlightsReasonAsItsStatusReadsIt()
    {
        _node.State.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "o/r", RepoPath = "r", Issue = 1, Branch = "flight/tia1", Worktree = "w", Base = "main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
            Holding = new FlightHolding { Reason = "the watchtower is making the review's small fixes", Since = DateTimeOffset.UnixEpoch, By = "node" },
        });

        var replies = await Serve(Server(), Initialize,
            """{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":"pilot://flights"}}""");

        var text = replies[1].GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString().ShouldNotBeNull();
        var flight = JsonDocument.Parse(text).RootElement.EnumerateArray().Single().Deserialize(PilotJsonContext.Default.FlightRow).ShouldNotBeNull();
        FlightWaiting.HoldingText(flight).ShouldBe("holding: the watchtower is making the review's small fixes");
    }

    [Fact]
    public async Task WithNoNodeACallAndARead_SaySo()
    {
        // No wait: a node that is not coming says so at once; the waiting is tested beside it (ANodeThatGoesDown...).
        var server = new McpServer(_node.Folder, node: null, socket: Path.Combine(_node.Folder, "none.sock"), nodeWait: TimeSpan.Zero);
        var replies = await Serve(server,
            Call(1, "status", "{}"),
            """{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":"pilot://sessions"}}""");

        var status = Result(replies[0]);
        status.IsError.ShouldBeTrue();
        status.Text.ShouldContain("no node answers");
        replies[1].GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32603);
        replies[1].GetProperty("error").GetProperty("message").GetString().ShouldNotBeNull().ShouldContain("no node answers");
        // Before initialize, calls are from mcp.
        server.Who.ShouldBe("mcp");
    }

    /// <summary>A stand-in for the new binary's <c>pilot mcp</c>: a real server on in-memory pipes, with what it was started with and what it was sent.</summary>
    private sealed class FakeChild(string folder, string socket)
    {
        public string[]? Args { get; private set; }

        public List<string> Heard { get; } = [];

        public Task Running { get; private set; } = Task.CompletedTask;

        public McpChild Start(string[] args)
        {
            Args = args;
            var toChild = new FedReader();
            var fromChild = new FedReader();
            var server = new McpServer(folder, node: null, socket: socket, handedOver: true);
            Running = server.RunAsync(new TappedReader(toChild, Heard), new FeedWriter(fromChild), Ct);
            return new McpChild(new FeedWriter(toChild), fromChild, () => toChild.Dispose());
        }
    }

    [Fact]
    public async Task WhenTheInstalledVersionChangesTheSessionIsHandedOverToTheNewServerAndRunAsyncOutlivesIt()
    {
        var log = new StringWriter();
        var input = new FedReader();
        var output = new LineWriter();
        var child = new FakeChild(_node.Folder, _node.SocketPath);

        // Nothing changed for the first message; the update lands before the second is answered. The server looks once after each
        // reply (the quiet timer is its default 30 s here and cannot fire), so the second look is the one that sees it.
        var looks = 0;
        var server = new McpServer(_node.Folder, node: null, socket: _node.SocketPath,
            installed: _ => Task.FromResult<string?>(Interlocked.Increment(ref looks) >= 2 ? "99.0.0+abc" : McpServer.Running), log: log, startChild: child.Start);
        var running = server.RunAsync(input, output, Ct);

        input.Feed(Initialize);
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(1);
        input.Feed("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");

        // The reply to the ping comes first, then the tools may differ on the new binary.
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(2);
        (await output.NextAsync()).GetProperty("method").GetString().ShouldBe("notifications/tools/list_changed");
        child.Args.ShouldBe(["--node-socket", _node.SocketPath, "mcp", "--handed-over"]);
        // The child's server reads what it was written on its own task, so it may not have taken the second line yet.
        string[] heard = [];
        for (var i = 0; i < 400; i++)
        {
            lock (child.Heard)
            {
                heard = [.. child.Heard];
            }
            if (heard.Length >= 2)
            {
                break;
            }
            await Task.Delay(50, Ct);
        }
        heard.Length.ShouldBe(2);
        JsonDocument.Parse(heard[0]).RootElement.GetProperty("method").GetString().ShouldBe("initialize");
        JsonDocument.Parse(heard[1]).RootElement.GetProperty("method").GetString().ShouldBe("notifications/initialized");

        // From here the new server answers, and the client's later lines reach it; its initialize reply was not passed on.
        input.Feed("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(3);
        running.IsCompleted.ShouldBeFalse();
        log.ToString().ShouldContain("pilot 99.0.0 is installed");

        input.Dispose();
        await running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
        await child.Running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
    }

    [Fact]
    public async Task WhileTheInstalledVersionIsTheOneItRunsTheServerReadsToTheEndOfItsInput()
    {
        var log = new StringWriter();
        var server = new McpServer(_node.Folder, node: null, socket: _node.SocketPath,
            installed: _ => Task.FromResult<string?>(McpServer.Running + "+abc"), log: log);

        var replies = await Serve(server, Initialize, """{"jsonrpc":"2.0","id":2,"method":"ping"}""", """{"jsonrpc":"2.0","id":3,"method":"ping"}""");

        replies.Select(r => r.GetProperty("id").GetInt32()).ShouldBe([1, 2, 3]);
        log.ToString().ShouldBeEmpty();
    }

    [Fact]
    public async Task AQuietServerHandsOverOnAnUpdateWithoutAMessage()
    {
        var input = new FedReader();
        var output = new LineWriter();
        var child = new FakeChild(_node.Folder, _node.SocketPath);
        var server = new McpServer(_node.Folder, node: null, socket: _node.SocketPath,
            installed: _ => Task.FromResult<string?>("99.0.0"), watch: TimeSpan.FromMilliseconds(20), log: new StringWriter(), startChild: child.Start);
        var running = server.RunAsync(input, output, Ct);

        (await output.NextAsync()).GetProperty("method").GetString().ShouldBe("notifications/tools/list_changed");
        // A client that never initialized has nothing to replay; its first line goes to the new server.
        input.Feed("""{"jsonrpc":"2.0","id":7,"method":"ping"}""");
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(7);

        input.Dispose();
        await running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
    }

    [Fact]
    public async Task WhenTheNewServerCannotStartTheOldOneKeepsServingAndSaysWhyOnce()
    {
        var log = new StringWriter();
        var server = new McpServer(_node.Folder, node: null, socket: _node.SocketPath,
            installed: _ => Task.FromResult<string?>("99.0.0"), log: log, startChild: _ => throw new IOException("no pilot beside me"));

        var replies = await Serve(server, Initialize, """{"jsonrpc":"2.0","id":2,"method":"ping"}""", """{"jsonrpc":"2.0","id":3,"method":"ping"}""");

        replies.Select(r => r.GetProperty("id").GetInt32()).ShouldBe([1, 2, 3]);
        log.ToString().ShouldContain("no pilot beside me");
        log.ToString().Split("cannot start").Length.ShouldBe(2);
    }

    /// <summary>Fake children that record when each is disposed: real hand-over servers on in-memory pipes.</summary>
    private sealed class TrackedChildren(string folder, string socket)
    {
        private readonly List<bool[]> _disposed = [];

        public int Started => _disposed.Count;

        public bool Disposed(int index) => _disposed[index][0];

        public McpChild Start(string[] args)
        {
            var flag = new bool[1];
            _disposed.Add(flag);
            var toChild = new FedReader();
            var fromChild = new FedReader();
            _ = new McpServer(folder, node: null, socket: socket, handedOver: true).RunAsync(toChild, new FeedWriter(fromChild), Ct);
            return new McpChild(new FeedWriter(toChild), fromChild, () => { flag[0] = true; toChild.Dispose(); });
        }
    }

    [Fact]
    public async Task ThreeUpdatesInARowLeaveOneLiveChildAndTheClientIsAnsweredAfterEachSwap()
    {
        var children = new TrackedChildren(_node.Folder, _node.SocketPath);
        var version = McpServer.Running;
        var input = new FedReader();
        var output = new LineWriter();
        var server = new McpServer(_node.Folder, node: null, socket: _node.SocketPath,
            installed: _ => Task.FromResult<string?>(Volatile.Read(ref version)), watch: TimeSpan.FromMilliseconds(20), log: new StringWriter(), startChild: children.Start);
        var running = server.RunAsync(input, output, Ct);

        input.Feed(Initialize);
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(1);
        for (var update = 1; update <= 3; update++)
        {
            Volatile.Write(ref version, $"{90 + update}.0.0");
            (await output.NextAsync()).GetProperty("method").GetString().ShouldBe("notifications/tools/list_changed");
            input.Feed($$"""{"jsonrpc":"2.0","id":{{10 + update}},"method":"ping"}""");
            (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(10 + update);
        }

        children.Started.ShouldBe(3);
        children.Disposed(0).ShouldBeTrue();
        children.Disposed(1).ShouldBeTrue();
        children.Disposed(2).ShouldBeFalse();

        input.Dispose();
        await running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
        children.Disposed(2).ShouldBeTrue();
    }

    /// <summary>A hand-over child whose replies the test gives: what the server wrote to it is read from <see cref="ToChild"/>, a reply fed into <see cref="FromChild"/>.</summary>
    private sealed class HeldChild
    {
        public FedReader ToChild { get; } = new();

        public FedReader FromChild { get; } = new();

        public bool Disposed => Volatile.Read(ref _disposed);

        /// <summary>Completes when the server disposes the child, so a test waits on the event rather than polling for it.</summary>
        public Task WasDisposed => _wasDisposed.Task;

        private bool _disposed;

        private readonly TaskCompletionSource _wasDisposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public McpChild Start(string[] args) => new(new FeedWriter(ToChild), FromChild, () => { Volatile.Write(ref _disposed, true); _wasDisposed.TrySetResult(); ToChild.Dispose(); });
    }

    /// <summary>
    /// Proves no swap has happened, without waiting on the wall clock: a notification (it has no id, so what is owed does not change)
    /// is sent through to the held child, then a second. The loop does its swap check after the first before it reads the second,
    /// so the second arriving means the check ran and held.
    /// </summary>
    private async Task NoSwapYetAsync(FedReader input, HeldChild held)
    {
        for (var i = 0; i < 2; i++)
        {
            input.Feed("""{"jsonrpc":"2.0","method":"notifications/progress"}""");
            (await held.ToChild.ReadLineAsync(Ct)).ShouldNotBeNull().ShouldContain("notifications/progress");
        }
    }

    /// <summary>A clock the test moves.</summary>
    private sealed class MovableClock : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>
    /// A call that never answers holds a swap back only for the owed limit: past it the session moves to the newest server and the
    /// unanswered call is dropped with the old child, so one hung call cannot pin a session to an old binary for good.
    /// </summary>
    [Fact]
    public async Task AnUpdateSwapsOnceTheUnansweredCallIsOlderThanTheOwedLimit()
    {
        var held = new HeldChild();
        var later = new TrackedChildren(_node.Folder, _node.SocketPath);
        var clock = new MovableClock();
        var starts = 0;
        McpChild Start(string[] args) => Interlocked.Increment(ref starts) == 1 ? held.Start(args) : later.Start(args);
        var version = McpServer.Running;
        var input = new FedReader();
        var output = new LineWriter();
        var server = new McpServer(_node.Folder, node: null, socket: _node.SocketPath,
            installed: _ => Task.FromResult<string?>(Volatile.Read(ref version)), watch: TimeSpan.FromMilliseconds(20), log: new StringWriter(), startChild: Start, time: clock, drainWait: TimeSpan.FromMilliseconds(50));
        var running = server.RunAsync(input, output, Ct);

        input.Feed(Initialize);
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(1);
        Volatile.Write(ref version, "91.0.0");
        (await held.ToChild.ReadLineAsync(Ct)).ShouldNotBeNull().ShouldContain("\"initialize\"");
        held.FromChild.Feed("""{"jsonrpc":"2.0","id":1,"result":{}}""");
        (await held.ToChild.ReadLineAsync(Ct)).ShouldNotBeNull().ShouldContain("notifications/initialized");
        (await output.NextAsync()).GetProperty("method").GetString().ShouldBe("notifications/tools/list_changed");

        input.Feed("""{"jsonrpc":"2.0","id":20,"method":"ping"}""");
        (await held.ToChild.ReadLineAsync(Ct)).ShouldNotBeNull().ShouldContain("\"id\":20");
        Volatile.Write(ref version, "92.0.0");

        // Just inside the limit it still waits; the clock moving is seen on the next 20 ms look.
        clock.Advance(TimeSpan.FromHours(8) - TimeSpan.FromMinutes(1));
        await NoSwapYetAsync(input, held);
        (Volatile.Read(ref starts), held.Disposed).ShouldBe((1, false));

        // Past it, the call no longer holds the swap back.
        clock.Advance(TimeSpan.FromMinutes(2));
        (await output.NextAsync()).GetProperty("method").GetString().ShouldBe("notifications/tools/list_changed");
        await held.WasDisposed.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        later.Started.ShouldBe(1);

        input.Dispose();
        await running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
    }

    /// <summary>
    /// A stale call beside a fresh one does not let a swap drop the fresh one: the freshest owed call decides, so the swap waits
    /// for it even though the stale one is past the owed limit.
    /// </summary>
    [Fact]
    public async Task AStaleUnansweredCallDoesNotLetASwapDropAFreshOneStillOwed()
    {
        var held = new HeldChild();
        var later = new TrackedChildren(_node.Folder, _node.SocketPath);
        var clock = new MovableClock();
        var starts = 0;
        McpChild Start(string[] args) => Interlocked.Increment(ref starts) == 1 ? held.Start(args) : later.Start(args);
        var version = McpServer.Running;
        var input = new FedReader();
        var output = new LineWriter();
        var server = new McpServer(_node.Folder, node: null, socket: _node.SocketPath,
            installed: _ => Task.FromResult<string?>(Volatile.Read(ref version)), watch: TimeSpan.FromMilliseconds(20), log: new StringWriter(), startChild: Start, time: clock, drainWait: TimeSpan.FromMilliseconds(50));
        var running = server.RunAsync(input, output, Ct);

        input.Feed(Initialize);
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(1);
        Volatile.Write(ref version, "91.0.0");
        (await held.ToChild.ReadLineAsync(Ct)).ShouldNotBeNull().ShouldContain("\"initialize\"");
        held.FromChild.Feed("""{"jsonrpc":"2.0","id":1,"result":{}}""");
        (await held.ToChild.ReadLineAsync(Ct)).ShouldNotBeNull().ShouldContain("notifications/initialized");
        (await output.NextAsync()).GetProperty("method").GetString().ShouldBe("notifications/tools/list_changed");

        // A stale call (id 20, never answered) and a fresh one (id 21) are owed: the freshest decides, so nothing swaps until 21 is answered.
        input.Feed("""{"jsonrpc":"2.0","id":20,"method":"ping"}""");
        (await held.ToChild.ReadLineAsync(Ct)).ShouldNotBeNull().ShouldContain("\"id\":20");
        clock.Advance(TimeSpan.FromHours(9));
        input.Feed("""{"jsonrpc":"2.0","id":21,"method":"ping"}""");
        (await held.ToChild.ReadLineAsync(Ct)).ShouldNotBeNull().ShouldContain("\"id\":21");
        Volatile.Write(ref version, "92.0.0");
        await NoSwapYetAsync(input, held);
        (Volatile.Read(ref starts), held.Disposed).ShouldBe((1, false));

        // Once the fresh one is answered only the stale one is owed, and the swap goes ahead.
        held.FromChild.Feed("""{"jsonrpc":"2.0","id":21,"result":{}}""");
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(21);
        (await output.NextAsync()).GetProperty("method").GetString().ShouldBe("notifications/tools/list_changed");
        await held.WasDisposed.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        input.Dispose();
        await running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
    }

    /// <summary>
    /// An update while the current child still runs a call is not swapped to until that call is answered. The swap drained the
    /// old child for 3 s and disposed it, so a call still waiting out a node restart or running a long command was never answered
    /// (DE1, 2026-12-01: a review-pr sent across the 02:39 update; the client gave up after 1,800 s). The reply reaches the client,
    /// then the session moves to the newest server.
    /// </summary>
    [Fact]
    public async Task AnUpdateWaitsForTheRepliesTheCurrentChildStillOwes()
    {
        var held = new HeldChild();
        var later = new TrackedChildren(_node.Folder, _node.SocketPath);
        var starts = 0;
        McpChild Start(string[] args) => Interlocked.Increment(ref starts) == 1 ? held.Start(args) : later.Start(args);
        var version = McpServer.Running;
        var input = new FedReader();
        var output = new LineWriter();
        var server = new McpServer(_node.Folder, node: null, socket: _node.SocketPath,
            installed: _ => Task.FromResult<string?>(Volatile.Read(ref version)), watch: TimeSpan.FromMilliseconds(20), log: new StringWriter(), startChild: Start);
        var running = server.RunAsync(input, output, Ct);

        input.Feed(Initialize);
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(1);

        // The first update hands the session to the held child: it is sent the client's initialize, answers it, and is told initialized.
        Volatile.Write(ref version, "91.0.0");
        (await held.ToChild.ReadLineAsync(Ct)).ShouldNotBeNull().ShouldContain("\"initialize\"");
        held.FromChild.Feed("""{"jsonrpc":"2.0","id":1,"result":{}}""");
        (await held.ToChild.ReadLineAsync(Ct)).ShouldNotBeNull().ShouldContain("notifications/initialized");
        (await output.NextAsync()).GetProperty("method").GetString().ShouldBe("notifications/tools/list_changed");

        // A call goes to it and is not answered yet; a newer binary lands meanwhile, and the swap check runs after each message, and two notes sent through (neither is owed a reply) prove it ran without a swap.
        input.Feed("""{"jsonrpc":"2.0","id":20,"method":"ping"}""");
        (await held.ToChild.ReadLineAsync(Ct)).ShouldNotBeNull().ShouldContain("\"id\":20");
        Volatile.Write(ref version, "92.0.0");
        await NoSwapYetAsync(input, held);
        (Volatile.Read(ref starts), held.Disposed).ShouldBe((1, false));

        // Its reply reaches the client, and only then the session moves on to the newest server.
        held.FromChild.Feed("""{"jsonrpc":"2.0","id":20,"result":{}}""");
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(20);
        (await output.NextAsync()).GetProperty("method").GetString().ShouldBe("notifications/tools/list_changed");
        later.Started.ShouldBe(1);
        await held.WasDisposed.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        input.Feed("""{"jsonrpc":"2.0","id":21,"method":"ping"}""");
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(21);

        input.Dispose();
        await running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
    }

    [Fact]
    public async Task AServerStartedAsAHandOverChildNeverStartsAChildWhateverTheInstalledVersion()
    {
        var started = 0;
        var version = 0;
        var input = new FedReader();
        var output = new LineWriter();
        var server = new McpServer(_node.Folder, node: null, socket: _node.SocketPath,
            installed: _ => Task.FromResult<string?>($"{Interlocked.Increment(ref version)}.0.0"), watch: TimeSpan.FromMilliseconds(10), log: new StringWriter(),
            startChild: _ => { Interlocked.Increment(ref started); throw new IOException("must not start"); }, handedOver: true);
        var running = server.RunAsync(input, output, Ct);

        input.Feed(Initialize);
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(1);
        await Task.Delay(150, Ct);
        input.Feed("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(2);

        started.ShouldBe(0);
        input.Dispose();
        await running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
    }

    [Fact]
    public async Task AServerWhoseParentIsAPilotMcpNeverStartsAChildWhateverTheInstalledVersion()
    {
        var started = 0;
        var version = 0;
        var log = new StringWriter();
        var input = new FedReader();
        var output = new LineWriter();
        var server = new McpServer(_node.Folder, node: null, socket: _node.SocketPath,
            installed: _ => Task.FromResult<string?>($"{Interlocked.Increment(ref version)}.0.0"), watch: TimeSpan.FromMilliseconds(10), log: log,
            startChild: _ => { Interlocked.Increment(ref started); throw new IOException("must not start"); }, handedOver: false, parentIsMcp: () => true);
        var running = server.RunAsync(input, output, Ct);

        input.Feed(Initialize);
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(1);
        await Task.Delay(150, Ct);
        input.Feed("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(2);

        started.ShouldBe(0);
        log.ToString().ShouldContain("parent process is a pilot mcp");
        input.Dispose();
        await running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
    }

    [Fact]
    public async Task AServerWhoseParentIsNotAPilotMcpStillHandsOver()
    {
        var started = 0;
        var input = new FedReader();
        var output = new LineWriter();
        var server = new McpServer(_node.Folder, node: null, socket: _node.SocketPath,
            installed: _ => Task.FromResult<string?>("99.0.0"), watch: TimeSpan.FromMilliseconds(10), log: new StringWriter(),
            startChild: _ => { Interlocked.Increment(ref started); throw new IOException("tried"); }, handedOver: false, parentIsMcp: () => false);
        var running = server.RunAsync(input, output, Ct);

        input.Feed(Initialize);
        (await output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(1);
        await Task.Delay(150, Ct);

        started.ShouldBeGreaterThan(0);
        input.Dispose();
        await running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
    }

    [Theory]
    [InlineData("C:/x/pilot.exe", "mcp", true)]
    [InlineData("C:/x/PILOT.EXE", "mcp", true)]
    [InlineData("/opt/pilot", "mcp", true)]
    [InlineData("C:/x/pilot.exe~old-1", "mcp", true)]
    [InlineData("C:/x/pilot-node.exe", "mcp", false)]
    [InlineData("C:/x/pilot-gui.exe", "mcp", false)]
    [InlineData("C:/x/pilot.exe", "status", false)]
    public void TheParentMatchIsNarrow(string image, string argument, bool expected) =>
        McpParent.Matches(image, ["pilot", argument]).ShouldBe(expected);

    [Fact]
    public async Task ASwapWhoseNewChildDoesNotAnswerInitializeKeepsTheCurrentChildServingAndSaysWhyOnce()
    {
        var children = new TrackedChildren(_node.Folder, _node.SocketPath);
        var version = McpServer.Running;
        var deadStarts = 0;
        var dead = new List<bool[]>();
        var log = new StringWriter();
        var input = new FedReader();
        var output = new LineWriter();
        var server = new McpServer(_node.Folder, node: null, socket: _node.SocketPath,
            installed: _ => Task.FromResult<string?>(Volatile.Read(ref version)), watch: TimeSpan.FromMilliseconds(20), log: log,
            startChild: args =>
            {
                if (Volatile.Read(ref version) != "92.0.0")
                {
                    return children.Start(args);
                }
                // The new binary's server ends before it answers initialize.
                Interlocked.Increment(ref deadStarts);
                var flag = new bool[1];
                dead.Add(flag);
                var gone = new FedReader();
                gone.Dispose();
                return new McpChild(new FeedWriter(new FedReader()), gone, () => flag[0] = true);
            });
        var running = server.RunAsync(input, output, Ct);

        input.Feed(Initialize);
        Property(await output.NextAsync(), "id").GetInt32().ShouldBe(1);
        // A version newer than Running at start lets the 20 ms quiet tick hand over before initialize is
        // read, which puts list_changed ahead of the id-1 reply (#749); so it only changes after the reply.
        Volatile.Write(ref version, "91.0.0");
        Property(await output.NextAsync(), "method").GetString().ShouldBe("notifications/tools/list_changed");
        Volatile.Write(ref version, "92.0.0");
        await Task.Delay(200, Ct);
        input.Feed("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        Property(await output.NextAsync(), "id").GetInt32().ShouldBe(2);

        deadStarts.ShouldBe(1);
        dead[0][0].ShouldBeTrue();
        children.Started.ShouldBe(1);
        children.Disposed(0).ShouldBeFalse();
        log.ToString().ShouldContain("did not come up");
        log.ToString().Split("did not come up").Length.ShouldBe(2);

        input.Dispose();
        await running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
    }

    private const string Restarting = "the node is restarting (or not running): try again in a moment";

    [Fact]
    public async Task ANodeThatGoesDownIsAToolAndResourceErrorAndTheNextCallAfterItIsBackWorks()
    {
        var first = await NodeHarness.StartAsync(Ct);
        var folder = first.Folder;
        var socket = first.SocketPath;
        var input = new FedReader();
        var output = new LineWriter();
        var server = new McpServer(folder, node: null, socket: socket);
        var running = server.RunAsync(input, output, Ct);
        NodeHarness? second = null;
        try
        {
            input.Feed(Initialize);
            await output.NextAsync();
            input.Feed(Call(2, "note", """{"text":["before"]}"""));
            Result(await output.NextAsync()).IsError.ShouldBeFalse();

            await first.DisposeAsync();

            // A tool call and a resource read fed while the node is down wait for it (#1470): both are answered with success once a
            // second node is up on the same folder.
            input.Feed(Call(3, "status", "{}"));
            input.Feed("""{"jsonrpc":"2.0","id":4,"method":"resources/read","params":{"uri":"pilot://cards"}}""");
            running.IsCompleted.ShouldBeFalse();

            second = await NodeHarness.StartAsync(Ct, folder: folder);
            second.SocketPath.ShouldBe(socket);
            var status = Result(await output.NextAsync());
            status.IsError.ShouldBeFalse();
            // The wait's own line goes to its own sink, which a successful call leaves out: it reads as no failure (stderr stays; see
            // ASuccessKeepsItsStderrButNotTheWaitLineAndAFailureKeepsBoth).
            status.Text.ShouldNotContain("waiting for it");
            (await output.NextAsync()).GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString().ShouldBe("[]");
            running.IsCompleted.ShouldBeFalse();
            input.Feed(Call(5, "note", """{"text":["after"]}"""));
            Result(await output.NextAsync()).ShouldBe((false, "ok: note node"));
            input.Feed("""{"jsonrpc":"2.0","id":6,"method":"resources/read","params":{"uri":"pilot://cards"}}""");
            (await output.NextAsync()).GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString().ShouldBe("[]");
            running.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            input.Dispose();
            await running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
            if (second is not null)
            {
                await second.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// A command that exits 0 and says something on stderr (gui_overlaps when the node refused its card) keeps that line in the result, while
    /// the node wait's "waiting for it" line goes through its own sink and is left out of a call that went through (#1470). A call that fails
    /// after waiting still says it waited, ahead of the command's own error.
    /// </summary>
    [Fact]
    public async Task ASuccessKeepsItsStderrButNotTheWaitLineAndAFailureKeepsBoth()
    {
        const string wait = "pilot: no node answers on there.sock; waiting for it (up to 60 s)";
        var server = Server();
        server.Invoker = async (args, _, output, error, _, _, _, _, _, _, _, _, _, _, _, _, waiting) =>
        {
            waiting.ShouldNotBeNull();
            await waiting(wait);
            if (args.Contains("overlaps"))
            {
                await output.WriteLineAsync("1 visits; 3 faults found; 0 cards raised, 0 already open");
                await error.WriteLineAsync("pilot: the node refused the card for the Fleet page");
                return 0;
            }
            await error.WriteLineAsync("pilot: no node answers on there.sock (refused)");
            return 3;
        };
        var replies = await Serve(server, Initialize, Call(2, "gui_overlaps", "{}"), Call(3, "status", "{}"));

        var swept = Result(replies.Single(r => r.TryGetProperty("id", out var id) && id.GetInt32() == 2));
        swept.IsError.ShouldBeFalse();
        swept.Text.ShouldContain("0 cards raised");
        swept.Text.ShouldContain("the node refused the card for the Fleet page");
        swept.Text.ShouldNotContain("waiting for it");

        var failed = Result(replies.Single(r => r.TryGetProperty("id", out var id) && id.GetInt32() == 3));
        failed.IsError.ShouldBeTrue();
        failed.Text.ShouldContain(Restarting);
        failed.Text.ShouldContain("waiting for it (up to 60 s)");
        failed.Text.IndexOf("waiting for it", StringComparison.Ordinal).ShouldBeLessThan(failed.Text.IndexOf("(refused)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheToolsComeFromTheCommandTreeNotTheNode_ANodeStartedLaterAnswersTheNextCall()
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2t-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var socket = Path.Combine(folder, NodeSocket.DefaultFileName);
        var input = new FedReader();
        var output = new LineWriter();
        // No wait: the early call is meant to fail at once; the waiting is tested in ANodeThatGoesDown...
        var running = new McpServer(folder, node: null, socket: socket, nodeWait: TimeSpan.Zero).RunAsync(input, output, Ct);
        NodeHarness? node = null;
        try
        {
            input.Feed("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            var tools = (await output.NextAsync()).GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
            tools.ShouldContain("flight_review");
            tools.ShouldContain("note");
            tools.Count.ShouldBe(McpServer.Tools(PilotCommand.Build(folder, TextWriter.Null, TextWriter.Null, "mcp", agent: true)).Count);

            input.Feed(Call(2, "note", """{"text":["early"]}"""));
            var early = Result(await output.NextAsync());
            early.IsError.ShouldBeTrue();
            early.Text.ShouldContain(Restarting);

            node = await NodeHarness.StartAsync(Ct, folder: folder);
            node.SocketPath.ShouldBe(socket);
            input.Feed(Call(3, "note", """{"text":["late"]}"""));
            Result(await output.NextAsync()).ShouldBe((false, "ok: note node"));
        }
        finally
        {
            input.Dispose();
            await running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
            if (node is not null)
            {
                await node.DisposeAsync();
            }
            else
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public async Task EveryToolTakesAnOptionalNode_SaveThoseAboutTheirOwnNode_ConnectKeepsItsOwn()
    {
        var replies = await Serve(Server(), Initialize, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var tools = replies[1].GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
        tools.ShouldNotBeEmpty();
        string[] noNode = ["nodes", "nodes_add", "nodes_remove", "gui_overlaps", "node_label", "node_taint"];
        tools.Select(t => t.GetProperty("name").GetString()).ShouldContain("node_label");
        foreach (var tool in tools)
        {
            var schema = tool.GetProperty("inputSchema");
            var name = tool.GetProperty("name").GetString().ShouldNotBeNull();
            if (noNode.Contains(name))
            {
                schema.GetProperty("properties").TryGetProperty("node", out _).ShouldBeFalse(name);
                continue;
            }
            schema.GetProperty("properties").TryGetProperty("node", out var node).ShouldBeTrue(name);
            node.GetProperty("type").GetString().ShouldBe("string", name);
            if (name != "connect")
            {
                schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ShouldNotContain("node", name);
            }
        }
        // connect's own node argument (host:port) wins: its schema keeps connect's meaning. It is not required, as with a code there is none.
        var connect = tools.Single(t => t.GetProperty("name").GetString() == "connect").GetProperty("inputSchema");
        connect.GetProperty("properties").GetProperty("node").GetProperty("description").GetString().ShouldBe("The node to pair with, host:port");
        connect.GetProperty("properties").TryGetProperty("code", out _).ShouldBeTrue();
        connect.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ShouldNotContain("node");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARemoteNodeNobodyListensOn_IsTheSameToolErrorAndTheServerKeepsGoing()
    {
        using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var server = new McpServer(_node.Folder, node: $"127.0.0.1:{port}", socket: null);
        var replies = await Serve(server,
            Call(1, "status", "{}"),
            """{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":"pilot://cards"}}""",
            """{"jsonrpc":"2.0","id":3,"method":"ping"}""");

        var status = Result(replies[0]);
        status.IsError.ShouldBeTrue();
        status.Text.ShouldContain(Restarting);
        replies[1].GetProperty("error").GetProperty("message").GetString().ShouldNotBeNull().ShouldContain(Restarting);
        replies[2].GetProperty("id").GetInt32().ShouldBe(3);
    }

    /// <summary>A reader fed one line at a time by the test; it ends when disposed.</summary>
    private sealed class FedReader : TextReader
    {
        private readonly System.Threading.Channels.Channel<string> _lines = System.Threading.Channels.Channel.CreateUnbounded<string>();

        public void Feed(string line) => _lines.Writer.TryWrite(line);

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await _lines.Reader.WaitToReadAsync(cancellationToken) && _lines.Reader.TryRead(out var line) ? line : null;

        protected override void Dispose(bool disposing) => _lines.Writer.TryComplete();
    }

    /// <summary>Reads a property of a line, failing with the whole raw line when it is missing.</summary>
    private static JsonElement Property(JsonElement line, string name) =>
        line.ValueKind == JsonValueKind.Object && line.TryGetProperty(name, out var value)
            ? value
            : throw new Shouldly.ShouldAssertException($"expected property '{name}' in line: {line.GetRawText()}");

    /// <summary>A writer that hands each line written to whoever waits for the next.</summary>
    private sealed class LineWriter : StringWriter
    {
        private readonly System.Threading.Channels.Channel<string> _lines = System.Threading.Channels.Channel.CreateUnbounded<string>();

        public override Task WriteLineAsync(string? value)
        {
            _lines.Writer.TryWrite(value ?? "");
            return Task.CompletedTask;
        }

        public async Task<JsonElement> NextAsync() =>
            JsonDocument.Parse(await _lines.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(25), Ct)).RootElement.Clone();
    }

    /// <summary>A writer that feeds each line written to a <see cref="FedReader"/>: one end of an in-memory pipe.</summary>
    private sealed class FeedWriter(FedReader to) : StringWriter
    {
        public override Task WriteLineAsync(string? value)
        {
            to.Feed(value ?? "");
            return Task.CompletedTask;
        }
    }

    /// <summary>A reader that keeps what it handed on.</summary>
    private sealed class TappedReader(FedReader inner, List<string> heard) : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            var line = await inner.ReadLineAsync(cancellationToken);
            if (line is not null)
            {
                lock (heard)
                {
                    heard.Add(line);
                }
            }
            return line;
        }
    }

    private static Dictionary<string, JsonElement> Arguments(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

    [Fact]
    public async Task SessionInterruptIsAToolWithAnOptionalSessionAndReachesTheNode()
    {
        var tools = McpServer.Tools(PilotCommand.Build(_node.Folder, TextWriter.Null, TextWriter.Null));
        tools.ShouldContainKey("session_interrupt");

        var replies = await Serve(Server(), Initialize, Call(2, "session_interrupt", "{}"));

        var (isError, text) = Result(replies[1]);
        isError.ShouldBeTrue();
        text.ShouldStartWith("refused: session-interrupt watchtower: nothing is running");
    }
}
