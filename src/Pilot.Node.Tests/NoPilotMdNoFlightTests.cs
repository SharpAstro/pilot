using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A repo with no PILOT.md on origin's default branch does not fly (#2089): a create, a move's receive and an adopt are refused before anything is
/// written, a file that could not be read is never called missing, and a flight already in the air goes on. Two machines' clones of a repo seeded
/// without the file, as <see cref="FlightMoveTestsBase"/> makes them, all in memory.
/// </summary>
public sealed class NoPilotMdNoFlightTests : FlightMoveTestsBase
{
    private const string Missing = "the repo has no PILOT.md on origin/main, so it does not fly; run pilot repo setup there and commit the file through a PR";

    public NoPilotMdNoFlightTests() : base(withPilotMd: false)
    {
    }

    [Fact]
    public async Task ACreateIsRefusedAndNothingIsWritten()
    {
        var result = await Create(_flights);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldBe(Missing);
        await NothingMadeAsync(_state, _github, Receiving);
    }

    [Fact]
    public async Task ACreateInMaintenanceIsRefusedHereAndSentToNoPeer()
    {
        SenderMaintenance(true);

        var result = await Create(_senderFlights, Sending);

        result.Error.ShouldBe(Missing);
        _peer.Sent.ShouldBeEmpty();
        await NothingMadeAsync(_sender, _senderGitHub, Sending);
    }

    [Fact]
    public async Task AReceivedFlightIsRefusedAndNothingIsTaken()
    {
        var result = await Receive(Sent());

        result.Ok.ShouldBeFalse();
        result.Error.ShouldBe(Missing);
        NothingTaken();
        await NothingMadeAsync(_state, _github, Receiving);
    }

    [Fact]
    public async Task AnAdoptedFlightIsRefusedAndNothingIsTaken()
    {
        var sent = Sent();
        var copy = new FleetCopy(null, new HoursAgo());
        copy.Record("DE1", new FleetLoad(null, [sent.Flight], Legs: sent.Legs));
        _peer.Down = true;
        var options = new NodeOptions(Path.Combine(_root, "adopt.sock"), Path.Combine(_root, "adopt-data"), MachinePrefix: "SE1", RepoRootsGiven: [Path.Combine(_root, "sender")]);
        var other = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var adopter = new FlightCommander(other, _repos.Planes(), TimeProvider.System, github: _senderGitHub)
        {
            Models = _senderModels, Machine = "SE1", Fleet = new MoveFleet(_peer), Copy = copy, Repos = new RepoCatalog(other, options),
        };

        var result = await adopter.RunAsync(new CommandRequest { Verb = Verbs.AdoptFlight, Target = Verbs.FlightTarget(Code), Args = ["DE1"], Who = "tests" }, Ct);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldBe(Missing);
        await NothingMadeAsync(other, _senderGitHub, Sending);
    }

    [Fact]
    public async Task AFileInTheCheckoutThatIsNotCommittedDoesNotCount()
    {
        File.WriteAllText(Path.Combine(Receiving, "PILOT.md"), SeedRepo.PilotMdText);

        (await Create(_flights)).Error.ShouldBe(Missing);
        _state.Flights().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFileOnOriginFliesWithTheCheckoutAndItsRefsBehind()
    {
        Git(Sending, "switch", "-q", "main");
        File.WriteAllText(Path.Combine(Sending, "PILOT.md"), SeedRepo.PilotMdText);
        Git(Sending, "add", ".");
        Git(Sending, "commit", "-q", "-m", "PILOT.md");
        Git(Sending, "push", "-q", "origin", "main");
        File.Exists(Path.Combine(Receiving, "PILOT.md")).ShouldBeFalse();

        var result = await Create(_flights);

        result.Ok.ShouldBeTrue(result.Error);
        File.Exists(Path.Combine(_state.Flights().ShouldHaveSingleItem().Worktree, "PILOT.md")).ShouldBeTrue();
    }

    [Fact]
    public async Task AReadThatFailsOnceIsTriedAgainAndTheFlightIsMade()
    {
        var git = new FailingGit(_repos.Git) { ListingsToFail = 1 };
        PushPilotMd();

        var result = await Create(Commander(git));

        result.Ok.ShouldBeTrue(result.Error);
        git.Listings.ShouldBe(2);
    }

    [Fact]
    public async Task AReadThatKeepsFailingIsSaidAsAFailedReadNeverAsAMissingFile()
    {
        var git = new FailingGit(_repos.Git) { ListingsToFail = 2 };

        var result = await Create(Commander(git));

        result.Error.ShouldBe("PILOT.md could not be read (fatal: unable to read tree), so nothing was made; try again");
        git.Listings.ShouldBe(2);
        await NothingMadeAsync(_state, _github, Receiving);
    }

    [Fact]
    public async Task NothingListedAfterAFailedFetchIsAFailedReadTooSinceOriginMayHoldTheFile()
    {
        var git = new FailingGit(_repos.Git) { FetchFails = true };

        var result = await Create(Commander(git));

        result.Error.ShouldBe("PILOT.md could not be read (fatal: unable to access origin), so nothing was made; try again");
        _state.Flights().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFlightAlreadyInTheAirStillStartsItsNextLeg()
    {
        var plane = Path.Combine(Receiving, ".claude", "worktrees", "tia900");
        Git(Receiving, "worktree", "add", "-b", Branch, plane, "origin/main");
        _state.PutFlight(new FlightRow
        {
            Code = Code, Repo = "tianwen", RepoPath = Receiving, Issue = 900, Title = "Planets", Branch = Branch, Worktree = plane,
            Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
        });
        _state.PutLeg(new LegRow { Flight = Code, Name = "render", Order = 1, Goal = "Draw the planets", DoneWhen = "Shown", State = LegState.Planned, Checklist = [new CheckItem { Text = "Draw them" }] });

        var result = await _legs.RunAsync(new CommandRequest { Verb = Verbs.StartLeg, Target = Verbs.LegTarget(Code, "render"), Who = "tests" }, Ct);

        result.Ok.ShouldBeTrue(result.Error);
        _workers.Started.ShouldHaveSingleItem();
    }

    private Task<CommandResult> Create(FlightCommander commander, string? repo = null) =>
        commander.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(repo ?? Receiving), Args = ["900", "Planets"], Who = "tests" }, Ct);

    private FlightCommander Commander(IGit git) => new(_state, new Planes(git), TimeProvider.System, github: _github) { Models = _models, Machine = "DE1" };

    private void PushPilotMd()
    {
        Git(Sending, "switch", "-q", "main");
        File.WriteAllText(Path.Combine(Sending, "PILOT.md"), SeedRepo.PilotMdText);
        Git(Sending, "add", ".");
        Git(Sending, "commit", "-q", "-m", "PILOT.md");
        Git(Sending, "push", "-q", "origin", "main");
    }

    /// <summary>No flight row, no plane or branch of one in <paramref name="repo"/>, and no write to GitHub.</summary>
    private async Task NothingMadeAsync(NodeState state, FakeGitHub github, string repo)
    {
        state.Flights().ShouldBeEmpty();
        Directory.Exists(Path.Combine(repo, ".claude", "worktrees", "tia900")).ShouldBeFalse();
        state.Legs().ShouldBeEmpty();
        // The sender's clone holds the flight's branch from before; the receiver's never had it.
        if (repo == Receiving)
        {
            (await _repos.Git.RunAsync(["rev-parse", "--verify", "--quiet", "refs/heads/" + Branch], repo, Ct)).Ok.ShouldBeFalse();
        }
        github.LabelCalls.ShouldBeEmpty();
        github.RemoveCalls.ShouldBeEmpty();
        github.IssueComments.ShouldBeEmpty();
        github.PrioritySets.ShouldBeEmpty();
        github.Moves.ShouldBeEmpty();
        github.MilestonesMade.ShouldBeEmpty();
    }

    /// <summary>A clock three hours back, so a copy recorded on it is of a node long silent.</summary>
    private sealed class HoursAgo : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddHours(-3);
    }

    /// <summary>The test's git, refusing the first <see cref="ListingsToFail"/> reads of the file, and every fetch with <see cref="FetchFails"/>.</summary>
    private sealed class FailingGit(IGit inner) : IGit
    {
        public int ListingsToFail { get; init; }

        public bool FetchFails { get; init; }

        public int Listings { get; private set; }

        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            if (args is ["ls-tree", ..] && ++Listings <= ListingsToFail)
            {
                return Task.FromResult(new GitRun(128, "", "fatal: unable to read tree"));
            }
            return FetchFails && args is ["fetch", ..] ? Task.FromResult(new GitRun(128, "", "fatal: unable to access origin")) : inner.RunAsync(args, cwd, cancellationToken);
        }
    }
}
