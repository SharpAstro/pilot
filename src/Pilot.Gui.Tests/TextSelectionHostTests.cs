using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// Every page and side panel hosts the one text selection (PIL535): a drag over the Home page, the cards panel and the chat's
/// transcript selects what it covers across lines, Ctrl+C copies it through that view's own CopyText, a press on a button is
/// still the button's, and leaving the page or the panel lets the selection go.
/// </summary>
public sealed class TextSelectionHostTests
{
    private static readonly DateTimeOffset Now = Live.At.AddHours(2);

    private static CardRow Card(string id, string title) => new()
    {
        Id = id, Bin = CardBin.Ring, Kind = "leg-failed", Subject = "flight/TIA1818/leg-" + id, Title = title, Detail = "detail of " + title,
        At = DateTimeOffset.UnixEpoch, State = CardState.Open,
    };

    private static TranscriptEntry[] Feed() =>
    [
        new() { Index = 0, Kind = TranscriptKind.User, Text = "Which repo holds the planets?", At = Live.At },
        new() { Index = 1, Kind = TranscriptKind.User, Text = "And who reviews it?", At = Live.At.AddSeconds(5) },
    ];

    private sealed class Window : IDisposable
    {
        private readonly RecordingRgbaRenderer _renderer;
        private readonly InputRouter _router;
        private readonly RectF32 _size;

        public Window(int width = 1400, int height = 900)
        {
            _renderer = new RecordingRgbaRenderer((uint)width, (uint)height);
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath };
            Chrome.Home.CopyText = Home.Add;
            Chrome.Cards.CopyText = Cards.Add;
            Chrome.Chat.CopyText = Chat.Add;
            Chrome.Chat.OnSend = _ => Task.FromResult<string?>(null);
            _router = new InputRouter(Chrome.Flights.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => Chrome.Widgets };
            _size = new RectF32(0, 0, width, height);
        }

        public PilotChrome<RgbaImage> Chrome { get; }
        public CardsScreen CardsScreen { get; set; } = CardsScreen.From([Card("c1", "Planets draw from the GPU"), Card("c2", "Shader compile is red")]);
        public List<string> Home { get; } = [];
        public List<string> Cards { get; } = [];
        public List<string> Chat { get; } = [];
        public RecordingRgbaRenderer Renderer => _renderer;

        public void Render() =>
            Chrome.Render(new SessionsScreen([], "test", Now), new FlightsScreen([], "test", Now), CardsScreen, _size);

        public bool Send(InputEvent evt)
        {
            var handled = Chrome.HandleInput(evt) || _router.Handle(evt);
            Render();
            return handled;
        }

        public void Drag((float X, float Y) from, (float X, float Y) to)
        {
            Send(new InputEvent.MouseDown(from.X, from.Y));
            Send(new InputEvent.MouseMove(to.X, to.Y, MouseButton.Left));
            Send(new InputEvent.MouseUp(to.X, to.Y));
        }

        public void CtrlC() => Send(new InputEvent.KeyDown(InputKey.C, InputModifier.Ctrl));

        public void Dispose() => _renderer.Dispose();
    }

    private static (float X, float Y) Start(SelectableTextRegion r) => (r.X + 0.5f, r.Y + r.Height / 2f);

    private static (float X, float Y) End(SelectableTextRegion r) => (r.X + r.Width - 0.5f, r.Y + r.Height / 2f);

    [Fact]
    public void ADragOverTheHomePageSelectsAcrossLinesAndCtrlCCopiesItThroughItsCopyText()
    {
        using var window = new Window { };
        window.Chrome.Show(PilotPage.Home);
        window.Render();
        var regions = window.Chrome.Home.SelectableTextRegions.ToArray();
        regions.Length.ShouldBeGreaterThanOrEqualTo(2);
        var first = regions[0];
        var last = regions[^1];

        window.Drag(Start(first), End(last));

        window.Chrome.Home.Selection.HasSelection.ShouldBeTrue();
        window.CtrlC();
        window.Home.Single().ShouldContain("\n");
        window.Home.Single().ShouldStartWith(first.Text.Trim());
        window.Cards.ShouldBeEmpty();
    }

    [Fact]
    public void ADragOverTheCardsPanelSelectsTheCardTitlesAndCopiesThemThroughItsCopyText()
    {
        using var window = new Window();
        window.Chrome.Show(PilotPage.Home);
        window.Render();
        window.Chrome.ShowsCards.ShouldBeTrue();
        var regions = window.Chrome.Cards.SelectableTextRegions.ToArray();
        var first = regions.First(r => r.Text.Trim() == "Planets");
        var last = regions.First(r => r.Text.Trim() == "red");

        window.Drag(Start(first), End(last));

        window.Chrome.Cards.Selection.HasSelection.ShouldBeTrue();
        window.Chrome.Home.Selection.HasSelection.ShouldBeFalse();
        window.CtrlC();
        window.Cards.Single().ShouldContain("Planets draw from the GPU");
        window.Cards.Single().ShouldEndWith("Shader compile is red");
        window.Cards.Single().ShouldContain("\n");
        window.Home.ShouldBeEmpty();
    }

    [Fact]
    public void ADragOverTheChatTranscriptSelectsAcrossMessagesAndCopiesThemThroughItsCopyText()
    {
        using var window = new Window();
        var feed = Feed();
        window.Chrome.Chat.Hold(new ChatPage { Entries = feed, Total = feed.Length });
        window.Chrome.Show(PilotPage.Chat);
        window.Chrome.Chat.Entries.Count.ShouldBe(feed.Length);
        window.Render();
        var regions = window.Chrome.Chat.SelectableTextRegions.ToArray();
        var first = regions.First(r => r.Text.StartsWith("Which", StringComparison.Ordinal));
        var last = regions.Last(r => r.Text.Trim() == "it?");

        window.Drag(Start(first), End(last));

        window.Chrome.Chat.Selection.HasSelection.ShouldBeTrue();
        window.CtrlC();
        var copied = window.Chat.Single();
        copied.ShouldStartWith("Which repo holds the planets?");
        copied.ShouldEndWith("reviews it?");
        copied.ShouldContain("\n");
    }

    private static Window ChatWindow()
    {
        var window = new Window();
        var feed = Feed();
        // The page is held directly: no load runs, so there is nothing to wait for.
        window.Chrome.Chat.Hold(new ChatPage { Entries = feed, Total = feed.Length });
        window.Chrome.Show(PilotPage.Chat);
        window.Render();
        return window;
    }

    [Fact]
    public void ADragBegunInTheGapBetweenTheNameColumnAndAMessagesFirstLetterSelectsFromThatLetter()
    {
        using var window = ChatWindow();
        window.Chrome.Chat.Entries.Count.ShouldBe(Feed().Length);
        var regions = window.Chrome.Chat.SelectableTextRegions.ToArray();
        var first = regions.First(r => r.Text.StartsWith("Which", StringComparison.Ordinal));
        var last = regions.Last(r => r.Text.Trim() == "it?");

        window.Drag((first.X - 6f, first.Y + first.Height / 2f), End(last));

        window.Chrome.Chat.Selection.HasSelection.ShouldBeTrue();
        window.CtrlC();
        window.Chat.Single().ShouldStartWith("Which repo holds the planets?");
    }

    // A message long enough to wrap over several lines at 1400 px, so a selection can start and end mid-line.
    private const string LongMessage =
        "The planets draw from the GPU now, but the shader compile on the Windows leg is still red and nobody has looked at why; "
        + "the log says the include path for the common lighting header is missing, which points at the build script rather than "
        + "the shader itself. Could you check whether the script picks the right folder on that machine, and whether the cache "
        + "from the previous run is stale, before we ask the reviewer to look at the whole change again tomorrow morning?";

    private static TranscriptEntry[] LongFeed() =>
    [
        new() { Index = 0, Kind = TranscriptKind.User, Text = "Which repo holds the planets?", At = Live.At },
        new() { Index = 1, Kind = TranscriptKind.User, Text = LongMessage, At = Live.At.AddSeconds(5) },
    ];

    // The chat with the long feed and the For you panel collapsed to its strip, so nothing covers the page (its stamp column too).
    private static Window LongChatWindow()
    {
        var window = new Window();
        var feed = LongFeed();
        window.Chrome.Chat.Hold(new ChatPage { Entries = feed, Total = feed.Length });
        window.Chrome.Notifications.Open = false;
        window.Chrome.Show(PilotPage.Chat);
        window.Render();
        window.Chrome.Chat.Entries.Count.ShouldBe(feed.Length);
        return window;
    }

    // The long message's visual lines, top to bottom, each its word regions left to right.
    private static List<SelectableTextRegion[]> BodyLines(SelectableTextRegion[] regions)
    {
        var words = LongMessage.Split(' ').ToHashSet(StringComparer.Ordinal);
        return regions.Where(r => r.Width > 0f && words.Contains(r.Text.Trim()))
            .GroupBy(r => MathF.Round(r.Y)).OrderBy(g => g.Key)
            .Select(g => g.OrderBy(r => r.X).ToArray()).Where(l => l.Length > 3).ToList();
    }

    private static void Write(Window window, string name)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "captures", "text-selection");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, PngWriter.Encode(window.Renderer.Surface.Pixels, 1400, 900));
        if (Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts)
        {
            Directory.CreateDirectory(artifacts);
            File.Copy(path, Path.Combine(artifacts, Path.GetFileName(path)), true);
        }
        System.Console.WriteLine("capture: " + path);
        File.ReadAllBytes(path).Take(4).ShouldBe(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' });
    }

    // The x a region's glyphs end at, by its alignment, as the selection measures them.
    private static float GlyphRight(Window window, SelectableTextRegion r)
    {
        var width = window.Renderer.MeasureText(r.Text.AsSpan(), r.FontPath, r.FontSize).Width;
        return r.HorizontalAlign switch
        {
            TextAlign.Far => r.X + MathF.Max(r.Width, width),
            TextAlign.Center => r.X + (r.Width + width) / 2f,
            _ => r.X + width,
        };
    }

    // The selection's bands, read from a fresh frame's fills: the topmost fill under a covered glyph of each region (the selection
    // paints after the page, so the last fill there is its band). A region's last glyph is sampled, but the range's last region
    // is covered only from its start, so its first glyph is.
    private static List<RectInt> Bands(Window window, IReadOnlyList<SelectableTextRegion> covered)
    {
        var points = covered.Select((r, k) => (X: k == covered.Count - 1 ? r.X + 1f : GlyphRight(window, r) - 2f, Y: r.Y + r.Height / 2f)).ToArray();
        window.Renderer.Fills.Clear();
        window.Render();
        var fills = window.Renderer.Fills;
        var bands = new List<RectInt>();
        foreach (var p in points)
        {
            var (x, y) = ((int)p.X, (int)p.Y);
            var top = fills.LastOrDefault(f => x >= f.UpperLeft.X && x < f.LowerRight.X && y >= f.UpperLeft.Y && y < f.LowerRight.Y);
            if (top.LowerRight.X > top.UpperLeft.X && !bands.Contains(top))
            {
                bands.Add(top);
            }
        }
        return bands;
    }

    /// <summary>A CPU-rendered capture of the chat with a selection begun in the gutter left of a later line and ended mid-word, for the person to look at (the live window is the controller's).</summary>
    [Fact]
    public void ACaptureOfTheChatWithASelectionBegunInTheGutterIsWritten()
    {
        using var window = LongChatWindow();
        var regions = window.Chrome.Chat.SelectableTextRegions.ToArray();
        var lines = BodyLines(regions);
        lines.Count.ShouldBeGreaterThanOrEqualTo(3, "the long message wraps over at least three lines");
        // The press is in the gutter left of the message's second line, the release mid-word on its third.
        var start = lines[1][0];
        var end = lines[2].First(r => r.Text.Trim().Length >= 5);
        window.Drag((start.X - 6f, start.Y + start.Height / 2f), (end.X + end.Width / 3f, end.Y + end.Height / 2f));
        window.Chrome.Chat.Selection.HasSelection.ShouldBeTrue();

        window.CtrlC();
        var copied = window.Chat.Single();
        copied.ShouldStartWith(start.Text.Trim());
        copied.EndsWith(end.Text.Trim(), StringComparison.Ordinal).ShouldBeFalse("the selection ends mid-word");
        var tail = copied.Split(' ', '\n')[^1];
        tail.ShouldNotBeEmpty();
        end.Text.Trim().ShouldStartWith(tail, Case.Sensitive, "the selection ends inside the word released on");
        copied.ShouldNotContain("planets?", Case.Sensitive, "nothing of the earlier message is taken");
        Write(window, "chat-gutter-selection.png");
    }

    /// <summary>
    /// A CPU-rendered capture of a multi-line chat selection started and ended mid-line, over the stamp column (the For you panel
    /// collapsed so the page is not covered): a partial first line, full middle lines and a partial last line, one band each, none
    /// between words, and each line covered to its end has its band end on its last selected glyph (the stamp's, where it holds one).
    /// </summary>
    [Fact]
    public void ACaptureOfAMultiLineChatSelectionIsWrittenAsOneBandPerLine()
    {
        using var window = LongChatWindow();
        var regions = window.Chrome.Chat.SelectableTextRegions.ToArray();
        var lines = BodyLines(regions);
        lines.Count.ShouldBeGreaterThanOrEqualTo(3, "the long message wraps over at least three lines");
        // From mid-line in the first message (its line runs on to its stamp) to mid-line on the long message's last line.
        var start = regions.First(r => r.Text.Trim() == "repo");
        var last = lines[^1];
        var end = last[last.Length / 2];
        window.Drag((start.X + start.Width / 3f, start.Y + start.Height / 2f), (end.X + end.Width / 3f, end.Y + end.Height / 2f));
        window.Chrome.Chat.Selection.HasSelection.ShouldBeTrue();

        // The regions in the range, in paint order: what the selection covers (whole, but the first and last only in part).
        var from = Array.IndexOf(regions, start);
        var to = Array.IndexOf(regions, end);
        from.ShouldBeGreaterThanOrEqualTo(0);
        to.ShouldBeGreaterThan(from);
        var covered = regions[from..(to + 1)].Where(r => r.Width > 0f && r.Height > 0f && r.Text.Trim().Length > 0).ToArray();
        var bodyRight = lines[0][^1].X;
        covered.Any(r => r.Y + r.Height / 2f >= start.Y && r.Y + r.Height / 2f < start.Y + start.Height && r.X > bodyRight)
            .ShouldBeTrue("the first message's stamp is in the range and shown");

        // One band per visual line: the first message's line and each of the long message's.
        var bands = Bands(window, covered).OrderBy(b => b.UpperLeft.Y).ToList();
        bands.Count.ShouldBe(lines.Count + 1);
        for (var k = 2; k < bands.Count; k++)
        {
            bands[k].UpperLeft.Y.ShouldBeLessThanOrEqualTo(bands[k - 1].LowerRight.Y, "consecutive lines of a message meet with no gap");
        }
        // Every line but the last is covered to its end: its band ends at the right edge of its last selected region's glyphs,
        // not at the margin.
        for (var k = 0; k < bands.Count - 1; k++)
        {
            var band = bands[k];
            var onLine = covered.Where(r => r.Y + r.Height / 2f >= band.UpperLeft.Y && r.Y + r.Height / 2f < band.LowerRight.Y).ToArray();
            onLine.ShouldNotBeEmpty();
            var right = onLine.Max(r => GlyphRight(window, r));
            ((float)band.LowerRight.X).ShouldBe(right, 2f, $"line {k}'s band ends on its last selected glyph");
        }
        // The partial first line starts at the press, not at the line's start; the partial last line stops before its end.
        ((float)bands[0].UpperLeft.X).ShouldBeGreaterThan(start.X);
        ((float)bands[^1].LowerRight.X).ShouldBeLessThan(last[^1].X);

        Write(window, "chat-line-bands.png");
    }

    /// <summary>Pilot routes every selection itself (PilotWidgetBase.HandleSelection), so DIR.Lib's InputRouter must find none of them enabled.</summary>
    [Fact]
    public void AfterARenderNoPageNorTheCardsPanelLetsTheInputRouterDriveItsSelection()
    {
        using var window = LongChatWindow();
        // Designs is skipped: DesignsView derives from PilotWidgetBase, so the SelectionRouted override covers it like every page here.
        foreach (var page in Enum.GetValues<PilotPage>().Where(p => p != PilotPage.Designs))
        {
            window.Chrome.Show(page);
            window.Render();
            foreach (var widget in window.Chrome.Widgets.OfType<ITextSelectionHost>())
            {
                widget.SelectionEnabled.ShouldBeFalse($"{widget.GetType().Name} on {page}");
            }
        }
        ((ITextSelectionHost)window.Chrome.Cards).SelectionEnabled.ShouldBeFalse("the cards panel");
    }

    [Fact]
    public void ADragOverTheTranscriptWhileTheChatBoxHoldsTheKeyboardCopiesOnceAndTheBoxKeepsIt()
    {
        using var window = ChatWindow();
        var chat = window.Chrome.Chat;
        chat.Ui.Focus.Focus(chat.Input);
        var regions = chat.SelectableTextRegions.ToArray();
        var first = regions.First(r => r.Text.StartsWith("Which", StringComparison.Ordinal));
        var last = regions.Last(r => r.Text.Trim() == "it?");

        window.Drag(Start(first), End(last));
        chat.Selection.HasSelection.ShouldBeTrue();
        window.CtrlC();

        window.Chat.Count.ShouldBe(1, "one Ctrl+C copies the text once, not once for pilot's routing and again for the router's");
        window.Chat.Single().ShouldStartWith("Which repo holds the planets?");
        chat.Ui.Focus.Current.ShouldBe(chat.Input, "the box still has the keyboard");
    }

    [Fact]
    public void APressOnAButtonInThePageOrThePanelIsTheButtonsAndSelectsNothing()
    {
        using var window = new Window();
        window.Chrome.Show(PilotPage.Home);
        window.Render();

        foreach (var (name, widget) in new (string, IPixelWidget)[] { ("cards", window.Chrome.Cards), ("home", window.Chrome.Home) })
        {
            var regions = new List<ClickableRegion>();
            widget.CollectPaintedRegions(regions);
            var at = regions.FindIndex(r => r is { Result: HitResult.ButtonHit } && r.Width > 4f && r.Height > 4f);
            if (name == "cards")
            {
                at.ShouldBeGreaterThanOrEqualTo(0);
            }
            if (at < 0)
            {
                continue;
            }
            var button = regions[at];
            // The chrome's selection leaves the press to the router, which gives it to the button.
            window.Chrome.HandleInput(new InputEvent.MouseDown(button.X + button.Width / 2f, button.Y + button.Height / 2f)).ShouldBeFalse($"{name}'s button");
            window.Send(new InputEvent.MouseUp(button.X + button.Width / 2f, button.Y + button.Height / 2f));
            window.Chrome.Cards.Selection.HasSelection.ShouldBeFalse(name);
            window.Chrome.Home.Selection.HasSelection.ShouldBeFalse(name);
        }
    }

    [Fact]
    public void APressOnTheRailLevelWithThePagesTextIsTheRailsAndSelectsNothing()
    {
        // DIR.Lib's selection starts a press as far as five font sizes beside a line (12.5), and from a page's first column that reaches
        // into the rail: a click on a tab level with the page's text selected that text, and the tab never got the click.
        foreach (var page in new[] { PilotPage.Home, PilotPage.Chat })
        {
            using var window = page == PilotPage.Chat ? ChatWindow() : new Window();
            window.Chrome.Show(page);
            window.Render();
            PilotWidgetBase<RgbaImage> view = page == PilotPage.Chat ? window.Chrome.Chat : window.Chrome.Home;
            var rail = new List<ClickableRegion>();
            window.Chrome.Rail.CollectPaintedRegions(rail);
            var cells = rail.Where(r => r.Result is HitResult.ListItemHit).ToList();
            var railRight = cells.Max(c => c.X + c.Width);
            // Every line of the page's own text that some tab is level with, pressed at the tab's middle and at the rail's right edge.
            var presses = view.SelectableTextRegions.ToArray()
                .Where(r => r.Text.Trim().Length > 0)
                .Select(r => r.Y + r.Height / 2f)
                .Where(y => cells.Any(c => y >= c.Y && y < c.Y + c.Height))
                .SelectMany(y => new[] { (cells[0].X + cells[0].Width / 2f, y), (railRight - 1f, y) })
                .ToList();
            presses.ShouldNotBeEmpty($"{page}: some text is level with a tab");

            foreach (var (x, y) in presses)
            {
                window.Chrome.HandleInput(new InputEvent.MouseDown(x, y)).ShouldBeFalse($"{page}: a press on the rail at ({x}, {y}) is the rail's");
                window.Chrome.HandleInput(new InputEvent.MouseUp(x, y));
                view.Selection.HasSelection.ShouldBeFalse($"{page}: ({x}, {y})");
                view.Selection.Pending.ShouldBeFalse($"{page}: ({x}, {y})");
            }

            // And the click reaches the tab: the router gets it and shows the tab's page. The rail's cells are Pages in order.
            var (tx, ty, opens) = presses
                .Select(p => (p.Item1, p.Item2, Opens: cells.First(c => p.Item2 >= c.Y && p.Item2 < c.Y + c.Height).Result is HitResult.ListItemHit { Index: var i }
                    ? PilotChrome<RgbaImage>.Pages[i].Page : page))
                .First(p => p.Opens != page);
            window.Send(new InputEvent.MouseDown(tx, ty));
            window.Send(new InputEvent.MouseUp(tx, ty));
            window.Chrome.Page.ShouldBe(opens, $"{page}: the tab at ({tx}, {ty}) was clicked");
            view.Selection.HasSelection.ShouldBeFalse(page.ToString());
        }
    }

    [Fact]
    public void LeavingThePageOrClosingThePanelLetsTheSelectionGo()
    {
        using var window = new Window();
        window.Chrome.Show(PilotPage.Home);
        window.Render();
        var home = window.Chrome.Home.SelectableTextRegions.ToArray().First(r => r.Text.Length > 0);
        window.Drag(Start(home), End(home));
        window.Chrome.Home.Selection.HasSelection.ShouldBeTrue();

        window.Chrome.Show(PilotPage.Jobs);
        window.Chrome.Home.Selection.HasSelection.ShouldBeFalse();

        window.Chrome.Show(PilotPage.Home);
        window.Render();
        var title = window.Chrome.Cards.SelectableTextRegions.ToArray().First(r => r.Text.Trim() == "Planets");
        window.Drag(Start(title), End(title));
        window.Chrome.Cards.Selection.HasSelection.ShouldBeTrue();

        // The For you bar collapsed to its strip: the panel's text is not there to keep selected. (A narrow window no longer drops the
        // panel: the open bar lies over the page rather than beside it, #1184.)
        window.Chrome.Notifications.Open = false;
        window.Render();
        window.Send(new InputEvent.MouseMove(10, 10));
        window.Chrome.Cards.Selection.HasSelection.ShouldBeFalse();
    }
}
