using System.Net;
using System.Text;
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
/// The merge and test guard served by the node (#1811): POST /api/v1/hooks/guard answers what <c>pilot-node merge-guard</c> prints
/// for the same stdin, from the node's own options, roster and an injected git query. In memory: no port, no process.
/// </summary>
public sealed class GuardRouteTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const int Port = NodeWire.DefaultHooksPort;
    private const string Plane = "/work/repo/.claude/worktrees/plane";
    private const string Session = "3f2a9c1e-1111-2222-3333-444455556666";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2gr-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly TempProfile _profile = new();
    private readonly HookBook _book = new();
    private readonly NodeOptions _options;
    private readonly HookHttp _http;
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero));
    private readonly ShellLines _lines;

    // What happens while the guards ask git.
    private Action? _whileDeciding;

    public GuardRouteTests()
    {
        var data = Path.Combine(_root, "data");
        Directory.CreateDirectory(data);
        _options = new NodeOptions(Path.Combine(_root, "node.sock"), data, MachinePrefix: "DE1", HooksPort: Port);
        _lines = new ShellLines(_time);
        var tracker = new SessionTracker(_state, new FakeClaudeAgents(), _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);
        _http = new HookHttp(_options, _book, new StopGate(_state, new Planes(new FakeRepoGit(_root)), TimeProvider.System), new PermissionGate(_state),
            new DesignerGuard(_state, new DesignStore(Path.Combine(data, "designs"))), tracker, TimeProvider.System, new SessionAsks(_book, TimeProvider.System), _lines, NullLogger<HookHttp>.Instance, FakePlaces.Linux, (cwd, args) =>
            {
                _whileDeciding?.Invoke();
                return Git("main")(cwd, args);
            });
    }

    public void Dispose()
    {
        _profile.Dispose();
        TestDirs.DeleteTree(_root);
    }

    private static MergeGuard.GitQuery Git(string? branch) => (_, args) =>
        args.Contains("HEAD") && args.Count == 4 ? branch : args.Contains("refs/remotes/origin/HEAD") ? "origin/main" : null;

    private static string Input(string command, string cwd = Plane, string tool = "Bash") =>
        new JsonObject { ["hook_event_name"] = "PreToolUse", ["session_id"] = Session, ["tool_name"] = tool, ["tool_input"] = new JsonObject { ["command"] = command }, ["cwd"] = cwd }.ToJsonString();

    private static DefaultHttpContext Request(string body, string? token = null, int localPort = 0, string? session = null)
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Request.Method = "POST";
        context.Request.Path = NodeWire.HooksGuardRoute;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Connection.LocalPort = localPort;
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        if (token is not null)
        {
            context.Request.Headers.Authorization = "Bearer " + token;
        }
        if (session is not null)
        {
            context.Request.Headers["X-Pilot-Session"] = session;
        }
        context.Response.Body = new MemoryStream();
        return context;
    }

    private async Task<(int Status, string Body)> GuardAsync(DefaultHttpContext context)
    {
        var answer = await _http.GuardAsync(context, Ct);
        await answer.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync(Ct));
    }

    [Theory]
    [InlineData("gh pr merge 12 --squash")]
    [InlineData("gh api -X PUT repos/o/r/pulls/3/merge")]
    [InlineData("git push origin main")]
    public async Task AMergeIsRefusedWithTheBodyTheMergeGuardCommandWrites(string command)
    {
        var input = Input(command);
        var written = new StringWriter();
        await MergeGuard.RunAsync(new MemoryStream(Encoding.UTF8.GetBytes(input)), written, Git("main"), roster: Path.Combine(_root, "none.json"));
        written.ToString().ShouldContain("pilot flight merge");

        var (status, body) = await GuardAsync(Request(input));

        status.ShouldBe(StatusCodes.Status200OK);
        body.ShouldBe(written.ToString());
    }

    [Fact]
    public async Task ADirectDotnetTestInANodeSessionIsRefusedOnceFoundThroughTheRoster()
    {
        var input = Input("dotnet test src/X.Tests");
        (await GuardAsync(Request(input))).Status.ShouldBe(StatusCodes.Status204NoContent);

        SessionRoster.Mark(SessionRoster.FileIn(_options.DataFolder), Session);

        var (status, body) = await GuardAsync(Request(input));
        status.ShouldBe(StatusCodes.Status200OK);
        body.ShouldBe(MergeGuard.Answer(TestGuard.Decide(input, true).ShouldNotBeNull()));
    }

    [Fact]
    public async Task ADirectDotnetTestIsRefusedOnTheSessionHeaderAlone()
    {
        var input = Input("dotnet test src/X.Tests");

        var (status, body) = await GuardAsync(Request(input, session: "worker"));

        status.ShouldBe(StatusCodes.Status200OK);
        body.ShouldBe(MergeGuard.Answer(TestGuard.Decide(input, true).ShouldNotBeNull()));
        (await GuardAsync(Request(input, session: ""))).Status.ShouldBe(StatusCodes.Status204NoContent);
    }

    /// <summary>A node session that has moved to another folder is still one: the header its hook sends says so, or the roster.</summary>
    [Fact]
    public async Task AMergeIsRefusedToANodeSessionInAnyFolderByTheHeaderOrTheRoster()
    {
        var input = Input("gh pr merge 1", cwd: "/work/repo");
        (await GuardAsync(Request(input, session: "worker"))).Body.ShouldContain("pilot flight merge");
        (await GuardAsync(Request(input, session: ""))).Status.ShouldBe(StatusCodes.Status204NoContent);

        SessionRoster.Mark(SessionRoster.FileIn(_options.DataFolder), Session);

        (await GuardAsync(Request(input))).Body.ShouldContain("pilot flight merge");
    }

    [Fact]
    public async Task AMonitorsLineIsReadForBothRules()
    {
        (await GuardAsync(Request(Input("while true; do gh pr merge 1; sleep 30; done", tool: "Monitor")))).Body.ShouldContain("pilot flight merge");
        (await GuardAsync(Request(Input("dotnet test src/X.Tests", tool: "Monitor"), session: "worker"))).Body.ShouldContain("pilot test");
        (await GuardAsync(Request(Input("tail -f build.log", tool: "Monitor"), session: "worker"))).Status.ShouldBe(StatusCodes.Status204NoContent);
    }

    [Fact]
    public async Task APersonsSessionInItsOwnFolderGets204()
    {
        (await GuardAsync(Request(Input("gh pr merge 1", cwd: "/work/repo")))).Status.ShouldBe(StatusCodes.Status204NoContent);
        (await GuardAsync(Request(Input("git status")))).Status.ShouldBe(StatusCodes.Status204NoContent);
    }

    // The person's own session: no header, no roster entry, a folder of its own.
    [Theory]
    [InlineData("Bash", "find ~ -name '*.cr3'")]
    [InlineData("PowerShell", "Get-ChildItem $HOME -Recurse")]
    public async Task APersonsSessionIsRefusedAWideSearchAsTheMergeGuardCommandRefusesIt(string tool, string command)
    {
        var input = Input(command, cwd: "/home/owner/source/repo", tool: tool);
        var written = new StringWriter();
        await MergeGuard.RunAsync(new MemoryStream(Encoding.UTF8.GetBytes(input)), written, Git("main"), roster: Path.Combine(_root, "none.json"), places: FakePlaces.Linux);
        written.ToString().ShouldContain("your home folder");

        var (status, body) = await GuardAsync(Request(input));

        status.ShouldBe(StatusCodes.Status200OK);
        body.ShouldBe(written.ToString());
        _lines.Of(Session).Lines.ShouldBeEmpty();
    }

    // A person's own session and one of the node's alike, and no git is asked for either.
    [Theory]
    [InlineData("Grep", "path", "/home/owner", "your home folder", null)]
    [InlineData("Grep", "path", "/home/owner", "your home folder", "worker")]
    [InlineData("Glob", "pattern", "/*.txt", "a drive's root", null)]
    [InlineData("Glob", "pattern", "/*.txt", "a drive's root", "worker")]
    [InlineData("Read", "file_path", "/home/owner/OneDrive/online.cr3", "is online only", null)]
    [InlineData("Read", "file_path", "/home/owner/OneDrive/online.cr3", "is online only", "worker")]
    public async Task ASearchOrReadToolIsRefusedAsTheMergeGuardCommandRefusesIt(string tool, string key, string value, string says, string? session)
    {
        var input = new JsonObject
        {
            ["hook_event_name"] = "PreToolUse", ["session_id"] = Session, ["tool_name"] = tool, ["tool_input"] = new JsonObject { [key] = value }, ["cwd"] = Plane,
        }.ToJsonString();
        var written = new StringWriter();
        await MergeGuard.RunAsync(new MemoryStream(Encoding.UTF8.GetBytes(input)), written, NoGit, roster: Path.Combine(_root, "none.json"), places: FakePlaces.Linux);
        var reason = JsonNode.Parse(written.ToString())?["hookSpecificOutput"]?["permissionDecisionReason"]?.GetValue<string>();
        reason.ShouldNotBeNull().ShouldContain(says);
        _whileDeciding = () => throw new InvalidOperationException("git was asked");

        var (status, body) = await GuardAsync(Request(input, session: session));

        status.ShouldBe(StatusCodes.Status200OK);
        body.ShouldBe(written.ToString());
        _lines.Of(Session).Lines.ShouldBeEmpty();
    }

    private static string? NoGit(string folder, IReadOnlyList<string> args) => throw new InvalidOperationException("git was asked");

    [Fact]
    public async Task TheWatchtowerFolderComesFromTheNodesOptions()
    {
        var input = Input("gh pr merge 1", cwd: _options.WatchtowerFolder);
        (await GuardAsync(Request(input))).Body.ShouldContain("pilot flight merge");
    }

    [Fact]
    public async Task OnTheHooksPortANoTokenIs401AndTheTokenLetsTheGuardAnswer()
    {
        var input = Input("gh pr merge 1");
        (await GuardAsync(Request(input, localPort: Port))).Status.ShouldBe(StatusCodes.Status401Unauthorized);

        var token = HookHttp.ReadOrCreateToken(_options.DataFolder);
        (await GuardAsync(Request(input, token, Port))).Body.ShouldContain("pilot flight merge");
    }

    [Fact]
    public async Task ALineThatIsLetThroughIsKeptUnderItsSessionAndARefusedOneIsNot()
    {
        await GuardAsync(Request(Input("git status")));
        await GuardAsync(Request(Input("gh pr merge 1")));
        await GuardAsync(Request(Input("tail -f build.log", tool: "Monitor")));
        // Another tool's call has no shell line, and what cannot be read is nobody's.
        await GuardAsync(Request(Input("x", tool: "Read")));
        (await GuardAsync(Request("not json"))).Status.ShouldBe(StatusCodes.Status204NoContent);

        _lines.Of(Session).Lines.Select(l => l.Text).ShouldBe(["git status", "tail -f build.log"]);
    }

    /// <summary>The body: its bytes, then what <paramref name="atEnd"/> does, as a client that gives up or a connection that breaks.</summary>
    private sealed class CutStream(string body, Action atEnd) : MemoryStream(Encoding.UTF8.GetBytes(body))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = Read(buffer.Span);
            if (read == 0)
            {
                atEnd();
            }
            return ValueTask.FromResult(read);
        }
    }

    [Fact]
    public async Task APostThatIsCutOffBeforeItsBodyIsReadLeavesNoSessionsLinesCountedAsAll()
    {
        await GuardAsync(Request(Input("git status")));
        _time.Advance(TimeSpan.FromMinutes(1));
        var context = Request("");
        context.Request.Body = new CutStream(Input("gh pr view 1"), () => throw new IOException("the connection was reset"));

        (await GuardAsync(context)).Status.ShouldBe(StatusCodes.Status204NoContent);

        var held = _lines.Of(Session);
        held.AllSince.ShouldBe(_time.GetUtcNow());
        held.Lines.Select(l => l.Text).ShouldBe(["git status"]);
        _lines.Of("another").AllSince.ShouldBe(_time.GetUtcNow());
    }

    [Fact]
    public async Task APostThatIsGivenUpBeforeItsBodyIsReadDoesTheSameAndStaysCancelled()
    {
        await GuardAsync(Request(Input("git status")));
        _time.Advance(TimeSpan.FromMinutes(1));
        using var given = new CancellationTokenSource();
        var context = Request("");
        context.Request.Body = new CutStream("", () => throw new OperationCanceledException(given.Token));

        await Should.ThrowAsync<OperationCanceledException>(() => _http.GuardAsync(context, given.Token));

        _lines.Of(Session).AllSince.ShouldBe(_time.GetUtcNow());
    }

    [Fact]
    public async Task APostThatIsGivenUpOnceItsBodyIsReadGivesUpItsSessionsLinesOnly()
    {
        await GuardAsync(Request(Input("git status")));
        _lines.Add("another", "git log");
        _time.Advance(TimeSpan.FromMinutes(1));
        using var given = new CancellationTokenSource();
        var context = Request("");
        context.Request.Body = new CutStream(Input("gh pr view 1"), given.Cancel);

        await Should.ThrowAsync<OperationCanceledException>(() => _http.GuardAsync(context, given.Token));

        _lines.Of(Session).ShouldSatisfyAllConditions(h => h.Lines.ShouldBeEmpty(), h => h.AllSince.ShouldBe(_time.GetUtcNow()));
        _lines.Of("another").Lines.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ALineRefusedAfterItsPostWasGivenUpLeavesItsSessionsLinesNotCountedAsAll()
    {
        await GuardAsync(Request(Input("git status")));
        _lines.Add("another", "git log");
        _time.Advance(TimeSpan.FromMinutes(1));
        using var given = new CancellationTokenSource();
        _whileDeciding = given.Cancel;

        var answer = await _http.GuardAsync(Request(Input("git push && pilot flight review TIA1 pass \"ok\"")), given.Token);

        given.IsCancellationRequested.ShouldBeTrue();
        answer.ShouldNotBeOfType<Microsoft.AspNetCore.Http.HttpResults.NoContent>();
        _lines.Of(Session).ShouldSatisfyAllConditions(h => h.Lines.ShouldBeEmpty(), h => h.AllSince.ShouldBe(_time.GetUtcNow()));
        _lines.Of("another").Lines.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AGuardPostChangesNoHookBookState()
    {
        await GuardAsync(Request(Input("gh pr merge 1")));

        _book.Of(Session).ShouldBeNull();
    }
}
