using System.Collections.Immutable;
using Console.Lib;
using DIR.Lib;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// The Flights and Background tasks headers' counts as icons: each is its icon and number with the whole line in words as the tooltip, the landed
/// flights and the finished jobs keep their click to Everything, and every icon is really drawn in both palettes. PNGs are written only where
/// PILOT_HEADERBAR_CAPTURES names a folder.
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

    private static Layout.Node Bar(Renderer<RgbaImage> renderer, NightSwitch night, PlayFilter play)
    {
        Palette.Use(night, renderer);
        return TopBar.Build(new PageHeader("Flights")
        {
            Planned = new PlannedSegment(), Counts = Words, CountMarks = All, Hidden = Landed.Text, HiddenMark = Landed, HiddenAction = "flights:play-all",
        }, new TopBarParts(null, play, null, null, night));
    }

    // The Background tasks page's jobs: two running, one of them paused, one queued, and two that finished long enough ago for In play to hide them.
    private static JobRow Job(string id, JobState state, int startedMinutesAgo, int? endedMinutesAgo = null, bool paused = false) => new()
    {
        Id = id, Command = $"dotnet test {id}", Cwd = "/r/orbit", State = state, LogPath = $"/data/jobs/{id}.log", Timeout = TimeSpan.FromHours(1),
        StartedAt = Live.At.AddMinutes(-startedMinutesAgo), EndedAt = endedMinutesAgo is { } ended ? Live.At.AddMinutes(-ended) : null,
        PausedAt = paused ? Live.At.AddMinutes(-2) : null,
    };

    private static JobsScreen Jobs() => new(JobLine.Build(
    [
        Job("jrun", JobState.Running, 30), Job("jrun2", JobState.Running, 12), Job("jpause", JobState.Running, 20, paused: true), Job("jque", JobState.Queued, 3),
        Job("jold", JobState.Succeeded, 90, 60), Job("jfail", JobState.Failed, 200, 180),
    ], Live.At), "test", Live.At);

    private const string JobWords = "6 jobs · 2 running · 1 paused · 1 queued";

    // Every icon of the Background tasks header in one bar: the counts of all its jobs, and what In play would hide of them.
    private static Layout.Node JobsBar(Renderer<RgbaImage> renderer, NightSwitch night, PlayFilter play)
    {
        Palette.Use(night, renderer);
        var finished = Jobs().InPlay().HiddenMark.ShouldNotBeNull();
        return TopBar.Build(new PageHeader("Background tasks")
        {
            Planned = new PlannedSegment(), Counts = JobWords, CountMarks = Jobs().CountMarks, Hidden = finished.Text, HiddenMark = finished, HiddenAction = "jobs:play-all",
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
        var arranged = Arrange(renderer, Bar(renderer, new NightSwitch { On = dark }, new PlayFilter()), width, 240);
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
        var arranged = Arrange(renderer, Bar(renderer, new NightSwitch { On = dark }, new PlayFilter()));
        Palette.Use(null);

        // The same colour emoji in both palettes; night only recolours them.
        string[] icons = ["✈", "🕒", "🚦", "🛑", "🔧"];
        var said = arranged.Where(a => a.Node.Tooltip == Words).ToList();
        said.Count.ShouldBe(All.Length);
        for (var i = 0; i < All.Length; i++)
        {
            TextIn(arranged, said[i]).ShouldBe(i == 0 ? ["46 flights"] : [icons[i - 1], $"{All[i].Count}"]);
        }
        var landed = arranged.Single(a => HeaderBar.Is(a.Node, "flights:play-all"));
        TextIn(arranged, landed).ShouldBe(["🛬", "149"]);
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
        var jobRows = AboutCard.CountMarks.Where(r => r.What.StartsWith(AboutCard.JobMarksLead, StringComparison.Ordinal)).ToList();
        string.Join(", ", AboutCard.CountMarks.Except(jobRows).Select(r => r.What)).ShouldBe("flying, in review, at the gate, on layover, circling, on hold, fix rounds, landed");
        jobRows.ShouldHaveSingleItem().What.ShouldBe("jobs: running, paused, queued, finished");
        jobRows[0].Marks.ShouldBe(string.Join(" ", CountIcon.Jobs.Select(i => i.Emoji)));
        AboutCard.CountMarks.ShouldAllBe(r => r.What.Length <= AboutCard.TerminalLineChars);

        var jobs = new JobsScreen([], "test", Live.At);
        jobs.CountMarks.Select(m => m.Text).ShouldBe(["0 jobs"]);
        jobs.Counts.ShouldBe("0 jobs");
    }

    /// <summary>
    /// The Background tasks header said <c>15 jobs · 4 running · 1 paused</c> in words after the Flights header had become icons (2026-12-18). It is
    /// the same row of icons now, built by the page itself: the total in words, then 🔄 💤 🕓, and the finished In play hides as 🏁 with its click.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheJobsHeaderCountsAreIconsWithTheWholeLineInWordsAsTheirTooltip(bool dark)
    {
        using var renderer = new RgbaImageRenderer(1280, 400);
        var night = new NightSwitch { On = dark };
        var play = new PlayFilter();
        var view = new JobsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Play = play, Night = night };
        Palette.Use(night, renderer);

        play.ShowEverything();
        var everything = Arrange(renderer, view.Tree(Jobs()), 1280, 400);
        play.ShowInPlay();
        var inPlay = Arrange(renderer, view.Tree(Jobs()), 1280, 400);
        Palette.Use(null);

        var said = everything.Where(a => a.Node.Tooltip == JobWords).ToList();
        said.Select(a => TextIn(everything, a)).ShouldBe([["6 jobs"], ["🔄", "2"], ["💤", "1"], ["🕓", "1"]]);
        everything.ShouldNotContain(a => HeaderBar.Is(a.Node, "jobs:play-all"), "Everything hides nothing");

        const string InPlayWords = "3 jobs · 2 running · 1 paused";
        inPlay.Where(a => a.Node.Tooltip == InPlayWords).Select(a => TextIn(inPlay, a)).ShouldBe([["3 jobs"], ["🔄", "2"], ["💤", "1"]]);
        var finished = inPlay.Single(a => HeaderBar.Is(a.Node, "jobs:play-all"));
        TextIn(inPlay, finished).ShouldBe(["🏁", "2"]);
        finished.Node.Tooltip.ShouldBe("2 finished hidden: click to show everything");
    }

    [Fact]
    public void TheJobsWordsAreTheirIconsWordsAndAFinishedCountStillComingSaysSoFar()
    {
        foreach (var mark in Jobs().CountMarks)
        {
            if (mark.Icon is { } icon)
            {
                mark.Words.ShouldBe(CountMark.WordsOf(icon, mark.Count), mark.Text);
            }
        }
        Jobs().Counts.ShouldBe(JobWords);
        CountMark.WordsOf(CountIcon.Finished, 3).ShouldBe("finished hidden");

        var coming = (Jobs() with { HistoryComing = true }).InPlay().HiddenMark.ShouldNotBeNull();
        coming.Icon.ShouldBe(CountIcon.Finished);
        coming.Text.ShouldBe("2 finished hidden so far");
    }

    [Fact]
    public void TheRailsRunningAndWaitingGlyphsAreTheHeadersIcons()
    {
        JobsScreen Of(params JobRow[] rows) => new(JobLine.Build(rows, Live.At), "test", Live.At);

        PilotChrome<RgbaImage>.JobsGlyph(Of(Job("j1", JobState.Running, 5)), Live.At).Glyph.ShouldBe(CountIcon.Running.Emoji);
        PilotChrome<RgbaImage>.JobsGlyph(Of(Job("j1", JobState.Queued, 5)), Live.At).Glyph.ShouldBe(CountIcon.Queued.Emoji);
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

    /// <summary>
    /// ⏸, then ⏳, drew nothing in the first captures of this header. The emoji are looked for only where the machine has an emoji font. The Background
    /// tasks bar carries every icon of its own: running, paused, queued and the finished hidden.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void EveryIconAndItsNumberAreDrawn(bool dark, bool jobs)
    {
        const int width = 1280, height = 120;
        using var renderer = new RgbaImageRenderer(width, height);
        var emoji = FontResolver.ResolveEmojiFont();
        var widget = new BarWidget(renderer) { FontPath = SessionsCapture.FontPath, EmojiFontPath = emoji, FontFallback = WindowFonts.For(SessionsCapture.FontPath) };
        var bar = jobs ? JobsBar(renderer, new NightSwitch { On = dark }, new PlayFilter()) : Bar(renderer, new NightSwitch { On = dark }, new PlayFilter());
        // The window's own helper set the tint: at night the colour emoji are stretched into the night reds, in the standard palette they keep their colours.
        (renderer.ColorGlyphTint is not null).ShouldBe(dark);
        var arranged = Arrange(renderer, bar);
        widget.Paint(bar, width, height);
        Palette.Use(null);
        var pixels = renderer.Surface.Pixels;

        var (words, action, icons) = jobs ? (JobWords, "jobs:play-all", CountIcon.Jobs.Count) : (Words, "flights:play-all", All.Length);
        var boxes = arranged.Where(a => a.Node.Tooltip == words).Skip(1).Append(arranged.Single(a => HeaderBar.Is(a.Node, action))).ToList();
        boxes.Count.ShouldBe(icons);
        foreach (var box in boxes)
        {
            var leaves = Leaves(arranged, box).ToList();
            var text = string.Join(' ', TextIn(arranged, box));
            Inked(leaves[1].Bounds).ShouldBeGreaterThan(8, $"{text}: the number");
            if (emoji.Length > 0)
            {
                Inked(leaves[0].Bounds).ShouldBeGreaterThan(8, $"{text}: the icon");
            }
        }

        if (Environment.GetEnvironmentVariable("PILOT_HEADERBAR_CAPTURES") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, $"countmarks-{(jobs ? "jobs-" : "")}{(dark ? "night" : "standard")}.png"), PngWriter.Encode([.. pixels], width, height));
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

    // The pixels of each icon's box that are not the bar's fill (read just left of the box), by the icon's text.
    private static Dictionary<string, List<(byte R, byte G, byte B)>> IconInk(bool dark, bool jobs, string emoji)
    {
        const int width = 1280, height = 120;
        using var renderer = new RgbaImageRenderer(width, height);
        var widget = new BarWidget(renderer) { FontPath = SessionsCapture.FontPath, EmojiFontPath = emoji, FontFallback = WindowFonts.For(SessionsCapture.FontPath) };
        var bar = jobs ? JobsBar(renderer, new NightSwitch { On = dark }, new PlayFilter()) : Bar(renderer, new NightSwitch { On = dark }, new PlayFilter());
        var arranged = Arrange(renderer, bar);
        widget.Paint(bar, width, height);
        Palette.Use(null);
        var icons = jobs ? CountIcon.Jobs.Select(i => i.Emoji) : All.Skip(1).Append(Landed).Select(m => m.Icon.ShouldNotBeNull().Emoji);
        return InkOf(arranged, [.. renderer.Surface.Pixels], width, [.. icons]);
    }

    private static Dictionary<string, List<(byte R, byte G, byte B)>> InkOf(ImmutableArray<Layout.ArrangedNode<float>> arranged, byte[] pixels, int width, HashSet<string> icons)
    {
        var found = new Dictionary<string, List<(byte R, byte G, byte B)>>();
        foreach (var leaf in arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && icons.Contains(t.Value)))
        {
            var text = ((Layout.Content.Text)((Layout.Node.Leaf)leaf.Node).Content).Value;
            var box = leaf.Bounds;
            (byte, byte, byte) At(int x, int y) => (pixels[(y * width + x) * 4], pixels[(y * width + x) * 4 + 1], pixels[(y * width + x) * 4 + 2]);
            var fill = At((int)box.X - 3, (int)(box.Y + box.Height / 2f));
            var ink = new List<(byte R, byte G, byte B)>();
            for (var y = (int)box.Y; y < (int)(box.Y + box.Height); y++)
            {
                for (var x = (int)box.X; x < (int)(box.X + box.Width); x++)
                {
                    if (At(x, y) != fill)
                    {
                        ink.Add(At(x, y));
                    }
                }
            }
            found.TryAdd(text, ink);
        }
        return found;
    }

    /// <summary>
    /// At night the header's icons are the colour emoji recoloured into the night reds (pilot #1967): inked like the same icon in the standard palette
    /// (about as many pixels, so the shape is the emoji and not a blot), every inked pixel red only, and more than one level of it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AtNightTheIconsAreTheEmojiRecolouredIntoRedsOnly(bool jobs)
    {
        // ResolveEmojiFont answers "" (never null) where the machine has no emoji face: nothing to recolour then.
        if (FontResolver.ResolveEmojiFont() is not { Length: > 0 } emoji)
        {
            return;
        }
        var standard = IconInk(false, jobs, emoji);
        var night = IconInk(true, jobs, emoji);

        night.Keys.ShouldBe(standard.Keys, ignoreOrder: true);
        night.Count.ShouldBeGreaterThan(2);
        foreach (var (icon, ink) in night)
        {
            ink.Count.ShouldBeGreaterThan(8, $"{icon} is inked at night");
            ink.ShouldAllBe(p => p.G == 0 && p.B == 0, $"{icon} at night is red only");
            ink.Count.ShouldBeInRange((int)(standard[icon].Count * 0.6), (int)(standard[icon].Count * 1.5) + 8, $"{icon} at night keeps the emoji's shape");
        }
        night.Values.SelectMany(i => i).Select(p => p.R).Distinct().Count().ShouldBeGreaterThan(1, "more than one level of red");
    }

    /// <summary>
    /// The ? card's rows of marks at night (pilot #1967): the same colour emoji as in the standard palette, not a plain night mark, and the words under them.
    /// </summary>
    [Fact]
    public void TheHelpCardListsTheSameEmojiAtNightAsByDay()
    {
        string[] RowsOf(Palette? night)
        {
            using var vessel = new RgbaImageRenderer(1, 1);
            var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel));
            chrome.About.Toggle();
            var arranged = Layout.Engine.Arrange(chrome.About.Over(Layout.Builder.Spacer().WStar().HStar(), night), new Rect<int>(0, 0, 160, 80), CellMeasureContext.PixelAuthored);
            return [.. arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)];
        }

        var day = RowsOf(null);
        var dark = RowsOf(Palette.Night);
        foreach (var (marks, what) in AboutCard.CountMarks)
        {
            dark.ShouldContain(marks, $"the ? card's marks for {what} at night");
            dark.ShouldContain(what);
            day.ShouldContain(marks);
        }
        AboutCard.CountMarks.ShouldAllBe(r => r.Marks.Split(' ').All(m => m.Length > 0 && m[0] > 0x7f), "every mark is a non-ASCII emoji, not a plain letter");
    }

    /// <summary>
    /// The Background tasks page drawn through the chrome at night, with no emoji face handed to any view by the test: the chrome hands it, so the
    /// header's icons are drawn, red only.
    /// </summary>
    [Fact]
    public void TheChromeDrawsTheJobsHeaderIconsAtNightRedOnly()
    {
        if (FontResolver.ResolveEmojiFont() is not { Length: > 0 })
        {
            return;
        }
        const int width = 1280, height = 800;
        using var renderer = new RgbaImageRenderer(width, height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Night.On = true;
        chrome.Show(PilotPage.Jobs);
        ImmutableArray<Layout.ArrangedNode<float>> arranged = [];
        var inner = chrome.Jobs.Arranged;
        chrome.Jobs.Arranged = nodes =>
        {
            arranged = nodes;
            inner?.Invoke(nodes);
        };
        var sessions = new SessionsScreen(SessionLine.Order([SessionLine.From(Live.Row("aaaa0000", "worker", SessionState.Working), Live.At)]), "test", Live.At);
        chrome.Render(sessions, new FlightsScreen(FlightLine.Build([], [], Live.At), "test", Live.At), CardsScreen.Empty, Jobs(), new FleetScreen([], Live.At),
            new ReposScreen([], "test", Live.At), new RectF32(0, 0, width, height));
        Palette.Use(null);

        (renderer.ColorGlyphTint is not null).ShouldBeTrue("the chrome set the night tint");
        var ink = InkOf(arranged, [.. renderer.Surface.Pixels], width, [.. CountIcon.Jobs.Select(i => i.Emoji)]);
        ink.Keys.ShouldContain(CountIcon.Running.Emoji);
        ink.Keys.ShouldContain(CountIcon.Paused.Emoji);
        ink.Count.ShouldBeGreaterThan(2);
        foreach (var (icon, pixels) in ink)
        {
            pixels.Count.ShouldBeGreaterThan(8, $"{icon} is drawn");
            pixels.ShouldAllBe(p => p.G == 0 && p.B == 0, $"{icon} is red only");
        }
    }

    /// <summary>
    /// With PILOT_HEADERBAR_CAPTURES naming a folder, the Background tasks header before and after it took the icons, day and night, wide and narrow,
    /// as PNGs for the PR: before on top, after under it. Before is main's bar rebuilt, the same <see cref="TopBar"/> given the counts and the hidden
    /// clause in words and no <see cref="PageHeader.CountMarks"/>, as JobsView built it; after is the page itself.
    /// </summary>
    [Fact]
    public void CapturesOfTheJobsHeaderBeforeAndAfterItsIcons()
    {
        if (Environment.GetEnvironmentVariable("PILOT_HEADERBAR_CAPTURES") is not { Length: > 0 } folder)
        {
            return;
        }
        Directory.CreateDirectory(folder);
        const string Source = "live from the node on DE1";
        const int Room = 200, Gap = 6;
        var screen = Jobs() with { Source = Source };
        var emoji = FontResolver.ResolveEmojiFont();
        foreach (var dark in new[] { false, true })
        {
            foreach (var width in new[] { 1280, 700 })
            {
                var night = new NightSwitch { On = dark };
                var play = new PlayFilter();

                using var after = new RgbaImageRenderer((uint)width, Room);
                var view = new JobsView<RgbaImage>(after) { FontPath = SessionsCapture.FontPath, EmojiFontPath = emoji, Play = play, Night = night };
                view.Render(screen, new RectF32(0, 0, width, Room));
                Palette.Use(night);
                var afterHeight = HeaderBottom(Arrange(after, view.Tree(screen), width, Room));

                var shown = screen.InPlay();
                var old = TopBar.Build(new PageHeader("Background tasks")
                {
                    Counts = shown.Counts, Hidden = shown.Hidden, HiddenAction = "jobs:play-all", Planned = new PlannedSegment(shown.PlannedCount),
                    Source = PageHeader.SourceLine(Source, Live.At),
                }, new TopBarParts(null, play, null, null, night));
                using var before = new RgbaImageRenderer((uint)width, Room);
                new BarWidget(before) { FontPath = SessionsCapture.FontPath, EmojiFontPath = emoji }.Paint(old, width, Room);
                var beforeHeight = HeaderBottom(Arrange(before, old, width, Room));
                Palette.Use(null);

                // Before, a grey band, then after: each cut at its source line's foot.
                var height = beforeHeight + Gap + afterHeight;
                var pixels = new byte[width * height * 4];
                Array.Fill(pixels, (byte)128);
                Array.Copy(before.Surface.Pixels, 0, pixels, 0, width * beforeHeight * 4);
                Array.Copy(after.Surface.Pixels, 0, pixels, width * (beforeHeight + Gap) * 4, width * afterHeight * 4);
                File.WriteAllBytes(Path.Combine(folder, $"jobs-header-{(dark ? "night" : "standard")}-{width}.png"), PngWriter.Encode(pixels, width, height));
            }
        }

        // The foot of the bar: its source line's bottom and the bar's padding under it.
        int HeaderBottom(ImmutableArray<Layout.ArrangedNode<float>> arranged) =>
            (int)MathF.Ceiling(arranged.Where(a => a.Node.Tooltip?.StartsWith(Source, StringComparison.Ordinal) == true).Max(a => a.Bounds.Y + a.Bounds.Height) + TopBar.PadY);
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
