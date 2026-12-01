using DIR.Lib;
using Pilot.Buddy;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1483 part 2 on the CPU, in memory: the watchtower's answer on the chat card is Markdown, not the raw text. The layout turns DIR.Lib's parsed blocks into
/// the card's items, lines and hits, with the GUI's styling rules: no asterisks drawn, strong in the header tone, a list item per line under a hanging
/// indent, links as accent words with their arrow, a hit and the URL.
/// </summary>
public sealed class ChatMarkdownTests
{
    private const float Size = 13, Room = 296;

    private static ChatMarkdownLayout Lay(string markdown, float room = Room, int maxLines = 40)
    {
        using var renderer = new RgbaImageRenderer(400, 400);
        var pen = new Pen<RgbaImage>(renderer, SessionsCapture.FontPath, 0, 0, 1f);
        var lineH = MathF.Ceiling(MathF.Max(pen.Measure("Ag", Size).Height, Size * SpeechBubble.LineSpacing));
        return ChatMarkdown.Layout(pen, markdown, 12, 0, room, Size, lineH, maxLines);
    }

    private static float Measure(string text)
    {
        using var renderer = new RgbaImageRenderer(400, 400);
        return new Pen<RgbaImage>(renderer, SessionsCapture.FontPath, 0, 0, 1f).Measure(text, Size).Width;
    }

    private static List<string> Overlaps(IReadOnlyList<CardLine> lines)
    {
        var faults = new List<string>();
        for (var i = 0; i < lines.Count; i++)
        {
            for (var j = i + 1; j < lines.Count; j++)
            {
                var (a, b) = (lines[i], lines[j]);
                var w = MathF.Min(a.X + a.Width, b.X + b.Width) - MathF.Max(a.X, b.X);
                var h = MathF.Min(a.Y + a.Height, b.Y + b.Height) - MathF.Max(a.Y, b.Y);
                if (w > 0.5f && h > 0.5f)
                {
                    faults.Add($"'{a.Text}' over '{b.Text}'");
                }
            }
        }
        return faults;
    }

    [Fact]
    public void AFencedLineWiderThanTheRoomWrapsAndShowsEveryCharacterWithNoEllipsis()
    {
        const string Command = "dotnet test src/Pilot.Gui.Tests -c Release --no-build --filter FullyQualifiedName~BuddyChatTests";
        Measure(Command).ShouldBeGreaterThan(Room, "the sample must be wider than the room");
        var layout = Lay("```\n" + Command + "\n```");
        layout.Lines.Count.ShouldBeGreaterThan(1);
        string.Concat(layout.Lines.Select(l => l.Text)).ShouldBe(Command);
        layout.Lines.ShouldAllBe(l => !l.Text.Contains('…'));
        layout.Items.ShouldAllBe(i => i.Tone == CardTone.Code);
        layout.Truncated.ShouldBeFalse();
    }

    [Fact]
    public void BoldWordsDrawNoAsterisksAndTakeTheHeaderTone()
    {
        var md = Lay("**Bureau of Meteorology page:** see below");

        md.Lines.ShouldAllBe(l => !l.Text.Contains('*'));
        md.Items.Where(i => i.Kind == CardItemKind.Text).ShouldAllBe(i => !i.Text.Contains('*'));
        var bold = md.Items.Single(i => i.Tone == CardTone.Header);
        bold.Text.ShouldBe("Bureau of Meteorology page:");
        var rest = md.Items.Single(i => i.Tone == CardTone.Body);
        rest.Text.ShouldBe("see below");
        md.Lines.Select(l => l.Y).Distinct().Count().ShouldBe(1, "one line, the two runs side by side");
        rest.X.ShouldBeGreaterThan(bold.X + Measure(bold.Text), "a space apart, never over each other");
        Overlaps(md.Lines).ShouldBeEmpty();
    }

    [Fact]
    public void AListIsOneItemPerLineWithABullet()
    {
        var md = Lay("- one\n- two\n- three");

        var bullets = md.Items.Where(i => i.Tone == CardTone.Muted).ToList();
        bullets.Count.ShouldBe(3);
        bullets.ShouldAllBe(b => b.Text == "•");
        md.Items.Where(i => i.Tone == CardTone.Body).Select(i => i.Text).ShouldBe(["one", "two", "three"]);
        md.Items.Where(i => i.Tone == CardTone.Body).Select(i => i.Y).Distinct().Count().ShouldBe(3);
        md.Lines.ShouldAllBe(l => !l.Text.Contains('-') || l.Text.Length > 1);
        Overlaps(md.Lines).ShouldBeEmpty();
    }

    [Fact]
    public void ANumberedListKeepsItsNumbers()
    {
        var md = Lay("1. first\n2. second");

        md.Items.Where(i => i.Tone == CardTone.Muted).Select(i => i.Text).ShouldBe(["1.", "2."]);
        md.Items.Where(i => i.Tone == CardTone.Body).Select(i => i.Text).ShouldBe(["first", "second"]);
    }

    [Fact]
    public void ALongItemWrapsUnderItsTextNotItsBullet()
    {
        var md = Lay("- " + string.Join(' ', Enumerable.Repeat("the flight is waiting on a review of its pull request", 3)) + "\n- short");

        var text = md.Items.Where(i => i.Tone == CardTone.Body).ToList();
        var bullet = md.Items.First(i => i.Tone == CardTone.Muted);
        var first = text.First();
        first.X.ShouldBeGreaterThan(bullet.X + Measure("•"), "the text starts after the marker");
        text.Count.ShouldBeGreaterThan(2, "the first item wrapped");
        text.ShouldAllBe(t => MathF.Abs(t.X - first.X) < 0.01f, "every wrapped line is under the first word, not the bullet");
        md.Items.Count(i => i.Tone == CardTone.Muted).ShouldBe(2, "a wrapped line carries no second bullet");
        md.Lines.ShouldAllBe(l => l.X + l.Width <= 12 + Room + 0.5f);
        Overlaps(md.Lines).ShouldBeEmpty();
    }

    [Fact]
    public void EmphasisAndCodeTakeTheirOwnTonesOnOneLine()
    {
        var md = Lay("it is *really* so, run `pilot status` now");

        md.Items.Single(i => i.Tone == CardTone.Emphasis).Text.ShouldBe("really");
        md.Items.Single(i => i.Tone == CardTone.Code).Text.ShouldBe("pilot status");
        md.Lines.ShouldAllBe(l => !l.Text.Contains('*') && !l.Text.Contains('`'));
        md.Lines.Select(l => l.Y).Distinct().Count().ShouldBe(1);
        Overlaps(md.Lines).ShouldBeEmpty();
        md.Lines.Select(l => l.Text).ShouldBe(["it is", "really", "so, run", "pilot status", "now"]);
    }

    [Fact]
    public void ALinksHitCoversItsWordsAndItsUrlIsKept()
    {
        var md = Lay("see [the pilot docs](https://example.com/docs) for more");

        md.Links.ShouldBe(["https://example.com/docs"]);
        var link = md.Items.Single(i => i.Tone == CardTone.Accent);
        link.Text.ShouldBe("the pilot docs");
        var hit = md.Hits.Single();
        hit.Id.ShouldBe("link:0");
        hit.X.ShouldBeLessThanOrEqualTo(link.X);
        (hit.X + hit.Width).ShouldBeGreaterThanOrEqualTo(link.X + Measure(link.Text));
        var arrow = md.Items.Single(i => i.Kind == CardItemKind.Arrow);
        arrow.X.ShouldBeGreaterThanOrEqualTo(link.X + Measure(link.Text), "after the last word");
        Overlaps(md.Lines).ShouldBeEmpty();
    }

    [Fact]
    public void ALinkThatWrapsHasAHitOverEachLineOfItsWords()
    {
        var md = Lay("go to [" + string.Join(' ', Enumerable.Repeat("the long page about weather", 5)) + "](http://example.com/a) now", 200);

        md.Hits.Count.ShouldBeGreaterThan(1);
        md.Hits.ShouldAllBe(h => h.Id == "link:0");
        md.Items.Count(i => i.Kind == CardItemKind.Arrow).ShouldBe(1, "one arrow, after the last word");
    }

    [Fact]
    public void APlainSentenceLaysOutAsBefore()
    {
        var md = Lay("Three flights are flying and one waits on you.");

        md.Items.ShouldHaveSingleItem().Text.ShouldBe("Three flights are flying and one waits on you.");
        md.Hits.ShouldBeEmpty();
        md.Truncated.ShouldBeFalse();
    }

    [Fact]
    public void ParagraphsAreApartAndALineBreakStartsALine()
    {
        var md = Lay("first paragraph\n\nsecond paragraph");
        var ys = md.Lines.Select(l => l.Y).ToList();
        ys.Count.ShouldBe(2);
        (ys[1] - ys[0]).ShouldBeGreaterThan(md.Lines[0].Height, "a gap between paragraphs");

        var broken = Lay("one  \ntwo");
        broken.Lines.Select(l => l.Y).Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public void AnAnswerPastTheLinesEndsInAnEllipsisAndSaysSo()
    {
        var md = Lay(string.Join(' ', Enumerable.Repeat("a long answer that goes on", 40)), Room, 3);

        md.Truncated.ShouldBeTrue();
        md.Lines.Select(l => l.Y).Distinct().Count().ShouldBe(3);
        md.Lines.Last().Text.ShouldEndWith(TextWrap.Ellipsis);
        md.Lines.ShouldAllBe(l => l.X + l.Width <= 12 + Room + 0.5f);
    }

    [Fact]
    public void AWordWiderThanTheCardIsBrokenToFitNotCut()
    {
        var word = new string('w', 90);
        var md = Lay(word, 100);

        md.Lines.Count.ShouldBeGreaterThan(1);
        string.Concat(md.Lines.Select(l => l.Text)).ShouldBe(word);
        md.Lines.ShouldAllBe(l => Measure(l.Text) <= 100.5f);
    }
}
