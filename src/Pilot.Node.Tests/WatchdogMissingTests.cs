using System.Threading.Channels;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2240: a node with a logon entry and no live watchdog says so, on the setup row and on one card that closes by itself. On a fake process table, a fake
/// Run value and a fake starter: no process is read or started and no registry is touched.
/// </summary>
public sealed class WatchdogMissingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Node = @"C:\pilot\pilot-node.exe";
    private const int NodePid = 4000;
    private static readonly DateTimeOffset T0 = new(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pilot-watchdog-" + Guid.NewGuid().ToString("N"));
    private readonly AutostartTests.FakeRuns _runs = new();
    private readonly FakeProcessTable _table = new();
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly List<(string Program, string[] Args)> _started = [];
    private readonly NodeSetup _setup;
    private readonly WatchdogWatch _watch;

    public WatchdogMissingTests()
    {
        _setup = Setup();
        _watch = new WatchdogWatch(_state, _setup, TimeProvider.System, TextWriter.Null);
        _runs.Write(Autostart.Name, Entry(Socket));
        _table.Add(NodePid, 1, "pilot-node.exe", T0, Line(Socket, watchdog: false));
    }

    private string Socket => Path.Combine(_root, "n.sock");

    private static string Entry(string socket) => Autostart.WindowsCommand(Node, ["--node-socket", socket], @"C:\Windows\System32");

    private static string Line(string socket, bool watchdog = true, string program = Node) =>
        string.Join(' ', new[] { program }.Concat(watchdog ? [Autostart.WatchdogArgument, "--"] : Array.Empty<string>()).Concat(["--node-socket", socket]).Select(Autostart.Quote));

    private void Watchdog(int pid = 4100, string program = Node) => _table.Add(pid, 1, "pilot-node.exe", T0, Line(Socket, program: program));

    private NodeSetup Setup(bool windows = true, Func<string?>? entry = null) => new(new NodeOptions(Socket, _root), Node, Path.Combine(_root, ".claude"))
    {
        AutostartEntry = entry,
        Runs = _runs,
        RunKeyApplies = windows,
        Processes = _table,
        StartDetached = (program, args) =>
        {
            _started.Add((program, [.. args]));
            return true;
        },
        Run = (_, _, _) => (1, ""),
        UnitText = () => null,
        BuddyBesideNode = () => null,
        SettingsFile = Path.Combine(_root, "settings.json"),
        SkillsFolder = Path.Combine(_root, "skills"),
        MachineFolder = _root,
        FindRunawayAgent = () => null,
        ShortcutToken = () => null,
        DefenderApplies = false,
        ToastsApply = false,
        CrashDumpsApply = false,
    };

    private SetupCheck? Row(NodeSetup? setup = null) => (setup ?? _setup).Checks().SingleOrDefault(c => c.Key == NodeSetup.WatchdogKey);

    private IReadOnlyList<CardRow> Cards() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == WatchdogWatch.Kind)];

    private void LookTwice()
    {
        _watch.Look();
        _watch.Look();
    }

    [Fact]
    public void WithNoWatchdogTheRowIsNotDoneAndOffersTheFix()
    {
        var row = Row().ShouldNotBeNull();

        row.Ok.ShouldBeFalse();
        row.Optional.ShouldBeFalse();
        row.Line.ShouldContain("stays down until the next logon");
        row.Fix.ShouldBe("Start the watchdog");
    }

    [Fact]
    public void TwoLooksWithNoWatchdogRaiseOneCardNamingItAndAWatchdogClosesIt()
    {
        _watch.Look();
        Cards().ShouldBeEmpty("one look can fall between a watchdog's end and the next one's start");

        _watch.Look();
        _watch.Look();

        var card = Cards().ShouldHaveSingleItem();
        card.Kind.ShouldBe("watchdog-missing");
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Title.ShouldContain("stays down until the next logon");
        var choice = card.Choices.ShouldNotBeNull().ShouldHaveSingleItem();
        choice.Verb.ShouldBe(Verbs.Setup);
        choice.Target.ShouldBe(Verbs.NodeTarget);
        choice.Args.ShouldBe([NodeSetup.WatchdogKey]);
        choice.Consequence.ShouldNotBeNull().ShouldContain("Starts the watchdog");

        Watchdog();
        _watch.Look();

        Cards().ShouldBeEmpty();
    }

    [Fact]
    public void TheCardClosesWhenTheLogonEntryIsGone()
    {
        LookTwice();
        Cards().ShouldHaveSingleItem();

        _runs.Delete(Autostart.Name);
        _watch.Look();

        Cards().ShouldBeEmpty();
    }

    [Fact]
    public void AWatchdogOfThisSocketOnAnOlderVersionCounts()
    {
        Watchdog(program: @"C:\Program Files\pilot 1.0\pilot-node.exe");

        LookTwice();

        var row = Row().ShouldNotBeNull();
        row.Ok.ShouldBeTrue();
        row.Line.ShouldContain("4100");
        row.Fix.ShouldBeNull();
        Cards().ShouldBeEmpty();
    }

    [Fact]
    public void AWatchdogOfAnotherSocketDoesNotCount()
    {
        _table.Add(4200, 1, "pilot-node.exe", T0, Line(Path.Combine(_root, "other.sock")));

        LookTwice();

        Row().ShouldNotBeNull().Ok.ShouldBeFalse();
        Cards().ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("none")]
    [InlineData("older entry with no watchdog")]
    [InlineData("another node's socket")]
    public void WithNoEntryThatStartsAWatchdogForThisNodeNothingIsRaised(string entry)
    {
        if (entry == "none")
        {
            _runs.Delete(Autostart.Name);
        }
        else
        {
            _runs.Write(Autostart.Name, entry == "another node's socket" ? Entry(Path.Combine(_root, "other.sock")) : Entry(Socket).Replace($" {Autostart.WatchdogArgument} --", "", StringComparison.Ordinal));
        }

        LookTwice();

        Row().ShouldBeNull();
        Cards().ShouldBeEmpty();
    }

    [Fact]
    public void OffWindowsNothingIsRaised()
    {
        var setup = Setup(windows: false);
        var watch = new WatchdogWatch(_state, setup, TimeProvider.System, TextWriter.Null);

        watch.Look();
        watch.Look();

        Row(setup).ShouldBeNull();
        Cards().ShouldBeEmpty();
    }

    [Fact]
    public void APilotNodeProcessThatCannotBeReadSaysNothingAndBreaksTheRow()
    {
        _watch.Look();
        _table.Add(4300, 1, "pilot-node.exe", T0);

        LookTwice();

        Row().ShouldBeNull();
        Cards().ShouldBeEmpty();

        _table.Remove(4300);
        _watch.Look();
        Cards().ShouldBeEmpty("the two looks with none must follow each other");
        _watch.Look();
        Cards().ShouldHaveSingleItem();
    }

    // The timer loop on a clock the test moves. Each look reads the logon entry once, before it can raise anything, so that read says a look began
    // and how many cards the looks before it left: asked from outside, a look already under way could have raised one.
    [Fact]
    public async Task TheLoopLooksAfterItsFirstDelayThenEveryIntervalAndAFailedLookEndsNothing()
    {
        var looks = Channel.CreateUnbounded<int>();
        var fail = true;
        var time = new TimerTime(T0);
        var setup = Setup(entry: () =>
        {
            looks.Writer.TryWrite(Cards().Count);
            if (fail)
            {
                fail = false;
                throw new OperationCanceledException("a time limit of the look's own");
            }
            return _runs.Read(Autostart.Name);
        });
        var error = new StringWriter();
        using var watch = new WatchdogWatch(_state, setup, time, error);

        await watch.StartAsync(Ct);
        await time.WhenWaiting(1);
        time.Advance(WatchdogWatch.FirstAfter - TimeSpan.FromSeconds(1));
        looks.Reader.TryRead(out _).ShouldBeFalse("nothing is looked at before the first delay is over");
        time.Advance(TimeSpan.FromSeconds(1));
        var cards = new List<int> { await looks.Reader.ReadAsync(Ct) };
        // The failed look, then two that find no watchdog, then one more that begins with what the second of them raised.
        for (var i = 0; i < 3; i++)
        {
            await time.WhenWaiting(1);
            time.Advance(WatchdogWatch.Interval);
            cards.Add(await looks.Reader.ReadAsync(Ct));
        }

        cards.ShouldBe([0, 0, 0, 1]);
        await watch.StopAsync(Ct);
        watch.ExecuteTask.ShouldNotBeNull().IsCompletedSuccessfully.ShouldBeTrue();
        error.ToString().ShouldContain("a time limit of the look's own");
    }

    [Fact]
    public async Task TheFixStartsTheEntrysOwnWatchdogOnceAndRefusesWhenOneLives()
    {
        (await _setup.FixAsync(NodeSetup.WatchdogKey, Ct)).ShouldBeNull();

        var (program, args) = _started.ShouldHaveSingleItem();
        program.ShouldBe(Node);
        args.ShouldBe([Autostart.WatchdogArgument, "--", "--node-socket", Socket]);

        Watchdog();
        (await _setup.FixAsync(NodeSetup.WatchdogKey, Ct)).ShouldNotBeNull().ShouldContain("runs already");
        _started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheFixStartsNothingWithNoEntryOrAnUnreadableProcess()
    {
        _table.Add(4300, 1, "pilot-node.exe", T0);
        (await _setup.FixAsync(NodeSetup.WatchdogKey, Ct)).ShouldNotBeNull().ShouldContain("not known");

        _table.Remove(4300);
        _runs.Delete(Autostart.Name);
        (await _setup.FixAsync(NodeSetup.WatchdogKey, Ct)).ShouldNotBeNull().ShouldContain("Starts at logon");

        _started.ShouldBeEmpty();
    }

    [Fact]
    public void OnlyTheMachinesOwnNodeOnWindowsLooks()
    {
        var shared = new NodeOptions(NodeSocket.DefaultPath, _root);

        WatchdogWatch.Applies(shared, windows: true).ShouldBeTrue();
        WatchdogWatch.Applies(shared, windows: false).ShouldBeFalse();
        WatchdogWatch.Applies(shared with { LocalOnly = true }, windows: true).ShouldBeFalse();
        WatchdogWatch.Applies(shared with { MachineSampling = false }, windows: true).ShouldBeFalse();
        WatchdogWatch.Applies(shared with { SocketPath = Socket }, windows: true).ShouldBeFalse();
    }

    // The watchdog the node started is its child, and an orphan once that node stops, restarts or updates. The fake table refuses every kill.
    [Theory]
    [InlineData(NodePid)]
    [InlineData(999999)]
    public void TheStraySweepNeitherNamesNorEndsTheWatchdog(int parent)
    {
        _table.Add(4100, parent, "pilot-node.exe", T0, Line(Socket));
        _state.PutJob(new JobRow
        {
            Id = "j1", Command = "dotnet test", Cwd = _root, State = JobState.Succeeded, LogPath = Path.Combine(_root, "j1.log"), Timeout = TimeSpan.FromMinutes(10),
            StartedAt = T0, EndedAt = T0, Pid = 500, ProcessStartedAt = T0,
        });
        var sweep = new StraySweep(_state, _table, TimeProvider.System) { SelfPid = NodePid, Windows = true };

        sweep.SweepOnce().ShouldBeEmpty();
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }
}
