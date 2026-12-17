using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// A leg named in running text carries its tip (#954): the one word rule (<see cref="LegWords"/>), a card in the panel, on the page and as a toast, the
/// Summary card, and a chat message; an ordinary word that equals a leg's name shows none, and a second frame with the same book walks and parses nothing.
/// </summary>
public sealed class LegNamesInTextTests
{
    private static readonly DateTimeOffset At = Live.At;

    private static FlightRow Flight(string code, string title) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "/r/pilot", Issue = 954, Title = title, Branch = $"flight/{code}",
        Worktree = $"/r/pilot/.claude/worktrees/{code}", Base = "main", State = FlightState.Flying, CreatedAt = At.AddHours(-2),
    };

    private static LegRow Leg(string flight, string name) => new()
    {
        Flight = flight, Name = name, Order = 1, Goal = $"Goal of {name}. More.", DoneWhen = "d", State = LegState.Flying,
        Worker = $"se1-{flight.ToLowerInvariant()}-{name}", Validator = $"se1-{flight.ToLowerInvariant()}-{name}-validator",
    };

    // PIL954: leg-names-in-text, review, parser. PIL955: parser, render-pass. A leg called review is in PIL954 only; parser is in both.
    private static LegBook Book() => LegBook.For(
        [
            FlightLine.Build([Flight("PIL954", "Say what a leg is")], [], At, [Leg("PIL954", "leg-names-in-text"), Leg("PIL954", "review"), Leg("PIL954", "parser")]).Single(),
            FlightLine.Build([Flight("PIL955", "Second flight")], [], At, [Leg("PIL955", "parser"), Leg("PIL955", "render-pass")]).Single(),
        ], null);

    private static string?[] Named(string text, LegBook book, string? flight = null)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return [.. LegWords.Scan(words, book, flight).Select(n => n is { } hit ? $"{hit.Code}/{hit.Leg}" : null)];
    }

    // ---- the word rule

    [Theory]
    [InlineData("PIL954/review", "PIL954/review")]
    [InlineData("(`PIL954/leg-names-in-text`,", "PIL954/leg-names-in-text")]
    [InlineData("\"PIL955/parser.\"", "PIL955/parser")]
    [InlineData("se1-pil954-review", "PIL954/review")]
    [InlineData("se1-pil954-review-validator", "PIL954/review")]
    [InlineData("PIL954/nothing", null)]
    public void ACodeSlashLegAndASessionNameAlwaysNameTheirLeg(string word, string? expected) =>
        Named(word, Book()).ShouldBe([expected]);

    [Fact]
    public void ABareNameNamesALegBesideTheWordLegWhenOneLegHasThatName()
    {
        Named("Redo leg review now", Book()).ShouldBe([null, null, "PIL954/review", null]);
        Named("the review leg failed", Book()).ShouldBe([null, "PIL954/review", null, null]);
        Named("a (`leg` \"render-pass\")", Book()).ShouldBe([null, null, "PIL955/render-pass"]);
    }

    [Fact]
    public void ABareNameInOrdinaryProseIsAnOrdinaryWord()
    {
        Named("The review of the parser went well", Book()).ShouldAllBe(n => n == null);
    }

    [Fact]
    public void ADashedBareNameNamesItsLegWhenTheFlightInViewHasOneOrOnlyOneLegHasThatName()
    {
        // Only one leg has the name.
        Named("then render-pass ran", Book()).ShouldBe([null, "PIL955/render-pass", null]);
        // The flight last named in the paragraph has such a leg.
        Named("PIL954/review ok, leg-names-in-text next", Book()).ShouldBe(["PIL954/review", null, "PIL954/leg-names-in-text", null]);
        // Without a dash a bare name with no leg beside it is ordinary even if the flight has it.
        Named("PIL954 then parser next", Book()).ShouldAllBe(n => n == null);
    }

    [Fact]
    public void ANameTwoLegsShareIsAmbiguousUnlessTheFlightInViewHasIt()
    {
        // parser is in both flights: beside "leg" it names nothing without a flight in view...
        Named("Redo leg parser", Book()).ShouldAllBe(n => n == null);
        // ...and names the flight's own once a flight was named in the paragraph (or is the card's).
        Named("PIL955 has leg parser", Book()).ShouldBe([null, null, null, "PIL955/parser"]);
        Named("Redo leg parser", Book(), "PIL954").ShouldBe([null, null, "PIL954/parser"]);
    }

    [Fact]
    public void ACardsOwnLegIsNamedByTheSameRuleWithItsFlightAsContext()
    {
        var leg = new CardLeg("PIL954", "parser");
        // As a card builds its text: the book may not hold the card's leg yet.
        var text = new LegText(LegBook.Empty, leg.Code, lookup: new CardLegLookup(LegBook.Empty, leg));
        LegNamed? Of(string words, int at) => text.Scan(words.Split(' '))[at];
        var own = new LegNamed("PIL954", "parser");
        Of("PIL954/parser, failed", 0).ShouldBe(own);
        Of("Redo leg parser", 2).ShouldBe(own);
        Of("the parser leg", 1).ShouldBe(own);
        Of("The parser of it", 1).ShouldBeNull();
        Of("PIL955/parser", 0).ShouldBeNull();
    }

    [Fact]
    public void ACardsOwnLegTheBookDoesNotHoldYetMakesANameOfAnotherFlightAmbiguous()
    {
        // The book holds one render-pass, of PIL955; the card is about another flight's, not in the book yet.
        var lookup = new CardLegLookup(Book(), new CardLeg("PIL999", "render-pass"));
        lookup.Named("render-pass").ShouldBe(2);
        lookup.OnlyOne("render-pass", out _).ShouldBeFalse();
        // After a third flight is named the word could be either, so it names neither.
        LegWords.Scan(["PIL954", "then", "render-pass"], lookup, "PIL999").ShouldAllBe(n => n == null);
        // With the book's own the only one, it is the card's.
        var held = new CardLegLookup(Book(), new CardLeg("PIL955", "render-pass"));
        held.OnlyOne("render-pass", out var code).ShouldBeTrue();
        code.ShouldBe("PIL955");
    }

    // ---- cards

    private static IEnumerable<string> Tips(Layout.Node node, float width = 420f)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 1600);
        var arranged = Layout.Engine.Arrange(node, new Rect<float>(0, 0, width, 1600), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        return [.. arranged.Select(a => a.Node.Tooltip).OfType<string>()];
    }

    private static CardRow Card(string title, string? summary, string? detail = null) => new()
    {
        Id = "c1", Bin = CardBin.Ring, Kind = "leg-failed", Subject = "flight/PIL954/leg-names-in-text", Title = title, Summary = summary, Detail = detail ?? "",
        At = At, State = CardState.Open,
    };

    private static CardsView<RgbaImage> View(RgbaImageRenderer renderer) => new(renderer) { FontPath = SessionsCapture.FontPath, Legs = Book() };

    [Fact]
    public void ACardInPanelPageAndToastGivesItsOwnLegAndTheOtherLegsInItsTextTheirTips()
    {
        var card = Card("leg-names-in-text failed", "PIL954/leg-names-in-text stopped. Redo leg review, or look at PIL955/render-pass. The review of it is ordinary prose.");
        using var renderer = new RgbaImageRenderer(420, 1600);
        var view = View(renderer);
        foreach (var node in new[] { view.PanelCard(card, null), view.FullCard(card, null, closed: false), view.ToastCard(card, null, cutShort: false, () => { }) })
        {
            var tips = Tips(node).ToList();
            tips.ShouldContain(t => t.Contains("leg-names-in-text: Goal of leg-names-in-text.", StringComparison.Ordinal));
            tips.ShouldContain(t => t.Contains("render-pass: Goal of render-pass.", StringComparison.Ordinal));
            // Redo leg review: the card's own flight has a review leg.
            tips.ShouldContain(t => t.Contains("review: Goal of review.", StringComparison.Ordinal));
            // "The review of it": one word, no tip, so exactly one review tip (for the one named beside "leg").
            tips.Count(t => t.Contains("review: Goal of review.", StringComparison.Ordinal)).ShouldBe(1);
        }
    }

    [Fact]
    public void ACardsMarkdownDetailGivesItsLegsTheirTipsAndIsNotWalkedAgainForTheSameBook()
    {
        var detail = "## Review\n- `PIL955/render-pass` is blocked\n- see leg review and a-very-long-name-that-is-not-a-leg/with/a/long/path/in/it";
        var card = Card("t", null, detail);
        using var renderer = new RgbaImageRenderer(420, 1600);
        var view = View(renderer);
        var tips = Tips(view.FullCard(card, null, closed: false)).ToList();
        tips.ShouldContain(t => t.Contains("render-pass: Goal of render-pass.", StringComparison.Ordinal));
        tips.ShouldContain(t => t.Contains("review: Goal of review.", StringComparison.Ordinal));
        // A heading called Review is ordinary, so only one review tip.
        tips.Count(t => t.Contains("review: Goal of review.", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public void TheCardsMarkdownCacheWalksOnceForOneBookAndNeverForADetailThatNamesNoLeg()
    {
        var cache = new CardMarkdown.Cache(() => null);
        var book = Book();
        var legs = new LegText(book, "PIL954");
        cache.Of("see `PIL955/render-pass` and leg review", legs);
        cache.Of("see `PIL955/render-pass` and leg review", legs);
        cache.Walks.ShouldBe(1);
        cache.Parses.ShouldBe(1);
        // A changed book walks again, without a parse.
        cache.Of("see `PIL955/render-pass` and leg review", new LegText(Book(), "PIL954"));
        cache.Walks.ShouldBe(2);
        cache.Parses.ShouldBe(1);
        // A text with no word that could name a leg is never walked.
        cache.Of("plain words here", legs);
        cache.Of("plain words here", new LegText(Book(), "PIL954"));
        cache.Walks.ShouldBe(2);
    }

    // ---- the Summary card

    [Fact]
    public void ASummaryWithTwoFlightsGivesEachFlightsLegItsOwnTipAndIsWalkedOncePerBook()
    {
        const string source = "## Where it is\nPIL954 is on leg review. PIL955 is on leg parser, then render-pass.\n";
        var card = new SummaryCard();
        var book = Book();
        var tree = card.Parsed(source, Palette.Standard, book);
        var tips = Tips(tree, 700f).ToList();
        tips.ShouldContain(t => t.Contains("review: Goal of review.", StringComparison.Ordinal) && t.Contains("PIL954 Say what a leg is", StringComparison.Ordinal));
        tips.ShouldContain(t => t.Contains("parser: Goal of parser.", StringComparison.Ordinal) && t.Contains("PIL955 Second flight", StringComparison.Ordinal));
        tips.ShouldContain(t => t.Contains("render-pass: Goal of render-pass.", StringComparison.Ordinal));
        // A second frame with the same book: the same tree, no walk, no parse.
        card.Parsed(source, Palette.Standard, book).ShouldBeSameAs(tree);
        card.Walks.ShouldBe(1);
        card.Parses.ShouldBe(1);
    }

    // ---- the chat

    private static TranscriptEntry Said(int index, string text) => new() { Index = index, Kind = TranscriptKind.Assistant, Text = text, At = At };

    [Fact]
    public void AChatMessageWithACodeSpanAndABrokenLongNameCarriesTheTipOnEveryPiece()
    {
        var long_ = "se1-pil954-review-validator-with-a-very-long-suffix-that-gets-broken";
        var book = LegBook.For([FlightLine.Build([Flight("PIL954", "Say what a leg is")], [], At,
            [Leg("PIL954", "review") with { Worker = long_ }]).Single()], null);
        var view = new TranscriptEntryView { Legs = book };

        var nodes = view.Rows([Said(0, $"Look at `PIL954/review` and {long_} now.")], live: false);

        var tips = Tips(Layout.Builder.VStack([.. nodes]), 300f).Where(t => t.Contains("review: Goal of review.", StringComparison.Ordinal)).ToList();
        // The code span, and the session name cut in pieces, each of which carries the tip.
        tips.Count.ShouldBeGreaterThan(2);
    }

    [Fact]
    public void ASecondFrameWithTheSameBookWalksAndParsesNothingAndAMessageThatNamesNoLegIsNeverWalked()
    {
        var book = Book();
        var view = new TranscriptEntryView { Legs = book };
        var entries = new List<TranscriptEntry> { Said(0, "Redo leg review please, and PIL955/render-pass."), Said(1, "All good here, nothing to see.") };

        var first = view.Rows(entries, live: false);
        view.Walks.ShouldBe(1);
        var parses = view.Parses;
        var again = view.Rows(entries, live: false);
        again.ShouldBe(first);
        view.Walks.ShouldBe(1);
        view.Parses.ShouldBe(parses);
        view.RowsBuilt.ShouldBe(0);

        // A leg elsewhere changed: the entry that names a leg is walked again (no parse), the other is not touched.
        view.Legs = LegBook.For([FlightLine.Build([Flight("PIL954", "A new title")], [], At, [Leg("PIL954", "review")]).Single()], book);
        view.Rows(entries, live: false);
        view.Walks.ShouldBe(2);
        view.Parses.ShouldBe(parses);
        view.RowsBuilt.ShouldBe(1);
    }
}
