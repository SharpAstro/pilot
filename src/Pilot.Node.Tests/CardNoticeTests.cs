using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1036: the card message the node says to the watchtower is written and read back in one place (CardNotice). #1441: a card is told by its
/// summary, never its detail, in at most 300 characters; the detail is the watchtower's to read with <c>pilot cards</c>.
/// </summary>
public sealed class CardNoticeTests
{
    // The summary is what the line carries; the detail stays on the card, and every card here has one the line must never hold.
    private static CardRow Card(string id, string title, string? summary = null, params string[] choices) => new()
    {
        Id = id, Bin = CardBin.ForYou, Kind = "review", Subject = "flight/PIL1027", Title = title, Summary = summary, Detail = WholeDetail,
        At = DateTimeOffset.UnixEpoch, State = CardState.Open,
        Choices = [.. choices.Select(c => new CardChoice { Label = c, Verb = Verbs.Dismiss, Target = Verbs.CardTarget(id) })],
    };

    // A review round's Earlier points table, as c32503 carried under a title about checks running (#1441).
    private const string WholeDetail = "| Point | Answer |\n|---|---|\n| 1. The fetch is dropped | Said in the log now |\n| 2. No test | PlaneBaseFetchTests |";

    private static CardNoticeMessage Parsed(params CardRow[] cards)
    {
        CardNotice.TryParse(CardNotice.Compose(cards), out var notice).ShouldBeTrue();
        return notice;
    }

    [Fact]
    public void ThePrefixTheWatchtowerReadsIsUnchanged()
    {
        Briefs.CardLine(Card("c1", "Title", "Some summary.", "Merge", "Redo"))
            .ShouldBe("- c1 [for you, review] about flight/PIL1027: Title (Some summary.). Choices: 1 Merge, 2 Redo.");
        CardNotice.Compose([Card("c1", "T")]).ShouldStartWith("A card opened:\n- c1 [for you, review] about flight/PIL1027: T.\nThese are yours to see through");
    }

    [Fact]
    public void AMarkedLineCarriesThePushMarkAndAnUnmarkedOneDoesNot()
    {
        var card = Card("c7", "Leg failed", "Decide.", "Redo") with { Bin = CardBin.Ring, Kind = "leg-failed" };

        CardNotice.Line(card, push: true).ShouldBe("- c7 [ring, leg-failed, push] about flight/PIL1027: Leg failed (Decide.). Choices: 1 Redo.");
        CardNotice.Line(card).ShouldBe("- c7 [ring, leg-failed] about flight/PIL1027: Leg failed (Decide.). Choices: 1 Redo.");

        CardNotice.TryParse(CardNotice.Compose([card, card with { Id = "c8" }], c => c.Id == "c7"), out var notice).ShouldBeTrue();
        notice.Cards.Select(c => (c.Id, c.Kind, c.Push)).ShouldBe([("c7", "leg-failed", true), ("c8", "leg-failed", false)]);
        notice.Cards[0].Choices.ShouldBe(["Redo"]);
        notice.Cards[0].Detail.ShouldBe("Decide.");
    }

    [Fact]
    public void OneCardRoundTrips()
    {
        var notice = Parsed(Card("c21082", "Review failed", "Two findings.", "Redo", "Dismiss"));

        notice.Header.ShouldBe("A card opened:");
        notice.Instruction.ShouldBe(CardNotice.Instruction);
        var card = notice.Cards.ShouldHaveSingleItem();
        (card.Id, card.Bin, card.Kind, card.Subject, card.Title, card.Detail).ShouldBe(("c21082", "for you", "review", "flight/PIL1027", "Review failed", "Two findings."));
        card.Choices.ShouldBe(["Redo", "Dismiss"]);
    }

    [Fact]
    public void SeveralCardsRoundTripInOrder()
    {
        var notice = Parsed(Card("c1", "One", "a"), Card("c2", "Two", null, "OK"), Card("c3", "Three"));

        notice.Header.ShouldBe("3 cards opened:");
        notice.Cards.Select(c => c.Id).ShouldBe(["c1", "c2", "c3"]);
        notice.Cards[1].Choices.ShouldBe(["OK"]);
    }

    [Fact]
    public void ATitleHoldingParenthesesAndColonsRoundTripsWithAndWithoutDetail()
    {
        var withDetail = Parsed(Card("c1", "Fix (round 2): the stall (again)", "Detail (with parens): yes")).Cards.Single();
        (withDetail.Title, withDetail.Detail).ShouldBe(("Fix (round 2): the stall (again)", "Detail (with parens): yes"));

        var bare = Parsed(Card("c2", "Review failed (round 2)")).Cards.Single();
        (bare.Title, bare.Detail).ShouldBe(("Review failed (round 2)", null));

        var middle = Parsed(Card("c3", "A (b) c")).Cards.Single();
        (middle.Title, middle.Detail).ShouldBe(("A (b) c", null));
    }

    [Fact]
    public void ACardIsToldByItsSummaryAndNeverItsDetail()
    {
        var line = Briefs.CardLine(Card("c32503", "DOT249's PR #360's checks are running", "Its checks are running; the node merges it when they pass."));

        line.ShouldContain("(Its checks are running; the node merges it when they pass.)");
        line.ShouldNotContain("| Point |");
        line.ShouldNotContain("PlaneBaseFetchTests");
        CardNotice.Compose([Card("c1", "T")]).ShouldContain("`pilot cards` has each one whole");
    }

    [Fact]
    public void ADigestIsToldByItsCountsLineAlone()
    {
        var digest = new CardRow
        {
            Id = "c32529", Bin = CardBin.ForYou, Kind = Digest.Kind, Subject = "node", Title = "Digest: 8 landed, 8 flying, 3 parked",
            Detail = string.Join("\n", Enumerable.Range(1, 200).Select(i => $"- PIL{i} landed: https://github.com/SharpAstro/pilot/pull/{i}")),
            At = DateTimeOffset.UnixEpoch, State = CardState.Open,
        };

        Briefs.CardLine(digest).ShouldBe("- c32529 [for you, digest] about node: Digest: 8 landed, 8 flying, 3 parked.");
    }

    [Fact]
    public void ALongTitleSummaryAndChoicesStillFitThreeHundredCharacters()
    {
        var words = string.Join(' ', Enumerable.Range(1, 120).Select(i => $"word{i}"));
        var card = Card("c32413", "A title " + words, "A summary (with a parenthesis that the cut leaves open, " + words, "Merge it now " + words, "Redo the leg");

        var line = Briefs.CardLine(card);

        line.Length.ShouldBeLessThanOrEqualTo(CardNotice.MaxLine);
        var parsed = Parsed(card).Cards.Single();
        parsed.Title.ShouldStartWith("A title word1 ");
        parsed.Title.ShouldEndWith("\u2026");
        parsed.Choices.Length.ShouldBe(2);
    }

    [Fact]
    public void ASummaryCutWithAParenthesisOpenStillReadsBackItsTitle()
    {
        var words = string.Join(' ', Enumerable.Range(1, 60).Select(i => $"w{i}"));
        var parsed = Parsed(Card("c1", "Short title", "Before (inside " + words)).Cards.Single();

        parsed.Title.ShouldBe("Short title");
        parsed.Detail.ShouldNotBeNull().ShouldStartWith("Before (inside w1 ");
        Briefs.CardLine(Card("c1", "Short title", "Before (inside " + words)).Length.ShouldBeLessThanOrEqualTo(CardNotice.MaxLine);
    }

    [Fact]
    public void ALineFromBeforeTheKindWasSaidStillParses()
    {
        CardNotice.TryParse("A card opened:\n- c1 [ring] about flight/PIL1: T (old detail).\nThese are yours.", out var notice).ShouldBeTrue();

        var card = notice.Cards.Single();
        (card.Bin, card.Kind, card.Title, card.Detail).ShouldBe(("ring", (string?)null, "T", "old detail"));
    }

    [Fact]
    public void NoDetailAndNoChoicesGiveNullAndNone()
    {
        var card = Parsed(Card("c1", "Plain")).Cards.Single();

        card.Detail.ShouldBeNull();
        card.Choices.ShouldBeEmpty();
    }

    [Fact]
    public void ASummaryOverSeveralLinesIsOneLine()
    {
        Parsed(Card("c1", "T", "line one\nline two")).Cards.Single().Detail.ShouldBe("line one line two");
    }

    [Theory]
    [InlineData("A card opened: c17 asks to dismiss the stall")]
    [InlineData("A card opened:\n- c10277 [ring] about session/500fb3b1")]
    [InlineData("2 cards opened")]
    [InlineData("hello")]
    [InlineData("")]
    public void AnOlderOrOtherLineDoesNotParse(string text)
    {
        CardNotice.TryParse(text, out _).ShouldBeFalse();
    }
}
