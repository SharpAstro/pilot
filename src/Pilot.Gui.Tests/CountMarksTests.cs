using System.Collections.Immutable;
using DIR.Lib;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// The Flights header's counts as icons: each is its icon and number with the whole line in words as the tooltip, the landed ones keep their click to
/// Everything, and every icon is really drawn in both palettes. PNGs are written only where PILOT_HEADERBAR_CAPTURES names a folder.
/// </summary>
public sealed class CountMarksTests
{
    private static readonly CountMark[] All =
    [
        new(46, "flights"), new(1, "flying", CountIcon.Flying), new(42, "at the gate", CountIcon.AtTheGate), new(1, "on layover", CountIcon.Layover),
        new(2, "on hold", CountIcon.OnHold), new(3, "fix rounds", CountIcon.FixRounds),
    ];

    private static readonly CountMark Landed = new(149, "landed hidden", CountIcon.Landed);

    private const string Words = "46 flights · 1 flying · 42 at the gate · 1 on layover · 2 on hold · 3 fix rounds";

    private static Layout.Node Bar(NightSwitch night, PlayFilter play)
    {
        Palette.Use(night);
        return TopBar.Build(new PageHeader("Flights")
        {
            Planned = new PlannedSegment(), Counts = Words, CountMarks = All, Hidden = Landed.Text, HiddenMark = Landed, HiddenAction = "flights:play-all",
        }, new TopBarParts(null, play, null, null, night));
    }

    private static ImmutableArray<Layout.ArrangedNode<float>> Arrange(RgbaImageRenderer renderer, Layout.Node tree, float width = 1280, float height = 120) =>
        Layout.Engine.Arrange(tree, new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheCountsWrapAtTheBarsWidthAndNoneRunsPastIt(bool dark)
    {
        const float width = 420;
        using var renderer = new RgbaImageRenderer((int)width, 240);
        var arranged = Arrange(renderer, Bar(new NightSwitch { On = dark }, new PlayFilter()), width, 240);
        Palette.Use(null);

        var boxes = arranged.Where(a => a.Node.Tooltip == Words).Append(arranged.Single(a => HeaderBar.Is(a.Node, "flights:play-all"))).ToList();
        boxes.Count.ShouldBe(All.Length + 1);
        foreach (var box in boxes)
        {
            (box.Bounds.X + box.Bounds.Width).ShouldBeLessThanOrEqualTo(width + 0.5f, $"{string.Join(' ', TextIn(arranged, box))} runs past the bar");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachCountIsItsIconAndNumberWithTheWholeLineInWordsAsItsTooltip(bool dark)
    {
        using var renderer = new RgbaImageRenderer(1280, 120);
        var arranged = Arrange(renderer, Bar(new NightSwitch { On = dark }, new PlayFilter()));
        Palette.Use(null);

        string[] icons = dark ? ["✈", "◷", "‖", "⚑", "⚒"] : ["✈", "🕒", "🚦", "🛑", "🔧"];
        var said = arranged.Where(a => a.Node.Tooltip == Words).ToList();
        said.Count.ShouldBe(All.Length);
        for (var i = 0; i < All.Length; i++)
        {
            TextIn(arranged, said[i]).ShouldBe(i == 0 ? ["46 flights"] : [icons[i - 1], $"{All[i].Count}"]);
        }
        var landed = arranged.Single(a => HeaderBar.Is(a.Node, "flights:play-all"));
        TextIn(arranged, landed).ShouldBe([dark ? "↧" : "🛬", "149"]);
        landed.Node.Tooltip.ShouldBe("149 landed hidden: click to show everything");
    }

    private static string[] TextIn(ImmutableArray<Layout.ArrangedNode<float>> arranged, Layout.ArrangedNode<float> box) =>
        [.. Leaves(arranged, box).Select(a => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value)];

    private static IEnumerable<Layout.ArrangedNode<float>> Leaves(ImmutableArray<Layout.ArrangedNode<float>> arranged, Layout.ArrangedNode<float> box) =>
        arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text } && a.Bounds.X >= box.Bounds.X - 0.5f && a.Bounds.X + a.Bounds.Width <= box.Bounds.X + box.Bounds.Width + 0.5f
            && a.Bounds.Y >= box.Bounds.Y - 0.5f && a.Bounds.Y < box.Bounds.Y + box.Bounds.Height).OrderBy(a => a.Bounds.X);

    [Fact]
    public void TheWordsAndTheIconsAreOneList()
    {
        var screen = new FlightsScreen(FlightLine.Build([], [], Live.At), "test", Live.At);

        screen.CountMarks.Select(m => m.Text).ShouldBe(["0 flights"]);
        screen.Counts.ShouldBe("0 flights");
        string.Join(", ", AboutCard.CountMarks.Select(r => r.What)).ShouldBe("flying, in review, at the gate, on layover, circling, on hold, fix rounds, landed");
        AboutCard.CountMarks.ShouldAllBe(r => r.What.Length <= AboutCard.TerminalLineChars);
    }

    [Fact]
    public void EachCountsWordsAreItsIconsWord()
    {
        static FlightRow Flight(string code, FlightState state = FlightState.Flying, string? queued = null, FlightOnHold? hold = null) => new()
        {
            Code = code, Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Title = $"Flight {code}", Branch = $"flight/{code}",
            Worktree = $"/w/{code}", Base = "origin/main", State = state, CreatedAt = Live.At, Queued = queued, OnHold = hold,
            Connections = state == FlightState.Held ? ["PIL0"] : [],
        };
        var round = new PrReviewRow
        {
            Repo = "SharpAstro/pilot", Number = 1000, Title = "A PR", Url = "https://github.com/SharpAstro/pilot/pull/1000", Base = "main", Head = "abc123",
            ClonePath = "/r/pilot", Worktree = "/r/pilot/.claude/worktrees/review-pilot-1000", Reviewer = "de1-review-pilot-1000",
            State = PrReviewState.Reviewed, Fixer = "de1-fix-pilot-1000", FixRound = 1, StartedAt = Live.At,
        };
        var sessions = new[] { Live.Row("s1", "de1-fix-pilot-1000", SessionState.Working) };
        // A flight with no leg flown is at the gate, the owner's hold is on hold, and a fix round has its own count.
        var screen = new FlightsScreen(FlightLine.Build(
            [Flight("GAT"), Flight("QUE", queued: "waiting for an Opus slot"), Flight("HLD", hold: new FlightOnHold { Reason = "wait", Since = Live.At, By = "seb" })],
            sessions, Live.At), "test", Live.At) { Rounds = PrRoundLine.Build([round], sessions) };

        var marks = screen.CountMarks.Where(m => m.Icon is not null).ToList();
        marks.Select(m => m.Icon).ShouldBe([CountIcon.AtTheGate, CountIcon.OnHold, CountIcon.FixRounds]);
        foreach (var mark in marks)
        {
            mark.Words.ShouldBe(CountMark.WordsOf(mark.Icon.ShouldNotBeNull(), mark.Count), mark.Text);
        }
        marks.Where(m => m.Icon != CountIcon.FixRounds).ShouldAllBe(m => m.Words == m.Icon.ShouldNotBeNull().Word);
        new CountMark(1, CountMark.WordsOf(CountIcon.FixRounds, 1), CountIcon.FixRounds).Words.ShouldBe("fix round");
        CountMark.WordsOf(CountIcon.Landed, 1).ShouldBe("landed hidden");
        CountMark.WordsOf(CountIcon.AtTheGate, 5).ShouldBe(CountIcon.AtTheGate.Word);
    }

    /// <summary>⏸, then ⏳, drew nothing in the first captures of this header. The emoji are looked for only where the machine has an emoji font.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryIconAndItsNumberAreDrawn(bool dark)
    {
        const int width = 1280, height = 120;
        using var renderer = new RgbaImageRenderer(width, height);
        var emoji = FontResolver.ResolveEmojiFont();
        var widget = new BarWidget(renderer) { FontPath = SessionsCapture.FontPath, EmojiFontPath = emoji };
        var bar = Bar(new NightSwitch { On = dark }, new PlayFilter());
        var arranged = Arrange(renderer, bar);
        widget.Paint(bar, width, height);
        Palette.Use(null);
        var pixels = renderer.Surface.Pixels;

        var boxes = arranged.Where(a => a.Node.Tooltip == Words).Skip(1).Append(arranged.Single(a => HeaderBar.Is(a.Node, "flights:play-all"))).ToList();
        boxes.Count.ShouldBe(All.Length);
        foreach (var box in boxes)
        {
            var leaves = Leaves(arranged, box).ToList();
            var text = string.Join(' ', TextIn(arranged, box));
            Inked(leaves[1].Bounds).ShouldBeGreaterThan(8, $"{text}: the number");
            if (dark || emoji is not null)
            {
                Inked(leaves[0].Bounds).ShouldBeGreaterThan(8, $"{text}: the icon");
            }
        }

        if (Environment.GetEnvironmentVariable("PILOT_HEADERBAR_CAPTURES") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, $"countmarks-{(dark ? "night" : "standard")}.png"), PngWriter.Encode([.. pixels], width, height));
        }

        // The pixels of a leaf that are not the bar's fill, read just left of it.
        int Inked(Rect<float> box)
        {
            var fill = At((int)box.X - 3, (int)(box.Y + box.Height / 2f));
            var count = 0;
            for (var y = (int)box.Y; y < (int)(box.Y + box.Height); y++)
            {
                for (var x = (int)box.X; x < (int)(box.X + box.Width); x++)
                {
                    count += At(x, y) != fill ? 1 : 0;
                }
            }
            return count;
        }

        (byte, byte, byte) At(int x, int y) => (pixels[(y * width + x) * 4], pixels[(y * width + x) * 4 + 1], pixels[(y * width + x) * 4 + 2]);
    }

    private sealed class BarWidget(Renderer<RgbaImage> renderer) : PixelWidgetBase<RgbaImage>(renderer)
    {
        public void Paint(Layout.Node tree, float width, float height)
        {
            BeginFrame();
            RenderLayout(tree, new RectF32(0, 0, width, height), FontPath, DesignScale.One);
        }
    }
}
