using System.Net;
using System.Text.Json;
using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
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

        public Machine(string name, int number, TimeProvider time)
        {
            (Name, Ip, _time) = (name, $"10.0.0.{number}", time);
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

        /// <summary>Its pilot is from before there was a fleet, and does not know the route.</summary>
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

        private NodeLan NewLan() => new(State, new NodeOptions("/s", Folder, MachinePrefix: Name), _time);

        public void Dispose()
        {
            Lan.Dispose();
            TestDirs.DeleteTree(Folder);
        }
    }

    /// <summary>The nodes that <paramref name="of"/> holds a pairing for, each reached where it is held.</summary>
    private sealed class Network(Machine of, List<Machine> all) : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => [.. of.Held.Entries.Where(e => e.Address.Length > 0).Select(e => new Peer(of, e, all.FirstOrDefault(m => m.Endpoint == e.Address)))];
    }

    private sealed class Peer(Machine from, HeldGrant held, Machine? to) : IFleetPeer
    {
        public string Name => held.Key;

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
        var machine = new Machine(name, _all.Count + 1, _time);
        _all.Add(machine);
        return machine;
    }

    public void Dispose() => _all.ForEach(m => m.Dispose());

    /// <summary>A person at <paramref name="asker"/> pairs it with <paramref name="asked"/>, and one there says yes; both ways unless told otherwise. What was asked on the card there.</summary>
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
        (await asked.Lan.AnswerAsync(ticket.Id, allow: true, byPerson: true, Ct)).ShouldBeNull();
        var peer = found.ShouldNotBeNull().Peer;
        asker.Held.SavePaired(asked.Name, asked.Endpoint, PairedNode.Held(peer, _time.GetUtcNow()), asked.Name + "-HOST");
        if (bothWays)
        {
            (await asker.Lan.GrantPairedAsync(peer.ToString(), asked.Name, byPerson: true, Ct)).ShouldBeNull();
            asked.Lan.AskBack = (_, _) => Task.FromResult(new NodeInfo
            {
                WireVersion = NodeWire.Version, Version = "3", MachineName = asker.Name + "-HOST", MachinePrefix = asker.Name, ProcessId = 1, StartedAt = DateTimeOffset.UnixEpoch, DataFolder = "/d", SocketPath = "/s", Stream = "s",
            });
            (await asked.Lan.KeepWayBackAsync(own.Public, IPAddress.Parse(asker.Ip), new PairBack { Name = asker.Name, Host = asker.Name + "-HOST", Port = 47731 }, Ct)).Success.ShouldBeTrue();
        }
        return card;
    }

    /// <summary>The two paired both ways as before there was a fleet: a pairing from each.</summary>
    private async Task PairTwiceAsync(Machine one, Machine other)
    {
        await PairAsync(one, other, bothWays: false);
        await PairAsync(other, one, bothWays: false);
    }

    private Task RoundAsync(Machine of) => of.Lan.TellFleetAsync(new Network(of, _all), Ct);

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
        return (string.Join(" ", of.Held.Entries.Select(e => PairedNode.TryRead(e.Token, out var key) ? names[key.ToString()] : e.Key).Order(StringComparer.Ordinal)),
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

    private async Task<string> RevokeAsync(Machine on, Machine whom)
    {
        _time.Advance(TimeSpan.FromMinutes(1));
        var key = (await whom.KeyAsync()).Public.ToString();
        var (error, way) = await on.Lan.RevokeAsync((await on.Lan.GrantsAsync(Ct)).Single(g => g.Key == key).Id, Ct);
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
    public async Task TheCardSaysWhomAYesLetsIn()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));

        var alone = await PairAsync(de1, se1);
        await SettleAsync();
        var third = await PairAsync(le1, se1);

        alone.Detail.ShouldNotBeNull().ShouldContain("Allowing makes DE1, this machine and every machine that DE1 is in a fleet with one fleet: each may run any command on the others");
        third.Detail.ShouldNotBeNull().ShouldContain("Allowing makes LE1, this machine, DE1 and every machine that LE1 is in a fleet with one fleet");
        third.Choices[0].Label.ShouldEndWith(": pair with LE1");
    }

    [Fact]
    public async Task OneThatIsTakenOutOnOneMachineIsOutOnAllAndLetsGoOfThemItself()
    {
        var (de1, se1, le1, se2) = (Start("DE1"), Start("SE1"), Start("LE1"), Start("SE2"));
        await PairAsync(de1, se1);
        await PairAsync(le1, se1);
        await PairAsync(se2, se1);
        await SettleAsync();

        (await RevokeAsync(de1, le1)).ShouldBe("LE1 is out of the fleet: it may no longer command this machine, nor this one it, and SE1, SE2 are told the same");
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
    public async Task OneThatWasTakenOutIsToldSoAndNothingItSaysIsRead()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, se1);
        await SettleAsync();
        await RevokeAsync(se1, le1);

        var key = (await le1.KeyAsync()).Public;
        var answer = await se1.Lan.AnswerFleetAsync(key, near: false, () => throw new InvalidOperationException("it was read"), Ct);

        // Only that it is out: not who else is in it, nor where they are.
        answer.Response.ShouldNotBeNull().Members.ShouldHaveSingleItem().ShouldSatisfyAllConditions(m => m.Key.ShouldBe(key.ToString()), m => m.Out.ShouldBe(true), m => m.By.ShouldBe("SE1"));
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

        // SE2 has heard that LE1 is out, and DE1 has not.
        de1.Away = true;
        await RevokeAsync(se1, le1);
        await SettleAsync();
        se2.Away = true;
        de1.Away = false;
        await PairAsync(le1, de1);
        await RoundAsync(se1);
        await SettleAsync();
        (await TiesAsync(de1)).ShouldBe(("LE1 SE1 SE2", "LE1 SE1 SE2"));
        (await TiesAsync(se2)).ShouldBe(("DE1 SE1", "DE1 SE1"));
        se2.Away = false;
        await SettleAsync();

        await ShouldBeOneFleetAsync(de1, se1, le1, se2);
        se2.Told[^1].ShouldBe("LE1 joined the fleet, paired on DE1");
    }

    [Fact]
    public async Task ARemovalThatIsHeardOfAfterANewPairingDoesNotUndoIt()
    {
        var (de1, se1, le1) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(le1, se1);
        await SettleAsync();
        de1.Away = true;
        await RevokeAsync(se1, le1);
        await SettleAsync();
        de1.Away = false;

        await PairAsync(le1, de1);
        // Before DE1 and LE1 have said a word to each other.
        await RoundAsync(se1);
        (await TiesAsync(de1)).ShouldBe(("LE1 SE1", "LE1 SE1"));
        await SettleAsync();

        await ShouldBeOneFleetAsync(de1, se1, le1);
        de1.Told.ShouldNotContain(t => t.Contains("taken out", StringComparison.Ordinal));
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
        card.Summary.ShouldNotBeNull().ShouldStartWith(Replaces + "\nSay yes only when the screen of LE1 shows ");
        card.Choices[0].Consequence.ShouldBe(PutsInPlace);
        CardLint.Consequence(card.Choices[0].Label, PutsInPlace).ShouldBeEmpty();
        // The one that goes is not among those that stay.
        card.Detail.ShouldNotBeNull().ShouldContain("Allowing makes LE1, this machine, DE1 and every machine that LE1 is in a fleet with one fleet");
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

    private const string Replaces = "This one takes the place of the LE1 that is paired here now, which leaves the fleet. That is right when LE1 was set up anew. "
        + "When they are two machines, say no, and give one of them another name first (pilot settings set machine).";

    private const string PutsInPlace = "Puts this LE1 in the place of the one paired before, which leaves the fleet. Each machine of the fleet may command the others.";

    /// <summary>The card a machine's person is asked on when the pairing with <paramref name="with"/> is started there, as <c>pilot connect</c> has its node ask it.</summary>
    private static async Task<CardRow> AskedHereAsync(Machine on, Machine with)
    {
        var key = (await with.KeyAsync()).Public;
        var ticket = on.Lan.AskCode(new CodeQuestion { Name = with.Name, Code = "123456", Key = key.ToString(), TakesPlace = on.Held.IsAnothers(with.Name, key) }).Response.ShouldNotBeNull();
        var card = on.State.Cards(openOnly: true).Single(c => c.Kind == CardKinds.PairCode);
        on.Lan.WithdrawCode(ticket.Id);
        card.Detail.ShouldNotBeNull().ShouldContain("that makes LE1, this machine, SE1 and every machine that LE1 is in a fleet with one fleet");
        return card;
    }

    [Fact]
    public async Task PairedFromHereASecondMachineOfAMembersNameTakesItsPlaceAndThePersonHereIsToldBeforeAndAfter()
    {
        var (de1, se1, first) = (Start("DE1"), Start("SE1"), Start("LE1"));
        await PairAsync(de1, se1);
        await PairAsync(first, se1);
        await SettleAsync();
        // The same machine paired once more takes nobody's place.
        (await AskedHereAsync(de1, first)).ShouldSatisfyAllConditions(c => c.Summary.ShouldBeNull(), c => c.Choices[0].Consequence.ShouldNotBeNull().ShouldStartWith("Makes one fleet of the two"));

        var second = Start("LE1");
        (await AskedHereAsync(de1, second)).ShouldSatisfyAllConditions(c => c.Summary.ShouldBe(Replaces), c => c.Choices[0].Consequence.ShouldBe(PutsInPlace));
        var there = await PairAsync(de1, second);
        await SettleAsync();

        there.Summary.ShouldBeNull("nobody has the name DE1 there");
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

        (await TiesAsync(de1)).ShouldBe(($"LE1@{other.Ip} SE1", $"LE1@{le1.Ip} SE1"));
        de1.State.Cards().Single(c => c.Kind == CardKinds.FleetChanged).Detail.ShouldNotBeNull()
            .ShouldContain("but this machine cannot command it, as another node is called LE1 here: give one of the two another name");

        // Once the other one is forgotten, the name is free.
        de1.Held.Forget("LE1").ShouldBeTrue();
        await SettleAsync();
        (await TiesAsync(de1)).Commands.ShouldBe($"LE1@{le1.Ip} SE1");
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
        FleetMember Told(string key, string name) => new() { Key = key, Name = name, Host = "DE1-HOST", Address = le1.Endpoint, At = _time.GetUtcNow().AddSeconds(1), By = "SE1" };

        await SayAsync(le1, se1, Told(de1Key, "DE9"), Told(le1Key, "DE1"));
        // It says the same of itself, as it may of its own name.
        (await se1.Lan.AnswerFleetAsync((await le1.KeyAsync()).Public, near: false, () => Task.FromResult<FleetWord?>(new FleetWord { Members = [], Called = "DE1" }), Ct)).Success.ShouldBeTrue();

        se1.Held.Entries.Select(e => (e.Name, e.Host, HeldGrants.IsOf(e, de1.KeyAsync().Result.Public))).ShouldBe([("DE1", "DE1-HOST", true), ("LE1", "LE1-HOST", false)]);
        (await se1.Lan.GrantsAsync(Ct)).Select(g => (g.Name, g.Key)).Order().ShouldBe([("DE1", de1Key), ("LE1", le1Key)]);
        se1.Told[lines..].ShouldBe(["LE1 says that it is called DE1, as another machine is here"]);
        // Said once, however often it comes back to it.
        await se1.Lan.AnswerFleetAsync((await le1.KeyAsync()).Public, near: false, () => Task.FromResult<FleetWord?>(new FleetWord { Members = [], Called = "DE1" }), Ct);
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

        await SayAsync(se1, de1, new FleetMember { Key = key.ToString(), Name = "DE1", Address = second.Endpoint, At = _time.GetUtcNow(), By = "SE1" });

        de1.Held.ByName("DE1").ShouldBeNull();
        de1.State.Cards().Single(c => c.Title == "DE1 joined the fleet, paired on SE1").Detail.ShouldNotBeNull().ShouldContain("but this machine cannot command it, as another node is called DE1 here");
        (await de1.Lan.AnswerFleetAsync(key, near: false, () => Task.FromResult<FleetWord?>(new FleetWord { Members = [], Called = "de2" }), Ct)).Success.ShouldBeTrue();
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

        (await TiesAsync(de1)).ShouldBe(("LE1 SE1", "LE1 SE1"));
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
        await RoundAsync(de1);
        await ShouldBeOneFleetAsync(de1, se1, le1);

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
    [InlineData("nonsense", "", "no address")]
    [InlineData("10.0.0.60:47731", "10.0.0.60:47731", "an address")]
    public async Task AnAddressAnotherMachineGivesIsTakenOnlyWhenItCanBeRightHere(string told, string held, string what)
    {
        var (de1, se1) = (Start("DE1"), Start("SE1"));
        await PairAsync(de1, se1);
        await SettleAsync();
        de1.Held.SavePaired("NAS1", "10.0.0.50:47731", PairedTestMachine.PairingWithSomebody());

        await SayAsync(se1, de1, Somebody("LE1") with { Address = told });

        de1.Held.ByName("LE1").ShouldNotBeNull().Address.ShouldBe(held, what);
        de1.Held.ByName("NAS1").ShouldNotBeNull().Address.ShouldBe("10.0.0.50:47731");
    }

    [Fact]
    public async Task WhatCannotBeReadOfAWordIsLeftOutAndTheRestIsTaken()
    {
        var (de1, se1) = (Start("DE1"), Start("SE1"));
        await PairAsync(de1, se1);
        await SettleAsync();

        await SayAsync(se1, de1, Somebody("LE1") with { Key = "p384.nonsense" }, Somebody("two words"), Somebody(new string('x', 61)), Somebody("LE2 123 456"), Somebody("LE1234"), Somebody("LE3") with { By = "on; it" },
            Somebody("LE4") with { At = DateTimeOffset.MaxValue }, Somebody("SE2"));

        de1.Held.Entries.Select(e => e.Name).Order().ShouldBe(["SE1", "SE2"]);
        (await de1.Lan.GrantsAsync(Ct)).Length.ShouldBe(2);
    }

    private static FleetMember Somebody(string name)
    {
        using var key = LanDeviceKey.Create();
        return new FleetMember { Key = key.Public.ToString(), Name = name, Address = "", At = new DateTimeOffset(2026, 12, 24, 9, 30, 0, TimeSpan.Zero), By = "SE1" };
    }

    private static async Task SayAsync(Machine from, Machine to, params FleetMember[] members) =>
        (await to.Lan.AnswerFleetAsync((await from.KeyAsync()).Public, near: false, () => Task.FromResult<FleetWord?>(new FleetWord { Members = members }), Ct)).Success.ShouldBeTrue();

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
    public async Task ANodeReachedOverSshAloneIsInNoFleet()
    {
        var (de1, se1) = (Start("DE1"), Start("SE1"));
        await PairAsync(de1, se1);
        using var ssh = new NodeLan(se1.State, new NodeOptions("/s", se1.Folder, MachinePrefix: "SE1", LanLoopbackOnly: true), _time);

        (await ssh.AnswerFleetAsync((await de1.KeyAsync()).Public, near: true, () => throw new InvalidOperationException("it was read"), Ct)).StatusCode.ShouldBe(409);
        await ssh.TellFleetAsync(new Network(se1, _all), Ct);

        de1.Talks.ShouldBeEmpty();
        (await ssh.GrantsAsync(Ct)).ShouldHaveSingleItem().Fleet.ShouldBeNull();
    }
}

/// <summary>What the book of the fleet does with two words on one machine, and with a file it cannot use.</summary>
public sealed class FleetBookTests : IDisposable
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2t", "fb-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    private string File => FleetBook.FileIn(_folder);

    public void Dispose() => TestDirs.DeleteTree(_folder);

    private static FleetMember Member(string key, int minute, bool isOut = false, string name = "SE1") =>
        new() { Key = key, Name = name, At = new DateTimeOffset(2026, 12, 24, 9, minute, 0, TimeSpan.Zero), By = "DE1", Out = isOut ? true : null };

    [Fact]
    public void TheLaterWordCountsWhateverTheOrderAndTakenOutCountsOverInAtTheSameTime()
    {
        FleetMember[] words = [Member("k", 1), Member("k", 3, isOut: true), Member("k", 2), Member("k", 3)];
        foreach (var order in new int[][] { [0, 1, 2, 3], [3, 2, 1, 0], [1, 3, 0, 2], [3, 1, 2, 0], [2, 0, 3, 1] })
        {
            var book = new FleetBook(Path.Combine(_folder, string.Concat(order) + ".json"));
            foreach (var word in order.Select(i => words[i]).Where(book.IsNews))
            {
                book.Keep(word);
            }
            book.Of("k").ShouldBe(words[1], string.Join(",", order));
            book.IsIn("k").ShouldBeFalse();
        }
    }

    [Fact]
    public void WhatIsKeptIsThereAtTheNextStartAndLeavingKeepsThisMachineOnly()
    {
        var book = new FleetBook(File);
        book.Keep(Member("a", 1) with { Address = "10.0.0.2:47731", Host = "H" });
        book.Keep(Member("b", 2, isOut: true));

        var next = new FleetBook(File);
        next.Of("a").ShouldBe(book.Of("a"));
        next.In.Select(m => m.Key).ShouldBe(["a"]);
        next.All.Count().ShouldBe(2);

        next.LeaveOnly(Member("me", 3, isOut: true));
        new FleetBook(File).All.ShouldHaveSingleItem().Key.ShouldBe("me");
    }

    [Fact]
    public void ADamagedFileCountsAsEmptyAndOneThatCannotBeOpenedIsNotWrittenOver()
    {
        System.IO.File.WriteAllText(File, "{ \"members\": [ {");
        new FleetBook(File).All.ShouldBeEmpty();

        var before = new FleetBook(File);
        before.Keep(Member("a", 1));
        var book = new FleetBook(File);
        using (new FileStream(File, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Should.Throw<IOException>(() => book.Keep(Member("b", 1)));
        }
        book.Keep(Member("b", 1));
        new FleetBook(File).All.Select(m => m.Key).Order().ShouldBe(["a", "b"]);
    }

    [Fact]
    public void AWriteThatFailedIsMadeUpForByTheNext()
    {
        var book = new FleetBook(File);
        // Nothing can be put in the place of a folder that has something in it.
        Directory.CreateDirectory(Path.Combine(File, "in the way"));
        book.All.ShouldBeEmpty();
        book.Keep(Member("a", 1));
        book.IsIn("a").ShouldBeTrue();

        Directory.Delete(File, recursive: true);
        book.Save();

        new FleetBook(File).IsIn("a").ShouldBeTrue();
    }
}
