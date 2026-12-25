using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// The files a script card's encoded text unpacks to (#2127), drawn on the CPU: the run file open under the script, the others folded under a count
/// and opened by a click, what was not read said in words, and nothing over text in light and dark, narrow and wide.
/// </summary>
public sealed class DecodedCardViewTests
{
    private const float Height = 6000f;

    private static readonly string LongName = "deeply/nested/" + new string('n', 200) + ".txt";

    private static CardDecoded Files(int runLines = 60) => new()
    {
        Files =
        [
            new CardDecodedFile { Name = "job.ps1", Size = 1234, Line = 1, RunOn = [1], Text = string.Join('\n', Enumerable.Range(1, runLines).Select(n => $"Write-Output step{n}")) },
            new CardDecodedFile { Name = LongName, Size = 8, Line = 1, Text = "in other file\n" },
            new CardDecodedFile { Name = "../out.txt", Size = 1, Line = 1, Outside = true, NotRead = "encrypted" },
        ],
        NotRead = ["blob #1: ../out.txt: encrypted"],
    };

    private static CardRow Card(string id = "c900")
    {
        var script = $"[IO.File]::WriteAllBytes('job.tar.gz', [Convert]::FromBase64String('{new string('Q', 400)}')); tar xf job.tar.gz; ./job.ps1";
        return new CardRow
        {
            Id = id, Bin = CardBin.ForYou, Kind = CardKinds.ScriptRefused, Subject = "session/x/ab", State = CardState.Open, At = Live.At,
            Title = "xy1's script in orbit was refused at line 1", Summary = "The script review refused a script and nothing ran.",
            Detail = $"Refused line 1: ./job.ps1\nReason: it cannot be told safe\n\nHanded over by: xy1\nShell: pwsh\nFolder: /r/orbit\n\nScript:\n{script}",
        };
    }

    private static CardsView<RgbaImage> View(RgbaImageRenderer renderer, Func<CardRow, Task<CardLookup>?> fetch, string id = "c900")
    {
        var view = new CardsView<RgbaImage>(renderer)
        {
            FontPath = SessionsCapture.FontPath,
            Clock = () => Live.At.AddMinutes(1),
            FetchDecoded = (card, node, done) =>
            {
                if (fetch(card) is not { } asked)
                {
                    return false;
                }
                // Inline on the thread that completes it, so an answered ask is seen by the next build.
                _ = asked.ContinueWith(t => done(t.Result), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return true;
            },
        };
        view.ToggleDetail(id);
        return view;
    }

    private static Task<CardLookup> Answer(CardRow card, CardDecoded? decoded) => Task.FromResult(new CardLookup(card with { Decoded = decoded }, null));

    private static System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Arrange(CardsView<RgbaImage> view, RgbaImageRenderer renderer, CardRow card, float width) =>
        Layout.Engine.Arrange(view.Tree(CardsScreen.From([card])), new Rect<float>(0, 0, width, Height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

    private static string[] Texts(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged) =>
        [.. arranged.Select(a => (a.Node as Layout.Node.Leaf)?.Content is Layout.Content.Text t ? t.Value.Trim() : null).OfType<string>()];

    // Wrapped prose is one leaf a word or a line, so a sentence is looked for in them joined by one space.
    private static string Said(string[] texts) => string.Join(' ', texts.Where(t => t.Length > 0));

    private static void Click(CardsView<RgbaImage> view, CardRow card, float width, string action)
    {
        view.Render(CardsScreen.From([card]), new RectF32(0, 0, width, Height));
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
    }

    private static void Fits(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged, float width)
    {
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ShouldAllBe(a => a.Bounds.X + a.Bounds.Width <= width + 0.5f);
    }

    [Theory]
    [InlineData(420f, true)]
    [InlineData(1280f, true)]
    [InlineData(420f, false)]
    [InlineData(1280f, false)]
    public void TheRunFileIsOpenWithItsLineAndTheOthersAreFoldedUnderACountAndOpenByAClick(float width, bool dark)
    {
        using var theme = Palette.StandardForCapture(null, dark);
        using var renderer = new RgbaImageRenderer((uint)width, (uint)Height);
        var card = Card();
        var view = View(renderer, c => Answer(c, Files()));

        var texts = Texts(Arrange(view, renderer, card, width));

        texts.ShouldContain("job.ps1");
        Said(texts).ShouldContain("run by the script · from line 1 · 1,234 bytes");
        texts.ShouldContain("Write-Output step1");
        texts.ShouldContain("Write-Output step40");
        texts.ShouldNotContain("Write-Output step41");
        texts.ShouldContain("… 20 more lines: pilot card show c900");
        texts.ShouldContain("▸ 2 other files");
        // Folded: no row of its own yet (the name is a word of the "Not read" sentence below).
        texts.ShouldNotContain(t => t.StartsWith("▸ ../out.txt", StringComparison.Ordinal) || t.StartsWith("▸ " + LongName, StringComparison.Ordinal));
        texts.ShouldNotContain("in other file");
        string.Join(' ', texts).ShouldContain($"{ScriptCodeView.Warning} Not read: blob #1");
        Fits(Arrange(view, renderer, card, width), width);

        Click(view, card, width, "card:c900:decoded:files");
        var listed = Texts(Arrange(view, renderer, card, width));
        listed.ShouldContain("▾ 2 other files");
        listed.ShouldContain(t => t.StartsWith("▸ ../out.txt", StringComparison.Ordinal));
        string.Join(' ', listed).ShouldContain("its name leaves the folder");
        listed.ShouldNotContain("in other file");

        Click(view, card, width, "card:c900:decoded:1");
        Click(view, card, width, "card:c900:decoded:2");
        var opened = Arrange(view, renderer, card, width);
        Texts(opened).ShouldContain("in other file");
        Said(Texts(opened)).ShouldContain($"{ScriptCodeView.Warning} Not read: encrypted");
        Fits(opened, width);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheFilesInkReadsAtFourPointFiveOnItsGroundAndOnAHoveredFold(bool dark)
    {
        var p = dark ? Palette.BuiltIn : Palette.BuiltInLight;
        var ground = ScriptCodeView.Ground(p);

        Contrast.Ratio(ScriptCodeView.Ink(p, ground), ground).ShouldBeGreaterThanOrEqualTo(Contrast.AA);
        Contrast.Ratio(ScriptCodeView.Quiet(p, ground), ground).ShouldBeGreaterThanOrEqualTo(Contrast.AA);
        Contrast.Ratio(ScriptCodeView.Ink(p, ground), p.CardHover).ShouldBeGreaterThanOrEqualTo(Contrast.AA);
    }

    [Fact]
    public void ABlobThatWasNotReadShowsItsReasonAndNoFile()
    {
        using var renderer = new RgbaImageRenderer(800, (uint)Height);
        var view = View(renderer, c => Answer(c, new CardDecoded { NotRead = ["blob #1: the base64 is damaged or empty"] }));

        var texts = Texts(Arrange(view, renderer, Card(), 800f));

        string.Join(' ', texts).ShouldContain("Not read: blob #1: the base64 is damaged or empty");
        texts.ShouldNotContain(t => t.StartsWith("▸ ", StringComparison.Ordinal) && t.Contains("file", StringComparison.Ordinal));
    }

    [Fact]
    public void TheFilesAreAskedForOnceAndAWaitAndAFailureAreSaidInALine()
    {
        using var renderer = new RgbaImageRenderer(800, (uint)Height);
        var card = Card();
        var answer = new TaskCompletionSource<CardLookup>();
        var asks = 0;
        var view = View(renderer, _ =>
        {
            asks++;
            return answer.Task;
        });

        Said(Texts(Arrange(view, renderer, card, 800f))).ShouldContain("Reading the decoded files…");
        Arrange(view, renderer, card, 800f);
        asks.ShouldBe(1);

        answer.SetResult(new CardLookup(null, "The node did not answer", false));
        string.Join(' ', Texts(Arrange(view, renderer, card, 800f))).ShouldContain("The decoded files could not be read: The node did not answer");
        asks.ShouldBe(1);
    }

    [Fact]
    public void AnOlderNodeThatSendsNoDecodedFilesLeavesTheCardAsItWas()
    {
        using var renderer = new RgbaImageRenderer(800, (uint)Height);
        var card = Card();
        var view = View(renderer, c => Answer(c, null));
        var plain = View(renderer, _ => null);

        Texts(Arrange(view, renderer, card, 800f)).ShouldBe(Texts(Arrange(plain, renderer, card, 800f)));
    }

    [Fact]
    public void AFoldedCardAsksForNothing()
    {
        using var renderer = new RgbaImageRenderer(800, (uint)Height);
        var view = View(renderer, _ => throw new InvalidOperationException("asked"), "another");

        Texts(Arrange(view, renderer, Card(), 800f)).ShouldContain("▸ Detail");
    }

    [Fact]
    public void CapturesOfTheDecodedFilesAreWrittenWhenAskedFor()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        var folder = Path.GetDirectoryName(capture) ?? ".";
        var card = Card();
        foreach (var dark in new[] { true, false })
        {
            using var theme = Palette.StandardForCapture(null, dark);
            foreach (var width in new[] { 420u, 1280u })
            {
                const int height = 900;
                using var shot = new RgbaImageRenderer(width, height);
                var view = View(shot, c => Answer(c, Files(8)));
                view.Render(CardsScreen.From([card]), new RectF32(0, 0, width, height));
                Click(view, card, width, "card:c900:decoded:files");
                Click(view, card, width, "card:c900:decoded:1");
                view.Render(CardsScreen.From([card]), new RectF32(0, 0, width, height));
                File.WriteAllBytes(Path.Combine(folder, $"decoded-card-{(dark ? "dark" : "light")}-{width}.png"), PngWriter.Encode(shot.Surface.Pixels, (int)width, height));
            }
        }
    }
}
