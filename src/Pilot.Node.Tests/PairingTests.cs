using System.Net;
using System.Net.Http.Json;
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
/// <c>pilot connect</c> pairs this machine (DE1 here) with another (SE1): each shows a code, a person types it on the other one, and only then does either keep the
/// other's key. Each has a node of its own; what this machine holds is in DE1's data folder, as a user's is beside their node's.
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
        Environment.SetEnvironmentVariable(SshNodeFile.EnvironmentVariable, null);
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
        // It waits for the pairing to end, and at a terminal for what is typed there too.
        await Task.WhenAny(exit, _time.WhenWaiting(1));
        return new Connecting(exit, output, error);
    }

    /// <summary>Lets it read both answers.</summary>
    private async Task<int> EndAsync(Connecting connecting)
    {
        _time.Advance(LanAsk.DefaultInterval);
        return await connecting.Exit.WaitAsync(TimeSpan.FromSeconds(20), Ct);
    }

    /// <summary>Pairs DE1 with SE1, a person typing the code of each on the other.</summary>
    private async Task PairAsync()
    {
        var connecting = await ConnectAsync();
        await PairedTestMachine.TypeBothAsync(De1, Se1);
        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);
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
    public async Task EachMachinesCodeIsTypedOnTheOtherAndThenTheTwoTalkEncrypted()
    {
        var connecting = await ConnectAsync();

        var (asked, asking) = (Card(Se1, CardKinds.PairAsked), Card(De1, CardKinds.PairCode));
        (asked.Bin, asking.Bin, asked.ThisMachineOnly, asking.ThisMachineOnly).ShouldBe((CardBin.Ring, CardBin.Ring, true, true));
        var code = asking.Pairing.ShouldNotBeNull().Show.ShouldNotBeNull();
        code.ShouldMatch(@"^\d{3} \d{3}$");
        (asked.Title, asked.Pairing).ShouldBe(("DE1 wants to pair with this machine", new PairingRow { Name = "DE1", Waits = true }));
        (asking.Title, asking.Pairing).ShouldBe(($"Pairing with SE1: type {code} there", new PairingRow { Name = "SE1", Show = code, Waits = true }));
        connecting.Said.ShouldContain($"type {code} there");

        await PairedTestMachine.TypeAsync(Se1, CardKinds.PairAsked, code);
        // SE1 took the code, and lets nobody in for that yet.
        var reply = Card(Se1, CardKinds.PairReply);
        (reply.Title, reply.Pairing).ShouldBe(($"Type {reply.Pairing.ShouldNotBeNull().Show} on DE1", new PairingRow { Name = "DE1", Show = reply.Pairing.ShouldNotBeNull().Show }));
        (await GrantsThereAsync()).ShouldBeEmpty();
        NodeTargets.Held().Entries.ShouldBeEmpty("nothing is kept before both codes were typed");
        await PairedTestMachine.TypeAsync(De1, CardKinds.PairCode, reply.Pairing.ShouldNotBeNull().Show.ShouldNotBeNull());
        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);

        connecting.Said.ShouldContain("paired: commands go to SE1");
        connecting.Said.ShouldContain("One way only: SE1 is reached over SSH only");
        var held = NodeTargets.Held().Entries.ShouldHaveSingleItem();
        (held.Name, held.Address).ShouldBe(("SE1", There));
        (await NoteThereAsync("over the pairing")).Ok.ShouldBeTrue();
        Se1.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldBe("DE1/tests");
        (await GrantsThereAsync()).ShouldHaveSingleItem();
        Se1.State.Cards().Concat(De1.State.Cards()).Where(c => c.Pairing is not null).Select(c => (c.Kind, c.State, c.Outcome.ShouldNotBeNull().Split(':')[0])).ShouldBe(
            [(CardKinds.PairAsked, CardState.Closed, "the code was right"), (CardKinds.PairReply, CardState.Closed, "DE1 is paired with this machine"), (CardKinds.PairCode, CardState.Closed, "paired")], ignoreOrder: true);
    }

    /// <summary>Every program on a machine can read its cards, so what is waited for there is in none of them, nor in what it answers.</summary>
    [Fact]
    public async Task NeitherMachineTellsTheCodeThatItWaitsFor()
    {
        using var asker = new PairedTestMachine();
        var (_, who) = await asker.AskAsync(Se1, "LE2");
        string Everything(NodeHarness node) => System.Text.Json.JsonSerializer.Serialize(node.State.Snapshot(), PilotJsonContext.Default.SnapshotEvent) + File.ReadAllText(Path.Combine(node.Options.DataFolder, "logs", "node.log"));

        foreach (var code in new[] { who.Code, who.Reply })
        {
            Everything(Se1).ShouldNotContain(code);
            Everything(Se1).ShouldNotContain(PairedNode.ShowCode(code));
        }
        var wrong = (await PairedTestMachine.AnswerAsync(Se1, CardKinds.PairAsked, 0, words: who.Code == "000000" ? "000001" : "000000")).Error.ShouldNotBeNull();
        wrong.ShouldContain("that is not the code on LE2's screen; 2 tries left");
        Everything(Se1).ShouldNotContain(PairedNode.ShowCode(who.Code));
    }

    [Fact]
    public async Task AtATerminalThePersonTypesTheOtherMachinesCodeThere()
    {
        var person = new Person();
        var connecting = await ConnectAsync(person);
        connecting.Error.ToString().ShouldEndWith("Then type the code that SE1 shows (Enter alone stops): ");

        await PairedTestMachine.TypeAsync(Se1, CardKinds.PairAsked, PairedTestMachine.ShownBy(De1, CardKinds.PairCode));
        person.Says(PairedTestMachine.ShownBy(Se1, CardKinds.PairReply).Replace(" ", "-"));
        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);

        connecting.Said.ShouldContain("paired: commands go to SE1");
        NodeTargets.Held().Entries.ShouldHaveSingleItem().Name.ShouldBe("SE1");
    }

    [Fact]
    public async Task OnTheMachineThatWasAskedTheCodeIsTypedAtATerminalToo()
    {
        var connecting = await ConnectAsync();
        async Task<(int Exit, string Said)> ThereAsync(string code)
        {
            var said = new StringWriter();
            return (await PilotCommand.InvokeCoreAsync(["connect", "--code", code, "--node-socket", Se1.SocketPath], Path.GetTempPath(), said, said, "cli", bySession: true, console: false, Ct, agent: false, nodeClock: _time), said.ToString());
        }
        var code = PairedTestMachine.ShownBy(De1, CardKinds.PairCode);

        (await ThereAsync(code == "000 000" ? "000001" : "000000")).ShouldSatisfyAllConditions(r => r.Exit.ShouldBe(1), r => r.Said.ShouldContain("refused: that is not the code on DE1's screen; 2 tries left"));
        var right = await ThereAsync(code);
        right.Exit.ShouldBe(0, right.Said);
        right.Said.ShouldContain($"that is right. Now type {PairedTestMachine.ShownBy(Se1, CardKinds.PairReply)} on DE1");
        await PairedTestMachine.TypeAsync(De1, CardKinds.PairCode, PairedTestMachine.ShownBy(Se1, CardKinds.PairReply));
        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);
        (await ThereAsync(code)).Said.ShouldContain("no machine asks to be paired with this one now");
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task EnterAloneAtTheTerminalStopsThePairing(string? said)
    {
        var person = new Person();
        var connecting = await ConnectAsync(person);

        person.Says(said);

        (await EndAsync(connecting)).ShouldBe(1);
        connecting.Said.ShouldContain("not paired: stopped here, and nothing was let in");
        NodeTargets.Held().Entries.ShouldBeEmpty();
        Asks(De1, CardKinds.PairCode).ShouldBeFalse();
    }

    /// <summary>Somebody between the two machines has a pairing with each, so the codes of the two differ, and no word of theirs reaches a screen.</summary>
    [Fact]
    public async Task WithSomebodyInBetweenTheCodeOfOneMachineIsWrongOnTheOther()
    {
        using var between = new PairedTestMachine();
        var connecting = await ConnectAsync();
        var onDe1 = PairedTestMachine.ShownBy(De1, CardKinds.PairCode);
        // DE1's own ask is refused on SE1, as if it had not come, and another one comes in its name.
        (await PairedTestMachine.AnswerAsync(Se1, CardKinds.PairAsked, 1)).Success.ShouldBeTrue();
        var (_, theirs) = await between.AskAsync(Se1, "DE1");
        PairedNode.ShowCode(theirs.Code).ShouldNotBe(onDe1);
        var card = Card(Se1, CardKinds.PairAsked);
        (card.Title, card.Pairing).ShouldBe(("DE1 wants to pair with this machine", new PairingRow { Name = "DE1", Waits = true }));

        for (var left = 2; left >= 0; left--)
        {
            var refused = await PairedTestMachine.AnswerAsync(Se1, CardKinds.PairAsked, 0, words: onDe1);
            refused.Error.ShouldNotBeNull().ShouldContain(left > 0 ? $"{left} {(left == 1 ? "try" : "tries")} left" : "that was the third wrong code, so the pairing is over");
        }

        Asks(Se1, CardKinds.PairAsked).ShouldBeFalse();
        Se1.State.FindCard(card.Id).ShouldNotBeNull().Outcome.ShouldBe("that was the third wrong code, so the pairing is over");
        (await Se1.Client.SendAsync(new CommandRequest { Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [card.Choices[0].Args[0], "code", theirs.Code], Who = "gui" }, Ct)).Success.ShouldBeFalse("the right code comes too late");
        (await GrantsThereAsync()).ShouldBeEmpty();
        // To DE1 its own ask was refused there.
        await UntilAsync(() => !Asks(De1, CardKinds.PairCode), "DE1 hears of it");
        (await EndAsync(connecting)).ShouldBe(1);
        NodeTargets.Held().Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhatWasNeverFinishedLetsNobodyIn()
    {
        using var asker = new PairedTestMachine();
        var (id, who) = await asker.AskAsync(Se1, "LE2");
        using var early = NodeClient.Remote(There, PairedNode.Held(who.Peer, _time.GetUtcNow()), "SE1", asker.Keys);

        (await early.PairBackAsync(new PairBack { Id = id, Name = "LE2", Host = "HOST" }, Ct)).Error.ShouldBe("it was stopped here, or nobody here has just typed that machine's code");
        await PairedTestMachine.TypeAsync(Se1, CardKinds.PairAsked, who.Code);

        (await GrantsThereAsync()).ShouldBeEmpty();
        (await early.SendAsync(Note("before the other code was typed"), Ct)).Success.ShouldBeFalse();
        // Nor is another machine let in on that code.
        using var other = new PairedTestMachine();
        await other.Keys.ReadOrMakeAsync(Ct);
        using var fromOther = NodeClient.Remote(There, PairedNode.Held(who.Peer, _time.GetUtcNow()), "SE1", other.Keys);
        (await fromOther.PairBackAsync(new PairBack { Id = id, Name = "LE2", Host = "HOST" }, Ct)).Success.ShouldBeFalse();
        (await early.PairBackAsync(new PairBack { Id = "another", Name = "LE2", Host = "HOST" }, Ct)).Success.ShouldBeFalse();
        (await GrantsThereAsync()).ShouldBeEmpty();

        (await early.PairBackAsync(new PairBack { Id = id, Name = "LE2", Host = "HOST" }, Ct)).Success.ShouldBeTrue();
        var grant = (await GrantsThereAsync()).ShouldHaveSingleItem();
        // An answer that was lost is given again, and not to one that was taken out since.
        (await early.PairBackAsync(new PairBack { Id = id, Name = "LE2", Host = "HOST" }, Ct)).Success.ShouldBeTrue();
        (await Se1.Client.SendAsync(new CommandRequest { Verb = Verbs.RevokeGrant, Target = Verbs.NodeTarget, Args = [grant.Id], Who = "gui" }, Ct)).Success.ShouldBeTrue();
        (await early.PairBackAsync(new PairBack { Id = id, Name = "LE2", Host = "HOST" }, Ct)).Error.ShouldBe("LE2 was taken out here since");
        (await GrantsThereAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ARefusalThereEndsItHereAndTheCardHereGoes()
    {
        var connecting = await ConnectAsync();

        (await PairedTestMachine.AnswerAsync(Se1, CardKinds.PairAsked, 1)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();
        await UntilAsync(() => !Asks(De1, CardKinds.PairCode), "DE1 hears of it");
        (await EndAsync(connecting)).ShouldBe(1);

        connecting.Said.ShouldContain("not paired: SE1 refused, or the code was typed wrong there three times");
        (await GrantsThereAsync()).ShouldBeEmpty();
        NodeTargets.Held().Entries.ShouldBeEmpty();
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            (DateTime.UtcNow < until).ShouldBeTrue($"it never came to that: {what}");
            await Task.Delay(50, Ct);
        }
    }

    [Theory]
    [InlineData(CardKinds.PairCode)]
    [InlineData(CardKinds.PairAsked)]
    public async Task ADismissedCardIsANo(string kind)
    {
        var connecting = await ConnectAsync();
        var node = kind == CardKinds.PairCode ? De1 : Se1;

        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Dismiss, Target = Verbs.CardTarget(Card(node, kind).Id), Who = "gui" }, Ct)).Success.ShouldBeTrue();
        await UntilAsync(() => !Asks(De1, CardKinds.PairCode), "DE1's card goes");
        (await EndAsync(connecting)).ShouldBe(1);

        connecting.Said.ShouldContain("not paired");
        NodeTargets.Held().Entries.ShouldBeEmpty();
    }

    /// <summary>
    /// A code that is typed in the window closes the card before the node has tried it, and that takes seconds when the other machine is slow. <c>pilot connect</c>, which the window's Pair runs, waits for what comes of it, at a
    /// terminal too. Only a node that never says it, as one that was stopped in the middle, is not waited for for ever.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ConnectWaitsWhileTheNodeLooksAtTheCode(bool atTerminal, bool says)
    {
        var lan = De1.App.Services.GetRequiredService<NodeLan>();
        var (looks, goOn) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var ask = lan.AskBack;
        lan.AskBack = async (client, ct) =>
        {
            looks.TrySetResult();
            await goOn.Task.WaitAsync(ct);
            return await ask(client, ct);
        };
        var connecting = await ConnectAsync(atTerminal ? new Person() : null);
        await PairedTestMachine.TypeAsync(Se1, CardKinds.PairAsked, PairedTestMachine.ShownBy(De1, CardKinds.PairCode));
        var typing = PairedTestMachine.TypeAsync(De1, CardKinds.PairCode, PairedTestMachine.ShownBy(Se1, CardKinds.PairReply));
        await looks.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        for (var look = 0; look < 3; look++)
        {
            _time.Advance(LanAsk.DefaultInterval);
            await Task.WhenAny(connecting.Exit, _time.WhenWaiting(1));
        }
        connecting.Exit.IsCompleted.ShouldBeFalse(connecting.Said);
        if (!says)
        {
            _time.Advance(DateTimeOffset.UtcNow - _time.GetUtcNow() + TimeSpan.FromMinutes(2));
            (await connecting.Exit.WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBe(1);
            connecting.Said.ShouldContain("not paired: the code was typed, and this machine's node did not say what came of it");
        }

        goOn.SetResult();
        await typing;
        if (says)
        {
            (await EndAsync(connecting)).ShouldBe(0, connecting.Said);
        }
    }

    /// <summary>The code was right and no connection came about: whoever dismisses the card then is done with it, and this machine may pair again at once.</summary>
    [Fact]
    public async Task APairingThatIsDismissedAfterItsCodeWasRightKeepsNoOtherWaiting()
    {
        var lan = De1.App.Services.GetRequiredService<NodeLan>();
        lan.AskBack = (_, _) => throw new HttpRequestException("no route to it");
        await ConnectAsync();
        await PairedTestMachine.TypeAsync(Se1, CardKinds.PairAsked, PairedTestMachine.ShownBy(De1, CardKinds.PairCode));
        (await PairedTestMachine.AnswerAsync(De1, CardKinds.PairCode, 0, words: PairedTestMachine.ShownBy(Se1, CardKinds.PairReply))).Error.ShouldNotBeNull().ShouldContain("type it again to try again");
        var card = Card(De1, CardKinds.PairCode);

        (await De1.Client.SendAsync(new CommandRequest { Verb = Verbs.Dismiss, Target = Verbs.CardTarget(card.Id), Who = "gui" }, Ct)).Success.ShouldBeTrue();
        await UntilAsync(() => De1.State.FindCard(card.Id)?.Outcome == "stopped here, and nothing was let in", "the pairing is over");

        var (error, next) = await lan.PairAsync(There, Ct);
        error.ShouldBeNull();
        next.ShouldNotBeNull().ShouldNotBe(card.Id);
    }

    [Fact]
    public async Task OnlyThePersonAtAMachineTypesACodeThere()
    {
        // SE2 may command SE1 already, as another machine of the fleet does.
        using var se2 = new PairedTestMachine();
        using var fromSe2 = NodeClient.Remote(There, await se2.PairWithAsync(Se1, "SE2"), "SE1", se2.Keys);
        var connecting = await ConnectAsync();
        var code = PairedTestMachine.ShownBy(De1, CardKinds.PairCode);
        var asked = Card(Se1, CardKinds.PairAsked);

        // A session, by the card or by the verb, and the watchtower, whoever's word it says it has.
        (await PairedTestMachine.AnswerAsync(Se1, CardKinds.PairAsked, 0, who: "a-session", agent: true, words: code)).Error.ShouldNotBeNull().ShouldContain(NodeLan.CodesAreThePersons);
        var typed = new CommandRequest { Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [.. asked.Choices[0].Args, code], Who = "a-session", Agent = true };
        (await Se1.Client.SendAsync(typed, Ct)).Response.ShouldNotBeNull().Error.ShouldBe(NodeLan.CodesAreThePersons);
        (await Se1.Client.SendAsync(typed with { Agent = false, Who = "se1-watchtower", PersonsWord = "type it" }, Ct)).Response.ShouldNotBeNull().Error.ShouldNotBeNull();
        // And a person at another machine, over its grant.
        (await fromSe2.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(asked.Id), Args = [asked.Choices[0].Label, code], Who = "gui" }, Ct)).Success.ShouldBeFalse();
        (await fromSe2.SendAsync(typed with { Agent = false, Who = "gui" }, Ct)).Success.ShouldBeFalse();
        (await fromSe2.SendAsync(new CommandRequest { Verb = Verbs.Pair, Target = Verbs.NodeTarget, Args = [There], Who = "gui" }, Ct)).Error.ShouldBe(Standing.OnlyAt("SE1", Verbs.Pair));

        (await GrantsThereAsync()).ShouldHaveSingleItem().Name.ShouldBe("SE2");
        // None of that used up a try, and the person's own typing counts.
        await PairedTestMachine.TypeBothAsync(De1, Se1);
        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);
    }

    [Fact]
    public async Task ASessionsConnectAsksThePersonOnThisMachinesCardAndNeverAtItsTerminal()
    {
        // What it runs in has a terminal, and whoever types there is the session: it is asked for nothing.
        var session = new Person();
        session.Says("123456");
        var connecting = await ConnectAsync(session, agent: true);

        connecting.Error.ToString().ShouldNotContain("type the code");
        connecting.Said.ShouldContain("in pilot's window on this machine");
        Asks(De1, CardKinds.PairCode).ShouldBeTrue();
        await PairedTestMachine.TypeBothAsync(De1, Se1);
        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);
    }

    [Fact]
    public async Task APairingThatComesToNothingLeavesTheOneBeforeWorking()
    {
        await PairAsync();
        var before = NodeTargets.Held().Entries.ShouldHaveSingleItem();

        var connecting = await ConnectAsync();
        await PairedTestMachine.TypeAsync(Se1, CardKinds.PairAsked, PairedTestMachine.ShownBy(De1, CardKinds.PairCode));
        (await NoteThereAsync("while they are asked")).Ok.ShouldBeTrue();
        (await PairedTestMachine.AnswerAsync(De1, CardKinds.PairCode, 1)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();
        (await EndAsync(connecting)).ShouldBe(1);

        NodeTargets.Held().Entries.ShouldHaveSingleItem().ShouldBe(before);
        (await NoteThereAsync("still over the first")).Ok.ShouldBeTrue();
    }

    /// <summary>
    /// A node over SSH is asked at its forward: nobody may be in front of its machine, so the command and the window say how to type the code there from here, and it is the node of the name that it was added by.
    /// </summary>
    [Fact]
    public async Task ANodeOverSshIsAskedAtItsForwardAndItsCodeCanBeTypedFromHere()
    {
        var entries = new SshNodeFile(Path.Combine(De1.Options.DataFolder, "ssh-nodes.json"));
        Environment.SetEnvironmentVariable(SshNodeFile.EnvironmentVariable, entries.Path);
        void Added(string name) => entries.Update(e => { e.Clear(); e.Add(new SshNode(name, "me@far", Se1.Options.LanPort)); return true; });

        Added("VM9");
        var other = await ConnectAsync();
        (await EndAsync(other)).ShouldBe(1, other.Said);
        other.Said.ShouldContain("refused: the node behind ssh me@far is called SE1, and was added as VM9");
        (Asks(De1, CardKinds.PairCode), Asks(Se1, CardKinds.PairAsked)).ShouldBe((false, false));

        Added("SE1");
        var connecting = await ConnectAsync();
        var typed = $"log in there (ssh me@far) and run: pilot connect --code {PairedTestMachine.ShownBy(De1, CardKinds.PairCode).Replace(" ", "", StringComparison.Ordinal)}";
        connecting.Said.ShouldContain($"to type it from here, {typed}{Environment.NewLine}");
        Card(De1, CardKinds.PairCode).Detail.ShouldNotBeNull().ShouldContain($"To type it from here, {typed}. ");
        await PairedTestMachine.TypeBothAsync(De1, Se1);
        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);
        connecting.Said.ShouldContain("One way only: SE1 is reached over SSH, which does not lead back here");
    }

    [Fact]
    public async Task APairedMachineMayPairAnew()
    {
        var first = await ConnectAsync();
        await PairedTestMachine.TypeBothAsync(De1, Se1);
        (await EndAsync(first)).ShouldBe(0, first.Said);
        var before = NodeTargets.Held().Entries.ShouldHaveSingleItem();

        // What is held names the second it was paired in, by the node's own clock.
        await Task.Delay(TimeSpan.FromSeconds(1.1), Ct);
        var again = await ConnectAsync();
        Card(De1, CardKinds.PairCode).Pairing.ShouldNotBeNull().Warning.ShouldBeNull("it takes nobody's place");
        await PairedTestMachine.TypeBothAsync(De1, Se1);
        (await EndAsync(again)).ShouldBe(0, again.Said);
        var after = NodeTargets.Held().Entries.ShouldHaveSingleItem();
        after.Token.ShouldNotBe(before.Token, "a window that was refused sees that it was paired again");
        (await GrantsThereAsync()).ShouldHaveSingleItem("the same machine has one grant, however often it is paired");
    }

    [Fact]
    public async Task WhoPairsASecondMachineOfANameThatIsPairedHereIsToldWhoseThatNameIsBeforeTheyType()
    {
        var first = PairedTestMachine.PairingWithSomebody();
        NodeTargets.Held().SavePaired("SE1", "192.168.1.20:47731", first);

        var connecting = await ConnectAsync(new Person());

        const string Replaces = "This one takes the place of the SE1 that is paired here now, which this machine then commands no more. That is right when SE1 was set up anew. "
            + "When they are two machines, say no, and give one of them another name first (pilot settings set machine).";
        var card = Card(De1, CardKinds.PairCode);
        (card.Summary, card.Pairing.ShouldNotBeNull().Warning).ShouldBe((Replaces, Replaces));
        connecting.Said.ShouldContain(Replaces);
        card.Choices[0].Consequence.ShouldBe("Puts this SE1 in the place of the one paired before, which this machine then commands no more.");
        CardLint.Consequence(card.Choices[0].Label, card.Choices[0].Consequence).ShouldBeEmpty();
        (await PairedTestMachine.AnswerAsync(De1, CardKinds.PairCode, 1)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();
        (await EndAsync(connecting)).ShouldBe(1);
        NodeTargets.Held().Entries.ShouldHaveSingleItem().Token.ShouldBe(first);
    }

    /// <summary>A name is one machine's here. One that only commands this machine under it gives it up to the one that this machine pairs with, also when that goes one way.</summary>
    [Fact]
    public async Task OneThatCommandsThisMachineGivesUpItsNameToTheOneThatThisMachinePairsWithOneWay()
    {
        using var before = LanDeviceKey.Create();
        var lan = De1.App.Services.GetRequiredService<NodeLan>();
        var ticket = (await lan.AskPairingAsync("SE1", bothWays: false, Ct)).Response.ShouldNotBeNull();
        var asker = new LanPairingAsker(before, new LanPairingLimit(TimeProvider.System));
        asker.TryShowKey(ticket.Commitment.ShouldNotBeNull(), out var key, out _).ShouldBeTrue();
        asker.TryFinish(lan.ShowKey(ticket.Id, key.ShouldNotBeNull()).Response.ShouldNotBeNull().Reveal.ShouldNotBeNull(), out var who, out _).ShouldBeTrue();
        (await lan.TypeAsync(ticket.Id, who.ShouldNotBeNull().Code, byPerson: true, Ct)).Error.ShouldBeNull();
        (await lan.FinishAsync(before.Public, IPAddress.Loopback, new PairBack { Id = ticket.Id, Name = "SE1", Host = "HOST-1" }, Ct)).Success.ShouldBeTrue();
        (await lan.GrantsAsync(Ct)).ShouldHaveSingleItem().Name.ShouldBe("SE1");

        var connecting = await ConnectAsync();
        var card = Card(De1, CardKinds.PairCode);
        await PairedTestMachine.TypeBothAsync(De1, Se1);

        (await EndAsync(connecting)).ShouldBe(0, connecting.Said);
        connecting.Said.ShouldContain("One way only: ");
        card.Pairing.ShouldNotBeNull().Warning.ShouldNotBeNull().ShouldStartWith("This one takes the place of the SE1 that is paired here now, which then commands this machine no more. ");
        card.Choices[0].Consequence.ShouldBe("Puts this SE1 in the place of the one paired before, which then commands this machine no more.");
        CardLint.Consequence(card.Choices[0].Label, card.Choices[0].Consequence).ShouldBeEmpty();
        (await lan.GrantsAsync(Ct)).ShouldBeEmpty();
        De1.State.Cards().ShouldContain(c => c.Title == "The SE1 that was paired before may command this machine no more");
        NodeTargets.Held().Entries.ShouldHaveSingleItem().Name.ShouldBe("SE1");
    }

    /// <summary>One that is in the fleet keeps its name on all of its machines, so one that is paired one way, and in no fleet, cannot have it.</summary>
    [Fact]
    public async Task AOneWayPairingTakesNoMachineOfTheFleetsName()
    {
        using var member = LanDeviceKey.Create();
        using var own = await DeviceKeys.For(De1.Options.DataFolder).ReadOrMakeAsync(Ct);
        var pairing = PairedNode.Held(member.Public, _time.GetUtcNow());
        await De1.App.Services.GetRequiredService<NodeLan>().LetInBothWaysAsync(NodeTargets.Held(), "SE1", "10.0.0.9:47731", pairing, "HOST-1", member.Public, Ct);

        var connecting = await ConnectAsync();

        (await EndAsync(connecting)).ShouldBe(1, connecting.Said);
        connecting.Said.ShouldContain("refused: another machine of the fleet is called SE1: give one of the two another name (pilot settings set machine), or take that one out first (pilot grants)");
        Asks(De1, CardKinds.PairCode).ShouldBeFalse();
        NodeTargets.Held().Entries.ShouldHaveSingleItem().Token.ShouldBe(pairing);
    }

    /// <summary>What a node is called is read in the clear before the two are paired, where anybody on the way can change it. A person who was asked about SE9 has not said that SE1 may go.</summary>
    [Fact]
    public async Task AMachineThatIsCalledOtherwiseOnceEncryptedIsNotKept()
    {
        var first = PairedTestMachine.PairingWithSomebody();
        NodeTargets.Held().SavePaired("SE1", "192.168.1.20:47731", first);
        De1.App.Services.GetRequiredService<NodeLan>().AskBack = async (client, ct) => (await client.GetNodeAsync(ct)) with { CallsItself = "SE9" };
        var connecting = await ConnectAsync();
        await PairedTestMachine.TypeAsync(Se1, CardKinds.PairAsked, PairedTestMachine.ShownBy(De1, CardKinds.PairCode));

        var refused = await PairedTestMachine.AnswerAsync(De1, CardKinds.PairCode, 0, words: PairedTestMachine.ShownBy(Se1, CardKinds.PairReply));

        refused.Error.ShouldNotBeNull().ShouldContain("the code is right, but over the encrypted connection SE1 says that it is called SE9: nothing was kept");
        (await EndAsync(connecting)).ShouldBe(1);
        NodeTargets.Held().Entries.ShouldHaveSingleItem().Token.ShouldBe(first);
        (await GrantsThereAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOlderPilotIsNotPairedWithAndIsNotAsked()
    {
        await using var older = await OlderPilot.StartAsync("SE0");

        var pairing = await ConnectToAsync(older.Endpoint);

        (await pairing.Exit).ShouldBe(1);
        pairing.Said.ShouldContain("refused: the pilot on SE0 is older than this one's way of pairing: update it there");
        older.Asked.ShouldBeEmpty();
        NodeTargets.Held().Entries.ShouldBeEmpty();
    }

    /// <summary>An older asker has the person say whether two codes are the same, and one is shown here only once the other was typed: it is told so before anything rings.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(NodeWire.PairsByTyping - 1)]
    public async Task AnAskerThatPairsTheOlderWayIsToldToUpdateAndKeepsNobodyWaiting(int? wire)
    {
        using (var http = new HttpClient())
        using (var response = await http.PostAsJsonAsync($"http://{There}{NodeWire.GrantsRoute}", new GrantRequest { Name = "LE1", Pair = true, BothWays = true, Wire = wire }, PilotJsonContext.Default.GrantRequest, Ct))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await response.Content.ReadFromJsonAsync(PilotJsonContext.Default.ResponseEnvelopeGrantTicket, Ct)).ShouldNotBeNull().Error.ShouldBe(NodeLan.PairsByTyping);
        }
        Se1.State.Cards(openOnly: true).ShouldBeEmpty();

        await PairAsync();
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

    /// <summary>SE1 was set up anew, and is somewhere else than where it was proved last. A command that is given that address says to pair with that one, whoever is at the other by now.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACommandGivenWhereAMachineIsThatWasSetUpAnewSaysToPairThere(bool somebodyWhereItWas)
    {
        await using var other = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "NA1");
        var before = somebodyWhereItWas ? $"127.0.0.1:{other.Options.LanPort}" : $"127.0.0.1:{PairedTestMachine.FreePort()}";
        await PairAsync();
        NodeTargets.Held().SavePaired("SE1", before, PairedTestMachine.PairingWithSomebody());

        var (exit, said) = await CliAsync("note", "hello", "--node", $"SE1@{There}");

        exit.ShouldBe(3, said);
        said.ShouldContain($"To pair again: pilot connect {There}");
        said.ShouldNotContain(before);
    }

    /// <summary>A network on which <paramref name="name"/> announces itself at <paramref name="at"/>; no socket listens for it.</summary>
    private static NodeTargets.PeerDiscovery Announced(string at, string name = "SE1")
    {
        var peer = new LanPeer($"p-{name}", NodeWire.LanService, $"{name} HOST", IPEndPoint.Parse(at), $"n-{name}", "HOST", 1, new Dictionary<string, string> { ["machine"] = name }, DateTimeOffset.UnixEpoch);
        return (_, _, _) => Task.FromResult<IReadOnlyList<LanPeer>>([peer]);
    }

    /// <summary><paramref name="name"/> announces itself at <paramref name="at"/> and is asked for by that name: what is kept of it, by the MCP server say.</summary>
    private async Task<string> ByNameAsync(string at, string name = "SE1")
    {
        var (node, here, why) = await NodeTargets.ResolveAsync(name, Ct, discover: Announced(at, name), socket: De1.SocketPath);
        (here, why).ShouldBe((false, null));
        return node.ShouldNotBeNull();
    }

    /// <summary>SE1 is not where it was proved last: nobody is there now.</summary>
    private static void HasMoved()
    {
        var se1 = NodeTargets.Held().Entries.Single(e => e.Name == "SE1");
        // Nor is it known where it was before.
        NodeTargets.Held().SavePaired(se1.Name, $"127.0.0.1:{PairedTestMachine.FreePort()}", se1.Token, se1.Host);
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

        (await AskedForAsync("SE1")).ShouldBe(($"SE1@{There}", false, null), "it is paired, so it is looked for where it was proved last before anywhere else");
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
    [InlineData("""{"label":"DE1) asks to pair with this node: code 111 222","pair":true,"node":"DE1","wire":50}""")]
    [InlineData("""{"name":"DE1 code 111 222","pair":true,"bothWays":true,"wire":50}""")]
    [InlineData("""{"name":"DE111222","wire":51}""")]
    [InlineData("""{"pair":true,"wire":50}""")]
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
        (await ByNameAsync(relay.Endpoint, "DE2")).ShouldBe($"DE2@{relay.Endpoint}");

        var se1 = $"SE1@{relay.Endpoint}";
        using var client = waiting ? await NodeTargets.ConnectAsync(se1, null, Ct) : NodeTargets.Connect(se1, null);
        (await client.SendAsync(Note("still for SE1 only"), Ct)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();

        Se1.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("still for SE1 only");
        client.SocketPath.ShouldBe(There, "it says where it was proved, and not where it was looked for");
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
        NodeTargets.Held().SavePaired("SE2", "", PairedNode.Held(other.Public, _time.GetUtcNow()));
        await using var relay = new RecordingRelay(Se1.Options.LanPort);
        HasMoved();
        async Task<NodeClient> ToAsync(string name) =>
            waiting ? await NodeTargets.ConnectAsync($"{name}@{relay.Endpoint}", null, Ct, discover: Announced(relay.Endpoint, name)) : NodeTargets.Connect($"{name}@{relay.Endpoint}", null, discover: Announced(relay.Endpoint, name));

        using var se2 = await ToAsync("SE2");
        await Should.ThrowAsync<HttpRequestException>(async () => await se2.SendAsync(Note("SE2's"), Ct));
        using var client = await ToAsync("SE1");
        (await client.SendAsync(Note("still SE1's"), Ct)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();

        Se1.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("still SE1's");
        NodeTargets.Held().Entries.Select(e => (e.Name, e.Address)).ShouldBe([("SE1", relay.Endpoint), ("SE2", "")], ignoreOrder: true);
        relay.Passed.ShouldNotBeEmpty();
        relay.Passed.ShouldNotContain("HTTP/1.1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APairedNodeIsReachedWhereItWasWhenWhatWasAnnouncedForItPassesNothingOnAnyMore(bool waiting)
    {
        await PairAsync();
        var held = NodeTargets.Held();
        string found;
        await using (var relay = new RecordingRelay(Se1.Options.LanPort))
        {
            found = relay.Endpoint;
            held.KeepProved(held.Entries.ShouldHaveSingleItem(), found);
        }

        using var client = waiting ? await NodeTargets.ConnectAsync($"SE1@{found}", null, Ct, discover: Announced(found)) : NodeTargets.Connect($"SE1@{found}", null, discover: Announced(found));
        (await client.SendAsync(Note("where it was"), Ct)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();

        Se1.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("where it was");
        held.Entries.ShouldHaveSingleItem().ShouldSatisfyAllConditions(e => e.Address.ShouldBe(There), e => e.Before.ShouldBe(""));
    }

    [Fact]
    public async Task ACommandGivenThePairedNodesNameAtAnotherMachineGoesToThatNodeAndSaysNothingToTheOther()
    {
        await PairAsync();
        await using var stranger = await OlderPilot.StartAsync("SE0");
        await using var relay = new RecordingRelay(new Uri($"http://{stranger.Endpoint}").Port);

        var (exit, said) = await CliAsync("note", "for SE1 only", "--node", $"SE1@{relay.Endpoint}");

        exit.ShouldBe(0, said);
        Se1.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("for SE1 only");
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
        HasMoved();
        var endpoint = await ByNameAsync(relay.Endpoint);

        using var client = waiting ? await NodeTargets.ConnectAsync(endpoint, null, Ct, discover: Announced(relay.Endpoint)) : NodeTargets.Connect(endpoint, null, discover: Announced(relay.Endpoint));
        (await client.SendAsync(Note("by name, somewhere new"), Ct)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();

        Se1.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("by name, somewhere new");
        (client.SocketPath, NodeTargets.Held().Entries.ShouldHaveSingleItem().Address).ShouldBe((relay.Endpoint, relay.Endpoint));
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
        HasMoved();
        var before = NodeTargets.Held().Entries.ShouldHaveSingleItem().Address;
        var endpoint = await ByNameAsync(relay.Endpoint);

        using var client = waiting ? await NodeTargets.ConnectAsync(endpoint, null, Ct, discover: Announced(relay.Endpoint)) : NodeTargets.Connect(endpoint, null, discover: Announced(relay.Endpoint));
        await Should.ThrowAsync<HttpRequestException>(async () => await client.SendAsync(Note("for SE1 only"), Ct));

        relay.Passed.ShouldNotBeEmpty();
        relay.Passed.ShouldNotContain("for SE1 only");
        // No request went out: the stranger's own answer to the sealed bytes is HTTP, so it is the path that tells.
        relay.Passed.ShouldNotContain("/api/");
        NodeTargets.Held().Entries.ShouldHaveSingleItem().Address.ShouldBe(before, "an address that proves nothing is no hint");
    }

    /// <summary>A stream is of the pairing it was opened under: what follows the node opens it again under the one that is held then.</summary>
    [Fact]
    public async Task PairingAnewWhileBothStreamsAreUpEndsThem()
    {
        await PairAsync();
        var fleet = new HeldTokenFleet(NodeTargets.TokenFile);
        var before = fleet.Peers().ShouldHaveSingleItem();
        await using var prs = before.PullRequestsAsync(Ct).GetAsyncEnumerator(Ct);
        await using var jobs = before.JobsAsync(after: null, Ct).GetAsyncEnumerator(Ct);
        // The job stream says its snapshot at once: it is up. The PR stream says nothing before SE1 has read.
        (await jobs.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBeTrue();
        var (nextRow, nextJobs) = (prs.MoveNextAsync().AsTask(), jobs.MoveNextAsync().AsTask());

        // What is held names the second it was paired in, by the node's own clock.
        await Task.Delay(TimeSpan.FromSeconds(1.1), Ct);
        await PairAsync();
        Se1.State.PutJob(new JobRow { Id = "j1", Command = "dotnet test", Cwd = "/w", Kind = JobKind.Run, State = JobState.Running, LogPath = "", Timeout = TimeSpan.FromMinutes(5), QueuedAt = _time.GetUtcNow(), StartedAt = _time.GetUtcNow() });
        Se1.State.PutPullRequests(new PullRequestsRow { ReadAt = _time.GetUtcNow(), PullRequests = [], RepoReads = [] });

        // Events the node made before the new pairing was held give rows with no job (#2265); the job put since does not come over the old stream.
        for (var more = await nextJobs.WaitAsync(TimeSpan.FromSeconds(20), Ct); more; more = await jobs.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct))
        {
            jobs.Current.Rows.ShouldBeEmpty("what comes over the old stream is not taken");
        }
        (await nextRow.WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBeFalse();
        (await before.JobsAsync(after: null, Ct).GetAsyncEnumerator(Ct).MoveNextAsync()).ShouldBeFalse("nor is it opened again as it was");

        // A relay stands where SE1 answers from here on, to read what the new stream puts on the wire.
        await using var relay = new RecordingRelay(Se1.Options.LanPort);
        var held = NodeTargets.Held();
        // Saved as the only address: KeepProved would keep SE1's own as the earlier one, which is tried beside the relay and can win.
        var paired = held.Entries.ShouldHaveSingleItem();
        held.SavePaired(paired.Name, relay.Endpoint, paired.Token, paired.Host);

        var after = fleet.Peers().ShouldHaveSingleItem();
        after.Endpoint.ShouldBe(relay.Endpoint);
        after.HeldAs.ShouldNotBe(before.HeldAs);
        await using var again = after.JobsAsync(after: null, Ct).GetAsyncEnumerator(Ct);
        (await again.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBeTrue();
        again.Current.Rows.ShouldHaveSingleItem().Id.ShouldBe("j1");
        relay.Passed.ShouldNotBeEmpty();
        relay.Passed.ShouldNotContain("HTTP/1.1");
        relay.Passed.ShouldNotContain("dotnet test");
    }

    /// <summary>They are counted in a file, so that a node that starts again does not start the count over.</summary>
    [Fact]
    public async Task ACodeThatEarlierProgramsUsedUpIsNotShown()
    {
        using var laptop = LanDeviceKey.Create();
        using var node = LanDeviceKey.Create();
        for (var i = 0; i < LanPairingLimit.InARow; i++)
        {
            var earlier = new LanPairingAsker(laptop, new LanPairingLimit(TimeProvider.System, Path.Combine(De1.Options.DataFolder, "pairing-codes.txt")));
            earlier.TryShowKey(new LanPairingAnswerer(node, new LanPairingLimit(TimeProvider.System)).Commitment, out _, out _).ShouldBeTrue($"code {i + 1}");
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
        Directory.CreateDirectory(Path.Combine(De1.Options.DataFolder, "pairing-codes.txt"));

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
        (await client.SendAsync(Note("for SE1, paired since"), Ct)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();

        Se1.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("for SE1, paired since");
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
            read.ShouldHaveSingleItem().Name.ShouldBe("SE1");
        }
    }

    [Fact]
    public async Task WhatAPairedNodeIsIsAskedEncryptedToo()
    {
        await PairAsync();
        await using var relay = new RecordingRelay(Se1.Options.LanPort);
        NodeTargets.Held().SavePaired("SE1", relay.Endpoint, NodeTargets.Held().Entries.ShouldHaveSingleItem().Token);

        (await NodeTargets.InfoAsync(relay.Endpoint, TimeSpan.FromSeconds(20), Ct)).ShouldNotBeNull().MachinePrefix.ShouldBe("SE1");

        relay.Passed.ShouldNotBeEmpty();
        foreach (var plain in new[] { "HTTP/1.1", NodeWire.NodeRoute, "machinePrefix" })
        {
            relay.Passed.ShouldNotContain(plain, Case.Insensitive);
        }
    }

    [Fact]
    public async Task TheListOfGrantsSaysWhoIsPairedWithTheNodeAndHow()
    {
        await PairAsync();

        var (exit, said) = await CliAsync("grants", "--node-socket", Se1.SocketPath);

        exit.ShouldBe(0, said);
        var line = said.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).ShouldHaveSingleItem();
        line.ShouldContain("  DE1  since ");
        line.ShouldEndWith("  paired one way, encrypted");
    }

    [Fact]
    public async Task WithoutANodeHereNothingPairsSoSe1IsNotAsked()
    {
        await De1.StopKeepingFolderAsync();
        _here = null;
        try
        {
            var output = new StringWriter();
            (await PilotCommand.InvokeCoreAsync(["connect", There, "--node-socket", Path.Combine(Path.GetTempPath(), "p2t", "nobody.sock")], Path.GetTempPath(), output, output, "cli", bySession: true, console: false, Ct, agent: true, nodeClock: _time))
                .ShouldBe(1);

            output.ToString().ShouldContain("refused: no node answers on this machine, and it is the one that pairs: start it, then ask again");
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
        _lan = new NodeLan(_state, new NodeOptions("/s", _data, LanLoopbackOnly: true), _time);
    }

    public void Dispose()
    {
        _lan.Dispose();
        _asker.Dispose();
        TestDirs.DeleteTree(_data);
    }

    // The code that this machine shows for the one that asked last, as that one works it out.
    private string? _reply;

    private async Task<(string Id, string Code)> AskAsync(string name = "LE2", LanDeviceKey? with = null)
    {
        var ticket = (await _lan.AskPairingAsync(name, bothWays: false, Ct)).Response.ShouldNotBeNull();
        var asker = new LanPairingAsker(with ?? _asker, new LanPairingLimit(_time));
        asker.TryShowKey(ticket.Commitment.ShouldNotBeNull(), out var key, out _).ShouldBeTrue();
        var reveal = _lan.ShowKey(ticket.Id, key.ShouldNotBeNull()).Response.ShouldNotBeNull().Reveal.ShouldNotBeNull();
        asker.TryFinish(reveal, out var node, out _).ShouldBeTrue();
        _reply = PairedNode.ShowCode(node.ShouldNotBeNull().Reply);
        return (ticket.Id, PairedNode.ShowCode(node.Code));
    }

    // As the person at this machine dismisses a card.
    private void Dismiss(CardRow card) => _state.CloseCard(card.Id, "dismissed", "gui").ShouldBeTrue();

    private CardRow[] Open => _state.Cards(openOnly: true);

    [Fact]
    public async Task NoCardRingsBeforeThereIsACodeToType()
    {
        var ticket = (await _lan.AskPairingAsync("LE2", bothWays: false, Ct)).Response.ShouldNotBeNull();

        Open.ShouldBeEmpty();
        (await _lan.TypeAsync(ticket.Id, "123456", byPerson: true, Ct)).Error.ShouldNotBeNull().ShouldContain("not waiting any more");
        (await _lan.GrantsAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ACodeIsGoodForFiveMinutesAndNotLongerHoweverLongItsAskerWaits()
    {
        var (id, code) = await AskAsync();
        Open.ShouldHaveSingleItem().Title.ShouldBe("LE2 wants to pair with this machine");

        for (var waited = TimeSpan.Zero; waited < NodeLan.CodeLifetime; waited += TimeSpan.FromSeconds(20))
        {
            _lan.Ticket(id).Outcome.ShouldBe("pending");
            _time.Advance(TimeSpan.FromSeconds(20));
        }
        _time.Advance(TimeSpan.FromSeconds(1));

        _lan.Ticket(id).Outcome.ShouldBe("withdrawn");
        _lan.Sweep();
        Open.ShouldBeEmpty();
        (await _lan.TypeAsync(id, code, byPerson: true, Ct)).Error.ShouldNotBeNull().ShouldContain("not waiting any more");
        (await _lan.GrantsAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAskWhoseAskerWentAwayClosesItsCardAndGivesNothing()
    {
        var (id, code) = await AskAsync();
        _time.Advance(NodeLan.PresenceLapse + TimeSpan.FromSeconds(1));

        _lan.Sweep();

        Open.ShouldBeEmpty();
        _state.Cards().Single().Outcome.ShouldBe("the asker went away");
        (await _lan.TypeAsync(id, code, byPerson: true, Ct)).Error.ShouldNotBeNull().ShouldContain("not waiting any more");
    }

    /// <summary>The earlier ask's card is that ask's: what is typed on it would go to an ask that is gone.</summary>
    [Fact]
    public async Task ANewerAskHasACardOfItsOwnAlsoBeforeTheEarlierOnesWasSwept()
    {
        await AskAsync();
        _time.Advance(NodeLan.PresenceLapse + TimeSpan.FromSeconds(1));

        var (id, _) = await AskAsync();

        Open.ShouldHaveSingleItem().Choices.ShouldAllBe(c => c.Args[0] == id);
        _state.Cards().Count(c => c.Kind == CardKinds.PairAsked).ShouldBe(2);
        _lan.Refuse(id).ShouldBeNull();
        _lan.Refuse(id).ShouldBe("that ask is not waiting any more: its asker went away, or it was answered");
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

        Open.ShouldHaveSingleItem().Title.ShouldBe("LE2 wants to pair with this machine");
        (await _lan.TypeAsync(id, code, byPerson: true, Ct)).Error.ShouldBeNull();
        _lan.Ticket(id).Outcome.ShouldBe("accepted");
        (await _lan.FinishAsync(_asker.Public, IPAddress.Loopback, new PairBack { Id = id, Name = "LE2", Host = "H" }, Ct)).Success.ShouldBeTrue();
        (await _lan.GrantsAsync(Ct)).ShouldHaveSingleItem().ShouldSatisfyAllConditions(g => g.Name.ShouldBe("LE2"), g => g.Key.ShouldBe(_asker.Public.ToString()));
    }

    [Fact]
    public async Task WhoeverAsksOverAndOverRunsOutOfCodes()
    {
        for (var i = 0; i < 5; i++)
        {
            var (id, _) = await AskAsync();
            _lan.Refuse(id).ShouldBeNull();
        }
        var ticket = (await _lan.AskPairingAsync("LE2", bothWays: false, Ct)).Response.ShouldNotBeNull();
        var asker = new LanPairingAsker(_asker, new LanPairingLimit(_time));
        asker.TryShowKey(ticket.Commitment.ShouldNotBeNull(), out var key, out _).ShouldBeTrue();

        var refused = _lan.ShowKey(ticket.Id, key.ShouldNotBeNull());

        (refused.StatusCode, refused.Error).ShouldBe((429, "This node has given out as many pairing codes as it may for now; try again in a minute"));
        _time.Advance(TimeSpan.FromMinutes(1));
        await AskAsync();
    }

    /// <summary>Whoever sits here sees nothing of an ask that is turned away over there, so a line says what stands in its way, once however often it comes.</summary>
    [Fact]
    public async Task AnAskThatIsTurnedAwayIsSaidHereOnce()
    {
        await AskAsync("XX9");

        for (var i = 0; i < 3; i++)
        {
            (await _lan.AskPairingAsync("LE2", bothWays: true, Ct)).StatusCode.ShouldBe(409);
        }

        var line = _state.Cards().Single(c => c.Kind == CardKinds.PairTurnedAway);
        (line.Bin, line.Title, line.ThisMachineOnly).ShouldBe((CardBin.Handled, "LE2 asked to pair and was turned away", true));
        line.Detail.ShouldBe("An ask of XX9 waits here, and one is taken at a time. When that is not yours, refuse it, or start the pairing on this machine.");
    }

    [Fact]
    public async Task OneThatAsksAndShowsNoKeyDoesNotKeepOthersOut()
    {
        var silent = (await _lan.AskPairingAsync("XX9", bothWays: true, Ct)).Response.ShouldNotBeNull();
        for (var waited = TimeSpan.Zero; waited <= NodeLan.KeyLimit; waited += TimeSpan.FromSeconds(5))
        {
            _lan.Ticket(silent.Id).Outcome.ShouldBe("pending");
            _time.Advance(TimeSpan.FromSeconds(5));
        }

        await AskAsync();

        _lan.Ticket(silent.Id).Outcome.ShouldBe("withdrawn");
        Open.ShouldHaveSingleItem().Title.ShouldBe("LE2 wants to pair with this machine");
    }

    [Fact]
    public async Task ACodeThatWasTypedIsWaitedForNoLongerThanTheOther()
    {
        var (id, code) = await AskAsync();
        (await _lan.TypeAsync(id, code, byPerson: true, Ct)).Error.ShouldBeNull();
        Open.ShouldHaveSingleItem().Kind.ShouldBe(CardKinds.PairReply);

        _time.Advance(NodeLan.CodeLifetime + TimeSpan.FromSeconds(1));
        _lan.Sweep();

        Open.ShouldBeEmpty();
        _state.Cards().Single(c => c.Kind == CardKinds.PairReply).Outcome.ShouldBe("nobody typed the code on LE2 in time, so nothing was let in");
        (await _lan.FinishAsync(_asker.Public, IPAddress.Loopback, new PairBack { Id = id, Name = "LE2", Host = "H" }, Ct)).StatusCode.ShouldBe(409);
        (await _lan.GrantsAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task APairingIsStoppedHereEvenAfterItsCodeWasTyped()
    {
        var (id, code) = await AskAsync();
        (await _lan.TypeAsync(id, code, byPerson: true, Ct)).Error.ShouldBeNull();

        _lan.Refuse(id).ShouldBeNull();

        Open.ShouldBeEmpty();
        (await _lan.FinishAsync(_asker.Public, IPAddress.Loopback, new PairBack { Id = id, Name = "LE2", Host = "H" }, Ct)).StatusCode.ShouldBe(409);
        (await _lan.GrantsAsync(Ct)).ShouldBeEmpty();
    }

    /// <summary>The first machine's person never typed the second code, and another pairing is begun: its card has its own code, and only that one can still be finished.</summary>
    [Theory]
    [InlineData("LE2")]
    [InlineData("SO2")]
    public async Task APairingThatWasNotFinishedLeavesItsPlaceToTheNext(string next)
    {
        using var other = LanDeviceKey.Create();
        var (first, code) = await AskAsync();
        (await _lan.TypeAsync(first, code, byPerson: true, Ct)).Error.ShouldBeNull();
        var before = Open.ShouldHaveSingleItem();

        var (second, nextCode) = await AskAsync(next, next == "LE2" ? _asker : other);
        (await _lan.TypeAsync(second, nextCode, byPerson: true, Ct)).Error.ShouldBeNull();

        var reply = Open.ShouldHaveSingleItem();
        (reply.Kind, reply.Pairing.ShouldNotBeNull().Name).ShouldBe((CardKinds.PairReply, next));
        reply.Title.ShouldBe($"Type {_reply} on {next}");
        _state.FindCard(before.Id).ShouldNotBeNull().Outcome.ShouldBe($"a newer pairing came, with {next}, and nothing was let in");
        (await _lan.FinishAsync(_asker.Public, IPAddress.Loopback, new PairBack { Id = first, Name = "LE2", Host = "H" }, Ct)).StatusCode.ShouldBe(409);
        (await _lan.GrantsAsync(Ct)).ShouldBeEmpty();
        (await _lan.FinishAsync((next == "LE2" ? _asker : other).Public, IPAddress.Loopback, new PairBack { Id = second, Name = next, Host = "H" }, Ct)).Success.ShouldBeTrue();
        (await _lan.GrantsAsync(Ct)).ShouldHaveSingleItem().Name.ShouldBe(next);
    }

    /// <summary>A dismissed card was one ask's. When the same machine asks again, a card rings again.</summary>
    [Fact]
    public async Task AMachineWhoseAskWasDismissedMayAskAgain()
    {
        var (id, _) = await AskAsync();
        Dismiss(Open.ShouldHaveSingleItem());
        _lan.Sweep();
        _lan.Ticket(id).Outcome.ShouldBe("declined");

        var (again, code) = await AskAsync();

        Open.ShouldHaveSingleItem().Title.ShouldBe("LE2 wants to pair with this machine");
        _lan.Ticket(again).Outcome.ShouldBe("pending");
        (await _lan.TypeAsync(again, code, byPerson: true, Ct)).Error.ShouldBeNull();
    }

    /// <summary>The card with the second code can be dismissed too, which is a no there as on any other: nobody is let in, however right the code is that is typed on the other machine.</summary>
    [Fact]
    public async Task ADismissalOfTheSecondCodeIsANoToo()
    {
        var (id, code) = await AskAsync();
        (await _lan.TypeAsync(id, code, byPerson: true, Ct)).Error.ShouldBeNull();

        Dismiss(Open.ShouldHaveSingleItem());

        (await _lan.FinishAsync(_asker.Public, IPAddress.Loopback, new PairBack { Id = id, Name = "LE2", Host = "H" }, Ct)).StatusCode.ShouldBe(409);
        (await _lan.GrantsAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public void APairingThatANodeWasInAsItStoppedIsOverWhenItStartsAgain()
    {
        foreach (var kind in new[] { CardKinds.PairAsked, CardKinds.PairCode, CardKinds.PairReply })
        {
            _state.RaiseCard(CardBin.Ring, kind, Verbs.NodeTarget, kind, thisMachineOnly: true, pairing: new PairingRow { Name = "SE1", Waits = true });
        }

        _lan.Sweep();

        Open.ShouldBeEmpty();
    }
}
