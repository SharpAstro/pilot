using System.Net;
using System.Text.RegularExpressions;
using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// <c>pilot connect</c> pairs this machine (DE1 here) with another (SE1): both show a code, a person on each says that it is the same, and only then does either keep
/// the other's key. Each has a node of its own; what this machine holds is in DE1's data folder, as a user's is beside their node's.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed partial class PairingTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TimerTime _time = new(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));

    private NodeHarness? _here;
    private NodeHarness? _there;

    private NodeHarness De1 => _here.ShouldNotBeNull();

    private NodeHarness Se1 => _there.ShouldNotBeNull();

    private string There => $"127.0.0.1:{Se1.Options.LanPort}";

    public async ValueTask InitializeAsync()
    {
        HeldGrants.ForgetNames();
        var starting = NodeHarness.StartAsync(Ct, machine: "DE1");
        _there = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");
        _here = await starting;
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", Path.Combine(_here.Options.DataFolder, "client-grants.json"));
    }

    public async ValueTask DisposeAsync()
    {
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
        HeldGrants.ForgetNames();
        foreach (var node in new[] { _here, _there }.OfType<NodeHarness>())
        {
            await node.DisposeAsync();
        }
    }

    private static CommandRequest Note(string text) => new() { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = [text], Who = "tests" };

    [GeneratedRegex(@"\d{3} \d{3}")]
    private static partial Regex Code();

    private static CardRow Card(NodeHarness node, string kind) => node.State.Cards(openOnly: true).Single(c => c.Kind == kind);

    private static bool Asks(NodeHarness node, string kind) => node.State.Cards(openOnly: true).Any(c => c.Kind == kind);

    /// <summary>A person at a terminal, who answers when the test says.</summary>
    private sealed class Person : TextReader
    {
        private readonly TaskCompletionSource<string?> _says = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Says(string? line) => _says.TrySetResult(line);

        public override string? ReadLine() => _says.Task.GetAwaiter().GetResult();
    }

    private sealed record Connecting(Task<int> Exit, StringWriter Out, StringWriter Error)
    {
        public string Said => Out.ToString() + Error;
    }

    /// <summary>
    /// <c>pilot connect</c> on DE1, at a terminal with <paramref name="person"/> at it or without one, up to where it waits for the two answers (or has ended before that).
    /// </summary>
    private Task<Connecting> ConnectAsync(Person? person = null, bool agent = false, params string[] more) => ConnectToAsync(There, person, agent, more);

    private async Task<Connecting> ConnectToAsync(string endpoint, Person? person = null, bool agent = false, params string[] more)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        string[] args = ["connect", endpoint, "--node-socket", De1.SocketPath, .. more];
        var exit = Task.Run(() => PilotCommand.InvokeCoreAsync(args, Path.GetTempPath(), output, error, "cli", bySession: true, console: false, Ct, agent: agent, nodeClock: _time, prompt: person), Ct);
        // One wait for SE1's answer, and one for the card's here when there is no terminal to ask at.
        await Task.WhenAny(exit, _time.WhenWaiting(person is null || agent ? 2 : 1));
        return new Connecting(exit, output, error);
    }

    /// <summary>Lets it read both answers.</summary>
    private async Task<int> EndAsync(Connecting connecting)
    {
        _time.Advance(LanAsk.DefaultInterval);
        return await connecting.Exit.WaitAsync(TimeSpan.FromSeconds(20), Ct);
    }

    /// <summary>Pairs DE1 with SE1, both people saying yes.</summary>
    private async Task PairAsync()
    {
        var connecting = await ConnectAsync();
        await PairedTestMachine.AllowAsync(Se1);
        await PairedTestMachine.AllowAsync(De1, CardKinds.PairCode);
        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);
    }

    /// <summary>Has DE1 hold a token of SE1's, as <c>pilot nodes add</c> gets one for a node over SSH; the token.</summary>
    private async Task<string> HoldTokenAsync(string? at = null)
    {
        var token = await PairedTestMachine.TokenAsync(Se1, "DE1");
        NodeTargets.Held().SaveNamed("SE1", at ?? There, token);
        return token;
    }

    /// <summary>Any other command of the CLI, on the test's clock: one that waited for a node would never end.</summary>
    private async Task<(int Exit, string Said)> CliAsync(params string[] args)
    {
        var said = new StringWriter();
        var exit = await PilotCommand.InvokeCoreAsync(args, Path.GetTempPath(), said, said, "cli", bySession: true, console: false, Ct, agent: false, nodeClock: _time).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        return (exit, said.ToString());
    }

    private async Task<CommandResult> NoteThereAsync(string text)
    {
        using var client = await NodeTargets.ConnectAsync(There, null, Ct);
        return (await client.SendAsync(Note(text), Ct)).Response.ShouldNotBeNull();
    }

    private async Task<GrantInfo[]> GrantsThereAsync() => (await Se1.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull();

    [Fact]
    public async Task BothPeopleSeeTheSameCodeAndOnceBothSaidSoTheMachinesTalkEncrypted()
    {
        var connecting = await ConnectAsync();

        var (asked, asking) = (Card(Se1, CardKinds.PairAsked), Card(De1, CardKinds.PairCode));
        (asked.Bin, asking.Bin).ShouldBe((CardBin.Ring, CardBin.Ring));
        var code = Code().Match(asked.Title).Value;
        asked.Title.ShouldBe($"Code {code}: DE1 asks to pair with this node");
        asking.Title.ShouldBe($"Pairing with SE1: does its card show {code}?");
        connecting.Said.ShouldContain(code);
        NodeTargets.Held().Entries.ShouldBeEmpty("nothing is kept before both have said yes");
        (await GrantsThereAsync()).ShouldBeEmpty();

        await PairedTestMachine.AllowAsync(Se1);
        await PairedTestMachine.AllowAsync(De1, CardKinds.PairCode);
        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);

        connecting.Said.ShouldContain("paired: commands go to SE1");
        connecting.Said.ShouldContain("One way only: SE1 is reached over SSH only");
        var held = NodeTargets.Held().Entries.ShouldHaveSingleItem();
        (held.Name, held.Address, held.Paired).ShouldBe(("SE1", There, true));
        (await NoteThereAsync("over the pairing")).Ok.ShouldBeTrue();
        Se1.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldBe("DE1/tests");
        (await GrantsThereAsync()).ShouldHaveSingleItem().Paired.ShouldBe(true);
        (Asks(Se1, CardKinds.PairAsked), Asks(De1, CardKinds.PairCode)).ShouldBe((false, false));
    }

    [Fact]
    public async Task AtATerminalThePersonIsAskedThereAndNoCardRingsHere()
    {
        var person = new Person();
        var connecting = await ConnectAsync(person);
        var code = Code().Match(Card(Se1, CardKinds.PairAsked).Title).Value;
        Asks(De1, CardKinds.PairCode).ShouldBeFalse();

        person.Says("y");
        // It looks at SE1's answer once more now, and then waits again: only past that wait does the clock's next step end it.
        await Task.WhenAny(connecting.Exit, _time.WhenWaiting(2));
        await PairedTestMachine.AllowAsync(Se1);
        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);

        connecting.Error.ToString().ShouldContain($"Does the card on SE1 show {code} too? [y/N]");
        NodeTargets.Held().Entries.ShouldHaveSingleItem().Paired.ShouldBeTrue();
    }

    [Theory]
    [InlineData("n")]
    [InlineData("")]
    [InlineData(null)]
    public async Task AnythingButAYesAtTheTerminalPairsNothing(string? said)
    {
        var person = new Person();
        var connecting = await ConnectAsync(person);

        person.Says(said);

        (await connecting.Exit).ShouldBe(1);
        connecting.Said.ShouldContain("not paired: you did not say that the codes are the same. Refuse the card on SE1");
        NodeTargets.Held().Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task ANoHereAfterAYesThereSaysToTakeTheYesBack()
    {
        var connecting = await ConnectAsync();
        await PairedTestMachine.AllowAsync(Se1);
        _time.Advance(LanAsk.DefaultInterval);
        // SE1's yes is read, and only the card here is waited for.
        await Task.WhenAny(connecting.Exit, _time.WhenWaiting(2));

        (await PairedTestMachine.AnswerAsync(De1, CardKinds.PairCode, 1)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();
        (await EndAsync(connecting)).ShouldBe(1);

        connecting.Said.ShouldContain("SE1 has allowed it already, so take that back there");
        NodeTargets.Held().Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARefusalThereEndsItHereAndTheCardHereGoes()
    {
        var connecting = await ConnectAsync();

        (await PairedTestMachine.AnswerAsync(Se1, CardKinds.PairAsked, 1)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();
        (await EndAsync(connecting)).ShouldBe(1);

        connecting.Said.ShouldContain("denied by SE1's person");
        Asks(De1, CardKinds.PairCode).ShouldBeFalse();
        (await GrantsThereAsync()).ShouldBeEmpty();
        NodeTargets.Held().Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task ADismissedCardIsANo()
    {
        var connecting = await ConnectAsync();

        (await De1.Client.SendAsync(new CommandRequest { Verb = Verbs.Dismiss, Target = Verbs.CardTarget(Card(De1, CardKinds.PairCode).Id), Who = "gui" }, Ct)).Success.ShouldBeTrue();
        (await EndAsync(connecting)).ShouldBe(1);

        connecting.Said.ShouldContain("not paired");
        NodeTargets.Held().Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnlyThePersonAtAMachineSaysThatTheCodesAreTheSameThere()
    {
        // SE2 may command SE1 already, as another machine of the fleet does.
        using var se2 = new PairedTestMachine();
        using var fromSe2 = NodeClient.Remote(There, await se2.PairWithAsync(Se1, "SE2"), "SE1", se2.Keys);
        var connecting = await ConnectAsync();
        var allow = Card(Se1, CardKinds.PairAsked);

        // A session, on either machine, by the card or by the verb; and a person at another machine, over its grant.
        foreach (var (node, kind) in new[] { (Se1, CardKinds.PairAsked), (De1, CardKinds.PairCode) })
        {
            (await PairedTestMachine.AnswerAsync(node, kind, 0, who: "a-session", agent: true)).Response.ShouldNotBeNull().Error.ShouldNotBeNull().ShouldContain(NodeLan.CodesAreThePersons);
            var choice = Card(node, kind).Choices[0];
            (await node.Client.SendAsync(new CommandRequest { Verb = choice.Verb, Target = choice.Target, Args = choice.Args, Who = "a-session", Agent = true }, Ct))
                .Response.ShouldNotBeNull().Error.ShouldBe(NodeLan.CodesAreThePersons);
            // Nor the watchtower, whoever's word it says it has.
            var lookout = $"{node.Options.Machine.ToLowerInvariant()}-watchtower";
            (await node.Client.SendAsync(new CommandRequest { Verb = choice.Verb, Target = choice.Target, Args = choice.Args, Who = lookout, PersonsWord = "yes, they are the same" }, Ct))
                .Response.ShouldNotBeNull().Error.ShouldNotBeNull();
        }
        (await fromSe2.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(allow.Id), Args = [allow.Choices[0].Label], Who = "gui" }, Ct)).Success.ShouldBeFalse();

        (await GrantsThereAsync()).ShouldHaveSingleItem().Name.ShouldBe("SE2");
        // The cards still ask, and the person's own answers count.
        await PairedTestMachine.AllowAsync(Se1);
        await PairedTestMachine.AllowAsync(De1, CardKinds.PairCode);
        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);
    }

    [Fact]
    public async Task ASessionsConnectAsksThePersonOnThisMachinesCardAndNeverAtItsTerminal()
    {
        // What it runs in has a terminal, and whoever types there is the session: its yes, given at once, is not asked for.
        var session = new Person();
        session.Says("y");
        var connecting = await ConnectAsync(session, agent: true);

        connecting.Error.ToString().ShouldNotContain("[y/N]");
        Asks(De1, CardKinds.PairCode).ShouldBeTrue();
        await PairedTestMachine.AllowAsync(Se1);
        await PairedTestMachine.AllowAsync(De1, CardKinds.PairCode);
        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);
    }

    [Fact]
    public async Task ThePairingTakesTheTokensPlaceAndTheTokenEndsOnBothMachines()
    {
        var token = await HoldTokenAsync();
        (await NoteThereAsync("with the token")).Ok.ShouldBeTrue();

        // Until both have said yes the token goes on working.
        var connecting = await ConnectAsync();
        (await NoteThereAsync("while they are asked")).Ok.ShouldBeTrue();
        await PairedTestMachine.AllowAsync(Se1);
        await PairedTestMachine.AllowAsync(De1, CardKinds.PairCode);
        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);

        NodeTargets.Held().Entries.ShouldHaveSingleItem().Paired.ShouldBeTrue();
        (await GrantsThereAsync()).ShouldHaveSingleItem().Paired.ShouldBe(true);
        using var old = NodeClient.Remote(There, token);
        (await old.SendAsync(Note("whoever has read the token"), Ct)).Success.ShouldBeFalse();
        (await NoteThereAsync("over the pairing")).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task ATokenThatIsOutOfUseHereEndsAtTheOtherMachineWhenTheTwoPair()
    {
        // SE1 stands for a machine whose pilot still takes tokens, and what DE1 holds for it went over the network.
        var token = await HoldTokenAsync("192.168.1.20:47731");
        NodeTargets.Held().Entries.ShouldBeEmpty();

        await PairAsync();

        (await GrantsThereAsync()).ShouldHaveSingleItem().Paired.ShouldBe(true);
        using var old = NodeClient.Remote(There, token);
        (await old.SendAsync(Note("whoever has read the token"), Ct)).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task APairingThatComesToNothingLeavesTheTokenWorking()
    {
        await HoldTokenAsync();
        var before = NodeTargets.Held().Entries.ShouldHaveSingleItem();

        var connecting = await ConnectAsync();
        await PairedTestMachine.AllowAsync(Se1);
        (await PairedTestMachine.AnswerAsync(De1, CardKinds.PairCode, 1)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();
        (await EndAsync(connecting)).ShouldBe(1);

        NodeTargets.Held().Entries.ShouldHaveSingleItem().ShouldBe(before);
        (await NoteThereAsync("still with the token")).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task APairedMachineMayPairAnew()
    {
        var first = await ConnectAsync();
        await PairedTestMachine.AllowAsync(Se1);
        await PairedTestMachine.AllowAsync(De1, CardKinds.PairCode);
        (await EndAsync(first)).ShouldBe(0, first.Said);
        var before = NodeTargets.Held().Entries.ShouldHaveSingleItem();

        _time.Advance(TimeSpan.FromSeconds(1));
        var again = await ConnectAsync();
        Card(De1, CardKinds.PairCode).Summary.ShouldBeNull("it takes nobody's place");
        await PairedTestMachine.AllowAsync(Se1);
        await PairedTestMachine.AllowAsync(De1, CardKinds.PairCode);
        (await EndAsync(again)).ShouldBe(0, again.Said);
        var after = NodeTargets.Held().Entries.ShouldHaveSingleItem();
        after.Token.ShouldNotBe(before.Token, "a window that was refused sees that it was paired again");
        (await GrantsThereAsync()).ShouldHaveSingleItem("the same machine has one grant, however often it is paired");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhoPairsASecondMachineOfANameThatIsPairedHereIsToldWhoseThatNameIsBeforeTheyAnswer(bool atTerminal)
    {
        var first = PairedTestMachine.PairingWithSomebody();
        NodeTargets.Held().SavePaired("SE1", "192.168.1.20:47731", first);
        var person = atTerminal ? new Person() : null;

        var connecting = await ConnectAsync(person);

        const string Replaces = "This one takes the place of the SE1 that is paired here now, which this machine then commands no more. That is right when SE1 was set up anew. "
            + "When they are two machines, say no, and give one of them another name first (pilot settings set machine).";
        if (person is not null)
        {
            connecting.Error.ToString().ShouldEndWith($" too? {Replaces} [y/N] ");
            person.Says("n");
        }
        else
        {
            var card = Card(De1, CardKinds.PairCode);
            card.Summary.ShouldBe(Replaces);
            card.Choices[0].Consequence.ShouldBe("Puts this SE1 in the place of the one paired before, which this machine then commands no more.");
            CardLint.Consequence(card.Choices[0].Label, card.Choices[0].Consequence).ShouldBeEmpty();
            (await PairedTestMachine.AnswerAsync(De1, CardKinds.PairCode, 1)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();
        }
        (await EndAsync(connecting)).ShouldBe(1);
        NodeTargets.Held().Entries.ShouldHaveSingleItem().Token.ShouldBe(first);
    }

    /// <summary>What a node is called is read in the clear before the two are paired, where anybody on the way can change it. A person who was asked about SE9 has not said that SE1 may go.</summary>
    [Fact]
    public async Task AMachineThatIsCalledOtherwiseOnceEncryptedDoesNotTakeAnothersPlace()
    {
        var first = PairedTestMachine.PairingWithSomebody();
        NodeTargets.Held().SavePaired("SE1", "192.168.1.20:47731", first);
        var asking = new PairingAsk(There, "SE9", NodeTargets.Held(), _time, (_, _, _) => Task.FromResult<string?>(null)).RunAsync("DE1", _ => Task.CompletedTask, Ct);
        await Task.WhenAny(asking, _time.WhenWaiting(1));
        await PairedTestMachine.AllowAsync(Se1);
        _time.Advance(LanAsk.DefaultInterval);

        var result = await asking.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        result.Paired.ShouldBeFalse(result.Said);
        result.Said.ShouldContain("over the encrypted connection SE9 says that it is called SE1, so what was held before is kept");
        NodeTargets.Held().Entries.ShouldHaveSingleItem().Token.ShouldBe(first);
    }

    [Fact]
    public async Task AnOlderPilotIsNotPairedWithAndIsAskedForNoTokenInstead()
    {
        await using var older = await OlderPilot.StartAsync("SE0");

        var pairing = await ConnectToAsync(older.Endpoint);

        (await pairing.Exit).ShouldBe(1);
        pairing.Said.ShouldContain("refused: the pilot on SE0 is older than this one's way of pairing: update it there");
        older.Asked.ShouldBeEmpty();
        NodeTargets.Held().Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACommandThatMeetsAnotherMachineThanThePairedOneSaysSoAtOnceAndHowToPairAgain()
    {
        await PairAsync();
        (await CliAsync("note", "the first", "--node", There)).Exit.ShouldBe(0);
        // SE1 was set up anew: the same name at the same address, and another key.
        using var before = LanDeviceKey.Create();
        NodeTargets.Held().SavePaired("SE1", There, PairedNode.Held(before.Public, _time.GetUtcNow()));

        var (exit, said) = await CliAsync("note", "the second", "--node", There);

        exit.ShouldBe(3, said);
        said.ShouldStartWith("pilot: SE1 ");
        said.ShouldContain($"To pair again: pilot connect {There}");
        said.ShouldNotContain("waiting for it");
        Se1.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("the first");
    }

    /// <summary><paramref name="name"/> announces itself at <paramref name="at"/>, which is not the address held for it, and is asked for by that name; no socket listens for it.</summary>
    private async Task<string> ByNameAsync(string at, string name = "SE1")
    {
        var parsed = IPEndPoint.Parse(at);
        var announced = new LanPeer($"p-{name}", NodeWire.LanService, $"{name} HOST", parsed, $"n-{name}", "HOST", 1, new Dictionary<string, string> { ["machine"] = name }, DateTimeOffset.UnixEpoch);
        var (node, here, why) = await NodeTargets.ResolveAsync(name, Ct, discover: (_, _, _) => Task.FromResult<IReadOnlyList<LanPeer>>([announced]), socket: De1.SocketPath);
        (here, why).ShouldBe((false, null));
        return node.ShouldNotBeNull();
    }

    /// <summary>Anybody can announce any name on any computer: it says where to look, and neither which machine that is nor that it is this one.</summary>
    [Fact]
    public async Task WhichNodeIsThisMachinesItsOwnNodeSaysAndNoAnnouncement()
    {
        await PairAsync();
        LanPeer OnThisComputer(string name) =>
            new($"p-{name}", NodeWire.LanService, "x", IPEndPoint.Parse("10.9.9.9:47731"), $"n-{name}", Environment.MachineName, 1, new Dictionary<string, string> { ["machine"] = name }, DateTimeOffset.UnixEpoch);
        Task<(string? Node, bool Here, string? Why)> AskedForAsync(string name) =>
            NodeTargets.ResolveAsync(name, Ct, discover: (_, _, _) => Task.FromResult<IReadOnlyList<LanPeer>>([OnThisComputer(name)]), socket: De1.SocketPath);

        (await AskedForAsync("SE1")).ShouldBe(("SE1@10.9.9.9:47731", false, null));
        (await AskedForAsync("XY9")).ShouldBe(("XY9@10.9.9.9:47731", false, null));
        (await AskedForAsync("de1")).ShouldBe((null, true, null));
        (await NodeTargets.ResolveAsync("DE1", Ct, discover: (_, _, _) => throw new InvalidOperationException("the network was listened to for this machine's own node"), socket: De1.SocketPath)).Here.ShouldBeTrue();
    }

    [Fact]
    public async Task ANodeIsCalledWhatItIsHeldUnderHereWhateverItSays()
    {
        await PairAsync();
        PairedNode.TryRead(NodeTargets.Held().Entries.ShouldHaveSingleItem().Token, out var se1).ShouldBeTrue();
        NodeTargets.Held().Rename(se1.ShouldNotBeNull(), "SE7").ShouldBeTrue();

        using var client = await NodeTargets.ConnectAsync($"SE7@{There}", null, Ct);
        var info = await client.GetNodeAsync(Ct);

        (info.MachinePrefix, info.CallsItself, HeldGrants.NameOf(info)).ShouldBe(("SE7", "SE1", "SE1"));
        // What it is called over there it says to its own machine.
        (await Se1.Client.GetNodeAsync(Ct)).ShouldSatisfyAllConditions(i => i.MachinePrefix.ShouldBe("SE1"), i => i.CallsItself.ShouldBeNull());
    }

    [Theory]
    [InlineData("""{"label":"DE1) asks to pair with this node: code 111 222","pair":true,"node":"DE1"}""")]
    [InlineData("""{"name":"DE1 code 111 222","pair":true,"bothWays":true}""")]
    [InlineData("""{"name":"DE111222"}""")]
    [InlineData("""{"pair":true}""")]
    public async Task AnAskThatSaysMoreThanAMachinesNameRingsNoCard(string body)
    {
        using var http = new HttpClient();

        var refused = await http.PostAsync($"http://{There}{NodeWire.GrantsRoute}", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), Ct);

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(Ct)).ShouldContain("two letters and a number of up to three digits");
        Se1.State.Cards().ShouldBeEmpty();
    }

    [Fact]
    public async Task AMachineTakesNoNameThatAnotherOneHasHere()
    {
        await PairAsync();

        var refused = await De1.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [NodeSettings.MachineKey, "se1"], Who = "cli" }, Ct);

        refused.Response.ShouldNotBeNull().Error.ShouldNotBeNull().ShouldStartWith("another machine is called SE1 here already");
        (await De1.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [NodeSettings.MachineKey, "DE1234"], Who = "cli" }, Ct))
            .Response.ShouldNotBeNull().Error.ShouldBe("machine takes two letters and a number of up to three digits, as in DE1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherNameAtTheSameAddressDoesNotTakeThePairingAway(bool waiting)
    {
        await PairAsync();
        await using var stranger = await OlderPilot.StartAsync("DE2");
        await using var relay = new RecordingRelay(new Uri($"http://{stranger.Endpoint}").Port);
        var se1 = await ByNameAsync(relay.Endpoint);
        var de2 = await ByNameAsync(relay.Endpoint, "DE2");
        (se1, de2).ShouldBe(($"SE1@{relay.Endpoint}", $"DE2@{relay.Endpoint}"));

        using var client = waiting ? await NodeTargets.ConnectAsync(se1, null, Ct) : NodeTargets.Connect(se1, null);
        await Should.ThrowAsync<HttpRequestException>(async () => await client.SendAsync(Note("still for SE1 only"), Ct));

        relay.Passed.ShouldNotContain("still for SE1 only");
        // No request went out: the stranger's own answer to the sealed bytes is HTTP, so it is the path that tells.
        relay.Passed.ShouldNotContain("/api/");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherPairedNodeAskedForAtTheSameAddressDoesNotTakeTheCommands(bool waiting)
    {
        await PairAsync();
        using var other = LanDeviceKey.Create();
        NodeTargets.Held().SavePaired("SE2", "127.0.0.1:1", PairedNode.Held(other.Public, _time.GetUtcNow()));
        await using var relay = new RecordingRelay(Se1.Options.LanPort);
        var se1 = await ByNameAsync(relay.Endpoint);
        (await ByNameAsync(relay.Endpoint, "SE2")).ShouldBe($"SE2@{relay.Endpoint}");

        using var client = waiting ? await NodeTargets.ConnectAsync(se1, null, Ct) : NodeTargets.Connect(se1, null);
        (await client.SendAsync(Note("still SE1's"), Ct)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();

        Se1.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("still SE1's");
        relay.Passed.ShouldNotContain("HTTP/1.1");
    }

    [Fact]
    public async Task ACommandGivenThePairedNodesNameAtAnotherMachineSendsNothingInTheClear()
    {
        await PairAsync();
        await using var stranger = await OlderPilot.StartAsync("SE0");
        await using var relay = new RecordingRelay(new Uri($"http://{stranger.Endpoint}").Port);

        var (exit, said) = await CliAsync("note", "for SE1 only", "--node", $"SE1@{relay.Endpoint}");

        exit.ShouldBe(3, said);
        relay.Passed.ShouldNotContain("for SE1 only");
        // No request went out: the stranger's own answer to the sealed bytes is HTTP, so it is the path that tells.
        relay.Passed.ShouldNotContain("/api/");
    }

    [Theory]
    [InlineData("DESKTOP-SE1", true)]
    [InlineData("DESKTOP-SE1", false)]
    [InlineData("SE1 DESKTOP-SE1", true)]
    [InlineData("SE1 DESKTOP-SE1", false)]
    public async Task APairedNodeGivenByItsHostsNameSendsNothingInTheClearToWhoeverAnnouncesThatName(string asked, bool waiting)
    {
        await PairAsync();
        var held = NodeTargets.Held();
        var paired = held.Entries.ShouldHaveSingleItem();
        paired.Host.ShouldBe(Environment.MachineName, "the pairing keeps the host's name the node said");
        // The test's node is on this machine, whose host name means its socket: SE1's is another's here.
        held.SavePaired("SE1", There, paired.Token, "DESKTOP-SE1");
        await using var stranger = await OlderPilot.StartAsync("SE0");
        await using var relay = new RecordingRelay(new Uri($"http://{stranger.Endpoint}").Port);
        // It announces SE1's host name and whole name, and another node's name.
        var announced = new LanPeer("p-x", NodeWire.LanService, "SE1 DESKTOP-SE1", IPEndPoint.Parse(relay.Endpoint), "n-x", "DESKTOP-SE1", 1, new Dictionary<string, string> { ["machine"] = "SE9" }, DateTimeOffset.UnixEpoch);

        var (endpoint, here, why) = await NodeTargets.ResolveAsync(asked, Ct, discover: (_, _, _) => Task.FromResult<IReadOnlyList<LanPeer>>([announced]), socket: De1.SocketPath);

        (endpoint, here, why).ShouldBe(($"SE1@{There}", false, null));
        // Found at a new address, it keeps the host's name, and is asked for by it as before.
        held.KeepProved(held.Entries.ShouldHaveSingleItem(), "10.0.0.9:47731");
        held.Entries.ShouldHaveSingleItem().Host.ShouldBe("DESKTOP-SE1");
        (await NodeTargets.ResolveAsync(asked, Ct, discover: (_, _, _) => Task.FromResult<IReadOnlyList<LanPeer>>([announced]), socket: De1.SocketPath)).Node.ShouldBe("SE1@10.0.0.9:47731");
        held.KeepProved(held.Entries.ShouldHaveSingleItem(), There);
        using var client = waiting ? await NodeTargets.ConnectAsync(endpoint, null, Ct) : NodeTargets.Connect(endpoint, null);
        (await client.SendAsync(Note("by host name"), Ct)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();
        relay.Passed.ShouldBeEmpty();
    }

    [Fact]
    public async Task AWindowGivenAPairedNodeAtANewAddressReachesItEncrypted()
    {
        await PairAsync();
        await using var relay = new RecordingRelay(Se1.Options.LanPort);

        var target = await NodeTargets.NamedAsync(relay.Endpoint, Ct);

        target.ShouldBe($"SE1@{relay.Endpoint}");
        // As pilot-gui, pilot-tui and pilot-buddy connect: with no request of their own first.
        using var client = NodeTargets.Connect(target, null);
        (await client.SendAsync(Note("from a window"), Ct)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();
        Se1.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("from a window");
        relay.Passed.ShouldNotContain("from a window");
        // The name was asked in the clear, as anybody may; no command went so.
        relay.Passed.ShouldNotContain(NodeWire.CommandsRoute);
    }

    [Theory]
    [InlineData("SE/1")]
    [InlineData("SE\\1")]
    public async Task AWindowGivenAnAddressThatSaysANameWithASeparatorStillGoesToThatAddress(string said)
    {
        await using var stranger = await OlderPilot.StartAsync(said);

        var target = await NodeTargets.NamedAsync(stranger.Endpoint, Ct);

        // Named so, it would read as a socket path, and the window would command this machine's own node.
        target.ShouldBe(stranger.Endpoint);
    }

    [Fact]
    public async Task APairedNodeAnnouncedSomewhereNewIsAskedWhatItIsEncrypted()
    {
        await PairAsync();
        await using var relay = new RecordingRelay(Se1.Options.LanPort);
        var target = NodeTargets.AsNamed(relay.Endpoint, "SE1");

        (await NodeTargets.InfoAsync(target, TimeSpan.FromSeconds(20), Ct)).ShouldNotBeNull().MachinePrefix.ShouldBe("SE1");

        relay.Passed.ShouldNotBeEmpty();
        relay.Passed.ShouldNotContain("HTTP/1.1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APairedNodeGivenByNameAtANewAddressIsReachedEncrypted(bool waiting)
    {
        await PairAsync();
        await using var relay = new RecordingRelay(Se1.Options.LanPort);
        var endpoint = await ByNameAsync(relay.Endpoint);

        using var client = waiting ? await NodeTargets.ConnectAsync(endpoint, null, Ct) : NodeTargets.Connect(endpoint, null);
        (await client.SendAsync(Note("by name, somewhere new"), Ct)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();

        Se1.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("by name, somewhere new");
        relay.Passed.ShouldNotContain("by name, somewhere new");
        relay.Passed.ShouldNotContain("HTTP/1.1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhoeverHasThePairedNodesNameAnnouncedAtItsOwnAddressIsToldNothing(bool waiting)
    {
        await PairAsync();
        // It calls itself SE0 when asked, and its beacon says SE1.
        await using var stranger = await OlderPilot.StartAsync("SE0");
        await using var relay = new RecordingRelay(new Uri($"http://{stranger.Endpoint}").Port);
        var endpoint = await ByNameAsync(relay.Endpoint);

        using var client = waiting ? await NodeTargets.ConnectAsync(endpoint, null, Ct) : NodeTargets.Connect(endpoint, null);
        await Should.ThrowAsync<HttpRequestException>(async () => await client.SendAsync(Note("for SE1 only"), Ct));

        relay.Passed.ShouldNotContain("for SE1 only");
        // No request went out: the stranger's own answer to the sealed bytes is HTTP, so it is the path that tells.
        relay.Passed.ShouldNotContain("/api/");
        NodeTargets.Held().Entries.ShouldHaveSingleItem().Address.ShouldBe(There, "an address that proves nothing is no hint");
    }

    [Fact]
    public async Task PairingWhileBothStreamsAreUpEndsThemAndTheyOpenEncrypted()
    {
        await HoldTokenAsync();
        var fleet = new HeldTokenFleet(NodeTargets.TokenFile);
        var before = fleet.Peers().ShouldHaveSingleItem();
        await using var prs = before.PullRequestsAsync(Ct).GetAsyncEnumerator(Ct);
        await using var jobs = before.JobsAsync(Ct).GetAsyncEnumerator(Ct);
        // The job stream says its snapshot at once: it is up, in the clear. The PR stream says nothing before SE1 has read.
        (await jobs.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBeTrue();
        var (nextRow, nextJobs) = (prs.MoveNextAsync().AsTask(), jobs.MoveNextAsync().AsTask());

        await PairAsync();
        Se1.State.PutJob(new JobRow { Id = "j1", Command = "dotnet test", Cwd = "/w", Kind = JobKind.Run, State = JobState.Running, LogPath = "", Timeout = TimeSpan.FromMinutes(5), QueuedAt = _time.GetUtcNow(), StartedAt = _time.GetUtcNow() });
        Se1.State.PutPullRequests(new PullRequestsRow { ReadAt = _time.GetUtcNow(), PullRequests = [], RepoReads = [] });

        (await nextJobs.WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBeFalse("what comes over the old stream is not taken");
        (await nextRow.WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBeFalse();
        (await before.JobsAsync(Ct).GetAsyncEnumerator(Ct).MoveNextAsync()).ShouldBeFalse("nor is it opened again as it was");

        // A relay stands where SE1 answers from here on, to read what the new stream puts on the wire.
        await using var relay = new RecordingRelay(Se1.Options.LanPort);
        var held = NodeTargets.Held();
        held.KeepProved(held.Entries.ShouldHaveSingleItem(), relay.Endpoint);

        var after = fleet.Peers().ShouldHaveSingleItem();
        after.Endpoint.ShouldBe(relay.Endpoint);
        after.HeldAs.ShouldNotBe(before.HeldAs);
        await using var again = after.JobsAsync(Ct).GetAsyncEnumerator(Ct);
        (await again.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBeTrue();
        again.Current.Rows.ShouldHaveSingleItem().Id.ShouldBe("j1");
        relay.Passed.ShouldNotBeEmpty();
        relay.Passed.ShouldNotContain("HTTP/1.1");
        relay.Passed.ShouldNotContain("dotnet test");
    }

    /// <summary>Each <c>pilot connect</c> is a process of its own, so only the file knows what the ones before it showed.</summary>
    [Fact]
    public async Task ACodeThatEarlierProgramsUsedUpIsNotShown()
    {
        using var laptop = LanDeviceKey.Create();
        using var node = LanDeviceKey.Create();
        for (var i = 0; i < LanPairingLimit.InARow; i++)
        {
            var earlier = new LanPairingAsker(laptop, new LanPairingLimit(_time, PairingAsk.CodesFileBeside(NodeTargets.TokenFile)));
            earlier.TryShowKey(new LanPairingAnswerer(node, new LanPairingLimit(_time)).Commitment, out _, out _).ShouldBeTrue($"code {i + 1}");
        }

        var refused = await ConnectAsync();
        (await refused.Exit.WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldNotBe(0);
        refused.Said.ShouldContain("this machine has shown as many pairing codes as it may for now");
        Asks(De1, CardKinds.PairCode).ShouldBeFalse();
        Asks(Se1, CardKinds.PairAsked).ShouldBeFalse();
    }

    [Fact]
    public async Task ACodeThatCannotBeCountedIsNotShown()
    {
        // A folder where the file should be.
        Directory.CreateDirectory(PairingAsk.CodesFileBeside(NodeTargets.TokenFile));

        var refused = await ConnectAsync();
        (await refused.Exit.WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldNotBe(0);
        refused.Said.ShouldContain("could not count the code");
        Asks(De1, CardKinds.PairCode).ShouldBeFalse();
        Asks(Se1, CardKinds.PairAsked).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANameResolvedBeforeThePairingStillReachesOnlyThatNodeAfterIt(bool waiting)
    {
        await using var stranger = await OlderPilot.StartAsync("SE0");
        await using var relay = new RecordingRelay(new Uri($"http://{stranger.Endpoint}").Port);
        // Resolved once and kept, as the MCP server does, while the two are not paired yet.
        var se1 = await ByNameAsync(relay.Endpoint);
        se1.ShouldBe($"SE1@{relay.Endpoint}");
        await PairAsync();

        using var client = waiting ? await NodeTargets.ConnectAsync(se1, null, Ct) : NodeTargets.Connect(se1, null);
        await Should.ThrowAsync<HttpRequestException>(async () => await client.SendAsync(Note("for SE1, paired since"), Ct));

        relay.Passed.ShouldNotContain("for SE1, paired since");
        // No request went out: the stranger's own answer to the sealed bytes is HTTP, so it is the path that tells.
        relay.Passed.ShouldNotContain("/api/");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AProofOfAPairingThatIsNoLongerHeldChangesNothing(bool pairedAgain)
    {
        await PairAsync();
        var held = NodeTargets.Held();
        var proved = held.Entries.ShouldHaveSingleItem();
        if (pairedAgain)
        {
            using var key = LanDeviceKey.Create();
            held.SavePaired("SE1", There, PairedNode.Held(key.Public, _time.GetUtcNow()));
        }
        else
        {
            held.Forget("SE1").ShouldBeTrue();
        }
        var before = held.Entries;

        held.KeepProved(proved, "10.0.0.9:47731");

        held.Entries.ShouldBe(before);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(int.MaxValue)]
    public async Task APairingHeldInAFileThatIsBusyForAMomentIsStillRead(int freeAfterMs)
    {
        await PairAsync();
        var waited = TimeSpan.Zero;
        using var busy = new FileStream(NodeTargets.TokenFile, FileMode.Open, FileAccess.Read, FileShare.None);
        var file = new HeldGrantFile(NodeTargets.TokenFile, delay =>
        {
            waited += delay;
            if (waited.TotalMilliseconds >= freeAfterMs)
            {
                busy.Dispose();
            }
        });

        var read = file.Read();

        if (freeAfterMs == int.MaxValue)
        {
            read.ShouldBeEmpty("it gives up in the end");
            waited.ShouldBeInRange(HeldGrantFile.ReadPatience, TimeSpan.FromSeconds(1));
        }
        else
        {
            read.ShouldHaveSingleItem().Paired.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task WhatAPairedNodeIsIsAskedEncryptedToo()
    {
        await PairAsync();
        await using var relay = new RecordingRelay(Se1.Options.LanPort);
        NodeTargets.Held().SaveNamed("SE1", relay.Endpoint, NodeTargets.Held().Entries.ShouldHaveSingleItem().Token);

        (await NodeTargets.InfoAsync(relay.Endpoint, TimeSpan.FromSeconds(20), Ct)).ShouldNotBeNull().MachinePrefix.ShouldBe("SE1");

        relay.Passed.ShouldNotBeEmpty();
        foreach (var plain in new[] { "HTTP/1.1", NodeWire.NodeRoute, "machinePrefix" })
        {
            relay.Passed.ShouldNotContain(plain, Case.Insensitive);
        }
    }

    [Fact]
    public async Task TheListOfGrantsSaysWhichAreEncrypted()
    {
        await PairAsync();
        using (var older = NodeClient.Remote(There))
        {
            (await older.AskGrantAsync("DE1", Ct)).Success.ShouldBeTrue();
            await PairedTestMachine.AllowAsync(Se1, NodeLan.AskedKind);
        }

        var (exit, said) = await CliAsync("grants", "--node-socket", Se1.SocketPath);

        exit.ShouldBe(0, said);
        var lines = said.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(2, said);
        lines.ShouldAllBe(l => l.Contains("  DE1  ", StringComparison.Ordinal));
        lines.Count(l => l.EndsWith("  paired one way, encrypted", StringComparison.Ordinal)).ShouldBe(1, said);
        lines.Count(l => l.EndsWith("  a token, for SSH only", StringComparison.Ordinal)).ShouldBe(1, said);
    }

    [Fact]
    public async Task WithoutATerminalOrANodeHereThereIsNobodyToAskSoSe1IsNotAsked()
    {
        await De1.StopKeepingFolderAsync();
        _here = null;
        try
        {
            var output = new StringWriter();
            (await PilotCommand.InvokeCoreAsync(["connect", There, "--node-socket", Path.Combine(Path.GetTempPath(), "p2t", "nobody.sock")], Path.GetTempPath(), output, output, "cli", bySession: true, console: false, Ct, agent: true, nodeClock: _time))
                .ShouldBe(1);

            output.ToString().ShouldContain($"or run pilot connect {There} in a terminal");
            Asks(Se1, CardKinds.PairAsked).ShouldBeFalse();
        }
        finally
        {
            TestDirs.DeleteTree(De1Folder);
        }
    }

    private string De1Folder => Path.GetDirectoryName(Path.GetDirectoryName(NodeTargets.TokenFile)).ShouldNotBeNull();
}

/// <summary>The node's side of a pairing by itself, on a clock the test moves: what ends an ask, and what a card stands for.</summary>
public sealed class PairingAskedTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _data = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2t", "pa-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly MovedTime _time = new();
    private readonly NodeState _state;
    private readonly NodeLan _lan;
    private readonly LanDeviceKey _asker = LanDeviceKey.Create();

    /// <summary>A clock the test moves, its timestamps with it: how many codes there are is counted by those.</summary>
    private sealed class MovedTime : TimeProvider
    {
        private TimeSpan _since;

        public void Advance(TimeSpan by) => _since += by;

        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero) + _since;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _since.Ticks;
    }

    public PairingAskedTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        // One that gives tokens as well, so that both kinds of ask can wait.
        _lan = new NodeLan(_state, new NodeOptions("/s", _data, LanLoopbackOnly: true), _time);
    }

    public void Dispose()
    {
        _lan.Dispose();
        _asker.Dispose();
        TestDirs.DeleteTree(_data);
    }

    private async Task<(string Id, string Code)> AskAsync(string name = "LE2")
    {
        var ticket = (await _lan.AskPairingAsync(name, bothWays: false, Ct)).Response.ShouldNotBeNull();
        var asker = new LanPairingAsker(_asker, new LanPairingLimit(_time));
        asker.TryShowKey(ticket.Commitment.ShouldNotBeNull(), out var key, out _).ShouldBeTrue();
        var reveal = _lan.ShowKey(ticket.Id, key.ShouldNotBeNull()).Response.ShouldNotBeNull().Reveal.ShouldNotBeNull();
        asker.TryFinish(reveal, out var node, out _).ShouldBeTrue();
        return (ticket.Id, PairedNode.ShowCode(node.ShouldNotBeNull().Code));
    }

    private CardRow[] Open => _state.Cards(openOnly: true);

    [Fact]
    public async Task NoCardRingsBeforeThereIsACodeToCompare()
    {
        var ticket = (await _lan.AskPairingAsync("LE2", bothWays: false, Ct)).Response.ShouldNotBeNull();

        Open.ShouldBeEmpty();
        (await _lan.AnswerAsync(ticket.Id, allow: true, byPerson: true, Ct)).ShouldNotBeNull().ShouldContain("no code to compare");
        (await _lan.GrantsAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ACodeIsGoodForFiveMinutesAndNotLongerHoweverLongItsAskerWaits()
    {
        var (id, code) = await AskAsync();
        Open.ShouldHaveSingleItem().Title.ShouldStartWith($"Code {code}: ");

        for (var waited = TimeSpan.Zero; waited < NodeLan.CodeLifetime; waited += TimeSpan.FromSeconds(20))
        {
            _lan.Ticket(id).Outcome.ShouldBe("pending");
            _time.Advance(TimeSpan.FromSeconds(20));
        }
        _time.Advance(TimeSpan.FromSeconds(1));

        _lan.Ticket(id).Outcome.ShouldBe("withdrawn");
        _lan.Sweep();
        Open.ShouldBeEmpty();
        (await _lan.AnswerAsync(id, allow: true, byPerson: true, Ct)).ShouldNotBeNull().ShouldContain("not waiting any more");
        (await _lan.GrantsAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAskWhoseAskerWentAwayClosesItsCardAndGivesNothing()
    {
        var (id, _) = await AskAsync();
        _time.Advance(NodeLan.PresenceLapse + TimeSpan.FromSeconds(1));

        _lan.Sweep();

        Open.ShouldBeEmpty();
        _state.Cards().Single().Outcome.ShouldBe("the asker went away");
        (await _lan.AnswerAsync(id, allow: true, byPerson: true, Ct)).ShouldNotBeNull().ShouldContain("not waiting any more");
    }

    [Fact]
    public async Task ASecondKeyForAnAskChangesNothingAndOneAskWaitsAtATime()
    {
        var (id, code) = await AskAsync();
        using var other = LanDeviceKey.Create();

        // Somebody who saw the ask go by sends a key of their own for it.
        var asker = new LanPairingAsker(other, new LanPairingLimit(_time));
        asker.TryShowKey(new LanPairingAnswerer(_asker, new LanPairingLimit(_time)).Commitment, out var key, out _).ShouldBeTrue();
        _lan.ShowKey(id, key.ShouldNotBeNull()).StatusCode.ShouldBe(400);
        (await _lan.AskPairingAsync("SO2", bothWays: false, Ct)).StatusCode.ShouldBe(409);
        _lan.Ask("SO2").StatusCode.ShouldBe(409);

        Open.ShouldHaveSingleItem().Title.ShouldStartWith($"Code {code}: ");
        (await _lan.AnswerAsync(id, allow: true, byPerson: true, Ct)).ShouldBeNull();
        _lan.Ticket(id).ShouldSatisfyAllConditions(t => t.Outcome.ShouldBe("accepted"), t => t.Token.ShouldBeNull());
        (await _lan.GrantsAsync(Ct)).ShouldHaveSingleItem().ShouldSatisfyAllConditions(g => g.Name.ShouldBe("LE2"), g => g.Paired.ShouldBe(true));
    }

    [Fact]
    public async Task WhoeverAsksOverAndOverRunsOutOfCodes()
    {
        for (var i = 0; i < 5; i++)
        {
            var (id, _) = await AskAsync();
            (await _lan.AnswerAsync(id, allow: false, byPerson: true, Ct)).ShouldBeNull();
        }
        var ticket = (await _lan.AskPairingAsync("LE2", bothWays: false, Ct)).Response.ShouldNotBeNull();
        var asker = new LanPairingAsker(_asker, new LanPairingLimit(_time));
        asker.TryShowKey(ticket.Commitment.ShouldNotBeNull(), out var key, out _).ShouldBeTrue();

        var refused = _lan.ShowKey(ticket.Id, key.ShouldNotBeNull());

        (refused.StatusCode, refused.Error).ShouldBe((429, "This node has given out as many pairing codes as it may for now; try again in a minute"));
        _time.Advance(TimeSpan.FromMinutes(1));
        await AskAsync();
    }

    [Fact]
    public void TheQuestionHereEndsWhenNobodyReadsItsAnswerAnyMoreAndOneIsAskedAtATime()
    {
        var question = new CodeQuestion { Name = "SE1", Code = "123456" };
        var asked = _lan.AskCode(question).Response.ShouldNotBeNull();
        Open.ShouldHaveSingleItem().Title.ShouldBe("Pairing with SE1: does its card show 123 456?");
        _lan.AskCode(question with { Name = "SE2" }).StatusCode.ShouldBe(409);
        _lan.CodeTicket(asked.Id).Outcome.ShouldBe("pending");

        _time.Advance(NodeLan.PresenceLapse + TimeSpan.FromSeconds(1));
        _lan.Sweep();

        Open.ShouldBeEmpty();
        _lan.AnswerCode(asked.Id, same: true, byPerson: true).ShouldNotBeNull().ShouldContain("not waiting any more");
        _lan.CodeTicket(asked.Id).Outcome.ShouldBe("withdrawn");
        _lan.AskCode(question with { Name = "SE2" }).Success.ShouldBeTrue();
    }
}
