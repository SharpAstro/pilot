using System.Text.Json;
using System.Threading.Channels;
using Pilot.Commands;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The change notices of the design resources (PIL1187): a client subscribed to a design's URI is told when a version is published, the draft changes or the chat
/// gets an entry, through an in-process <c>pilot mcp</c> on a fed stdin with a short poll interval and an in-memory node.
/// </summary>
public sealed class McpDesignNoticesTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The server's reads run only when the test lets one go, and each says when it finished: no test waits on the clock to prove anything.
    private readonly SemaphoreSlim _release = new(0);
    private readonly Channel<bool> _ticks = Channel.CreateUnbounded<bool>();

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node
    {
        get => _nodeOrNull ?? throw new InvalidOperationException("InitializeAsync has not run: _node is not set yet");
        set => _nodeOrNull = value;
    }
    private Feed? _inputOrNull;
    private Feed _input
    {
        get => _inputOrNull ?? throw new InvalidOperationException("InitializeAsync has not run: _input is not set yet");
        set => _inputOrNull = value;
    }
    private Lines? _outputOrNull;
    private Lines _output
    {
        get => _outputOrNull ?? throw new InvalidOperationException("InitializeAsync has not run: _output is not set yet");
        set => _outputOrNull = value;
    }
    private Task? _runningOrNull;
    private Task _running
    {
        get => _runningOrNull ?? throw new InvalidOperationException("InitializeAsync has not run: _running is not set yet");
        set => _runningOrNull = value;
    }
    private int _next = 10;

    public async ValueTask InitializeAsync()
    {
        _node = await NodeHarness.StartAsync(Ct);
        _input = new Feed();
        _output = new Lines();
        _running = new McpServer(_node.Folder, node: null, socket: _node.SocketPath) { Pause = ct => _release.WaitAsync(ct), Ticked = () => _ticks.Writer.TryWrite(true) }.RunAsync(_input, _output, Ct);
        _input.Write(McpTests.Initialize);
        (await _output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(1);
    }

    public async ValueTask DisposeAsync()
    {
        _input.Dispose();
        await _running.WaitAsync(TimeSpan.FromSeconds(25), Ct);
        await _node.DisposeAsync();
    }

    private string DesignFolder() => Path.Combine(_node.Options.DataFolder, "designs", "DSN-1");

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Designs", name);

    private async Task<(int Exit, string Output)> Pilot(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, .. args], _node.Folder, output, error, Ct);
        return (exit, output.ToString() + error);
    }

    /// <summary>DSN-1 with a rendered draft, ready to publish.</summary>
    private async Task Drafted()
    {
        (await Pilot("design", "new", "--", "A fleet screen")).Exit.ShouldBe(0);
        (await Pilot("design", "draft", "DSN-1")).Exit.ShouldBe(0);
        var draft = Path.Combine(DesignFolder(), "draft");
        File.Copy(Fixture("sample.prototype.json"), Path.Combine(draft, "prototype.json"), overwrite: true);
        Directory.Delete(Path.Combine(draft, "screens"), recursive: true);
        File.WriteAllText(Path.Combine(draft, "DESIGN.md"), SampleDocument);
        File.WriteAllText(Path.Combine(draft, "NOTES.md"), "The sample: a home screen, settings and a confirm modal.");
        var (exit, said) = await Pilot("design", "render", "DSN-1");
        exit.ShouldBe(0, said);
    }

    private const string SampleDocument = """
        # A fleet screen

        **Objective:** Shows the sample: a home screen, its settings and a confirm modal.

        ## Home

        **Objective:** Shows the fleet at a glance.

        ```screen id=home
        ```

        ## Settings

        **Objective:** Shows what can be changed.

        ```screen id=settings size=Phone
        ```

        ## Confirm

        **Objective:** Shows the question asked before a change.

        ```screen id=confirm
        ```

        """;

    private async Task<JsonElement> Request(string method, string uri)
    {
        var id = _next++;
        _input.Write($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"{{{method}}}","params":{"uri":"{{{uri}}}"}}""");
        var reply = await _output.NextAsync();
        reply.GetProperty("id").GetInt32().ShouldBe(id);
        return reply;
    }

    private async Task Subscribe(string uri) => (await Request("resources/subscribe", uri)).TryGetProperty("result", out _).ShouldBeTrue();

    private async Task ExpectUpdated(string uri)
    {
        var line = await _output.NextAsync();
        line.GetProperty("method").GetString().ShouldBe("notifications/resources/updated");
        line.GetProperty("params").GetProperty("uri").GetString().ShouldBe(uri);
    }

    /// <summary>Lets one round of reads run and waits for it to finish (its notices are written by then).</summary>
    private async Task Tick()
    {
        _release.Release();
        await _ticks.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(25), Ct);
    }

    /// <summary>
    /// Nothing more arrives: two whole rounds run after the change (the first may have begun before it), then the next line is the reply to a ping sent now.
    /// Lines already written (a list change, say) are for the caller to have read first.
    /// </summary>
    private async Task Quiet(int rounds = 2)
    {
        for (var i = 0; i < rounds; i++)
        {
            await Tick();
        }
        var id = _next++;
        _input.Write($$"""{"jsonrpc":"2.0","id":{{id}},"method":"ping"}""");
        (await _output.NextAsync()).GetProperty("id").GetInt32().ShouldBe(id);
    }

    [Fact]
    public async Task APublishTellsTheSubscriberOnce()
    {
        await Drafted();
        await Subscribe("pilot://designs/DSN-1/document");
        var (exit, said) = await Pilot("design", "publish", "DSN-1", "--why", "brief");
        exit.ShouldBe(0, said);

        await Tick();
        await ExpectUpdated("pilot://designs/DSN-1/document");
        await Quiet();
    }

    [Fact]
    public async Task ADraftEditTellsTheSubscriber()
    {
        await Drafted();
        await Subscribe("pilot://designs/DSN-1");
        (await Pilot("design", "edit", "DSN-1", "title", "--", "Fleet list")).Exit.ShouldBe(0);

        await Tick();
        await ExpectUpdated("pilot://designs/DSN-1");
        await Quiet();
    }

    [Fact]
    public async Task AChatEntryTellsTheSubscriber()
    {
        await Drafted();
        await Subscribe("pilot://designs/DSN-1/chat");
        (await Pilot("design", "say", "DSN-1", "--", "wider please")).Exit.ShouldBe(0);

        await Tick();
        await ExpectUpdated("pilot://designs/DSN-1/chat");
        await Quiet();

        // A second subscribe for the same design, with a change before it, must not hide the change: both URIs are told.
        (await Pilot("design", "say", "DSN-1", "--", "and taller")).Exit.ShouldBe(0);
        await Subscribe("pilot://designs/DSN-1");
        await Tick();
        var told = new[] { (await _output.NextAsync()).GetProperty("params").GetProperty("uri").GetString(), (await _output.NextAsync()).GetProperty("params").GetProperty("uri").GetString() };
        told.Order().ShouldBe(["pilot://designs/DSN-1", "pilot://designs/DSN-1/chat"]);
        await Quiet();
    }

    [Fact]
    public async Task AfterUnsubscribeNothingIsSent()
    {
        await Drafted();
        await Subscribe("pilot://designs/DSN-1/chat");
        (await Request("resources/unsubscribe", "pilot://designs/DSN-1/chat")).TryGetProperty("result", out _).ShouldBeTrue();
        (await Pilot("design", "say", "DSN-1", "--", "wider please")).Exit.ShouldBe(0);
        (await Pilot("design", "edit", "DSN-1", "title", "--", "Fleet list")).Exit.ShouldBe(0);

        // The loop's one round finds nothing subscribed and ends; nothing is read, nothing sent.
        await Quiet(rounds: 1);
    }

    [Fact]
    public async Task AnotherDesignsChangesAreNotSentForADesignNotSubscribedTo()
    {
        await Drafted();
        (await Pilot("design", "new", "--", "Another")).Exit.ShouldBe(0);
        await Subscribe("pilot://designs/DSN-2/chat");
        (await Pilot("design", "say", "DSN-1", "--", "wider please")).Exit.ShouldBe(0);
        (await Pilot("design", "edit", "DSN-1", "title", "--", "Fleet list")).Exit.ShouldBe(0);

        // Two whole rounds, then a ping: whatever comes before its reply may be a list change, never an update for DSN-1 or DSN-2.
        await Tick();
        await Tick();
        var ping = _next++;
        _input.Write($$"""{"jsonrpc":"2.0","id":{{ping}},"method":"ping"}""");
        while (true)
        {
            var line = await _output.NextAsync();
            if (line.TryGetProperty("id", out var id) && id.GetInt32() == ping)
            {
                break;
            }
            line.GetProperty("method").GetString().ShouldBe("notifications/resources/list_changed");
        }
    }

    [Fact]
    public async Task EitherShapeSubscribesAndTheNoticeCarriesTheUriThatWasSubscribed()
    {
        await Drafted();
        new Pilot.Node.Designs.DesignStore(_node.Options.DataFolder).Update("DSN-1", r => r with { RepoId = "TIA-DSN3" });
        await Subscribe("pilot://designs/TIA-DSN3/document");
        await Subscribe("pilot://designs/DSN-1/chat");
        var (exit, said) = await Pilot("design", "publish", "TIA-DSN3", "--why", "brief");
        exit.ShouldBe(0, said);
        said.ShouldContain("TIA-DSN3 v1");

        await Tick();
        var told = new List<string?>();
        for (var i = 0; i < 2; i++)
        {
            var line = await _output.NextAsync();
            line.GetProperty("method").GetString().ShouldBe("notifications/resources/updated");
            told.Add(line.GetProperty("params").GetProperty("uri").GetString());
        }
        told.Order(StringComparer.Ordinal).ShouldBe(["pilot://designs/DSN-1/chat", "pilot://designs/TIA-DSN3/document"]);
    }

    [Fact]
    public async Task SubscribingToAnUnknownDesignIsRefusedWithAReason()
    {
        await Drafted();
        var reply = await Request("resources/subscribe", "pilot://designs/DSN-9/chat");

        reply.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32002);
        reply.GetProperty("error").GetProperty("message").GetString().ShouldNotBeNull().ShouldContain("DSN-1");
        var other = await Request("resources/subscribe", "pilot://flights");
        other.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32002);
    }

    [Fact]
    public async Task ANewDesignIsAListChange()
    {
        await Subscribe("pilot://designs");
        (await Pilot("design", "new", "--", "A fleet screen")).Exit.ShouldBe(0);

        await Tick();
        (await _output.NextAsync()).GetProperty("method").GetString().ShouldBe("notifications/resources/list_changed");
    }

    [Fact]
    public async Task TheInstructionsAndTheReadmeNameTheDesignResourcesAndSubscriptions()
    {
        var replies = await McpTests.Serve(new McpServer(_node.Folder, node: null, socket: _node.SocketPath), McpTests.Initialize);
        var result = replies[0].GetProperty("result");
        result.GetProperty("capabilities").GetProperty("resources").GetProperty("subscribe").GetBoolean().ShouldBeTrue();
        result.GetProperty("capabilities").GetProperty("resources").GetProperty("listChanged").GetBoolean().ShouldBeTrue();
        var instructions = result.GetProperty("instructions").GetString().ShouldNotBeNull();
        instructions.ShouldContain("pilot://designs");
        instructions.ShouldContain("resources/subscribe");
        instructions.ShouldContain("notifications/resources/updated");

        var folder = AppContext.BaseDirectory;
        while (folder is not null && !File.Exists(Path.Combine(folder, "Pilot.slnx")))
        {
            folder = Path.GetDirectoryName(folder);
        }
        folder.ShouldNotBeNull();
        var readme = File.ReadAllText(Path.Combine(folder, "README.md"));
        // The section alone, to the next heading of its level or above, so a later section cannot satisfy it (the review of #1203).
        var start = readme.IndexOf("### The MCP server", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var ends = new[] { readme.IndexOf("\n## ", start, StringComparison.Ordinal), readme.IndexOf("\n### ", start + 1, StringComparison.Ordinal) }.Where(i => i > start);
        var mcp = readme[start..(ends.Any() ? ends.Min() : readme.Length)];
        mcp.ShouldContain("pilot://designs");
        mcp.ShouldContain("resources/templates/list");
        mcp.ShouldContain("resources/subscribe");
        mcp.ShouldContain("resources/unsubscribe");
        mcp.ShouldContain("notifications/resources/updated");
        mcp.ShouldContain("notifications/resources/list_changed");
    }

    /// <summary>The server's stdin: a line at a time, ended on dispose.</summary>
    private sealed class Feed : TextReader
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

        public void Write(string line) => _lines.Writer.TryWrite(line);

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await _lines.Reader.WaitToReadAsync(cancellationToken) && _lines.Reader.TryRead(out var line) ? line : null;

        protected override void Dispose(bool disposing) => _lines.Writer.TryComplete();
    }

    /// <summary>The server's stdout: each line written waits for whoever asks for the next, which is bounded.</summary>
    private sealed class Lines : StringWriter
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

        public override Task WriteLineAsync(string? value)
        {
            _lines.Writer.TryWrite(value ?? "");
            return Task.CompletedTask;
        }

        public async Task<JsonElement> NextAsync() =>
            JsonDocument.Parse(await _lines.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(25), Ct)).RootElement.Clone();
    }
}
