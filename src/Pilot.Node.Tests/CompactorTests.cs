using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The compactor: the background sessions the node will wake again (the watchtower while it watches, a session waiting on
/// its job) compacted before their prompt cache goes cold, once per stretch of idleness, and nothing else touched.
/// </summary>
public sealed class CompactorTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-tower-" + Guid.NewGuid().ToString("N"));
    private readonly NodeState _state;
    private readonly List<CommandRequest> _said = [];
    private readonly Compactor _compactor;
    private readonly Watchtower _tower;
    private readonly FakeWorkers _workers = new();
    private int _persons;
    private readonly Pilot.Node.Sessions.SessionLedger _ledger = new();
    private string? _refuse;

    public CompactorTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        var tower = _tower = new Watchtower(_state, _workers, Run, new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1"), _time);
        _compactor = new Compactor(_state, tower, Run, _time) { PersonMessages = _ => _persons, Ledger = _ledger };
        // Something to watch: a flight in the air with a leg flying.
        _state.PutFlight(new FlightRow
        {
            Code = "TIA9", Repo = "tianwen", RepoPath = "/r", Issue = 9, Branch = "flight/tia9", Worktree = "/r/w", Base = "main",
            State = FlightState.Flying, CreatedAt = Start,
        });
        _state.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, WorkerJob = "w0000001" });
    }

    public void Dispose()
    {
        if (Directory.Exists(_data))
        {
            TestDirs.DeleteTree(_data);
        }
    }

    private Task<CommandResult> Run(CommandRequest command, CancellationToken cancellationToken)
    {
        _said.Add(command);
        // As the real refusal does, one may name the command's target.
        return Task.FromResult(_state.Complete(command, _refuse?.Replace("{target}", command.Target)));
    }

    private void Row(string id, string name, SessionState state = SessionState.Idle, long context = 180_000, DateTimeOffset? lastResponse = null,
        SessionKind kind = SessionKind.Background, string? flight = null, string? leg = null) =>
        _state.PutSession(new SessionRow
        {
            Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = kind, Cwd = "/r/w",
            Role = name.EndsWith("watchtower", StringComparison.Ordinal) ? SessionRole.Watchtower : SessionRole.Worker, Flight = flight, Leg = leg,
            ContextTokens = context, ContextWindow = 1_000_000, State = state, SpendWeighted = 0, LastResponseAt = lastResponse ?? Start, StartedAt = Start,
        });

    // A watchtower is full past its share only once it has also grown past where it started (#1397), and its start is the first reading the node
    // has of it: these fixtures built a watchtower whose first reading was already past the bare share, so each reads small first.
    private void Seed(string id)
    {
        Row(id, "du1-watchtower", context: 100_000);
        _tower.StartTokensOf(_state.Sessions().Single(r => r.Id == id)).ShouldBe(100_000);
    }

    private void Job(string owner, JobState state = JobState.Running, string id = "j1") => _state.PutJob(new JobRow
    {
        Id = id, Command = "dotnet test", Cwd = "/r/w", Owner = owner, State = state, LogPath = "/tmp/j1.log", Timeout = TimeSpan.FromHours(2), StartedAt = Start,
    });

    private string[] Handled() => [.. _state.Cards().Where(c => c.Kind == Compactor.Kind).Select(c => c.Title)];

    [Fact]
    public async Task TheWatchtowerIdleFiftyMinutesIsCompactedBeforeItsCacheGoesColdOnce()
    {
        Row("t0000001", "du1-watchtower");

        _time.Advance(TimeSpan.FromMinutes(49));
        await _compactor.LookAsync(Ct);
        _said.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(1));
        await _compactor.LookAsync(Ct);
        var compact = _said.ShouldHaveSingleItem();
        (compact.Verb, compact.Target, compact.Who).ShouldBe((Verbs.Compact, "session/t0000001", "node"));
        compact.Args.ShouldBe([Compactor.WatchtowerFocus]);
        Handled().ShouldBe(["Compacted du1-watchtower"]);

        // Not again until it has answered something since: the compaction is no response, and its context reads as before.
        _time.Advance(TimeSpan.FromMinutes(60));
        await _compactor.LookAsync(Ct);
        _said.Count.ShouldBe(1);

        // Answered, and idle fifty minutes more with a big context again: compacted again.
        Row("t0000001", "du1-watchtower", lastResponse: _time.GetUtcNow());
        _time.Advance(TimeSpan.FromMinutes(50));
        await _compactor.LookAsync(Ct);
        _said.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ALiveWatchtowerIdleAt70PercentIsCompactedOnceAndNotAgainUntilItGrowsPastTheShare()
    {
        Seed("t0000001");
        Row("t0000001", "du1-watchtower", context: 700_000);
        await _compactor.LookAsync(Ct);
        _said.ShouldHaveSingleItem();
        Handled().ShouldBe(["Compacted du1-watchtower"]);

        // The compaction answered and left it small: nothing more, however long it sits (under the idle floor of 100k).
        Row("t0000001", "du1-watchtower", context: 60_000, lastResponse: _time.GetUtcNow());
        _time.Advance(TimeSpan.FromMinutes(5));
        await _compactor.LookAsync(Ct);
        _said.Count.ShouldBe(1);

        // Grown past the share again: compacted again.
        Row("t0000001", "du1-watchtower", context: 650_000, lastResponse: _time.GetUtcNow());
        await _compactor.LookAsync(Ct);
        _said.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AWatchtowerUnderTheShareIsNotCompacted()
    {
        Row("t0000001", "du1-watchtower", context: 550_000);
        await _compactor.LookAsync(Ct);
        _said.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALongChatIsCompactedOnceIdleAndTheCountStartsOverAfterwards()
    {
        Row("t0000001", "du1-watchtower", context: 90_000);
        // First sight seeds the count (a node restart does not owe a compaction for the transcript's history).
        _persons = 0;
        await _compactor.LookAsync(Ct);
        _persons = 39;
        await _compactor.LookAsync(Ct);
        _said.ShouldBeEmpty();

        _persons = 40;
        await _compactor.LookAsync(Ct);
        _said.ShouldHaveSingleItem();
        Handled().ShouldBe(["Compacted du1-watchtower"]);

        // Answered and settled; thirty-nine more messages is under the count, forty is not.
        _time.Advance(_compactor.Settle + TimeSpan.FromMinutes(1));
        Row("t0000001", "du1-watchtower", context: 60_000, lastResponse: _time.GetUtcNow());
        _persons = 79;
        await _compactor.LookAsync(Ct);
        _said.Count.ShouldBe(1);
        _persons = 80;
        await _compactor.LookAsync(Ct);
        _said.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ATranscriptAlreadyPastTheChatCountAtFirstSightIsNotCompactedForItsHistory()
    {
        // A node restart sees a watchtower whose transcript already holds 45 person messages: that history owes no compaction.
        Row("t0000001", "du1-watchtower", context: 90_000);
        _persons = 45;
        await _compactor.LookAsync(Ct);
        _persons = 84;
        await _compactor.LookAsync(Ct);
        _said.ShouldBeEmpty();

        _persons = 85;
        await _compactor.LookAsync(Ct);
        _said.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ACompactionIsLoggedAndTheSessionRowCarriesWhenAndWhy()
    {
        var log = new StringWriter();
        _compactor.Error = log;
        _ledger.Started("t0000001", "du1-watchtower", Pilot.Node.Sessions.SessionRoles.Resolve("du1-watchtower", background: true), Pilot.Contracts.SessionStartReasons.WatchtowerStart, null);
        Seed("t0000001");
        Row("t0000001", "du1-watchtower", context: 700_000);

        await _compactor.LookAsync(Ct);

        log.ToString().ShouldContain("compactor: compacted du1-watchtower (t0000001): its context reached 70% of its window");
        var row = _state.Sessions().Single(r => r.Id == "t0000001");
        row.LastCompactedAt.ShouldBe(Start);
        row.CompactedBecause.ShouldBe("its context reached 70% of its window");
    }

    // A node restart: a second watchtower and compactor over the same state and data folder, with the in-memory sets gone.
    private (Compactor Compactor, Watchtower Tower) Restarted(string? keptWhy = null, string? job = null)
    {
        if (keptWhy is not null)
        {
            Directory.CreateDirectory(_data);
            File.WriteAllLines(Path.Combine(_data, "watchtower-sessions"), [string.Join('	', job, "", Start.ToString("O", System.Globalization.CultureInfo.InvariantCulture), keptWhy)]);
        }
        var tower = new Watchtower(_state, _workers, Run, new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1"), _time);
        return (new Compactor(_state, tower, Run, _time) { PersonMessages = _ => _persons, Ledger = _ledger }, tower);
    }

    private async Task<int> CompactThenSettleStillFullAsync(Compactor compactor, Watchtower tower, string id)
    {
        Row(id, "du1-watchtower", context: 100_000);
        tower.StartTokensOf(_state.Sessions().Single(r => r.Id == id)).ShouldBe(100_000);
        Row(id, "du1-watchtower", context: 800_000);
        await compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);
        _time.Advance(compactor.Settle + TimeSpan.FromMinutes(1));
        Row(id, "du1-watchtower", context: 750_000, lastResponse: _time.GetUtcNow());
        await compactor.LookAsync(Ct);
        return _workers.Started.Count;
    }

    [Fact]
    public async Task AfterARestartAReplacementWatchtowerStillFullAfterACompactionRaisesTheCardAndIsNotReplacedAgain()
    {
        var (compactor, tower) = Restarted(Compactor.ReplaceWhyPrefix + "still at 75% of its window after a compaction", "t0000002");
        (await CompactThenSettleStillFullAsync(compactor, tower, "t0000002")).ShouldBe(0);
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == Compactor.StuckKind);
    }

    [Fact]
    public async Task AfterARestartAnOpenStillFullCardKeepsAFullWatchtowerAloneAndReadingUnderTheShareClosesIt()
    {
        _state.RaiseCard(CardBin.ForYou, Compactor.StuckKind, Verbs.WatchtowerTarget, "du1-watchtower is still full after a compaction", "d");
        var (compactor, tower) = Restarted();
        Row("t0000003", "du1-watchtower", context: 100_000);
        tower.StartTokensOf(_state.Sessions().Single(r => r.Id == "t0000003")).ShouldBe(100_000);
        Row("t0000003", "du1-watchtower", context: 800_000);
        await compactor.LookAsync(Ct);
        _said.ShouldBeEmpty();
        _workers.Started.ShouldBeEmpty();
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == Compactor.StuckKind);

        Row("t0000003", "du1-watchtower", context: 250_000);
        await compactor.LookAsync(Ct);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == Compactor.StuckKind);
    }

    [Fact]
    public async Task AfterARestartAWatchtowerStartedForAnotherReasonIsStillReplacedOnce()
    {
        var (compactor, tower) = Restarted("brief changed", "t0000004");
        (await CompactThenSettleStillFullAsync(compactor, tower, "t0000004")).ShouldBe(1);
    }

    [Fact]
    public async Task AWatchtowerStillPastTheShareAfterCompactingIsReplacedNotCompactedAgain()
    {
        var log = new StringWriter();
        _compactor.Error = log;
        Seed("t0000001");
        Row("t0000001", "du1-watchtower", context: 800_000);
        await _compactor.LookAsync(Ct);
        _said.ShouldHaveSingleItem();

        // Answered, and once it has settled still at 75%: a fresh watchtower in its place, through the watchtower's own start.
        _time.Advance(_compactor.Settle + TimeSpan.FromMinutes(1));
        Row("t0000001", "du1-watchtower", context: 750_000, lastResponse: _time.GetUtcNow());
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);
        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-watchtower");
        Handled().ShouldContain(t => t.StartsWith("Replaced du1-watchtower", StringComparison.Ordinal));
        // The stored Why carries the compactor's prefix; the log line says "compactor:" once, not again inside the reason (#1397 review).
        log.ToString().ShouldContain("compactor: Replaced du1-watchtower (t0000001): still at 75% of its window after a compaction");
        log.ToString().ShouldNotContain("compactor: still at");
    }

    [Theory]
    [InlineData(SessionState.Idle)]
    [InlineData(SessionState.Working)]
    public async Task ARegrownWatchtowerAfterACompactionThatWorkedIsCompactedAgainNeverReplaced(SessionState smallSeenWhile)
    {
        // #1413: the compaction left 60k, a later turn grew it past its share before the first idle look after the settle.
        Seed("t0000001");
        Row("t0000001", "du1-watchtower", context: 800_000);
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);

        _time.Advance(TimeSpan.FromSeconds(30));
        Row("t0000001", "du1-watchtower", state: smallSeenWhile, context: 60_000, lastResponse: _time.GetUtcNow());
        await _compactor.LookAsync(Ct);

        _time.Advance(_compactor.Settle + TimeSpan.FromMinutes(1));
        Row("t0000001", "du1-watchtower", context: 700_000, lastResponse: _time.GetUtcNow());
        await _compactor.LookAsync(Ct);

        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(2);
        _workers.Started.ShouldBeEmpty();
        Handled().ShouldNotContain(t => t.StartsWith("Replaced", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(SessionState.Idle)]
    [InlineData(SessionState.Working)]
    public async Task AReadingStillAtTheSizeOfTheCompactionIsNeitherReplacedNorCompactedAgainUntilItChangesOrTheCeilingPasses(SessionState seenWhile)
    {
        // #961: an unchanged reading is the one from before the compaction, whether the watchtower is idle or working when it is seen.
        Seed("t0000001");
        Row("t0000001", "du1-watchtower", context: 800_000);
        await _compactor.LookAsync(Ct);

        for (var minutes = 1; minutes < 15; minutes++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            Row("t0000001", "du1-watchtower", state: seenWhile, context: 800_000, lastResponse: _time.GetUtcNow());
            await _compactor.LookAsync(Ct);
        }
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);
        _workers.Started.ShouldBeEmpty();

        // Past the ceiling the unchanged, still-full reading is judged as it stands: replaced.
        _time.Advance(TimeSpan.FromMinutes(1));
        Row("t0000001", "du1-watchtower", context: 800_000, lastResponse: _time.GetUtcNow());
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);
        _workers.Started.ShouldHaveSingleItem();
        Handled().ShouldContain(t => t.StartsWith("Replaced du1-watchtower", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnchangedReadingPastTheIdleThresholdIsNotCompactedAgainForIdlenessUntilItChangesOrTheCeilingPasses()
    {
        // #961 (b), the idleness half: over Above and idle long enough, so `cooling` is true at every look after the settle, yet the reading is
        // still the one the compaction was asked on, so only the Pending guard keeps it from a second compaction. Under the share, so not full.
        _compactor.Models = new RoleModels(new NodeSettings { WatchtowerCompactIdle = 2, WatchtowerCompactAbove = 100 });
        Seed("t0000001");
        Row("t0000001", "du1-watchtower", context: 300_000);
        _time.Advance(TimeSpan.FromMinutes(3));
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);

        // One response arrives after the compaction (so the row is no longer the compacted one) and the reading stays 300k.
        _time.Advance(TimeSpan.FromSeconds(30));
        Row("t0000001", "du1-watchtower", context: 300_000, lastResponse: _time.GetUtcNow());
        _time.Advance(_compactor.Settle + TimeSpan.FromMinutes(1));
        await _compactor.LookAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(8));
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);
        _workers.Started.ShouldBeEmpty();

        // Past the ceiling the unchanged reading is judged as it stands: not full, so no replacement, and idle past the threshold, so compacted again.
        _time.Advance(TimeSpan.FromMinutes(2));
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(2);
        _workers.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFirstFreshReadingStillPastTheShareIsReplacedAtTheNextIdleLookAfterTheSettle()
    {
        Seed("t0000001");
        Row("t0000001", "du1-watchtower", context: 800_000);
        await _compactor.LookAsync(Ct);

        // Seen only while working, and differing from the 800k: the verdict, but no replacement before the settle has passed.
        _time.Advance(TimeSpan.FromSeconds(30));
        Row("t0000001", "du1-watchtower", state: SessionState.Working, context: 750_000, lastResponse: _time.GetUtcNow());
        await _compactor.LookAsync(Ct);
        _workers.Started.ShouldBeEmpty();

        _time.Advance(_compactor.Settle + TimeSpan.FromMinutes(1));
        Row("t0000001", "du1-watchtower", context: 750_000, lastResponse: _time.GetUtcNow());
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);
        _workers.Started.ShouldHaveSingleItem();
        Handled().ShouldContain(t => t.StartsWith("Replaced du1-watchtower", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWatchtowerIsCompactedOnceThenLeftToSettleAndAStaleReadingNeverLoopsIt()
    {
        // SE1, 2026-11-10: compacted and "replaced" every 30 s for four minutes, each time on the reading from before the compaction.
        Seed("t0000001");
        Row("t0000001", "du1-watchtower", context: 800_000);
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);

        // The compaction answers, and the reading stays the old one: looks every 30 s through the settle window act on nothing.
        for (var look = 0; look < 8; look++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Row("t0000001", "du1-watchtower", context: 800_000, lastResponse: _time.GetUtcNow());
            await _compactor.LookAsync(Ct);
        }
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);
        _workers.Started.ShouldBeEmpty();

        // Settled and read again under its share: nothing more to do, and nothing was said twice.
        _time.Advance(_compactor.Settle);
        Row("t0000001", "du1-watchtower", context: 250_000, lastResponse: _time.GetUtcNow());
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);
        _workers.Started.ShouldBeEmpty();
        Handled().ShouldBe(["Compacted du1-watchtower"]);
    }

    [Fact]
    public async Task AWatchtowerStillFullAfterACompactionAndARestartIsSaidOnceAndLeftAlone()
    {
        var current = "t0000001";
        Seed(current);
        Row(current, "du1-watchtower", context: 800_000);
        await _compactor.LookAsync(Ct);
        // The replacement comes back as a fresh row of the role, and it too reads past its share.
        _workers.OnStart = _ =>
        {
            current = "t0000002";
            Seed(current);
            Row(current, "du1-watchtower", context: 800_000, lastResponse: _time.GetUtcNow());
        };

        // An hour of looks every 30 s with the reading stuck past its share. SE1 made eight compactions and eight "replacements" in
        // four minutes; here it is one compaction of each row, one replacement, and one card.
        for (var look = 0; look < 120; look++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Row(current, "du1-watchtower", context: 800_000, lastResponse: _time.GetUtcNow());
            await _compactor.LookAsync(Ct);
        }
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(2);
        _workers.Started.ShouldHaveSingleItem();
        Handled().Count(t => t.StartsWith("Replaced", StringComparison.Ordinal)).ShouldBe(1);
        var stuck = _state.Cards(openOnly: true).Where(c => c.Kind == "watchtower-still-full").ShouldHaveSingleItem();
        // It says what the replacement came to, not a restart it cannot vouch for, and offers the restart by hand.
        stuck.Detail.ShouldNotBeNull().ShouldContain("a fresh one started");
        stuck.Title.ShouldBe("du1-watchtower is still full after a compaction and a replacement");
        stuck.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.RestartWatchtower);

        // Back under its share: the card closes, and a later episode may be replaced again.
        Row(current, "du1-watchtower", context: 200_000, lastResponse: _time.GetUtcNow());
        await _compactor.LookAsync(Ct);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == "watchtower-still-full");
    }

    [Fact]
    public async Task AFailedRestartRetiresTheOldRowAndIsNeverCalledAReplacement()
    {
        // The watchtower's own failed start marks the old row replaced and forgets its job, so the row is never looked at again: one
        // compaction, the failure said as it is, and no card (review of #957, round three).
        Seed("t0000001");
        Row("t0000001", "du1-watchtower", context: 800_000);
        await _compactor.LookAsync(Ct);
        _workers.Fail = new FlightException("the watchtower did not start");

        for (var look = 0; look < 120; look++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Row("t0000001", "du1-watchtower", context: 800_000, lastResponse: _time.GetUtcNow());
            await _compactor.LookAsync(Ct);
        }
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);
        Handled().Count(t => t.StartsWith("Could not replace du1-watchtower", StringComparison.Ordinal)).ShouldBe(1);
        Handled().ShouldNotContain(t => t.StartsWith("Replaced", StringComparison.Ordinal));
        _state.Cards().ShouldNotContain(c => c.Kind == Compactor.StuckKind);
    }

    [Theory]
    [InlineData(null, "joined a start already in progress", "Did not replace du1-watchtower")]
    [InlineData("the watchtower did not start", "the restart failed: the watchtower did not start", "Could not replace du1-watchtower")]
    public async Task ARestartThatReplacedNothingWhileTheRowStaysIsSaidOnceAndNeverCalledAReplacement(string? error, string came, string said)
    {
        // As on SE1: the restart joins a start already in flight (or fails) and the same session stays the watchtower. After the settle
        // the row is compacted once more, then the card says what the restart came to and claims no replacement.
        _compactor.Restart = (_, _) => Task.FromResult<(string?, string?)>((error, error is null ? Watchtower.JoinedWay : null));
        Seed("t0000001");
        Row("t0000001", "du1-watchtower", context: 800_000);
        await _compactor.LookAsync(Ct);

        for (var look = 0; look < 120; look++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Row("t0000001", "du1-watchtower", context: 800_000, lastResponse: _time.GetUtcNow());
            await _compactor.LookAsync(Ct);
        }
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(2);
        Handled().Count(t => t.StartsWith(said, StringComparison.Ordinal)).ShouldBe(1);
        Handled().ShouldNotContain(t => t.StartsWith("Replaced", StringComparison.Ordinal));
        var stuck = _state.Cards(openOnly: true).Where(c => c.Kind == Compactor.StuckKind).ShouldHaveSingleItem();
        stuck.Title.ShouldBe("du1-watchtower is still full after a compaction");
        stuck.Detail.ShouldNotBeNull().ShouldContain(came);
        stuck.Choices.ShouldHaveSingleItem().Args.ShouldHaveSingleItem().ShouldNotContain("replacement");
    }

    [Fact]
    public async Task AFreshWatchtowerAt64PercentIsNeitherCompactedForItsSizeNorReplacedLookAfterLook()
    {
        // #1397: brief plus Claude Code's own prompt starts a watchtower at 128k of 200k, over the 60% share it is judged against.
        Row("t0000001", "du1-watchtower", context: 128_000);
        _state.PutSession(_state.Sessions().Single() with { ContextWindow = 200_000 });
        // (Looks for 40 minutes: past that an idle watchtower with this much context is compacted for its cold cache, a different trigger.)
        for (var look = 0; look < 80; look++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            await _compactor.LookAsync(Ct);
        }
        _said.ShouldBeEmpty();
        _workers.Started.ShouldBeEmpty();
        Handled().ShouldBeEmpty();
    }

    [Fact]
    public async Task AWatchtowerGrownPastItsStartByTheMarginIsCompactedAndOneBackNearItsStartIsNotReplaced()
    {
        Row("t0000001", "du1-watchtower", context: 128_000);
        _state.PutSession(_state.Sessions().Single() with { ContextWindow = 200_000 });
        await _compactor.LookAsync(Ct);
        _said.ShouldBeEmpty();

        // Grown past 128k plus 10% of the window (148k): full, so compacted.
        _time.Advance(TimeSpan.FromMinutes(1));
        _state.PutSession(_state.Sessions().Single() with { ContextTokens = 150_000, LastResponseAt = _time.GetUtcNow() });
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);

        // The compaction answers and leaves it at 130k, near its start though over the bare share: not replaced.
        _time.Advance(_compactor.Settle + TimeSpan.FromMinutes(1));
        _state.PutSession(_state.Sessions().Single() with { ContextTokens = 130_000, LastResponseAt = _time.GetUtcNow() });
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);
        _workers.Started.ShouldBeEmpty();
        Handled().ShouldNotContain(t => t.StartsWith("Replaced", StringComparison.Ordinal));
    }

    [Fact]
    public void AGenerationWithNoRecordedStartTakesTheFirstReadingTheNodeHasOfItAsItsStart()
    {
        // An older node's line has no start column: the first reading this node sees is the start, kept from then on.
        Directory.CreateDirectory(_data);
        File.WriteAllText(_tower.SessionsFile, $"t0000001\tt0000001-0000-4000-8000-000000000000\t{Start:O}\t\t\t\t\t\t\n");
        var reloaded = new Watchtower(_state, _workers, Run, new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1"), _time);
        reloaded.Generations().ShouldHaveSingleItem().StartTokens.ShouldBeNull();

        Row("t0000001", "du1-watchtower", context: 90_000);
        reloaded.Generations().ShouldHaveSingleItem().StartTokens.ShouldBe(90_000);
        Row("t0000001", "du1-watchtower", context: 400_000);
        reloaded.Generations().ShouldHaveSingleItem().StartTokens.ShouldBe(90_000);
    }

    [Fact]
    public void TheStartSurvivesAReloadOfTheSessionsFile()
    {
        Row("t0000001", "du1-watchtower", context: 128_000);
        _tower.Generations().ShouldHaveSingleItem().StartTokens.ShouldBe(128_000);

        var reloaded = new Watchtower(_state, _workers, Run, new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1"), _time);
        reloaded.Generations().ShouldHaveSingleItem().StartTokens.ShouldBe(128_000);
    }

    [Fact]
    public async Task AWorkerStillFullAfterACompactionIsToldOnceAndNotCompactedEveryFiveMinutes()
    {
        // Review of #957: the settle alone would compact a worker whose reading stays past its share every 5 min with no end.
        Row("w0000001", "du1-tia9-parser", context: 800_000, flight: "TIA9", leg: "parser");
        Job("w0000001");
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);

        for (var look = 0; look < 120; look++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Row("w0000001", "du1-tia9-parser", context: 800_000, lastResponse: _time.GetUtcNow(), flight: "TIA9", leg: "parser");
            await _compactor.LookAsync(Ct);
        }
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);
        Handled().Count(t => t == "du1-tia9-parser is still full after a compaction").ShouldBe(1);

        // Under its share again: an idle hour later it may be compacted again, as any session is.
        Row("w0000001", "du1-tia9-parser", context: 400_000, lastResponse: _time.GetUtcNow(), flight: "TIA9", leg: "parser");
        await _compactor.LookAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(55));
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(2);
    }

    /// <summary>
    /// #1586: the bound for its size ended only on a look that found the worker under its share. One its job woke inside the settle,
    /// which refilled past its share before the next idle look, read as still full after the compaction and was never compacted again.
    /// </summary>
    [Fact]
    public async Task AWorkerRefilledByATurnOfItsOwnAfterItsCompactionIsCompactedAgain()
    {
        Row("w0000001", "du1-tia9-parser", context: 800_000, flight: "TIA9", leg: "parser");
        Job("w0000001");
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);

        // Inside the settle: the compaction's own reading, then a turn of its own (its job ended) that fills it past its share again.
        _time.Advance(TimeSpan.FromSeconds(30));
        Row("w0000001", "du1-tia9-parser", context: 300_000, lastResponse: _time.GetUtcNow(), flight: "TIA9", leg: "parser");
        await _compactor.LookAsync(Ct);
        _time.Advance(TimeSpan.FromSeconds(30));
        Row("w0000001", "du1-tia9-parser", context: 820_000, lastResponse: _time.GetUtcNow(), flight: "TIA9", leg: "parser");
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1, "nothing is compacted inside the settle");

        // The first idle look past the settle: a new episode, compacted again, and nothing said about being still full.
        _time.Advance(_compactor.Settle);
        await _compactor.LookAsync(Ct);
        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(2);
        Handled().ShouldNotContain("du1-tia9-parser is still full after a compaction");
    }

    [Fact]
    public async Task AWorkerWhoseReadingHasNotMovedSinceWhatItsCompactionLeftIsNotCompactedAgain()
    {
        Row("w0000001", "du1-tia9-parser", context: 800_000, flight: "TIA9", leg: "parser");
        Job("w0000001");
        await _compactor.LookAsync(Ct);

        // The compaction left it past its share, and nothing of its own has moved the reading since.
        for (var look = 0; look < 60; look++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Row("w0000001", "du1-tia9-parser", context: 750_000, lastResponse: _time.GetUtcNow(), flight: "TIA9", leg: "parser");
            await _compactor.LookAsync(Ct);
        }

        _said.Count(c => c.Verb == Verbs.Compact).ShouldBe(1);
        Handled().Count(t => t == "du1-tia9-parser is still full after a compaction").ShouldBe(1);
    }

    [Fact]
    public async Task ASmallContextIsLeftToGoColdAndAFullOneIsCompactedAtOnce()
    {
        Row("t0000001", "du1-watchtower", context: 60_000);
        _time.Advance(TimeSpan.FromMinutes(55));
        await _compactor.LookAsync(Ct);
        _said.ShouldBeEmpty();

        Row("t0000001", "du1-watchtower", context: 750_000, lastResponse: _time.GetUtcNow());
        await _compactor.LookAsync(Ct);
        _said.ShouldHaveSingleItem();
        Handled().ShouldBe(["Compacted du1-watchtower"]);
    }

    [Fact]
    public async Task AWorkerWaitingOnItsJobIsCompactedWithWhatItWaitsOnAndOneNotWaitingIsNot()
    {
        Row("w0000001", "du1-tia9-parser", flight: "TIA9", leg: "parser");
        _time.Advance(TimeSpan.FromMinutes(50));

        // Idle with no job: the leg watch nudges it, so it is not the compactor's.
        await _compactor.LookAsync(Ct);
        _said.ShouldBeEmpty();

        Job("w0000001");
        await _compactor.LookAsync(Ct);
        _said.ShouldHaveSingleItem().Args.ShouldBe([Compactor.JobFocus]);
        _state.Cards().Single(c => c.Kind == Compactor.Kind).Subject.ShouldBe("flight/TIA9/parser");
    }

    [Fact]
    public async Task AWatchtowerWithNothingToWatchIsLeftAlone()
    {
        // Its watchtower stops it once it has been quiet a while; a compaction would only wake it.
        _state.PutLeg(_state.Legs().Single() with { State = LegState.Done });
        _state.PutFlight(_state.Flights().Single() with { State = FlightState.Landed, LandedAt = Start });
        Row("t0000001", "du1-watchtower");
        _time.Advance(TimeSpan.FromHours(2));

        await _compactor.LookAsync(Ct);

        _said.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASessionMidTurnAndAnInteractiveOneAreLeftAloneThoughTheyWaitOnJobs()
    {
        Row("w0000002", "busy-worker", state: SessionState.Working);
        Row("i0000003", "someones-terminal", kind: SessionKind.Interactive);
        Job("w0000002");
        _state.PutJob(new JobRow
        {
            Id = "j2", Command = "make", Cwd = "/r", Owner = "i0000003", State = JobState.Running, LogPath = "/tmp/j2.log", Timeout = TimeSpan.FromHours(1), StartedAt = Start,
        });
        _time.Advance(TimeSpan.FromHours(2));

        await _compactor.LookAsync(Ct);

        _said.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARefusedCompactionSaysWhyAndIsTriedAgainLater()
    {
        Row("t0000001", "du1-watchtower");
        _time.Advance(TimeSpan.FromMinutes(50));
        _refuse = "du1-watchtower is working, not idle";

        await _compactor.LookAsync(Ct);
        await _compactor.LookAsync(Ct);

        _said.Count.ShouldBe(1);
        Handled().ShouldHaveSingleItem().ShouldStartWith("Could not compact du1-watchtower; trying again in ");
        _refuse = null;
        _time.Advance(TimeSpan.FromMinutes(10));
        await _compactor.LookAsync(Ct);
        _said.Count.ShouldBe(2);
        Handled().ShouldContain(t => t.StartsWith("Compacted du1-watchtower", StringComparison.Ordinal));
    }

    private const string NotItsSession = "{target} is not DOT243's session: a flight's session stops and compacts its own flight's only";

    // Two workers waiting on jobs of their own, idle long enough with enough context to be compacted.
    private void TwoWaitingWorkers()
    {
        Row("w0000001", "du1-tia9-parser", flight: "TIA9", leg: "parser");
        Row("w0000002", "du1-tia9-printer", flight: "TIA9", leg: "printer");
        Job("w0000001");
        Job("w0000002", id: "j2");
        _time.Advance(TimeSpan.FromMinutes(50));
    }

    // One look, and the wait a refused compaction is tried again after.
    private async Task LookThenWaitForTheRetryAsync(Compactor? compactor = null)
    {
        await (compactor ?? _compactor).LookAsync(Ct);
        _time.Advance(_compactor.RetryAfter);
    }

    private CardRow[] RefusedCards() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == Compactor.RefusedKind)];

    [Fact]
    public async Task FiveRefusalsOfTheSameReasonOverTwoSessionsRaiseOneForYouCardAndFourRaiseNone()
    {
        TwoWaitingWorkers();
        _refuse = NotItsSession;
        var since = _time.GetUtcNow();
        await LookThenWaitForTheRetryAsync();
        await LookThenWaitForTheRetryAsync();
        _said.Count.ShouldBe(4);
        RefusedCards().ShouldBeEmpty();

        // The fifth alone: the other worker is mid-turn at this look.
        Row("w0000002", "du1-tia9-printer", state: SessionState.Working, flight: "TIA9", leg: "printer");
        await LookThenWaitForTheRetryAsync();
        _said.Count.ShouldBe(5);
        var card = RefusedCards().ShouldHaveSingleItem();
        (card.Kind, card.Bin, card.Subject).ShouldBe(("compactions-refused", CardBin.ForYou, Verbs.NodeTarget));
        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.Dismiss);
        card.Title.ShouldBe("5 compactions refused in a row");
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain($"{since.UtcDateTime:yyyy-MM-dd HH:mm} UTC");
        detail.ShouldContain("du1-tia9-parser");
        detail.ShouldContain("du1-tia9-printer");
        detail.ShouldContain("is not DOT243's session");
        detail.ShouldNotContain("w0000001");

        // Not raised again while it is open, and each refusal still has its own line.
        await LookThenWaitForTheRetryAsync();
        await LookThenWaitForTheRetryAsync();
        RefusedCards().ShouldHaveSingleItem().Id.ShouldBe(card.Id);
        Handled().Count(t => t.StartsWith("Could not compact", StringComparison.Ordinal)).ShouldBe(_said.Count);

        // Nor once the person has read it, though its count grows: the same run is not said twice.
        _state.CloseCard(card.Id, "dismissed", "owner").ShouldBeTrue();
        await LookThenWaitForTheRetryAsync();
        RefusedCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task OneSessionRefusedAgainAndAgainRaisesNoCard()
    {
        Row("w0000001", "du1-tia9-parser", flight: "TIA9", leg: "parser");
        Job("w0000001");
        _time.Advance(TimeSpan.FromMinutes(50));
        _refuse = NotItsSession;

        for (var look = 0; look < 8; look++)
        {
            await LookThenWaitForTheRetryAsync();
        }

        _said.Count.ShouldBe(8);
        RefusedCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task RefusalsOfDifferingReasonsRaiseNoCard()
    {
        TwoWaitingWorkers();
        for (var look = 0; look < 8; look++)
        {
            // Two of one reason, then two of another: never five of one in a row.
            _refuse = look % 2 == 0 ? NotItsSession : "{target} is working, not idle";
            await LookThenWaitForTheRetryAsync();
        }

        _said.Count.ShouldBe(16);
        RefusedCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task ACompactionThatGoesThroughClosesTheCardAndStartsTheCountOver()
    {
        TwoWaitingWorkers();
        _refuse = NotItsSession;
        for (var look = 0; look < 3; look++)
        {
            await LookThenWaitForTheRetryAsync();
        }
        RefusedCards().ShouldHaveSingleItem();

        _refuse = null;
        await LookThenWaitForTheRetryAsync();
        RefusedCards().ShouldBeEmpty();

        // Both answered and idle again: four refusals more are a new run, short of five.
        Row("w0000001", "du1-tia9-parser", lastResponse: _time.GetUtcNow(), flight: "TIA9", leg: "parser");
        Row("w0000002", "du1-tia9-printer", lastResponse: _time.GetUtcNow(), flight: "TIA9", leg: "printer");
        _time.Advance(TimeSpan.FromMinutes(50));
        _refuse = NotItsSession;
        await LookThenWaitForTheRetryAsync();
        await LookThenWaitForTheRetryAsync();
        RefusedCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOpenCardLeftByAnEarlierNodeIsClosedByTheFirstCompactionThatGoesThrough()
    {
        TwoWaitingWorkers();
        _refuse = NotItsSession;
        for (var look = 0; look < 3; look++)
        {
            await LookThenWaitForTheRetryAsync();
        }
        RefusedCards().ShouldHaveSingleItem();

        var (restarted, _) = Restarted();
        _refuse = null;
        await LookThenWaitForTheRetryAsync(restarted);
        RefusedCards().ShouldBeEmpty();
    }
}
