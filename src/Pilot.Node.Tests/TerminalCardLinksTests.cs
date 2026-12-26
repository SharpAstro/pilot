using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Card ids in terminal output are links to <c>pilot://card/&lt;id&gt;</c> (#1484 part 2): in the Markdown the rich renderer gets (which Console.Lib
/// writes as OSC 8 for any absolute URI), and in the node's reply lines when the host says its terminal takes links. Markdown and plain keep the bare id.
/// </summary>
public sealed class TerminalCardLinksTests : IAsyncLifetime
{
    private const string Esc = "\u001b";
    private const string Bel = "\u0007";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node
    {
        get => _nodeOrNull ?? throw new InvalidOperationException("InitializeAsync has not run: _node is not set yet");
        set => _nodeOrNull = value;
    }

    public async ValueTask InitializeAsync() => _node = await NodeHarness.StartAsync(Ct);

    public async ValueTask DisposeAsync() => await _node.DisposeAsync();

    private static string Osc8(string url, string text) => $"{Esc}]8;;{url}{Bel}{text}{Esc}]8;;{Bel}";

    private static CardRow Card(string id) => new()
    {
        Id = id, Bin = CardBin.ForYou, Kind = "test", Subject = "node", Title = "Look at me", State = CardState.Open, At = DateTimeOffset.UnixEpoch, Choices = [],
    };

    private static SnapshotEvent Snapshot(CardRow[] cards, FlightRow[]? flights = null) => new()
    {
        Seq = 1, At = DateTimeOffset.UnixEpoch, Stream = "s", Notes = [], Sessions = [], Cards = cards, Flights = flights ?? [],
    };

    [Fact]
    public void RichCardsCarryEachIdAsALink()
    {
        var markdown = CardsMarkdown.Build(Snapshot([Card("c3"), Card("PIL1410c4")]), links: true);
        markdown.ShouldContain("## [c3](pilot://card/c3) · for you");
        markdown.ShouldContain("## [PIL1410c4](pilot://card/PIL1410c4) · for you");
    }

    [Fact]
    public void RichCardsOfAnotherNodeCarryItsNameInTheLink()
    {
        CardsMarkdown.Build(Snapshot([Card("c3")]), links: true, node: "DE1").ShouldContain("[c3](pilot://card/c3?node=DE1)");
    }

    [Fact]
    public void MarkdownCardsKeepTheBareId()
    {
        var markdown = CardsMarkdown.Build(Snapshot([Card("c3")]));
        markdown.ShouldContain("## c3 · for you");
        markdown.ShouldNotContain("pilot://");
    }

    private static SnapshotEvent CappedFlight(string cardId) => Snapshot(
        [Card(cardId) with { Kind = CardKinds.CiCap, Subject = Verbs.FlightTarget("TIA1") }],
        [new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = "r", Issue = 1, Branch = "flight/tia1", Worktree = "w", Base = "main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch, Ci = new FlightCi { CappedWhy = "past it", CappedAt = DateTimeOffset.UnixEpoch },
        }]);

    [Fact]
    public void RichStatusLinksTheCardItNames()
    {
        StatusMarkdown.Build(CappedFlight("c7"), links: true).ShouldContain("card [c7](pilot://card/c7)");
        StatusMarkdown.Build(CappedFlight("c7"), links: true, node: "DE1").ShouldContain("card [c7](pilot://card/c7?node=DE1)");
    }

    [Fact]
    public void MarkdownStatusKeepsTheBareId()
    {
        var markdown = StatusMarkdown.Build(CappedFlight("c7"));
        markdown.ShouldContain("card c7");
        markdown.ShouldNotContain("pilot://card");
    }

    private async Task<(string Said, List<(string Format, string Markdown)> Rendered)> Cards(string format)
    {
        var rendered = new List<(string, string)>();
        RichOutput rich = (f, markdown, _, output, error) =>
        {
            rendered.Add((f, markdown));
            return Task.FromResult(f is "rich");
        };
        var output = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, "cards", "--output-format", format], _node.Folder, output, new StringWriter(), Ct, rich: rich);
        exit.ShouldBe(0);
        return (output.ToString(), rendered);
    }

    [Fact]
    public async Task OnlyTheRichPathHandsTheRendererLinks()
    {
        var card = _node.State.RaiseCard(CardBin.ForYou, "test", "node", "Look at me");
        var (_, rich) = await Cards("rich");
        rich.Single().Markdown.ShouldContain($"[{card.Id}](pilot://card/{card.Id})");

        var (markdown, _) = await Cards("markdown");
        markdown.ShouldContain($"## {card.Id} · ");
        markdown.ShouldNotContain("pilot://");

        var (plain, none) = await Cards("plain");
        plain.ShouldNotContain("pilot://");
        plain.ShouldContain(card.Id);
        none.ShouldBeEmpty();
    }

    [Fact]
    public void AReplyLineLinksCardIdsOnWordBoundariesWhenTheHostTakesLinks()
    {
        CardLinks.Osc8("ok: dismiss card/c3", enabled: true).ShouldBe($"ok: dismiss card/{Osc8("pilot://card/c3", "c3")}");
        CardLinks.Osc8("asked: card PIL1410c3 offers it, then c12.", enabled: true)
            .ShouldBe($"asked: card {Osc8("pilot://card/PIL1410c3", "PIL1410c3")} offers it, then {Osc8("pilot://card/c12", "c12")}.");
    }

    [Fact]
    public void AnIdInsideAnotherWordIsNotLinked()
    {
        CardLinks.Osc8("abc12 and tic3 and c3x and xc3", enabled: true).ShouldBe("abc12 and tic3 and c3x and xc3");
    }

    [Fact]
    public void AHashLikeTokenIsNotLinkedButAFlightCardWithASuffixIs()
    {
        // A commit hash ("deadbeef1c3": letters, digits, then c3) once read as a flight's card (R1.5): free text takes the flight code in capitals.
        CardLinks.Osc8("merged at deadbeef1c3 and 1a2b3c4", enabled: true).ShouldBe("merged at deadbeef1c3 and 1a2b3c4");
        CardLinks.Osc8("TIA1611cc3", enabled: true).ShouldBe(Osc8("pilot://card/TIA1611cc3", "TIA1611cc3"));
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(true, "xterm-256color", true)]
    [InlineData(true, "dumb", false)]
    [InlineData(true, "DUMB", false)]
    [InlineData(false, "xterm-256color", false)]
    public void ATerminalTakesLinksOnlyWhenItsStreamTakesEscapesAndTermIsNotDumb(bool streamTakesEscapes, string? term, bool takes)
    {
        // R1.4: a redirected stream, NO_COLOR or a Windows console without VT processing (StreamColor says None), and TERM=dumb, all get bare ids.
        CardLinks.TerminalTakesLinks(streamTakesEscapes, term).ShouldBe(takes);
    }

    [Theory]
    [InlineData("DE1", false, "DE1")]
    [InlineData("DE1", true, null)]
    [InlineData(null, false, null)]
    [InlineData("", false, null)]
    [InlineData("SE1@10.0.0.9:47731", false, "SE1")]
    [InlineData("10.0.0.9:47731", false, "10.0.0.9:47731")]
    public void ALinksNodeIsTheNamedNodeUnlessItResolvedToThisMachine(string? named, bool here, string? expected)
    {
        // R1.7: this node may be named by its machine property or display name, not only its host's; ResolveAsync's Here decides, whatever the name.
        PilotCommand.OtherNodeOf(named, here).ShouldBe(expected);
    }

    [Fact]
    public void AReplyLineIsUnchangedByteForByteWhenTheHostTakesNoLinks()
    {
        const string line = "ok: dismiss card/c3 (PIL1410c3)";
        CardLinks.Osc8(line, enabled: false).ShouldBeSameAs(line);
    }

    [Fact]
    public void AReplyLineOfAnotherNodeCarriesItsNameInTheLinkForCardIdsArePerNode()
    {
        // pilot dismiss c3 --node DE1 names DE1's c3: a link without ?node= would open this node's c3 (or the missed toast).
        var said = new StringWriter();
        var writer = new CardLinkWriter(said, () => "DE1");
        writer.WriteLine("ok: dismiss card/c3");
        said.ToString().ShouldBe($"ok: dismiss card/{Osc8("pilot://card/c3?node=DE1", "c3")}{Environment.NewLine}");

        var here = new StringWriter();
        new CardLinkWriter(here, () => null).WriteLine("ok: c3");
        here.ToString().ShouldBe($"ok: {Osc8("pilot://card/c3", "c3")}{Environment.NewLine}");
    }

    private async Task<string> Dismiss(bool terminalLinks)
    {
        // A subject of its own per call: raising the same kind and subject again gives back the card already dismissed.
        var card = _node.State.RaiseCard(CardBin.ForYou, "test", terminalLinks ? "linked" : "bare", "Look at me");
        var output = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, "dismiss", card.Id, "nothing to do"], _node.Folder, output, new StringWriter(), Ct, terminalLinks: terminalLinks);
        exit.ShouldBe(0, output.ToString());
        return output.ToString().Replace(Osc8($"pilot://card/{card.Id}", card.Id), "<link>").Replace(card.Id, "<id>");
    }

    [Fact]
    public async Task TheDismissReplyLinksTheCardOnlyWhenTheHostSaysSo()
    {
        var plain = await Dismiss(terminalLinks: false);
        plain.ShouldNotContain(Esc);
        plain.ShouldContain("<id>");

        var linked = await Dismiss(terminalLinks: true);
        linked.ShouldContain("<link>");
        linked.ShouldNotContain("<id>");
    }
}
