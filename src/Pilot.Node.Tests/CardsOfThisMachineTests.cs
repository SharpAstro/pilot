using System.Collections.Concurrent;
using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A card that is shown on its own machine only (<see cref="CardRow.ThisMachineOnly"/>), as a pairing's is: a window on another machine showed it beside its own, two cards of one
/// pairing with nothing to say which of them was meant for whoever sat there. No other machine is sent it, whatever that one may command, and none answers it.
/// </summary>
public sealed class CardsOfThisMachineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A client's queue that applies what it is sent, as a window does: one with a gap in its numbers throws there.</summary>
    private sealed class Reader(bool elsewhere) : INodeEventSink
    {
        public NodeMirror Mirror { get; } = new();

        public ConcurrentQueue<string> Messages { get; } = new();

        public int Capacity => 1000;

        public bool Elsewhere => elsewhere;

        public string[] Shown => [.. Mirror.Cards.Values.Select(c => c.Title).Order(StringComparer.Ordinal)];

        public bool TryWrite(byte[] message)
        {
            Messages.Enqueue(System.Text.Encoding.UTF8.GetString(message));
            Mirror.Apply(JsonSerializer.Deserialize(message, PilotJsonContext.Default.NodeEvent).ShouldNotBeNull());
            return true;
        }

        public void Overflowed() => throw new InvalidOperationException("this reader keeps up");
    }

    private static CardRow Raise(NodeState state, string title, bool thisMachineOnly) =>
        state.RaiseCard(CardBin.Ring, "test", $"about {title}", title, thisMachineOnly: thisMachineOnly);

    private static Reader Attach(NodeState state, bool elsewhere, string? scope = null, long? since = null)
    {
        var reader = new Reader(elsewhere);
        if (since is { } from)
        {
            // What it had when its connection dropped.
            reader.Mirror.Apply(new SnapshotEvent { Seq = from, At = DateTimeOffset.UnixEpoch, Stream = state.Stream, Sessions = [], Notes = [] });
        }
        state.Subscribe(since, since is null ? null : state.Stream, reader, scope);
        return reader;
    }

    [Fact]
    public void AWindowOnAnotherMachineIsSentNothingOfItAndItsNumbersRunOn()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var (here, there) = (Attach(state, elsewhere: false), Attach(state, elsewhere: true));

        var ours = Raise(state, "Ours: a code to compare", thisMachineOnly: true);
        var all = Raise(state, "For everybody", thisMachineOnly: false);
        state.CloseCard(ours.Id, "answered", "tests");

        here.Shown.ShouldBe(["For everybody", "Ours: a code to compare"]);
        there.Shown.ShouldBe(["For everybody"]);
        there.Messages.ShouldAllBe(m => !m.Contains("a code to compare"));
        (there.Mirror.Seq, here.Mirror.Seq).ShouldBe((state.Seq, state.Seq), "the numbers of both have no gap, or a window would start over");
        // Only the card that is not for everybody says so.
        (state.FindCard(ours.Id).ShouldNotBeNull().ThisMachineOnly, all.ThisMachineOnly).ShouldBe((true, false));
        here.Messages.Single(m => m.Contains("For everybody")).ShouldNotContain("thisMachineOnly");
    }

    [Theory]
    [InlineData(SnapshotScopes.Full)]
    [InlineData(SnapshotScopes.InPlay)]
    public void NorIsItInWhatOneStartsFrom(string scope)
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        Raise(state, "Ours", thisMachineOnly: true);
        Raise(state, "For everybody", thisMachineOnly: false);

        Attach(state, elsewhere: false, scope).Shown.ShouldBe(["For everybody", "Ours"]);
        Attach(state, elsewhere: true, scope).Shown.ShouldBe(["For everybody"]);
    }

    [Fact]
    public void NorInTheHistoryItAsksFor()
    {
        var clock = new InPlaySnapshotTests.Clock(InPlaySnapshotTests.Now);
        var state = new NodeState(new InMemoryJournal(), clock);
        foreach (var card in new[] { Raise(state, "Ours", thisMachineOnly: true), Raise(state, "For everybody", thisMachineOnly: false) })
        {
            state.CloseCard(card.Id, "answered", "tests");
        }
        // Closed long enough ago to be left out of the first snapshot.
        clock.Set(InPlaySnapshotTests.Now + InPlayWindows.CardsClosed + TimeSpan.FromMinutes(1));

        var (here, there) = (Attach(state, elsewhere: false, SnapshotScopes.InPlay), Attach(state, elsewhere: true, SnapshotScopes.InPlay));
        (here.Shown.Length, there.Shown.Length).ShouldBe((0, 0));
        state.SendHistory(here);
        state.SendHistory(there);

        here.Shown.ShouldBe(["For everybody", "Ours"]);
        there.Shown.ShouldBe(["For everybody"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NorInWhatItMissedWhileItWasAway(bool restarted)
    {
        var journal = new InMemoryJournal();
        var state = new NodeState(journal, TimeProvider.System);
        Raise(state, "For everybody first", thisMachineOnly: false);
        var from = state.Seq;
        Raise(state, "Ours", thisMachineOnly: true);
        Raise(state, "For everybody second", thisMachineOnly: false);
        if (restarted)
        {
            // The changes a node holds after a restart are those of its journal, made into messages again.
            state = new NodeState(journal, TimeProvider.System);
        }

        var there = Attach(state, elsewhere: true, since: from);

        there.Shown.ShouldBe(["For everybody second"]);
        there.Mirror.Seq.ShouldBe(state.Seq);
        Attach(state, elsewhere: false, since: from).Shown.ShouldBe(["For everybody second", "Ours"]);
    }

    [Fact]
    public async Task NorWhatWasDecidedOnItNorWhatCameOfACommandOnIt()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");
        using var se2 = new PairedTestMachine();
        var (here, there) = (Attach(node.State, elsewhere: false), Attach(node.State, elsewhere: true));
        await se2.AskAsync(node, "me@se2");
        var card = node.State.Cards(openOnly: true).Single(c => c.Kind == CardKinds.PairAsked);

        // One it does not offer is refused, with all that it does; and a no is a decision.
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = ["perhaps"], Who = "gui" }, Ct))
            .Response.ShouldNotBeNull().Error.ShouldNotBeNull().ShouldContain(card.Choices[0].Label);
        (await PairedTestMachine.AnswerAsync(node, CardKinds.PairAsked, 1)).Response.ShouldNotBeNull().Error.ShouldBeNull();

        var decided = node.State.Decisions().ShouldHaveSingleItem();
        (decided.Question, decided.Choice, decided.ThisMachineOnly).ShouldBe((card.Title, "Refuse me@se2", true));
        here.Messages.ShouldContain(m => m.Contains("\"kind\":\"decision\"") && m.Contains(card.Title));
        there.Messages.ShouldAllBe(m => !m.Contains("me@se2"));
        // Of a card for everybody they are told both.
        var all = Raise(node.State, "For everybody", thisMachineOnly: false);
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Dismiss, Target = Verbs.CardTarget(all.Id), Who = "gui" }, Ct)).Success.ShouldBeTrue();
        there.Messages.ShouldContain(m => m.Contains("\"kind\":\"decision\"") && m.Contains("For everybody"));
        there.Messages.ShouldContain(m => m.Contains("\"kind\":\"commandResult\"") && m.Contains(all.Id));
    }

    [Fact]
    public void NorIsItInTheDigestWhichEveryMachineShows()
    {
        var clock = new InPlaySnapshotTests.Clock(InPlaySnapshotTests.Now);
        var state = new NodeState(new InMemoryJournal(), clock);
        Raise(state, "Ours", thisMachineOnly: true);
        Raise(state, "For everybody", thisMachineOnly: false);
        state.RaiseCard(CardBin.Handled, "test", "about ours", "Ours was refused", thisMachineOnly: true);
        state.RecordDecision(Verbs.NodeTarget, DecisionKinds.Card, "Ours", ["Refuse ours"], "Refuse ours", "se1-watchtower", DecisionByKinds.Watchtower, "at the person's word", thisMachineOnly: true);
        var digest = new Digest(state, clock) { Autopilot = () => true };

        var (title, detail) = digest.Compose(InPlaySnapshotTests.Now.AddHours(-1), InPlaySnapshotTests.Now.AddHours(1));

        title.ShouldContain("1 card open");
        detail.ShouldContain("open: For everybody");
        detail.ShouldContain("Handled: nothing.");
        detail.ShouldNotContain("ours", Case.Insensitive);
        Digest.NewsItems(state, digest.Raise(InPlaySnapshotTests.Now.AddHours(1))).ShouldAllBe(item => !item.Contains("Ours"));
    }

    [Fact]
    public void NorIsItAmongWhatHasGoneStale()
    {
        var clock = new InPlaySnapshotTests.Clock(InPlaySnapshotTests.Now);
        var state = new NodeState(new InMemoryJournal(), clock);
        Raise(state, "Ours", thisMachineOnly: true);
        var all = Raise(state, "For everybody", thisMachineOnly: false);
        clock.Set(InPlaySnapshotTests.Now.AddHours(NodeSettings.DefaultStaleCardHours + 1));

        StaleSection.Read(state, clock.GetUtcNow(), new StaleBounds()).ShouldHaveSingleItem().Subject.ShouldBe(all.Id);
    }

    /// <summary>Another machine asks for them, to make a summary of the whole fleet, and is sent the one that this node makes of its own.</summary>
    [Fact]
    public async Task NorIsItInTheRecordsThatASummaryIsMadeFrom()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");
        using var de1 = new PairedTestMachine();
        using var se2 = new PairedTestMachine();
        using var fromDe1 = NodeClient.Remote($"127.0.0.1:{node.Options.LanPort}", await de1.PairWithAsync(node, "me@de1"), "SE1", de1.Keys);
        async Task<string?> RecordsAsync(NodeClient client)
        {
            var records = (await client.SendAsync(new CommandRequest { Verb = Verbs.Records, Target = Verbs.NodeTarget, Who = "summary" }, Ct)).Response.ShouldNotBeNull();
            records.Error.ShouldBeNull();
            return records.Made;
        }
        await se2.AskAsync(node, "me@se2");
        node.State.Cards(openOnly: true).ShouldContain(c => c.Kind == CardKinds.PairAsked);

        // With nothing but that there is nothing to say, so that no summary is made of it either.
        SummaryRecords.Fingerprint(node.State).ShouldBeEmpty();
        (await RecordsAsync(fromDe1)).ShouldBeNull();
        (await RecordsAsync(node.Client)).ShouldBeNull();
        Raise(node.State, "For everybody", thisMachineOnly: false);
        var records = (await RecordsAsync(fromDe1)).ShouldNotBeNull();
        records.ShouldContain("For everybody");
        records.ShouldNotContain("me@se2");
    }

    /// <summary>Whoever raises it: it says what was asked there, or what was done with it.</summary>
    [Fact]
    public void NorACardThatIsAboutIt()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var there = Attach(state, elsewhere: true);
        var (ours, all) = (Raise(state, "Ours", thisMachineOnly: true), Raise(state, "For everybody", thisMachineOnly: false));

        state.RaiseCard(CardBin.Handled, "test", Verbs.CardTarget(ours.Id), "Ours was answered").ThisMachineOnly.ShouldBeTrue();
        state.RaiseCard(CardBin.ForYou, "test", Verbs.NodeTarget, $"Look at {ours.Id}", aboutCard: ours.Id).ThisMachineOnly.ShouldBeTrue();
        state.RaiseCard(CardBin.Handled, "test", Verbs.CardTarget(all.Id), "Answered").ThisMachineOnly.ShouldBeFalse();

        there.Shown.ShouldBe(["Answered", "For everybody"]);
    }

    /// <summary>An assistant here may say no. Two lines say so: one of its answer, and one of what the answer ran, which is about the node.</summary>
    [Fact]
    public async Task NorWhatAnAssistantAnsweredOnIt()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");
        using var se2 = new PairedTestMachine();
        var there = Attach(node.State, elsewhere: true);
        await se2.AskAsync(node, "me@se2");

        (await PairedTestMachine.AnswerAsync(node, CardKinds.PairAsked, 1, who: "se1-helper", agent: true)).Response.ShouldNotBeNull().Error.ShouldBeNull();

        var lines = node.State.Cards().Where(c => c.Kind == CardKinds.NodeRan).ToArray();
        (lines.Length, lines.All(c => c.ThisMachineOnly)).ShouldBe((2, true));
        there.Shown.ShouldBeEmpty();
        there.Messages.ShouldAllBe(m => !m.Contains("me@se2"));
    }

    [Fact]
    public async Task AnotherMachineOfTheFleetNeitherShowsAPairingsCardNorAnswersIt()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");
        using var de1 = new PairedTestMachine();
        using var se2 = new PairedTestMachine();
        var endpoint = $"127.0.0.1:{node.Options.LanPort}";
        using var fromDe1 = NodeClient.Remote(endpoint, await de1.PairWithAsync(node, "me@de1"), "SE1", de1.Keys);
        // The next one asks, and its card is up on SE1.
        await se2.AskAsync(node, "me@se2");
        var card = node.State.Cards(openOnly: true).Single(c => c.Kind == CardKinds.PairAsked);

        (await CardsOf(node.Client)).ShouldContain(c => c.Id == card.Id);
        (await CardsOf(fromDe1)).ShouldNotContain(c => c.Kind == CardKinds.PairAsked);

        const string Said = "is for the person at SE1: it is shown there only, and answered there";
        var tell = new CommandRequest { Verb = Verbs.Tell, Target = Verbs.CardTarget(card.Id), Args = ["is", "this", "right?"], Who = "gui" };
        var ring = new CommandRequest { Verb = Verbs.Raise, Target = Verbs.CardTarget(card.Id), Args = ["ring", "Say yes to it"], Who = "gui" };
        var shown = await fromDe1.ShowCardAsync(card.Id, Ct);
        (shown.Card, shown.NodeRefused).ShouldBe((null, true), "it is the node's last word on that card, so a window that a link opened says it at once");
        shown.Refusal.ShouldNotBeNull().ShouldContain(Said);
        foreach (var command in new[]
        {
            // The no as well: whoever refuses has to have seen what is asked.
            new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = ["1"], Who = "gui" },
            new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = ["2"], Who = "gui" },
            new CommandRequest { Verb = Verbs.Dismiss, Target = Verbs.CardTarget(card.Id), Who = "gui" },
            // The first would bring the card's words into the watchtower's chat, which DE1 shows, and the second DE1's words onto the card.
            tell, ring,
        })
        {
            (await fromDe1.SendAsync(command, Ct)).Response.ShouldNotBeNull().Error.ShouldNotBeNull().ShouldContain(Said);
        }

        node.State.FindCard(card.Id).ShouldBe(card);
        (await node.Client.ShowCardAsync(card.Id, Ct)).Card.ShouldNotBeNull();
        // Nor is it told how the card was closed.
        (await PairedTestMachine.AnswerAsync(node, CardKinds.PairAsked, 1)).Response.ShouldNotBeNull().Error.ShouldBeNull();
        (await fromDe1.SendAsync(ring, Ct)).Response.ShouldNotBeNull().Error.ShouldNotBeNull().ShouldContain(Said);
    }

    private static async Task<CardRow[]> CardsOf(NodeClient client)
    {
        await using var events = await client.OpenEventsAsync(since: null, stream: null, Ct, scope: SnapshotScopes.InPlay);
        return (await events.ReadAsync(Ct)).ShouldBeOfType<SnapshotEvent>().Cards.ShouldNotBeNull();
    }
}
