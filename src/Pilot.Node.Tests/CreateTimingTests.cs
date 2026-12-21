using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #2067 point 3: a create-flight writes one node-log line naming each step and its ms (on a fake clock), reads its item once when no title
/// is given, and answers before the item's node label is written. Fakes only: a fake clock and a fake GitHub.
/// </summary>
public sealed class CreateTimingTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string GitHub = "SharpAstro/tianwen";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2t-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly SeededRepos _repos;
    private readonly FakeGitHub _github = new();
    private readonly StepClock _clock = new();
    private readonly StringWriter _log = new();
    private readonly FlightCommander _flights;

    public CreateTimingTests()
    {
        _repos = new SeededRepos(_root);
        _repos.Seed("tianwen", $"https://github.com/{GitHub}.git", withOrigin: true);
        _flights = new FlightCommander(_state, _repos.Planes(), _clock, github: _github) { Machine = "SE1", Error = _log };
    }

    private string Repo => Path.Combine(_root, "tianwen");

    public void Dispose() => _repos.Dispose();

    private Task<CommandResult> Create(params string[] args) =>
        _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = args, Who = "tests" }, Ct);

    private string TimingLine() => _log.ToString().Split('\n').Single(l => l.StartsWith("timing: create-flight", StringComparison.Ordinal)).Trim();

    [Fact]
    public async Task ACreateWritesOneLineNamingEachStepWithItsMs()
    {
        _github.Issues[11] = "Moons";
        _github.OnIssueRead = () => _clock.Advance(TimeSpan.FromMilliseconds(3000));

        var result = await Create("11");
        await _flights.WhenAdvancedAsync();

        result.Ok.ShouldBeTrue(result.Error);
        var line = TimingLine();
        line.ShouldStartWith($"timing: create-flight {result.Made} (3000 ms: ");
        line.ShouldContain("checkout 0 ms");
        line.ShouldContain("item 3000 ms");
        line.ShouldContain("needs 0 ms");
        line.ShouldContain("peers 0 ms");
        line.ShouldContain("title 0 ms");
        line.ShouldContain("plane 0 ms");
    }

    [Fact]
    public async Task ACreateRoutedToAPeerNamesTheRouteToThatNode()
    {
        var peer = new Peer("DE2") { Repos = [new RepoInfo { Name = "tianwen", Path = "D:/src/tianwen", GitHub = GitHub }] };
        _flights.Fleet = new Fleet(peer);
        _github.Issues[12] = "Rings";

        var result = await Create("12", "Rings", "--on=DE2");

        result.Ok.ShouldBeTrue(result.Error);
        TimingLine().ShouldContain("route DE2 ");
    }

    [Fact]
    public async Task AnItemGivenNoTitleIsReadOnceForItsLabelsAndItsTitle()
    {
        _github.Issues[13] = "Comets";

        var result = await Create("13");

        result.Ok.ShouldBeTrue(result.Error);
        _github.IssueReads.ShouldBe(1);
        _github.IssueLabelListReads.ShouldBe(0);
        _state.Flights().Single(f => f.Issue == 13).Title.ShouldBe("Comets");
    }

    [Fact]
    public async Task AFailedTitleReadStillMakesTheFlightUntitledAndKeepsTheOneRead()
    {
        _github.Issues[14] = "Nebulae";
        _github.IssueTitleFails = "rate limit";

        (await Create("14")).Ok.ShouldBeTrue();

        _github.IssueReads.ShouldBe(1);
        _state.Flights().Single(f => f.Issue == 14).Title.ShouldBeNullOrEmpty();
        _log.ToString().ShouldContain("its title could not be read");
    }

    [Fact]
    public async Task TheCreateAnswersWithItsCodeWhileTheNodeLabelWriteIsHeldAndTheLabelLandsOnceItIsLetGo()
    {
        var held = _github.LabelWriteHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var result = await Create("15", "Quasars");

        result.Ok.ShouldBeTrue(result.Error);
        result.Made.ShouldNotBeNull();
        _github.IssueLabels.TryGetValue(15, out var before).ShouldBeFalse(before?.Count.ToString());
        held.SetResult();
        await _flights.WhenAdvancedAsync();
        _github.IssueLabels[15].Keys.ShouldContain(PilotMarks.NodeLabel("SE1"));
    }

    [Fact]
    public async Task ARefusedNodeLabelIsStillTheNodeLabelRefusedCard()
    {
        _github.IssueLabelFails = "HTTP 403";

        (await Create("16", "Pulsars")).Ok.ShouldBeTrue();
        await _flights.WhenAdvancedAsync();

        _state.Cards().ShouldContain(c => c.Kind == "node-label-refused" && c.Bin == CardBin.Handled);
    }

    /// <summary>A clock that moves only when told: its timestamps are its milliseconds.</summary>
    private sealed class StepClock : TimeProvider
    {
        private long _ms;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(Interlocked.Read(ref _ms));

        public override long GetTimestamp() => Interlocked.Read(ref _ms);

        public override long TimestampFrequency => 1000;

        public void Advance(TimeSpan span) => Interlocked.Add(ref _ms, (long)span.TotalMilliseconds);
    }

    private sealed class Fleet(params IFleetPeer[] all) : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => all;
    }

    private sealed class Peer(string name) : IFleetPeer
    {
        public string Name => name;

        public string Endpoint => $"{name.ToLowerInvariant()}.local:47731";

        public bool HasGrant => true;

        public RepoInfo[] Repos { get; init; } = [];

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => Task.FromResult(new NodeInfo
        {
            WireVersion = NodeWire.Version, Version = "0", MachineName = name, MachinePrefix = name, ProcessId = 1, StartedAt = DateTimeOffset.UtcNow,
            DataFolder = "/data", SocketPath = "/sock", Stream = "s", AcceptsFleetFlights = true,
        });

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => Task.FromResult<RepoInfo[]?>(Repos);

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new FleetLoad(null, []));

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) => Task.FromResult(new CommandResult
        {
            Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true, Made = "PIL180", Seq = 1,
        });
    }
}
