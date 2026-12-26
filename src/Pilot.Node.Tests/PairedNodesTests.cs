using System.Text.RegularExpressions;
using LAN.Lib;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Whole nodes on one network, each with a data folder and a key of its own, paired as people do it: <c>pilot connect</c> on one of them, and a yes on the card of either. That one pairing goes
/// both ways, and brings a computer in with all that the other is paired with (<see cref="OneFleetTests"/> has the rules of that).
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed partial class PairedNodesTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TimerTime _time = new(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero));
    private readonly Dictionary<string, NodeHarness> _nodes = [];

    public ValueTask InitializeAsync()
    {
        HeldGrants.ForgetNames();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
        HeldGrants.ForgetNames();
        await Task.WhenAll(_nodes.Values.Select(n => n.DisposeAsync().AsTask()));
    }

    private async Task StartAsync(params string[] names)
    {
        var ports = new HashSet<int>();
        while (ports.Count < names.Length)
        {
            ports.Add(PairedTestMachine.FreePort());
        }
        foreach (var node in await Task.WhenAll(names.Zip(ports, (name, port) => NodeHarness.StartAsync(Ct, lanPort: port, machine: name, onTheNetwork: true))))
        {
            _nodes[node.Options.Machine] = node;
        }
    }

    /// <summary>A pilot command on the machine <paramref name="on"/>, whose user's own held grants are beside its node's files.</summary>
    private Task<int> RunAsync(string on, TextWriter output, TextWriter error, bool agent, params string[] args)
    {
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", HeldFileOf(on));
        return Task.Run(() => PilotCommand.InvokeCoreAsync([.. args, "--node-socket", _nodes[on].SocketPath], Path.GetTempPath(), output, error, "cli", bySession: true, console: false, Ct, agent: agent, nodeClock: _time), Ct);
    }

    private string HeldFileOf(string machine) => Path.Combine(_nodes[machine].Options.DataFolder, "client-grants.json");

    private async Task<(int Exit, string Said)> CliAsync(string on, params string[] args)
    {
        var said = new StringWriter();
        return (await RunAsync(on, said, said, agent: false, args).WaitAsync(TimeSpan.FromSeconds(20), Ct), said.ToString());
    }

    private string At(string machine) => $"127.0.0.1:{_nodes[machine].Options.LanPort}";

    private sealed record Pairing(string Said, CardRow There, CardRow Here);

    /// <summary>Pairs <paramref name="on"/> with <paramref name="with"/> from the first, a person typing the code of each on the other; what was said, and the two cards.</summary>
    private async Task<Pairing> PairAsync(string on, string with, bool agent = false)
    {
        var said = new StringWriter();
        var exit = RunAsync(on, said, said, agent, "connect", At(with));
        await Task.WhenAny(exit, _time.WhenWaiting(1));
        var (there, here) = (Card(with, CardKinds.PairAsked), Card(on, CardKinds.PairCode));
        await PairedTestMachine.TypeBothAsync(_nodes[on], _nodes[with]);
        _time.Advance(LanAsk.DefaultInterval);
        (await exit.WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBe(0, said.ToString());
        return new Pairing(said.ToString(), there, here);
    }

    private CardRow Card(string on, string kind) => _nodes[on].State.Cards(openOnly: true).Single(c => c.Kind == kind);

    private string[] HeldOn(string machine) => [.. new HeldGrants(HeldFileOf(machine)).Entries.Select(e => e.Key).Order(StringComparer.Ordinal)];

    private async Task<GrantInfo[]> GrantsOnAsync(string machine) => (await _nodes[machine].Client.GrantsAsync(Ct)).Response.ShouldNotBeNull();

    /// <summary>The machines whose reads and word the node of <paramref name="on"/> takes, of those that it reaches.</summary>
    private string[] InFleetOf(string on) => [.. _nodes[on].App.Services.GetRequiredService<PresenceFleet>().Peers().Where(p => p.InFleet).Select(p => p.Name).Order(StringComparer.Ordinal)];

    /// <summary>What <paramref name="to"/> answers when <paramref name="from"/> tells it, as the keeper of the shared count, which sessions it has. That the sender calls itself one of the fleet does not go over the wire.</summary>
    private Task<CommandResult> SyncAsync(string from, string to) => _nodes[from].App.Services.GetRequiredService<PresenceFleet>().Peers().Single(p => p.Name == to)
        .SendAsync(new CommandRequest { Verb = Verbs.AdmissionSync, Target = Verbs.NodeTarget, Who = from, Args = [from], OfFleet = true }, Ct);

    private async Task ShouldCommandAsync(string from, string to)
    {
        var (exit, said) = await CliAsync(from, "note", $"from {from}", "--node", to);
        exit.ShouldBe(0, said);
        _nodes[to].State.Snapshot().Notes.ShouldContain(n => n.Text == $"from {from}");
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            (DateTime.UtcNow < until).ShouldBeTrue($"the nodes never came to it: {what}");
            await Task.Delay(50, Ct);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnePairingLetsEachOfTheTwoCommandTheOther(bool agent)
    {
        await StartAsync("DE1", "SE1");

        var pairing = await PairAsync("DE1", "SE1", agent);

        pairing.There.Title.ShouldBe("DE1 wants to pair with this machine");
        pairing.Here.Title.ShouldMatch(@"^Pairing with SE1: type \d{3} \d{3} there$");
        pairing.There.Detail.ShouldNotBeNull().ShouldStartWith("It makes DE1, this machine and every machine that DE1 is in a fleet with one fleet");
        pairing.Here.Detail.ShouldNotBeNull().ShouldContain("That makes SE1, this machine and every machine that SE1 is in a fleet with one fleet");
        pairing.There.Choices[0].Label.ShouldBe("Pair with DE1");
        pairing.There.Choices[0].Consequence.ShouldBe(pairing.Here.Choices[0].Consequence);
        pairing.Said.ShouldContain($"paired both ways: commands go to SE1 ({At("SE1")}) with --node SE1");
        pairing.Said.ShouldContain("SE1 commands this machine with --node DE1");
        pairing.Said.ShouldNotContain("did not reach it");
        new HeldGrants(HeldFileOf("SE1")).Entries.ShouldHaveSingleItem().ShouldSatisfyAllConditions(h => h.Name.ShouldBe("DE1"), h => h.Address.ShouldBe(At("DE1")), h => h.Paired.ShouldBeTrue());
        (await GrantsOnAsync("SE1")).ShouldHaveSingleItem().Name.ShouldBe("DE1");
        (await GrantsOnAsync("DE1")).ShouldHaveSingleItem().Name.ShouldBe("SE1");
        await ShouldCommandAsync("DE1", "SE1");
        await ShouldCommandAsync("SE1", "DE1");
        _nodes["SE1"].State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldStartWith("DE1/");
    }

    [Fact]
    public async Task WhoeverPairsASecondMachineOfANameIsToldOnTheirCardWhatBecomesOfTheFirst()
    {
        await StartAsync("DE1", "SE1");
        // The first is commanded from here, and in no fleet.
        new HeldGrants(HeldFileOf("DE1")).SavePaired("SE1", "192.168.1.20:47731", PairedTestMachine.PairingWithSomebody());

        var pairing = await PairAsync("DE1", "SE1");

        pairing.Here.Pairing.ShouldNotBeNull().Warning.ShouldNotBeNull().ShouldStartWith("This one takes the place of the SE1 that is paired here now, which this machine then commands no more.");
        pairing.There.Pairing.ShouldNotBeNull().Warning.ShouldBeNull("nobody has the name DE1 there");
        await ShouldCommandAsync("DE1", "SE1");
    }

    [Fact]
    public async Task AThirdOnePairedWithOneOfTheTwoCommandsBothAndForgottenOnOneIsOutOnBoth()
    {
        await StartAsync("DE1", "SE1", "LE1");
        await PairAsync("DE1", "SE1");

        await PairAsync("LE1", "SE1");

        await UntilAsync(() => Task.FromResult(HeldOn("DE1").Length == 2 && HeldOn("LE1").Length == 2), "DE1 and LE1 hear of each other");
        await ShouldCommandAsync("DE1", "LE1");
        await ShouldCommandAsync("LE1", "DE1");
        await UntilAsync(() => Task.FromResult(InFleetOf("DE1") is ["LE1", "SE1"]), "DE1 has both in its fleet");
        (await SyncAsync("SE1", "DE1")).Ok.ShouldBeTrue("the two keep one count");
        var (_, list) = await CliAsync("DE1", "grants");
        // LE1 is in through SE1 alone, so it would go with it, which the list says before anybody takes SE1 out.
        list.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => line[(line.IndexOf("  ", StringComparison.Ordinal) + 2)..]).Select(line => (line[..3], line[(line.IndexOf(':') + 5)..]))
            .ShouldBe([("SE1", "in the fleet, paired on DE1, encrypted; LE1 came in through it and goes with it"), ("LE1", "in the fleet, paired on SE1, encrypted")], ignoreOrder: true);

        // As the windows' Forget and pilot grants revoke do.
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", HeldFileOf("DE1"));
        (await NodeTargets.ForgetAsync("LE1", _nodes["DE1"].Client, "gui", Ct))
            .ShouldBe((true, "LE1 is out of the fleet: it may no longer command this machine, nor this one it. SE1 knows"));

        HeldOn("DE1").ShouldBe(["SE1"]);
        InFleetOf("DE1").ShouldBe(["SE1"]);
        await UntilAsync(async () => HeldOn("SE1") is ["DE1"] && (await GrantsOnAsync("SE1")).Length == 1, "SE1 hears that LE1 is out");
        // It asks every minute, as it does when its network is back.
        _nodes["LE1"].App.Services.GetRequiredService<NodeLan>().TellFleetSoon();
        await UntilAsync(async () => HeldOn("LE1").Length == 0 && (await GrantsOnAsync("LE1")).Length == 0, "LE1 hears that it is out");
        await UntilAsync(() => Task.FromResult(_nodes["LE1"].State.Cards().Any(c => c.Kind == CardKinds.FleetChanged && c.Title == "This machine was taken out of the fleet on DE1")), "LE1 says so on a line");
        await ShouldCommandAsync("SE1", "DE1");
    }

    [Fact]
    public async Task ANodeThatIsNotOnTheNetworkCommandsAndIsNotCommandedAndForgettingIsItsOwnAffair()
    {
        await StartAsync("SE1");
        _nodes["DE1"] = await NodeHarness.StartAsync(Ct, machine: "DE1");

        var pairing = await PairAsync("DE1", "SE1");

        pairing.Said.ShouldContain("paired: commands go to SE1");
        pairing.Said.ShouldContain("One way only: this machine's own node is not on the network (pilot settings set lan on)");
        pairing.There.Title.ShouldBe("DE1 wants to pair with this machine");
        await ShouldCommandAsync("DE1", "SE1");
        (await SyncAsync("DE1", "SE1")).Error.ShouldNotBeNull().ShouldStartWith("only the machines of a fleet share the count");
        HeldOn("SE1").ShouldBeEmpty();
        (await GrantsOnAsync("SE1")).ShouldHaveSingleItem().Fleet.ShouldBeNull();
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", HeldFileOf("DE1"));
        // Only the node knows whether it is in the fleet, and so what forgetting it takes.
        using (var nobody = new NodeClient(Path.Combine(Path.GetTempPath(), "p2t", "none.sock")))
        {
            (await NodeTargets.ForgetAsync("SE1", nobody, "gui", Ct)).ShouldBe((false,
                "SE1 is held as before: this machine's node does not answer, which knows whether SE1 is in the fleet and takes it out of it. Start it, then try again"));
        }
        HeldOn("DE1").ShouldBe(["SE1"]);
        (await NodeTargets.ForgetAsync("SE1", _nodes["DE1"].Client, "gui", Ct)).ShouldBe((true, "forgot SE1"));
        HeldOn("DE1").ShouldBeEmpty();
    }

    /// <summary>What a machine has this one go on with by itself would outlast it.</summary>
    [Fact]
    public async Task WhatAMachineHadGoingHereEndsWithItAndALineSaysWhat()
    {
        _nodes["SE1"] = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1", onTheNetwork: true, watchtower: true);
        await StartAsync("DE1");
        await PairAsync("DE1", "SE1");
        var (exit, said) = await CliAsync("DE1", "schedule", "1h", "look at the disk", "--node", "SE1");
        exit.ShouldBe(0, said);
        (await CliAsync("SE1", "schedule", "2h", "its own")).Exit.ShouldBe(0);
        var schedules = _nodes["SE1"].App.Services.GetRequiredService<StandingJobs>();
        var key = (await GrantsOnAsync("SE1")).ShouldHaveSingleItem().Key;
        schedules.Standing().Select(j => (j.Text, j.Machine)).ShouldBe([("look at the disk", key), ("its own", null)]);

        (exit, said) = await CliAsync("SE1", "grants", "revoke", (await GrantsOnAsync("SE1"))[0].Id);
        exit.ShouldBe(0, said);

        schedules.Standing().ShouldHaveSingleItem().Text.ShouldBe("its own");
        var line = _nodes["SE1"].State.Cards().Single(c => c.Kind == CardKinds.MachineWorkEnded);
        (line.Bin, line.Title).ShouldBe((CardBin.Handled, "What DE1 had going here was stopped"));
        line.Detail.ShouldBe("DE1 may not command this machine any more, so schedule sj1, which it had asked for, ended. Start again what you still want (pilot run, pilot schedule).");
    }

    [Fact]
    public async Task TwoMachinesOfOneNameAreNotPairedAndToldWhy()
    {
        await StartAsync("SE1");
        _nodes["the other SE1"] = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1", onTheNetwork: true);

        var (exit, said) = await CliAsync("the other SE1", "connect", At("SE1"));

        exit.ShouldBe(1);
        said.ShouldContain($"refused: the node at {At("SE1")} is called SE1, as this one is: when it is another machine, give one of the two another name (pilot settings set machine) and ask again");
        _nodes["SE1"].State.Cards(openOnly: true).ShouldBeEmpty();
        HeldOn("the other SE1").ShouldBeEmpty();
    }
}
