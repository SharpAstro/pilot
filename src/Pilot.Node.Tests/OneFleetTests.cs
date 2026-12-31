using System.Net;
using System.Text.Json;
using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The fleet (NodeLan.Fleet.cs): a machine is paired with one of the others, once, and is in with all of them. The machines are the nodes' own parts in memory, each with its files and its key,
/// and what one tells another goes through the wire's JSON. <see cref="PairedNodesTests"/> has whole nodes do it.
/// </summary>
public sealed class OneFleetTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly MovedTime _time = new();
    private readonly List<Machine> _all = [];

    private sealed class MovedTime : TimeProvider
    {
        private TimeSpan _since;

        public void Advance(TimeSpan by) => _since += by;

        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero) + _since;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _since.Ticks;
    }

    /// <summary>A machine with a node on the network, as the others see it.</summary>
    private sealed class Machine : IDisposable
    {
        private readonly TimeProvider _time;
        private readonly List<Machine> _all;

        public Machine(string name, List<Machine> all, TimeProvider time)
        {
            (Name, Ip, _all, _time) = (name, $"10.0.0.{all.Count + 1}", all, time);
            State = new NodeState(new InMemoryJournal(), time);
            Lan = NewLan();
        }

        public string Name { get; private set; }

        public string Ip { get; }

        public string Endpoint => $"{Ip}:47731";

        public string Folder { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2t", "of-" + Guid.NewGuid().ToString("N")[..8])).FullName;

        public NodeState State { get; }

        public NodeLan Lan { get; private set; }

        public HeldGrants Held => new(Path.Combine(Folder, "client-grants.json"));

        /// <summary>Nothing reaches it.</summary>
        public bool Away { get; set; }

        /// <summary>Its pilot is from before this one's way of telling, and neither takes a word nor has one.</summary>
        public bool Old { get; set; }

        /// <summary>What it is asked, and what it answers.</summary>
        public List<(FleetWord Said, ResponseEnvelope<FleetWord> Answered)> Talks { get; } = [];

        public Task<LanDeviceKey> KeyAsync() => DeviceKeys.For(Folder).ReadOrMakeAsync(Ct);

        public void Restart(string? called = null)
        {
            Lan.Dispose();
            Name = called ?? Name;
            Lan = NewLan();
        }

        /// <summary>What its person was told about the fleet, the oldest first.</summary>
        public string[] Told => [.. State.Cards().Where(c => c.Kind == CardKinds.FleetChanged).OrderBy(c => c.At).ThenBy(c => c.Id.Length).ThenBy(c => c.Id, StringComparer.Ordinal).Select(c => c.Title)];

        /// <summary>What it keeps of the fleet goes, as on a machine whose pilot is from before there was one.</summary>
        public void ForgetFleet()
        {
            File.Delete(Path.Combine(Folder, "fleet.json"));
            Restart();
        }

        private NodeLan NewLan() => new(State, new NodeOptions("/s", Folder, MachinePrefix: Name), _time) { Fleet = new Network(this, _all) };

        public void Dispose()
        {
            Lan.Dispose();
            TestDirs.DeleteTree(Folder);
        }
    }

    /// <summary>The nodes that <paramref name="of"/> holds a pairing for, each reached where it is held.</summary>
    private sealed class Network(Machine of, List<Machine> all) : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => [.. of.Held.Entries.Where(e => e.Address.Length > 0).Select(e => At(e))];

        public IFleetPeer At(HeldGrant was) => new Peer(of, was, all.FirstOrDefault(m => m.Endpoint == was.Address));
    }

    private sealed class Peer(Machine from, HeldGrant held, Machine? to) : IFleetPeer
    {
        public string Name => held.Name;

        public string Endpoint => held.Address;

        public bool HasGrant => true;

        public string? HeldAs => held.Token;

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task<FleetWord?> TellFleetAsync(FleetWord word, CancellationToken cancellationToken)
        {
            // Nobody answers there, or not the machine with the key that is held.
            if (to is null || to.Away || from.Away || !PairedNode.TryRead(held.Token, out var expected) || (await to.KeyAsync()).Public != expected)
            {
                throw new HttpRequestException("nobody answers there");
            }
            if (to.Old)
            {
                return null;
            }
            var said = Sent(word);
            var answer = await to.Lan.AnswerFleetAsync((await from.KeyAsync()).Public, near: false, () => Task.FromResult<FleetWord?>(said), cancellationToken);
            to.Talks.Add((said, answer));
            return answer.Response is { } response ? Sent(response) : null;
        }

        private static FleetWord Sent(FleetWord word) =>
            JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(word, PilotJsonContext.Default.FleetWord), PilotJsonContext.Default.FleetWord).ShouldNotBeNull();
    }

    private Machine Start(string name)
    {
        var machine = new Machine(name, _all, _time);
        _all.Add(machine);
        return machine;
    }

    public void Dispose() => _all.ForEach(m => m.Dispose());

    /// <summary>A person at <paramref name="asker"/> pairs it with <paramref name="asked"/>, a person typing the code of each on the other; both ways unless told otherwise. The card there.</summary>
    private async Task<CardRow> PairAsync(Machine asker, Machine asked, bool bothWays = true)
    {
        // Codes are counted, and a person takes a moment.
        _time.Advance(TimeSpan.FromMinutes(1));
        var own = await asker.KeyAsync();
        var ticket = (await asked.Lan.AskPairingAsync(asker.Name, bothWays, Ct)).Response.ShouldNotBeNull();
        var asking = new LanPairingAsker(own, new LanPairingLimit(_time));
        asking.TryShowKey(ticket.Commitment.ShouldNotBeNull(), out var key, out _).ShouldBeTrue();
        asking.TryFinish(asked.Lan.ShowKey(ticket.Id, key.ShouldNotBeNull()).Response.ShouldNotBeNull().Reveal.ShouldNotBeNull(), out var found, out _).ShouldBeTrue();
        var card = asked.State.Cards(openOnly: true).Single(c => c.Kind == CardKinds.PairAsked);
        found = found.ShouldNotBeNull();
        (await asked.Lan.TypeAsync(ticket.Id, found.Code, byPerson: true, Ct)).Error.ShouldBeNull();
        asked.Lan.AskBack = (_, _) => Task.FromResult(new NodeInfo
        {
            WireVersion = NodeWire.Version, Version = "3", MachineName = asker.Name + "-HOST", MachinePrefix = asker.Name, ProcessId = 1, StartedAt = DateTimeOffset.UnixEpoch, DataFolder = "/d", SocketPath = "/s", Stream = "s",
        });
        (await asked.Lan.FinishAsync(own.Public, IPAddress.Parse(asker.Ip), new PairBack { Id = ticket.Id, Name = asker.Name, Host = asker.Name + "-HOST", Port = bothWays ? 47731 : null }, Ct)).ShouldSatisfyAllConditions(r => r.Success.ShouldBeTrue(r.Error));
        var pairing = PairedNode.Held(found.Peer, _time.GetUtcNow());
        if (bothWays)
        {
            await asker.Lan.LetInBothWaysAsync(asker.Held, asked.Name, asked.Endpoint, pairing, asked.Name + "-HOST", found.Peer, Ct);
        }
        else
        {
            asker.Held.SavePaired(asked.Name, asked.Endpoint, pairing, asked.Name + "-HOST");
        }
        return card;
    }

    /// <summary>The two paired both ways as before there was a fleet: a pairing from each, and nothing kept of one.</summary>
    private async Task PairTwiceAsync(Machine one, Machine other)
    {
        await PairAsync(one, other, bothWays: false);
        await PairAsync(other, one, bothWays: false);
        one.ForgetFleet();
        other.ForgetFleet();
    }

    private Task RoundAsync(Machine of) => of.Lan.TellFleetAsync(Ct);

    /// <summary>Everyone tells everyone, until nobody has anything new to say.</summary>
    private async Task SettleAsync()
    {
        for (var round = 0; round < 3; round++)
        {
            foreach (var machine in _all.Where(m => !m.Away && !m.Old))
            {
                await RoundAsync(machine);
            }
        }
    }

    /// <summary>Whom <paramref name="of"/> commands, and who commands it, by what each is called there now.</summary>
    private async Task<(string Commands, string CommandedBy)> TiesAsync(Machine of)
    {
        var names = new Dictionary<string, string>();
        foreach (var machine in _all)
        {
            names[(await machine.KeyAsync()).Public.ToString()] = _all.Count(m => m.Name == machine.Name) == 1 ? machine.Name : $"{machine.Name}@{machine.Ip}";
        }
        return (string.Join(" ", of.Held.Entries.Select(e => PairedNode.TryRead(e.Token, out var key) ? names[key.ToString()] : e.Name).Order(StringComparer.Ordinal)),
            string.Join(" ", (await of.Lan.GrantsAsync(Ct)).Select(g => names[g.Key.ShouldNotBeNull()]).Order(StringComparer.Ordinal)));
    }

    private async Task ShouldBeOneFleetAsync(params Machine[] fleet)
    {
        foreach (var machine in fleet)
        {
            var others = string.Join(" ", fleet.Where(m => m != machine).Select(m => m.Name).Order(StringComparer.Ordinal));
            (await TiesAsync(machine)).ShouldBe((others, others), machine.Name);
            (await machine.Lan.GrantsAsync(Ct)).ShouldAllBe(g => g.Fleet != null, machine.Name);
        }
    }

    private async Task<string> RevokeAsync(Machine on, Machine whom, string? session = null)
    {
        _time.Advance(TimeSpan.FromMinutes(1));
        var key = (await whom.KeyAsync()).Public.ToString();
        var (error, way) = await on.Lan.RevokeAsync((await on.Lan.GrantsAsync(Ct)).Single(g => g.Key == key).Id, session, Ct);
        error.ShouldBeNull();
        return way ?? "";
    }

    [Fact]
    public async Task WhoeverIsPairedWithOneIsPairedWithAllAndSaysSoOnALine()
    {
        var (de1, se1, le1, se2) = (Start("DE1"), Start("SE1"), Start("LE1"), Start("SE2"));

        await PairAsync(de1, se1);
        await SettleAsync();
        await PairAsync(le1, se1);
        await SettleAsync();
        await PairAsync(se2, le1);
        await SettleAsync();

        await ShouldBeOneFleetAsync(de1, se1, le1, se2);
        // A line for each that came in without a pairing here, and none for the one that a person here paired.
        de1.Told.ShouldBe(["LE1 joined the fleet, paired on SE1", "SE2 joined the fleet, paired on LE1"]);
        se1.Told.ShouldBe(["SE2 joined the fleet, paired on LE1"]);
        se2.Told.ShouldBe(["DE1 joined the fleet, paired on SE1", "SE1 joined the fleet, paired on LE1"], ignoreOrder: true);
        var line = de1.State.Cards().Single(c => c.Title.StartsWith("LE1 joined", StringComparison.Ordinal));
        (line.Kind, line.Bin, line.State, line.Choices.Length).ShouldBe((CardKinds.FleetChanged, CardBin.Handled, CardState.Closed, 0));
        line.Detail.ShouldBe("It may run any command here, as LE1/…, and this machine any command on LE1, until it is taken out of the fleet (pilot grants on any machine of it).");
        de1.Held.ByName("SE2").ShouldNotBeNull().ShouldSatisfyAllConditions(h => h.Address.ShouldBe(se2.Endpoint), h => h.Host.ShouldBe("SE2-HOST"));
    }

    [Fact]
    public async Task TheLogOfTheRemoteConnectionsHasWhoCameWithTheFleetAndWhoWentWithIt()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        var log = new RemoteAudit(de1.Folder, _time);
        using var http = new HttpClient();
        using var remote = new RemoteAccess(new NodeOptions("/s", de1.Folder, MachinePrefix: "DE1") { Saved = new NodeSettings { RemoteConnections = true } }, de1.State, de1.Lan, FakeSignIn.None, log,
            new RemoteDevices(de1.Folder), new LoginCheck(http, _time), new RemoteListener(), _time);

        await PairAsync(de1, se1);
        await PairAsync(le1, se1);
        await SettleAsync();
        // Again with the same key is nothing new.
        await PairAsync(de1, se1);
        await SettleAsync();
        AllowJobs();
        await RevokeAsync(se1, le1);
        await SettleAsync();
        await RevokeAsync(de1, se1, session: "helper");

        // Neither is there for what the person did on this machine.
        log.Read(only: RemoteAuditKinds.Change).Entries.Reverse().Select(e => (e.What.Split(", until")[0], e.Doer, e.By)).ShouldBe(
        [
            ("SE1 paired, so it may connect", null, null), ("LE1 paired, so it may connect", RemoteAuditDoers.Fleet, null), ("LE1 may run jobs for this session", null, null),
            ("LE1 has to ask again to run jobs: its pairing was taken back", RemoteAuditDoers.Fleet, null), ("LE1 unpaired", RemoteAuditDoers.Fleet, null), ("SE1 unpaired", null, "helper"),
        ]);

        // Allows LE1 to run jobs for its session, as the person at DE1 does.
        void AllowJobs()
        {
            var (at, line) = (_time.GetUtcNow(), "git status");
            var device = new RemotePeer(de1.Lan.PairedNow().Single(d => d.Name == "LE1").Key, "LE1", at, at.AddHours(1));
            var no = log.Write(new RemoteAuditEntry { No = 0, At = default, Kind = RemoteAuditKinds.Request, Device = "LE1", What = "Run a job", Result = RemoteAuditResults.Waiting });
            remote.Approvals.Ask(device, new CommandRequest { Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = ["/w", "0", line], Who = "LE1/gui (remote)", Remote = "LE1" }, no,
                new RemoteQuestion("run a job in widget") { Line = line, ForSession = RemoteLeave.Jobs }).Waiting.ShouldNotBeNull();
            remote.Approvals.Approve(de1.State.Cards(openOnly: true).Single(c => c.Kind == CardKinds.RemoteAsk).Id, "ada", forSession: true).ShouldBeNull();
        }
    }

    [Fact]
    public async Task TheCardSaysWhomAYesLetsIn()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));

        var alone = await PairAsync(de1, se1);
        await SettleAsync();
        var third = await PairAsync(le1, se1);

        alone.Detail.ShouldNotBeNull().ShouldStartWith("It makes DE1, this machine and every machine that DE1 is in a fleet with one fleet: each may run any command on the others");
        third.Detail.ShouldNotBeNull().ShouldStartWith("It makes LE1, this machine, DE1 and every machine that LE1 is in a fleet with one fleet");
        third.Choices[0].Label.ShouldBe("Pair with LE1");
    }

    [Fact]
    public async Task OneThatIsTakenOutOnOneMachineIsOutOnAllAndLetsGoOfThemItself()
    {
        var (de1, se1, le1, se2) = (Start("DE1"), Start("SE1"), Start("LE1"), Start("SE2"));
        await PairAsync(de1, se1);
        await PairAsync(le1, se1);
        await PairAsync(se2, se1);
        await SettleAsync();

        (await RevokeAsync(de1, le1)).ShouldBe("LE1 is out of the fleet: it may no longer command this machine, nor this one it. SE1 and SE2 know");
        (await TiesAsync(de1)).ShouldBe(("SE1 SE2", "SE1 SE2"));
        // What it knows it knows after a restart as well.
        de1.Restart();
        await SettleAsync();

        await ShouldBeOneFleetAsync(de1, se1, se2);
        (await TiesAsync(le1)).ShouldBe(("", ""));
        se1.Told[^1].ShouldBe("LE1 was taken out of the fleet on DE1");
        le1.Told[^1].ShouldBe("This machine was taken out of the fleet on DE1");
        le1.State.Cards().Single(c => c.Title == le1.Told[^1]).Detail.ShouldNotBeNull().ShouldStartWith("It may no longer run commands on DE1, SE1, SE2, nor they on it.");
    }

    [Fact]
    public async Task OneThatWasTakenOutIsToldSoAndNothingItSaysIsTaken()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, se1);
        await SettleAsync();
        await RevokeAsync(se1, le1);
        var (key, de1Key) = ((await le1.KeyAsync()).Public, (await de1.KeyAsync()).Public.ToString());
        var lines = se1.Told.Length;

        var answer = await se1.Lan.AnswerFleetAsync(key, near: false, () => Task.FromResult<FleetWord?>(new FleetWord
        {
            Paired = [Somebody("NA1")], TakenOut = [new FleetRemoval { Key = de1Key, Name = "DE1", At = _time.GetUtcNow(), By = "LE1" }], Called = "SE9",
        }), Ct);

        // Only that it is out: not who else is in it, nor where they are.
        var said = answer.Response.ShouldNotBeNull();
        (said.Paired.Length, said.Called).ShouldBe((0, null));
        said.TakenOut.ShouldHaveSingleItem().ShouldSatisfyAllConditions(o => o.Key.ShouldBe(key.ToString()), o => o.By.ShouldBe("SE1"));
        await ShouldBeOneFleetAsync(de1, se1);
        se1.Told.Length.ShouldBe(lines);
    }

    [Fact]
    public async Task WhoeverIsNotPairedBothWaysIsRefusedBeforeItsWordIsRead()
    {
        var (de1, commands, commanded, stranger) = (Start("DE1"), Start("SE1"), Start("LE1"), Start("SE2"));
        await PairAsync(commands, de1, bothWays: false);
        await PairAsync(de1, commanded, bothWays: false);
        await SettleAsync();

        foreach (var key in new[] { null, (await commands.KeyAsync()).Public, (await commanded.KeyAsync()).Public, (await stranger.KeyAsync()).Public })
        {
            var refused = await de1.Lan.AnswerFleetAsync(key, near: false, () => throw new InvalidOperationException("it was read"), Ct);
            (refused.StatusCode, refused.Response).ShouldBe((409, null));
        }
        // Nor does this machine tell them anything, and the pairings stay what they were.
        _all.ShouldAllBe(m => m.Talks.Count == 0);
        (await TiesAsync(de1)).ShouldBe(("LE1", "SE1"));
        (await de1.Lan.GrantsAsync(Ct)).ShouldAllBe(g => g.Fleet == null);
    }

    [Fact]
    public async Task PairingsBothWaysFromBeforeThereWasAFleetMakeOneWithoutAnother()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairTwiceAsync(de1, se1);
        await PairTwiceAsync(se1, le1);

        await SettleAsync();

        await ShouldBeOneFleetAsync(de1, se1, le1);
    }

    [Fact]
    public async Task NobodyIsToldAnythingNewWhenAllWerePairedWithEachOtherAlready()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairTwiceAsync(de1, se1);
        await PairTwiceAsync(se1, le1);
        await PairTwiceAsync(le1, de1);

        await SettleAsync();

        await ShouldBeOneFleetAsync(de1, se1, le1);
        _all.ShouldAllBe(m => m.Told.Length == 0);
    }

    [Fact]
    public async Task ARemovalCountsOverAPairingFromBeforeItThatAnotherMachineOnlyTellsOfLater()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairTwiceAsync(de1, se1);
        await PairTwiceAsync(se1, le1);
        await PairTwiceAsync(le1, de1);

        // DE1 has not told anybody yet, nor been told, that there is a fleet.
        await RevokeAsync(de1, le1);
        await RoundAsync(se1);
        await SettleAsync();

        await ShouldBeOneFleetAsync(de1, se1);
        (await TiesAsync(le1)).ShouldBe(("", ""));
    }

    [Fact]
    public async Task OneThatWasTakenOutIsBackWithANewPairingWhoeverHasNotHeardOfIt()
    {
        var (de1, se1, le1, se2) = (Start("DE1"), Start("SE1"), Start("LE1"), Start("SE2"));
        await PairAsync(de1, se1);
        await PairAsync(le1, se1);
        await PairAsync(se2, se1);
        await SettleAsync();

        // SE2 has heard that LE1 is out, and does not hear that it was paired again on DE1.
        de1.Away = true;
        await RevokeAsync(se1, le1);
        await SettleAsync();
        se2.Away = true;
        de1.Away = false;
        await RoundAsync(se1);
        (await TiesAsync(de1)).ShouldBe(("SE1 SE2", "SE1 SE2"));
        await PairAsync(le1, de1);
        await SettleAsync();
        (await TiesAsync(de1)).ShouldBe(("LE1 SE1 SE2", "LE1 SE1 SE2"));
        (await TiesAsync(se2)).ShouldBe(("DE1 SE1", "DE1 SE1"));
        se2.Away = false;
        await SettleAsync();

        await ShouldBeOneFleetAsync(de1, se1, le1, se2);
        se2.Told[^1].ShouldBe("LE1 joined the fleet, paired on DE1");
    }

    [Fact]
    public async Task APairingThatDidNotKnowOfARemovalEndsWithItAndThePersonReadsWhereThatWas()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, se1);
        await SettleAsync();
        de1.Away = true;
        await RevokeAsync(se1, le1);
        await SettleAsync();
        de1.Away = false;

        // Before DE1 has heard of that.
        await PairAsync(le1, de1);
        await RoundAsync(se1);

        (await TiesAsync(de1)).ShouldBe(("SE1", "SE1"));
        de1.Told[^1].ShouldBe("LE1 was taken out of the fleet on SE1");
        await PairAsync(le1, de1);
        await SettleAsync();
        await ShouldBeOneFleetAsync(de1, se1, le1);
    }

    [Fact]
    public async Task AMachineSetUpAnewTakesThePlaceOfTheOneWithItsName()
    {
        var (de1, se1, before) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(before, se1);
        await SettleAsync();

        before.Away = true;
        var anew = Start("LE1");
        var card = await PairAsync(anew, se1);
        await SettleAsync();

        // First on the card: the windows fold its longer text.
        (card.Summary, card.Pairing.ShouldNotBeNull().Warning).ShouldBe((Replaces, Replaces));
        card.Choices[0].Consequence.ShouldBe(PutsInPlace);
        CardLint.Consequence(card.Choices[0].Label, PutsInPlace).ShouldBeEmpty();
        // The one that goes is not among those that stay.
        card.Detail.ShouldNotBeNull().ShouldStartWith("It makes LE1, this machine, DE1 and every machine that LE1 is in a fleet with one fleet");
        se1.Told[^1].ShouldBe("The LE1 that was paired before is out of the fleet");
        de1.Told[^2..].ShouldBe(["LE1 was taken out of the fleet on SE1", "LE1 joined the fleet, paired on SE1"]);
        foreach (var machine in new[] { de1, se1 })
        {
            (await TiesAsync(machine)).ShouldBe((machine == de1 ? $"LE1@{anew.Ip} SE1" : $"DE1 LE1@{anew.Ip}", machine == de1 ? $"LE1@{anew.Ip} SE1" : $"DE1 LE1@{anew.Ip}"));
        }
        // The one before finds out when it comes back.
        before.Away = false;
        await SettleAsync();
        (await TiesAsync(before)).ShouldBe(("", ""));
    }

    [Fact]
    public async Task WhoLeavesWithTheMachineWhoseNameIsTakenIsNamedBeforeTheCodeIsTyped()
    {
        var (se1, before, na1, na2) = (Start("SE1"), Start("LE1"), Start("NA1"), Start("NA2"));
        await PairAsync(before, se1);
        await PairAsync(na1, before);
        await PairAsync(na2, before);
        await SettleAsync();
        (await TiesAsync(se1)).ShouldBe(("LE1 NA1 NA2", "LE1 NA1 NA2"));
        before.Away = true;

        var anew = Start("LE1");
        var card = await PairAsync(anew, se1);

        card.Pairing.ShouldNotBeNull().Warning.ShouldBe(HeldGrants.TakesPlace("LE1", HeldGrants.LeavesTheFleet, "NA1", "NA2"));
        card.Summary.ShouldBe(card.Pairing.Warning);
        (await TiesAsync(se1)).ShouldBe(($"LE1@{anew.Ip}", $"LE1@{anew.Ip}"));
        se1.Told[^3..].ShouldBe(["The LE1 that was paired before is out of the fleet", "NA1 is out of the fleet with LE1", "NA2 is out of the fleet with LE1"]);
    }

    [Fact]
    public async Task AMachineThatOnlyCommandsThisOneGivesUpItsPlaceToTheOneThatTakesItsName()
    {
        var (se1, before) = (Start("SE1"), Start("LE1"));
        await PairAsync(before, se1, bothWays: false);
        (await TiesAsync(se1)).ShouldBe(("", "LE1"));

        var anew = Start("LE1");
        var card = await PairAsync(anew, se1);

        // It is in no fleet that it could leave, and that is what the person is told, before and after.
        card.Pairing.ShouldNotBeNull().Warning.ShouldBe(Replaces.Replace("which leaves the fleet", "which then commands this machine no more", StringComparison.Ordinal));
        card.Choices[0].Consequence.ShouldBe(PutsInPlace.Replace("which leaves the fleet", "which then commands this machine no more", StringComparison.Ordinal));
        CardLint.Consequence(card.Choices[0].Label, card.Choices[0].Consequence).ShouldBeEmpty();
        se1.Told.ShouldContain("The LE1 that was paired before may command this machine no more");
        se1.Told.ShouldNotContain("The LE1 that was paired before is out of the fleet");
        (await TiesAsync(se1)).ShouldBe(($"LE1@{anew.Ip}", $"LE1@{anew.Ip}"));
        se1.Restart();
        await RoundAsync(se1);
        (await TiesAsync(se1)).ShouldBe(($"LE1@{anew.Ip}", $"LE1@{anew.Ip}"));
    }

    [Theory]
    [InlineData("", "which leaves the fleet. That is right when LE1 was set up anew. ")]
    [InlineData("NA1", "which leaves the fleet, and so does NA1, which it had brought in. That is right when LE1 was set up anew. ")]
    [InlineData("NA1 NA2", "which leaves the fleet, and so do NA1 and NA2, which it had brought in. That is right when LE1 was set up anew. ")]
    [InlineData("NA1 NA2 NA3", "which leaves the fleet, and so do NA1, NA2 and NA3, which it had brought in. That is right when LE1 was set up anew. ")]
    public void TheNoticeBeforeTheCodeNamesThoseThatGoAlong(string along, string said) =>
        HeldGrants.TakesPlace("LE1", HeldGrants.LeavesTheFleet, along.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ShouldStartWith($"This one takes the place of the LE1 that is paired here now, {said}");

    private const string Replaces = "This one takes the place of the LE1 that is paired here now, which leaves the fleet. That is right when LE1 was set up anew. "
        + "When they are two machines, say no, and give one of them another name first (pilot settings set machine).";

    private const string PutsInPlace = "Puts this LE1 in the place of the one paired before, which leaves the fleet. Each machine of the fleet may command the others.";

    [Fact]
    public async Task PairedFromHereASecondMachineOfAMembersNameTakesItsPlaceAndThePersonHereIsTold()
    {
        var (de1, se1, first) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(first, se1);
        await SettleAsync();

        var second = Start("LE1");
        var there = await PairAsync(de1, second);
        await SettleAsync();

        there.Pairing.ShouldNotBeNull().Warning.ShouldBeNull("nobody has the name DE1 there");
        de1.Told[^1].ShouldBe("The LE1 that was paired before is out of the fleet");
        se1.Told[^2..].ShouldBe(["LE1 was taken out of the fleet on DE1", "LE1 joined the fleet, paired on DE1"]);
        (await TiesAsync(de1)).ShouldBe(($"LE1@{second.Ip} SE1", $"LE1@{second.Ip} SE1"));
        (await TiesAsync(se1)).ShouldBe(($"DE1 LE1@{second.Ip}", $"DE1 LE1@{second.Ip}"));
        (await TiesAsync(second)).ShouldBe(("DE1 SE1", "DE1 SE1"));
        (await TiesAsync(first)).ShouldBe(("", ""));
        first.Told[^1].ShouldStartWith("This machine was taken out of the fleet on ");
    }

    [Fact]
    public async Task TheNameOfAnotherNodeHereIsNotTakenFromItAndTheLineSaysSo()
    {
        var (de1, se1, le1, other) = (Start("DE1"), Start("SE1"), Start("LE1"), Start("LE1"));
        await PairAsync(de1, other, bothWays: false);
        await PairAsync(de1, se1);
        await PairAsync(le1, se1);
        await SettleAsync();

        // Nor is it let in: two would stand under one name in the grants, and on what comes from them.
        (await TiesAsync(de1)).ShouldBe(($"LE1@{other.Ip} SE1", "SE1"));
        de1.State.Cards().Single(c => c.Kind == CardKinds.FleetChanged).ShouldSatisfyAllConditions(c => c.Title.ShouldBe("A second LE1 joined the fleet, paired on SE1"),
            c => c.Detail.ShouldNotBeNull().ShouldContain("Give one of the two another name, on that machine: pilot settings set machine."));

        // Once the other one is forgotten, the name is free.
        de1.Held.Forget("LE1").ShouldBeTrue();
        await SettleAsync();
        (await TiesAsync(de1)).ShouldBe(($"LE1@{le1.Ip} SE1", $"LE1@{le1.Ip} SE1"));
    }

    [Fact]
    public async Task NoMachineGivesAnotherOneANameOrTakesItsNameOrItsComputersFromIt()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, se1);
        await SettleAsync();
        var (de1Key, le1Key) = ((await de1.KeyAsync()).Public.ToString(), (await le1.KeyAsync()).Public.ToString());
        var lines = se1.Told.Length;
        FleetPairing Told(string key, string name) => new() { Key = key, Name = name, Host = "DE1-HOST", Address = le1.Endpoint, At = _time.GetUtcNow().AddSeconds(1) };

        await SayAsync(le1, se1, Told(de1Key, "DE9"), Told(le1Key, "DE1"));
        // It says the same of itself, as it may of its own name.
        await CallAsync(le1, se1, "DE1");

        se1.Held.Entries.Select(e => (e.Name, e.Host, HeldGrants.IsOf(e, de1.KeyAsync().Result.Public))).ShouldBe([("DE1", "DE1-HOST", true), ("LE1", "LE1-HOST", false)]);
        (await se1.Lan.GrantsAsync(Ct)).Select(g => (g.Name, g.Key)).Order().ShouldBe([("DE1", de1Key), ("LE1", le1Key)]);
        se1.Told[lines..].ShouldBe(["LE1 says that it is called DE1, as another machine is here"]);
        // Said once, however often it comes back to it.
        await CallAsync(le1, se1, "DE1");
        se1.Told.Length.ShouldBe(lines + 1);
        // So a removal by name takes out the one that a person paired by it.
        (await RevokeAsync(se1, le1)).ShouldStartWith("LE1 is out of the fleet");
        (await TiesAsync(se1)).ShouldBe(("DE1", "DE1"));
    }

    [Fact]
    public async Task AMachineThatIsGivenAnotherNameIsCalledThatOnAllWithoutAnotherPairing()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, se1);
        await SettleAsync();

        se1.Restart("SE2");
        await SettleAsync();

        await ShouldBeOneFleetAsync(de1, se1, le1);
        foreach (var machine in new[] { de1, le1 })
        {
            machine.Told[^1].ShouldBe("SE1 is called SE2 now");
            machine.Held.Entries.Select(e => e.Name).ShouldContain("SE2");
            machine.Held.ByName("SE2").ShouldNotBeNull().Address.ShouldBe(se1.Endpoint);
            (await machine.Lan.GrantsAsync(Ct)).Select(g => g.Name).ShouldContain("SE2");
            machine.Held.ByName("SE1").ShouldBeNull();
        }
    }

    [Fact]
    public async Task TheNameThatAMachineGaveUpIsFreeOnItAsWellForAnotherOfTheFleet()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, se1);
        await SettleAsync();
        de1.Restart("DE2");
        await SettleAsync();

        le1.Restart("DE1");
        await SettleAsync();

        de1.Told[^1].ShouldBe("LE1 is called DE1 now");
        se1.Told[^1].ShouldBe("LE1 is called DE1 now");
        await ShouldBeOneFleetAsync(de1, se1, le1);
    }

    /// <summary>Another name for this machine is the way out when it and one to be paired have the same.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheNameThatAMachineGaveUpIsFreeOnItAsWellForOneThatIsPaired(bool bothWays)
    {
        var (de1, se1, second) = (Start("DE1"), Start("SE1"), Start("DE1"));
        await PairAsync(de1, se1);
        await SettleAsync();
        de1.Restart("DE2");
        await SettleAsync();

        var card = await PairAsync(second, de1, bothWays);

        card.Summary.ShouldBeNull("it takes nobody's place");
        (await de1.Lan.GrantsAsync(Ct)).Select(g => (g.Name, g.Key)).ShouldContain(("DE1", (await second.KeyAsync()).Public.ToString()));
    }

    [Fact]
    public async Task ThisMachineMayNotBeCalledAsOneThatCommandsItWhetherOrNotItCommandsThatOne()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, de1, bothWays: false);
        await SettleAsync();

        (await de1.Lan.IsAnothersAsync("SE1", Ct)).ShouldBeTrue();
        (await de1.Lan.IsAnothersAsync("le1", Ct)).ShouldBeTrue();
        (await de1.Lan.IsAnothersAsync("NA1", Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task ANewMachineIsNotHeldUnderThisOnesNameAndIsOnceItHasItsOwn()
    {
        var (de1, se1, second) = (Start("DE1"), Start("SE1"), Start("DE1"));
        await PairAsync(de1, se1);
        await SettleAsync();
        var key = (await second.KeyAsync()).Public;

        await SayAsync(se1, de1, new FleetPairing { Key = key.ToString(), Name = "DE1", Address = second.Endpoint, At = _time.GetUtcNow() });

        // Neither held nor let in: what came from it would stand under this machine's own name.
        (await TiesAsync(de1)).ShouldBe(("SE1", "SE1"));
        de1.State.Cards().Single(c => c.Title == "A second DE1 joined the fleet, paired on SE1").Detail.ShouldNotBeNull().ShouldStartWith("It is not let in on this machine, nor commanded from here, as DE1 is another one's name.");
        await CallAsync(second, de1, "de2");
        de1.Told[^1].ShouldBe("DE1 is called DE2 now");
        (await de1.Lan.GrantsAsync(Ct)).Select(g => g.Name).ShouldBe(["SE1", "DE2"], ignoreOrder: true);
        de1.Held.ByName("DE2").ShouldNotBeNull().ShouldSatisfyAllConditions(h => HeldGrants.IsOf(h, key).ShouldBeTrue(), h => h.Address.ShouldBe(second.Endpoint));
    }

    [Fact]
    public async Task AGrantFromBeforeMachinesHadOneNameIsShownUnderTheNameItsMachineHas()
    {
        var de1 = Start("DE1");
        using var known = LanDeviceKey.Create();
        using var unknown = LanDeviceKey.Create();
        using (var before = new LanGrants(new LanGrantFile(de1.Lan.GrantsFile), _time))
        {
            await before.LoadAsync(Ct);
            await before.GrantAsync("somebody@laptop-7", known.Public, Ct);
            await before.GrantAsync("somebody@seb-tablet", unknown.Public, Ct);
        }
        de1.Held.SavePaired("LE1", "10.0.0.9:47731", PairedNode.Held(known.Public, _time.GetUtcNow()));

        (await de1.Lan.GrantsAsync(Ct)).Select(g => (g.Key, g.Name)).ShouldBe([(known.Public.ToString(), "LE1"), (unknown.Public.ToString(), "SE1")], ignoreOrder: true);
    }

    [Fact]
    public async Task OneThatOnlyCommandsThisMachineHasANameThatIsNobodyElsesHere()
    {
        var (de1, se1, other) = (Start("DE1"), Start("SE1"), Start("DE1"));
        await PairAsync(de1, se1);
        await SettleAsync();
        _time.Advance(TimeSpan.FromMinutes(1));

        var ticket = (await se1.Lan.AskPairingAsync("DE1", bothWays: false, Ct)).Response.ShouldNotBeNull();
        var asking = new LanPairingAsker(await other.KeyAsync(), new LanPairingLimit(_time));
        asking.TryShowKey(ticket.Commitment.ShouldNotBeNull(), out var key, out _).ShouldBeTrue();
        var refused = se1.Lan.ShowKey(ticket.Id, key.ShouldNotBeNull());

        (refused.StatusCode, refused.Error).ShouldBe((409, "Another machine is called DE1 here: give one of the two another name (pilot settings set machine), or take that one out first (pilot grants)"));
        se1.State.Cards(openOnly: true).ShouldBeEmpty();
        se1.Lan.Ticket(ticket.Id).Outcome.ShouldBe("withdrawn");
    }

    [Fact]
    public async Task OneThatIsAwayIsToldWhenItIsBackAndAnOlderPilotIsLeftAsItIs()
    {
        var (de1, se1, le1, old) = (Start("DE1"), Start("SE1"), Start("LE1"), Start("NA1"));
        await PairAsync(de1, se1);
        await SettleAsync();
        old.Old = true;
        await PairTwiceAsync(old, se1);
        de1.Away = true;
        await PairAsync(le1, se1);
        await SettleAsync();
        (await TiesAsync(de1)).ShouldBe(("SE1", "SE1"));

        de1.Away = false;
        await SettleAsync();

        // SE1 was paired with the older one, and says so. That one finds out once its pilot is updated.
        (await TiesAsync(de1)).ShouldBe(("LE1 NA1 SE1", "LE1 NA1 SE1"));
        (await TiesAsync(old)).ShouldBe(("SE1", "SE1"));
        (await TiesAsync(se1)).ShouldBe(("DE1 LE1 NA1", "DE1 LE1 NA1"));
        // Its pilot is updated.
        old.Old = false;
        await SettleAsync();
        await ShouldBeOneFleetAsync(de1, se1, le1, old);
    }

    [Fact]
    public async Task WhatIsHeldOrGrantedNoLongerIsPutBackAndTheNewestAddressGoesAround()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, se1);
        await SettleAsync();

        de1.Held.Forget("LE1").ShouldBeTrue();
        File.Delete(Path.Combine(de1.Folder, "grants.json"));
        de1.Restart();
        var paired = new List<(string, PairingDoer)>();
        de1.Lan.Paired += (_, name, by) => paired.Add((name, by));
        await RoundAsync(de1);
        await ShouldBeOneFleetAsync(de1, se1, le1);
        // It is not known any more who paired them, here or elsewhere.
        paired.ShouldBe([("SE1", PairingDoer.Pilot), ("LE1", PairingDoer.Pilot)], ignoreOrder: true);

        // LE1 has moved, which SE1 has seen; DE1 lost where it is.
        var pairing = se1.Held.ByName("LE1").ShouldNotBeNull();
        se1.Held.KeepProved(pairing, "10.0.0.77:47731");
        de1.Held.ForgetPeer((await le1.KeyAsync()).Public).ShouldBeTrue();
        File.Delete(Path.Combine(de1.Folder, "fleet.json"));
        de1.Restart();
        await RoundAsync(de1);
        de1.Held.ByName("LE1").ShouldNotBeNull().Address.ShouldBe("10.0.0.77:47731");
    }

    [Theory]
    [InlineData("127.0.0.1:47731", "", "another machine's own loopback")]
    [InlineData("10.0.0.50:47731", "", "where another node is reached from here")]
    [InlineData("10.0.0.49:47731", "", "where another node was before that")]
    [InlineData("nonsense", "", "no address")]
    [InlineData("10.0.0.60:47731", "10.0.0.60:47731", "an address")]
    public async Task AnAddressAnotherMachineGivesIsTakenOnlyWhenItCanBeRightHere(string told, string held, string what)
    {
        var (de1, se1) = (Start("DE1"), Start("SE1"));
        await PairAsync(de1, se1);
        await SettleAsync();
        de1.Held.SavePaired("NAS1", "10.0.0.49:47731", PairedTestMachine.PairingWithSomebody());
        de1.Held.KeepProved(de1.Held.ByName("NAS1").ShouldNotBeNull(), "10.0.0.50:47731");

        await SayAsync(se1, de1, Somebody("LE1") with { Address = told });

        de1.Held.ByName("LE1").ShouldNotBeNull().Address.ShouldBe(held, what);
        de1.Held.ByName("NAS1").ShouldNotBeNull().ShouldSatisfyAllConditions(n => n.Address.ShouldBe("10.0.0.50:47731"), n => n.Before.ShouldBe("10.0.0.49:47731"));
    }

    [Fact]
    public async Task WhatCannotBeReadOfAWordIsLeftOutAndTheRestIsTaken()
    {
        var (de1, se1) = (Start("DE1"), Start("SE1"));
        await PairAsync(de1, se1);
        await SettleAsync();

        await SayAsync(se1, de1, Somebody("LE1") with { Key = "p384.nonsense" }, Somebody("two words"), Somebody(new string('x', 61)), Somebody("LE2 123 456"), Somebody("LE1234"),
            Somebody("LE4") with { At = DateTimeOffset.MaxValue }, Somebody("SE2"));

        // When the two were paired is the one thing that may be nonsense: the pairing counts as one from long ago.
        de1.Held.Entries.Select(e => e.Name).Order().ShouldBe(["LE4", "SE1", "SE2"]);
        (await de1.Lan.GrantsAsync(Ct)).Length.ShouldBe(3);
        // A removal without an id is none that anybody could have known of.
        var le4 = de1.Held.Entries.Single(e => e.Name == "LE4");
        PairedNode.TryRead(le4.Token, out var key).ShouldBeTrue();
        foreach (var ids in new string[][] { [], [""], ["nonsense"], [new string('0', 17)], [new string('A', 16)] })
        {
            await SayAsync(se1, de1, new FleetWord { Paired = [], TakenOut = [new FleetRemoval { Key = key.ShouldNotBeNull().ToString(), Name = "LE4", At = _time.GetUtcNow(), By = "SE1", Ids = ids }] });
        }
        (await de1.Lan.GrantsAsync(Ct)).Length.ShouldBe(3);
    }

    private static FleetPairing Somebody(string name)
    {
        using var key = LanDeviceKey.Create();
        return new FleetPairing { Key = key.Public.ToString(), Name = name, Address = "", At = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero) };
    }

    private static Task SayAsync(Machine from, Machine to, params FleetPairing[] paired) => SayAsync(from, to, new FleetWord { Paired = paired, TakenOut = [] });

    private static Task CallAsync(Machine from, Machine to, string called) => SayAsync(from, to, new FleetWord { Paired = [], TakenOut = [], Called = called });

    private static async Task SayAsync(Machine from, Machine to, FleetWord word) =>
        (await to.Lan.AnswerFleetAsync((await from.KeyAsync()).Public, near: false, () => Task.FromResult<FleetWord?>(word), Ct)).Success.ShouldBeTrue();

    private int _removals;

    private async Task<FleetRemoval> OutAsync(Machine machine, Machine on) =>
        new() { Key = (await machine.KeyAsync()).Public.ToString(), Name = machine.Name, At = _time.GetUtcNow(), By = on.Name, Ids = [$"{++_removals:x16}"] };

    [Fact]
    public async Task WhomTheOneThatIsTakenOutHadBroughtInGoesWithItAndThePersonReadsWhoThatIsBeforeAndAfter()
    {
        var (de1, se1, le1, na1) = (Start("DE1"), Start("SE1"), Start("LE1"), Start("NA1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, de1);
        await PairAsync(na1, se1);
        await SettleAsync();
        await ShouldBeOneFleetAsync(de1, se1, le1, na1);
        (await de1.Lan.GrantsAsync(Ct)).Select(g => (g.Name, g.Fleet, string.Join(" ", g.Along ?? []))).ShouldBe([("SE1", "DE1", "NA1"), ("LE1", "DE1", ""), ("NA1", "SE1", "")], ignoreOrder: true);

        (await RevokeAsync(de1, se1)).ShouldBe("SE1 is out of the fleet: it may no longer command this machine, nor this one it. NA1 is out with it, as SE1 had brought it in: pair it again if it is yours. LE1 knows");
        await SettleAsync();

        await ShouldBeOneFleetAsync(de1, le1);
        le1.Told[^2..].ShouldBe(["NA1 is out of the fleet with SE1", "SE1 was taken out of the fleet on DE1"], ignoreOrder: true);
        // What SE1 had brought in lets go of SE1 too, whoever it belongs to.
        (await TiesAsync(na1)).ShouldBe(("", ""));
        (await TiesAsync(se1)).ShouldBe(("", ""));

        await PairAsync(na1, le1);
        await SettleAsync();
        await ShouldBeOneFleetAsync(de1, le1, na1);
    }

    [Fact]
    public async Task OneThatHasNotHeardOfARemovalIsNamedOnACardUntilItHas()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, de1);
        await SettleAsync();
        le1.Away = true;

        (await RevokeAsync(de1, se1)).ShouldBe("SE1 is out of the fleet: it may no longer command this machine, nor this one it. "
            + "LE1 has not heard of it yet, and until then SE1 may command it: it is told as soon as it answers");

        CardRow Waits() => de1.State.Cards(openOnly: true).ShouldHaveSingleItem();
        var card = Waits();
        (card.Bin, card.Kind, card.Title).ShouldBe((CardBin.ForYou, CardKinds.FleetUnheard, "LE1 has not heard yet that SE1 is out of the fleet"));
        card.Choices.ShouldHaveSingleItem().ShouldSatisfyAllConditions(c => (c.Label, c.Verb).ShouldBe(("Take LE1 out too", Verbs.RevokeGrant)), c => CardLint.Consequence(c.Label, c.Consequence.ShouldNotBeNull()).ShouldBeEmpty());
        var grant = card.Choices[0].Args.ShouldHaveSingleItem();
        (await de1.Lan.GrantsAsync(Ct)).ShouldHaveSingleItem().ShouldSatisfyAllConditions(g => g.Id.ShouldBe(grant), g => g.Name.ShouldBe("LE1"));
        // The same card after a restart, and none more.
        de1.Restart();
        await RoundAsync(de1);
        Waits().Id.ShouldBe(card.Id);
        (await TiesAsync(le1)).ShouldBe(("DE1 SE1", "DE1 SE1"));

        le1.Away = false;
        await RoundAsync(de1);

        de1.State.Cards(openOnly: true).ShouldBeEmpty();
        (await TiesAsync(le1)).ShouldBe(("DE1", "DE1"));
    }

    private static CardRow[] Waits(Machine on) => [.. on.State.Cards(openOnly: true).Where(c => c.Kind == CardKinds.FleetUnheard)];

    [Fact]
    public async Task OneThatWentWithTheMachineThatWasTakenOutIsNamedOnACardTooAndNotOfferedToBeTakenOut()
    {
        var (de1, se1, na1) = (Start("DE1"), Start("SE1"), Start("NA1"));
        await PairAsync(de1, se1);
        await PairAsync(na1, se1);
        await SettleAsync();
        na1.Away = true;

        (await RevokeAsync(de1, se1)).ShouldEndWith("NA1 has not heard of it yet, and until then SE1 may command it: it is told as soon as it answers");

        var card = Waits(de1).ShouldHaveSingleItem();
        (card.Bin, card.Title).ShouldBe((CardBin.ForYou, "NA1 has not heard yet that SE1 is out of the fleet"));
        card.Detail.ShouldBe("SE1 may go on commanding NA1 until it has. It is told as soon as it answers, and this card goes. NA1 is out of the fleet here too.");
        card.Choices.ShouldBeEmpty();
        (await TiesAsync(na1)).ShouldBe(("DE1 SE1", "DE1 SE1"));

        na1.Away = false;
        // It is looked for every now and then only.
        _time.Advance(TimeSpan.FromMinutes(10));
        await RoundAsync(de1);

        Waits(de1).ShouldBeEmpty();
        (await TiesAsync(na1)).ShouldBe(("", ""));
    }

    [Fact]
    public async Task OneCardNamesAllThatHaveNotHeardAndFewerAsTheyDo()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, de1);
        Machine[] brought = [.. Enumerable.Range(1, 5).Select(i => Start($"NA{i}"))];
        foreach (var machine in brought)
        {
            await PairAsync(machine, se1);
        }
        await SettleAsync();
        le1.Away = true;
        Array.ForEach(brought, m => m.Away = true);

        await RevokeAsync(de1, se1);

        var card = Waits(de1).ShouldHaveSingleItem();
        card.Title.ShouldBe("LE1, NA1, NA2, NA3 and 2 more have not heard yet that SE1 is out of the fleet");
        card.Detail.ShouldBe("SE1 may go on commanding LE1, NA1, NA2, NA3 and 2 more until they have. Each is told as soon as it answers, and this card goes with the last of them. "
            + "If LE1 is gone for good, take it out as well. NA1, NA2, NA3, NA4 and 1 more are out of the fleet here too.");
        card.Choices.ShouldHaveSingleItem().Label.ShouldBe("Take LE1 out too");

        Array.ForEach(brought[1..], m => m.Away = false);
        // Those that are out themselves are looked for every now and then only.
        _time.Advance(TimeSpan.FromMinutes(10));
        await RoundAsync(de1);
        Waits(de1).ShouldHaveSingleItem().ShouldSatisfyAllConditions(c => c.Id.ShouldBe(card.Id), c => c.Title.ShouldBe("LE1 and NA1 have not heard yet that SE1 is out of the fleet"),
            c => c.Detail.ShouldBe("SE1 may go on commanding LE1 and NA1 until they have. Each is told as soon as it answers, and this card goes with the last of them. If LE1 is gone for good, take it out as well. NA1 is out of the fleet here too."));

        // Another one goes, and LE1 has to hear of both.
        var ch1 = Start("CH1");
        await PairAsync(ch1, de1);
        await RevokeAsync(de1, ch1);
        Waits(de1).ShouldHaveSingleItem().ShouldSatisfyAllConditions(c => c.Title.ShouldBe("LE1 and NA1 have not heard yet who is out of the fleet"),
            c => c.Detail.ShouldNotBeNull().ShouldStartWith("SE1 may go on commanding LE1 and NA1 until they have. CH1 may go on commanding LE1 until it has."));

        (le1.Away, brought[0].Away) = (false, false);
        _time.Advance(TimeSpan.FromMinutes(10));
        await RoundAsync(de1);
        Waits(de1).ShouldBeEmpty();
    }

    [Fact]
    public async Task ACardOfWhoHasNotHeardThatAPersonDismissedComesBackWithAnotherRemovalOnly()
    {
        var (de1, se1, le1, na1) = (Start("DE1"), Start("SE1"), Start("LE1"), Start("NA1"));
        foreach (var machine in new[] { se1, le1, na1 })
        {
            await PairAsync(machine, de1);
        }
        await SettleAsync();
        le1.Away = true;
        await RevokeAsync(de1, se1);
        de1.State.CloseCard(Waits(de1).ShouldHaveSingleItem().Id, "dismissed", "gui").ShouldBeTrue();

        await RoundAsync(de1);
        // Not after days either, when the card that was dismissed is not kept any more.
        _time.Advance(TimeSpan.FromDays(4));
        de1.State.CardRecords = new CardRecords(de1.Folder);
        (await new CardRetentionSweep(de1.State, _time).SweepAsync(Ct)).ShouldBeGreaterThan(0);
        de1.State.CardsOf(CardKinds.FleetUnheard, Verbs.NodeTarget).ShouldBeEmpty();
        de1.Restart();
        await RoundAsync(de1);
        Waits(de1).ShouldBeEmpty();

        await RevokeAsync(de1, na1);
        Waits(de1).ShouldHaveSingleItem().Title.ShouldBe("LE1 has not heard yet who is out of the fleet");
    }

    /// <summary>One that is gone for good is waited for as long as it is looked for, or until a machine is paired under its name: that is this one, set up anew.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneThatWentWithTheMachineThatWasTakenOutIsNotWaitedForForEver(bool setUpAnew)
    {
        var (de1, se1, na1) = (Start("DE1"), Start("SE1"), Start("NA1"));
        await PairAsync(de1, se1);
        await PairAsync(na1, se1);
        await SettleAsync();
        na1.Away = true;
        await RevokeAsync(de1, se1);
        Waits(de1).ShouldHaveSingleItem();

        if (setUpAnew)
        {
            await PairAsync(Start("NA1"), de1);
        }
        else
        {
            _time.Advance(TimeSpan.FromDays(31));
        }
        await RoundAsync(de1);

        Waits(de1).ShouldBeEmpty();
    }

    [Fact]
    public async Task NobodyIsWaitedForOnceTheMachineThatWasTakenOutIsPairedAgainUntilItIsTakenOutAgain()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, de1);
        await SettleAsync();
        le1.Away = true;
        await RevokeAsync(de1, se1);
        Waits(de1).ShouldHaveSingleItem();

        await PairAsync(se1, de1);
        await RoundAsync(de1);

        (await TiesAsync(de1)).ShouldBe(("LE1 SE1", "LE1 SE1"));
        Waits(de1).ShouldBeEmpty();
        await RevokeAsync(de1, se1);
        Waits(de1).ShouldHaveSingleItem().Title.ShouldBe("LE1 has not heard yet that SE1 is out of the fleet");
    }

    [Fact]
    public async Task ARemovalDatedAheadOfTheClockIsNoNewsTheSecondTimeAndAPairingSinceHolds()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, de1);
        await SettleAsync();
        var word = new FleetWord { Paired = [], TakenOut = [(await OutAsync(le1, on: se1)) with { At = _time.GetUtcNow().AddHours(1) }] };
        HasNews(de1);

        await SayAsync(se1, de1, word);

        (HasNews(de1), await TiesAsync(de1)).ShouldBe((true, ("SE1", "SE1")));
        _time.Advance(TimeSpan.FromSeconds(1));
        await SayAsync(se1, de1, word);
        HasNews(de1).ShouldBeFalse("a round that brings news has the next one start at once");
        await PairAsync(le1, de1);
        HasNews(de1).ShouldBeTrue();
        foreach (var minutes in new[] { 1, 30, 40, 1 })
        {
            HasNews(de1);
            _time.Advance(TimeSpan.FromMinutes(minutes));
            await SayAsync(se1, de1, word);
        }
        (HasNews(de1), await TiesAsync(de1)).ShouldBe((false, ("LE1 SE1", "LE1 SE1")));
    }

    /// <summary>Whether the node has something to tell the others since this was asked last.</summary>
    private static bool HasNews(Machine of)
    {
        var any = false;
        while (of.Lan.FleetNews.TryRead(out _))
        {
            any = true;
        }
        return any;
    }

    [Fact]
    public async Task ThoseThatWentFromTheFleetByAnotherOnesWordAreToldOfItsRemovalToo()
    {
        var (de1, se1, le1, na1) = (Start("DE1"), Start("SE1"), Start("LE1"), Start("NA1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, de1);
        await PairAsync(le1, se1);
        await PairAsync(na1, de1);
        await SettleAsync();
        // SE1 has each of the two let go of the other.
        await SayAsync(se1, de1, new FleetWord { Paired = [], TakenOut = [await OutAsync(le1, on: se1)] });
        await SayAsync(se1, le1, new FleetWord { Paired = [], TakenOut = [await OutAsync(de1, on: se1)] });
        (await TiesAsync(de1)).ShouldBe(("NA1 SE1", "NA1 SE1"));
        (await TiesAsync(le1)).ShouldBe(("SE1", "SE1"));
        de1.State.Cards().Single(c => c.Title == "LE1 was taken out of the fleet on SE1").Detail.ShouldNotBeNull().ShouldEndWith("If nobody did that on SE1, take SE1 out as well.");

        (await RevokeAsync(de1, se1)).ShouldBe("SE1 is out of the fleet: it may no longer command this machine, nor this one it. NA1 knows. "
            + "LE1, which went from the fleet before by another machine's word, is told too. If that was not you, pair it again");

        (await TiesAsync(le1)).ShouldBe(("", ""));
        // LE1 is back with one pairing, and with all that DE1 is paired with. What it was told of DE1 it does not tell apart from what a person did, and NA1 hears it from it now.
        await PairAsync(le1, de1);
        await SettleAsync();
        (await TiesAsync(le1)).ShouldBe(("DE1 NA1", "DE1 NA1"));
        (await TiesAsync(na1)).ShouldBe(("", ""));
        na1.Told.ShouldContain("DE1 was taken out of the fleet on SE1");
        await PairAsync(na1, de1);
        await SettleAsync();
        await ShouldBeOneFleetAsync(de1, le1, na1);
    }

    [Fact]
    public async Task ThisMachineDoesNotLeaveByTheWordOfOneThatIsOutWhoeverPassesItOn()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, de1);
        await PairAsync(le1, se1);
        await SettleAsync();
        await SayAsync(se1, le1, new FleetWord { Paired = [], TakenOut = [await OutAsync(de1, on: se1)] });

        await RevokeAsync(de1, se1);
        await SettleAsync();

        // Of the two that took each other out LE1 cannot know which one is still its person's, so both are out there. DE1 keeps LE1, and its person reads what to do.
        (await TiesAsync(le1)).ShouldBe(("", ""));
        (await TiesAsync(de1)).ShouldBe(("LE1", "LE1"));
        de1.Told.ShouldBe(["LE1 has this machine as out of the fleet"]);
        await PairAsync(de1, le1);
        await SettleAsync();
        await ShouldBeOneFleetAsync(de1, le1);
    }

    [Fact]
    public async Task WhatEndsWithARemovalEndsAlsoOnANodeThatStoppedInBetween()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, de1);
        await SettleAsync();
        var (own, key) = ((await de1.KeyAsync()).Public.ToString(), (await se1.KeyAsync()).Public.ToString());
        // The book was written, and nothing after it.
        var book = new FleetBook(FleetBook.FileIn(de1.Folder));
        book.Keep(book.Roll.TakeOut(own, key, "DE1", _time.GetUtcNow()), ending: [key]);
        de1.Restart();
        (await TiesAsync(de1)).ShouldBe(("LE1 SE1", "LE1 SE1"));
        var ended = new List<(string, PairingDoer)>();
        de1.Lan.Unpaired += (_, name, by) => ended.Add((name, by));

        await RoundAsync(de1);

        (await TiesAsync(de1)).ShouldBe(("LE1", "LE1"));
        (await TiesAsync(le1)).ShouldBe(("DE1", "DE1"));
        // Whoever took it out is not known any more, so nobody is named.
        ended.ShouldBe([("SE1", PairingDoer.Pilot)]);
        // One that a person lets in again before that stays.
        book = new FleetBook(FleetBook.FileIn(de1.Folder));
        book.Keep(book.Roll, ending: [key]);
        de1.Restart();
        await PairAsync(se1, de1, bothWays: false);
        await RoundAsync(de1);
        (await TiesAsync(de1)).ShouldBe(("LE1", "LE1 SE1"));
    }

    [Fact]
    public async Task OnlyWhoeverIsPairedBothWaysAndNotTakenOutCountsAsOfTheFleet()
    {
        var (de1, se1, commands, commanded) = (Start("DE1"), Start("SE1"), Start("LE1"), Start("LE2"));
        await PairAsync(de1, se1);
        await PairAsync(commands, de1, bothWays: false);
        await PairAsync(de1, commanded, bothWays: false);
        await SettleAsync();

        async Task<string> OfFleetAsync()
        {
            var isIn = new List<string>();
            foreach (var machine in _all)
            {
                if (de1.Lan.IsOfFleet((await machine.KeyAsync()).Public))
                {
                    isIn.Add(machine.Name);
                }
            }
            return string.Join(' ', isIn.Where(name => name != "DE1"));
        }

        (await OfFleetAsync()).ShouldBe("SE1");
        de1.Restart();
        (await OfFleetAsync()).ShouldBe("SE1", "the book is kept");

        await RevokeAsync(de1, se1);
        (await OfFleetAsync()).ShouldBe("");
    }

    [Fact]
    public async Task WhileTheBookCannotBeOpenedNobodyCountsAsOfTheFleet()
    {
        var (de1, se1) = (Start("DE1"), Start("SE1"));
        await PairAsync(de1, se1);
        await SettleAsync();
        de1.Restart();
        var key = (await se1.KeyAsync()).Public;

        using (new FileStream(Path.Combine(de1.Folder, "fleet.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            de1.Lan.IsOfFleet(key).ShouldBeFalse();
        }

        de1.Lan.IsOfFleet(key).ShouldBeTrue("it can be opened again");
    }

    [Fact]
    public async Task WhoGoesAsAnotherMachineTakesANameEndsAlsoWhenThatPairingFailsHalfway()
    {
        var (de1, se1, na1) = (Start("DE1"), Start("SE1"), Start("NA1"));
        await PairAsync(de1, se1);
        await PairAsync(na1, se1);
        await SettleAsync();
        (await TiesAsync(de1)).ShouldBe(("NA1 SE1", "NA1 SE1"));
        (se1.Away, na1.Away) = (true, true);
        var anew = Start("SE1");
        var key = (await anew.KeyAsync()).Public;

        // What stands for all that may go wrong once the book is written, the node's own stop among it.
        await Should.ThrowAsync<ArgumentException>(() => de1.Lan.LetInBothWaysAsync(new HeldGrants("no\0file"), "SE1", anew.Endpoint, PairedNode.Held(key, _time.GetUtcNow()), null, key, Ct));
        de1.Restart();
        await RoundAsync(de1);

        (await TiesAsync(de1)).ShouldBe(($"SE1@{anew.Ip}", $"SE1@{anew.Ip}"));
    }

    [Fact]
    public async Task ANodeReachedOverSshAloneIsInNoFleet()
    {
        var (de1, se1) = (Start("DE1"), Start("SE1"));
        await PairAsync(de1, se1);
        using var ssh = new NodeLan(se1.State, new NodeOptions("/s", se1.Folder, MachinePrefix: "SE1", LanLoopbackOnly: true), _time);

        (await ssh.AnswerFleetAsync((await de1.KeyAsync()).Public, near: true, () => throw new InvalidOperationException("it was read"), Ct)).StatusCode.ShouldBe(409);
        ssh.Fleet = new Network(se1, _all);
        await ssh.TellFleetAsync(Ct);

        de1.Talks.ShouldBeEmpty();
        (await ssh.GrantsAsync(Ct)).ShouldHaveSingleItem().Fleet.ShouldBeNull();
    }
}

/// <summary>What the book of the fleet does with a file, one from before among them.</summary>
public sealed class FleetBookTests : IDisposable
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2t", "fb-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    private string File => FleetBook.FileIn(_folder);

    public void Dispose() => TestDirs.DeleteTree(_folder);

    private static DateTimeOffset At(int minute) => new(2026, 12, 24, 9, minute, 0, TimeSpan.Zero);

    private static FleetMachine Machine(string key, string name = "SE1") => new() { Key = key, Name = name, Address = "10.0.0.2:47731", Host = "H" };

    private static string In(FleetBook book) => string.Join(" ", book.Roll.Reach("me").Skip(1).Select(m => m.Key));

    [Fact]
    public void WhatIsKeptIsThereAtTheNextStart()
    {
        var book = new FleetBook(File);
        (book.IsNew, In(book)).ShouldBe((true, ""));
        var roll = FleetRoll.Empty.Pair("me", Machine("a"), At(1)).Pair("me", Machine("b", "LE1"), At(2)).TakeOut("me", "b", "DE1", At(3));
        book.Keep(roll, ending: ["b"]);

        var next = new FleetBook(File);

        (next.IsNew, In(next)).ShouldBe((false, "a"));
        next.Roll.Machines["a"].ShouldBe(roll.Machines["a"]);
        next.Roll.Out["b"].ShouldSatisfyAllConditions(o => (o.Name, o.At, o.By).ShouldBe(("LE1", At(3), "DE1")), o => o.Unheard.ShouldBe(["a"]), o => o.Via.ShouldBeEmpty());
        next.Ending.ShouldBe(["b"]);
        next.Ended("b");
        new FleetBook(File).Ending.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhatAPilotFromBeforeKeptBecomesPairingsOfThisMachineAndRemovals()
    {
        var keys = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            using var key = LanDeviceKey.Create();
            keys.Add(key.Public.ToString());
        }
        await System.IO.File.WriteAllTextAsync(File, $$"""
            {"members":[
              {"key":"{{keys[0]}}","name":"DE1","host":"DESKTOP","address":"","at":"2026-12-24T09:00:00+00:00","by":"DE1"},
              {"key":"{{keys[1]}}","name":"SE1","host":"SURFACE","address":"10.0.0.2:47731","at":"2026-12-24T09:01:00+00:00","by":"DE1"},
              {"key":"{{keys[2]}}","name":"LE1","address":"10.0.0.3:47731","at":"2026-12-24T09:02:00+00:00","by":"SE1"},
              {"key":"{{keys[3]}}","name":"NA1","address":"","at":"8999-12-24T09:02:00+00:00","by":"SE1","out":true},
              {"key":"{{keys[1]}} ","name":"SE1","address":"","at":"2026-12-24T09:05:00+00:00","by":"SE1"}]}
            """, TestContext.Current.CancellationToken);
        var book = new FleetBook(File);
        book.IsNew.ShouldBeTrue();

        book.TakeOver(keys[0], "DE1", [(Machine(keys[4], "NB1"), At(3)), (Machine(keys[3], "NA1"), At(4)), (Machine(keys[2], "LE1"), At(5))], At(30));

        var next = new FleetBook(File);
        next.IsNew.ShouldBeFalse();
        next.Roll.Reach(keys[0]).Skip(1).Select(m => (next.Roll.NameOf(m.Key), m.Through == keys[0])).ShouldBe([("SE1", true), ("LE1", true), ("NB1", true)]);
        next.Roll.Pairings[(keys[0], keys[2])].At.ShouldBe(At(2));
        // Never dated so late that a new pairing would not count.
        next.Roll.Out.ShouldHaveSingleItem().Value.ShouldSatisfyAllConditions(o => (o.Name, o.At, o.By).ShouldBe(("NA1", At(30), "SE1")));
        next.Roll.Pair(keys[0], Machine(keys[3], "NA1"), At(31)).IsIn(keys[0], keys[3]).ShouldBeTrue();
        // Once.
        next.TakeOver(keys[0], "DE1", [(Machine(keys[3], "NA1"), At(4))], At(31));
        next.Roll.IsIn(keys[0], keys[3]).ShouldBeFalse();
    }

    [Theory]
    [InlineData("{ \"members\": [ {")]
    [InlineData("{ \"pairings\": null }")]
    [InlineData("[]")]
    public void ADamagedFileCountsAsNoneAndOneThatCannotBeOpenedIsNotWrittenOver(string damaged)
    {
        System.IO.File.WriteAllText(File, damaged);
        var before = new FleetBook(File);
        (before.IsNew, In(before)).ShouldBe((true, ""));

        before.Keep(FleetRoll.Empty.Pair("me", Machine("a"), At(1)));
        var book = new FleetBook(File);
        using (new FileStream(File, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Should.Throw<IOException>(() => book.Roll);
        }
        book.Keep(book.Roll.Pair("me", Machine("b"), At(2)));
        In(new FleetBook(File)).ShouldBe("a b");
    }

    [Fact]
    public void AWriteThatFailedIsMadeUpForByTheNext()
    {
        var book = new FleetBook(File);
        // Nothing can be put in the place of a folder that has something in it.
        Directory.CreateDirectory(Path.Combine(File, "in the way"));
        In(book).ShouldBe("");
        book.Keep(FleetRoll.Empty.Pair("me", Machine("a"), At(1)));
        In(book).ShouldBe("a");

        Directory.Delete(File, recursive: true);
        book.Save();

        In(new FleetBook(File)).ShouldBe("a");
    }
}
