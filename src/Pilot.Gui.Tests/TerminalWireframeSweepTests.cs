using System.Collections.Immutable;
using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// Every pilot-tui page, built as Program.cs builds its frame (<see cref="TerminalFrame.Build"/>), painted into a cell buffer through Console.Lib's
/// <see cref="CellWireframe"/> and judged by <see cref="CellWireframe.CheckCells"/> at 80x24, 100x30, 160x44 and 250x60, over PageData's "long" and
/// "many" states. Cases: each page, the help card open, an open card (the For you bar open over the page), and Chat with a long transcript
/// and a typed multi-line message.
/// <para>The findings on main are the <see cref="Baseline"/>: a case fails on a finding that is not listed and on a listed entry that no longer
/// occurs, so the list can only shrink.</para>
/// </summary>
public static class TerminalWireframeSweepTests
{
    /// <summary>The sizes (columns, rows) and states the sweep classes split into; <c>SweepNamesTests</c> holds the class count to their product.</summary>
    internal static readonly (int Columns, int Rows)[] Sizes = [(80, 24), (100, 30), (160, 44), (250, 60)];

    internal static readonly string[] States = ["long", "many"];

    internal static readonly string[] Cases =
    [
        "home", "sessions", "flights", "repos", "pull requests", "jobs", "fleet", PageTextOverlapTests.PairingPage, "ideas", "spend", "settings", "chat", "designs", "design page",
        PageTextOverlapTests.DesignPageNoVersion, PageTextOverlapTests.NotificationsPage, "help card", "open card", "chat long typed", "tooltip open",
    ];

    internal static IEnumerable<TheoryDataRow<string, string, int, int>> RowsOf(int columns, int rows, string state) =>
        Cases.Select(c => new TheoryDataRow<string, string, int, int>(c, state, columns, rows) { TestDisplayName = Key(c, state, columns, rows) });

    internal static string Key(string page, string state, int columns, int rows) => $"{page} | {state} | {columns}x{rows}";

    private sealed class BufferedViewport(CellBuffer buffer, int width, int height) : ITerminalViewport
    {
        public (int Column, int Row) Offset => (0, 0);
        public (int Width, int Height) Size => (width, height);
        public TermCell CellSize => new(10, 20);
        public ColorMode ColorMode => ColorMode.TrueColor;
        public void SetCaret(int column, int row, CaretStyle style) { }
        public void SetCursorPosition(int left, int top) => buffer.MoveTo(left, top);
        public void Write(string text) => buffer.Write(text);
        public void WriteLine(string? text = null) { }
        public void Flush() { }
        public Stream OutputStream => Stream.Null;
    }

    // Built once a state: PageData.For is a few dozen ms, and the sweep asks for it in every case.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<PageData>> Datas = new();
    private static PageData Data(string state) => Datas.GetOrAdd(state, s => new Lazy<PageData>(() => PageData.For(s))).Value;

    /// <summary>The frame Program.cs would paint for the case, arranged, cropped and recorded.</summary>
    internal static async Task<CellWireframeFrame> RecordCase(string name, string state, int columns, int rows, CellBuffer? into = null, Action<PilotChrome<RgbaImage>>? setup = null, IdeasScreen? ideas = null, bool docked = false)
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var data = Data(state);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
        chrome.Chat.Cells = true;
        chrome.WithoutScrollBars();
        chrome.Flights.CanCommand = true;
        chrome.ForTerminal(); // as pilot-tui does: the sweep draws the lists the terminal shows
        chrome.Jobs.CanCommand = true;
        chrome.Cards.CanTell = true;
        chrome.Nodes.Choices = data.Nodes;
        chrome.About.Facts = () => [("pilot-tui", "2.1.1")];
        chrome.About.KeyList = AboutCard.TerminalKeys;
        chrome.About.KeysFirst = true;
        var page = name switch
        {
            "help card" or "open card" or "tooltip open" => PilotPage.Home,
            "chat long typed" => PilotPage.Chat,
            _ => PageTextOverlapTests.PageOf(name),
        };
        if (page == PilotPage.Settings && PageData.SettingsFor(state) is { } settingsPage)
        {
            chrome.Settings.Load = _ => Task.FromResult(settingsPage);
            // Every group open, so the sweep sees every row and not only those of This machine (#1896).
            chrome.Settings.RestoreOpenGroups(settingsPage.Groups.Select(g => g.Key));
            chrome.Settings.LoadRepos ??= _ => Task.FromResult<RepoInfo[]>(data.WizardRepos.Length > 0 ? data.WizardRepos : [new RepoInfo { Name = "pilot", Path = @"C:\work\pilot" }]);
        }
        chrome.Show(page);
        setup?.Invoke(chrome);
        var cards = name == "open card" ? data.CardsWithDetail : PageTextOverlapTests.CardsOf(data, name);
        if (name == PageTextOverlapTests.PairingPage)
        {
            chrome.OpenPairing(PageTextOverlapTests.PairingFor(state));
        }
        chrome.FollowPairings(cards);
        chrome.Cards.OnChatPage = page == PilotPage.Chat;
        // The For you bar as pilot-tui frames every page (Program.cs): collapsed to its edge strip, open over the page for an open card and a tooltip, docked in the docked sweep
        // (where a window too narrow to leave the page its least opens it over the page instead).
        chrome.Notifications.State = docked ? BarStates.Docked : name is "open card" or "tooltip open" ? BarStates.Over : BarStates.Collapsed;
        chrome.Notifications.RoomUnits = NotificationsHost.TerminalRoom(columns);
        var barShown = chrome.Notifications.Open && page != PilotPage.Notifications && (cards.HasAny || chrome.Cards.CanTell && !chrome.Cards.OnChatPage);
        var dockedBar = barShown && chrome.Notifications.DockedNow;
        var pageColumns = TerminalFrame.PageColumnsWithBar(columns, chrome.Notifications.DockedNow, dockedBar);
        chrome.Chat.CellColumns = pageColumns;
        if (page == PilotPage.Designs)
        {
            // pilot-tui plays the prototype in its own cells: the page embeds its tree, arranged in the room the page has (the strip's columns, or a docked bar's, are not the page's), as Program.cs sets it.
            chrome.Designs.Terminal = (pageColumns, rows);
            if (name is "design page" or PageTextOverlapTests.DesignPageNoVersion)
            {
                // The chat under the cell view has something said: three turns and two versions, the designer checking. The no-version
                // page (#1160) is the issue's design: a long title made from its brief, a long brief, and no version, so the page says so.
                await PageData.OpenDesignChat(chrome.Designs, PageTextOverlapTests.DesignsOf(data, name).Open.ShouldNotBeNull().Detail.Row.Id, PageData.DesignChatPage(lengthen: state is "long" or "many"));
            }
        }
        var width = pageColumns * 8f;
        if (page == PilotPage.Notifications)
        {
            // As Program.cs has it: the page with the For you bar's edge strip, the state's open cards under Needs you and its events in the history.
            PageData.PostEvents(chrome.Notifications, state);
            chrome.Notifications.Sync(cards.Open, c => chrome.Cards.NodeOf(c)?.Name, PageData.Now);
        }
        if (name == "help card")
        {
            chrome.About.Toggle();
        }
        if (name == "open card")
        {
            PageTextOverlapTests.OpenEveryDetail(chrome.Cards);
        }
        Layout.Node tree;
        switch (page)
        {
            case PilotPage.Chat:
                tree = await PageTextOverlapTests.OpenChat(chrome, data);
                if (name == "chat long typed")
                {
                    chrome.Chat.Input.InsertText("a typed message that goes on for a good while, past the width of the box\nand a second line\nand a third, with a path " + PageData.LongPath);
                    tree = chrome.Chat.Tree();
                }
                break;
            case PilotPage.Sessions: tree = chrome.Sessions.Tree(data.Sessions); break;
            case PilotPage.Flights: tree = chrome.Flights.Tree(data.Flights); break;
            case PilotPage.Repos: chrome.Repos.ExpandAll(data.Repos); tree = chrome.Repos.Tree(data.Repos); break;
            case PilotPage.PullRequests: tree = chrome.PullRequests.Tree(data.PullRequests, width); break;
            case PilotPage.Jobs: tree = chrome.Jobs.Tree(data.Jobs, width); break;
            case PilotPage.Fleet: tree = chrome.Fleet.Tree(data.Fleet); break;
            case PilotPage.Ideas: tree = chrome.Ideas.Tree(ideas ?? PageTextOverlapTests.IdeasFor(state)); break;
            case PilotPage.Spend: tree = chrome.Spend.Tree(data.Spend); break;
            case PilotPage.Designs: tree = chrome.Designs.Tree(PageTextOverlapTests.DesignsOf(data, name)); break;
            case PilotPage.Notifications: tree = chrome.NotificationsPage.Tree(data.Sessions.Source, data.Sessions.AsOf, width); break;
            case PilotPage.Settings:
                // The page is read from the node's answer on its own task: the first Tree starts the read, and Changed says the page is in.
                var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                chrome.Settings.Changed = () =>
                {
                    if (chrome.Settings.Page is not null)
                    {
                        loaded.TrySetResult();
                    }
                };
                // SettingsView.Tree stamps the read's liveness (Unseen) on the wall clock whatever `now` is passed, so a pinned `now` would not stop the read; this first draw at the real time is only a habit.
                chrome.Settings.Tree(DateTimeOffset.UtcNow, width);
                await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                tree = chrome.Settings.Tree(PageData.Now, width);
                break;
            default: tree = chrome.Home.Tree(new HomeScreen(data.Flights, data.Sessions, data.Jobs, cards, data.Machines)); break;
        }
        var rail = TerminalRail.Tree(page, GlyphMode.Emoji, data.Jobs, null, PageData.Now, _ => { }, null, columns);
        // Every case is framed through NotificationsHost.Frame with the bar's state above: the cards tree is the bar's panel, given only while the bar is shown.
        (NotificationsHost, PilotPage)? bar = (chrome.Notifications, page);
        var cardsTree = barShown ? chrome.Cards.Tree(cards) : null;
        var arranged = TerminalFrame.Build(rail, tree, cardsTree, columns, rows, CellMeasureContext.PixelAuthored, null, bar);
        if (!docked && name is "open card" or "tooltip open")
        {
            // The bar is really open over the page: its press-outside layer is in the frame, and it is not docked beside the page, so the case cannot fall back to a collapsed strip unseen.
            chrome.Notifications.State.ShouldBe(BarStates.Over, $"{name} | {columns}x{rows}");
            arranged.Any(a => a.Node.Hit is HitResult.ButtonHit { Action: NotificationsHost.OutsideAction })
                .ShouldBeTrue($"{name} | {columns}x{rows}: the For you bar is not open over the page");
        }
        if (name == "tooltip open")
        {
            // A hovered node's tooltip is due: the first node that carries one (a rail node, the page's, or the edge strip's), anchored on its cells as CellInputRouter anchors it.
            var hovered = arranged.FirstOrDefault(a => a.Node.Tooltip is { Length: > 0 });
            hovered.Node.ShouldNotBeNull($"{name} | {columns}x{rows}: no node carries a tooltip, so no tooltip was opened");
            var b = hovered.Bounds;
            arranged = TerminalFrame.Build(rail, tree, cardsTree, columns, rows, CellMeasureContext.PixelAuthored,
                new TooltipRequest(hovered.Node.Tooltip.ShouldNotBeNull(), new RectF32(b.X, b.Y, b.Width, b.Height)), bar);
        }
        return Record(arranged, columns, rows, into);
    }

    /// <summary>The frame painted into <paramref name="into"/> (a new buffer when null) and recorded.</summary>
    internal static CellWireframeFrame Record(ImmutableArray<Layout.ArrangedNode<int>> arranged, int columns, int rows, CellBuffer? into = null)
    {
        var buffer = into ?? new CellBuffer { ColorMode = ColorMode.TrueColor };
        buffer.Resize(columns, rows);
        return CellWireframe.RecordCells(new BufferedViewport(buffer, columns, rows), arranged, null, false);
    }

    /// <summary>
    /// A case's cells as text, one line a row, written beside the test's output (<c>terminal-wireframe/</c>) for every case, so a page can be looked
    /// at in cells as the GUI sweep's PNG shows it in pixels; a <paramref name="failed"/> case's also goes to <c>PILOT_JOB_ARTIFACTS</c> when a
    /// pilot job runs it, to start the fix from.
    /// </summary>
    internal static string CaptureOf(CellBuffer buffer, int columns, int rows, string key, bool failed)
    {
        var text = string.Join(Environment.NewLine, Enumerable.Range(0, rows).Select(y => string.Concat(Enumerable.Range(0, columns).Select(x => buffer.BackAt(x, y).Glyph)).TrimEnd()));
        var name = string.Concat(key.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '_')) + ".txt";
        var folder = Path.Combine(AppContext.BaseDirectory, "terminal-wireframe");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, text);
        if (failed && Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts && Directory.Exists(artifacts))
        {
            File.WriteAllText(Path.Combine(artifacts, "terminal-wireframe-" + name), text);
        }
        return path;
    }

    /// <summary>
    /// The edge strip (#1421) has its own two columns beside the page and covers none of it, so no rule hides what is under it. Its own tab is a
    /// count on a filled column, so its EmptyRows is the design. Its place and tint are judged by NotificationsCaptureTests and NotificationsHandleTests.
    /// The bar open over the page (#1262) is a surface laid after the page, so what the page painted under it is covered, not on show, and the check
    /// does not judge it (the cells counterpart of WireframeSweepTests.OpenBar and Under); the bar's own rows and the page beside it stay judged.
    /// </summary>
    internal static CellWireframeResult Check(CellWireframeFrame frame)
    {
        var handles = frame.Frame.Regions.Where(r => r.Result is HitResult.ButtonHit { Action: Pilot.Ui.NotificationsHost.HandleAction }).ToArray();
        var bar = OpenBar(frame);
        var options = new CellWireframeOptions
        {
            Pixel = new WireframeOptions
            {
                IgnoreRegion = r => r.Result is HitResult.ButtonHit { Action: Pilot.Ui.NotificationsHost.HandleAction } || Under(bar, r.Order, r.Visible),
                IgnoreText = t => Under(bar, t.Order, t.Visible),
            },
        };
        var result = CellWireframe.CheckCells(frame, options);
        return result with
        {
            CellFindings = [.. result.CellFindings.Where(f => !handles.Any(h => Math.Abs(h.Visible.X - f.Where.X) < 0.5f && Math.Abs(h.Visible.Y - f.Where.Y) < 0.5f) && !Covered(frame, bar, f))],
        };
    }

    /// <summary>The For you bar open over the page: its surface, and where in the frame's paint order it was laid.</summary>
    internal readonly record struct OpenBarSurface(int Order, RectF32 Rect, int FactAt);

    /// <summary>
    /// The open bar's surface, from the frame alone: NotificationsHost.Frame lays the bar after its press-outside layer (the region whose action is
    /// <see cref="Pilot.Ui.NotificationsHost.OutsideAction"/>), so the bar is the first thing painted after that layer and its surface the largest fill
    /// painted after it (the cards inside are smaller, a tooltip is laid later and smaller). Null for a collapsed or docked bar, which has no such layer
    /// and covers nothing of the page.
    /// </summary>
    internal static OpenBarSurface? OpenBar(CellWireframeFrame frame)
    {
        if (frame.Frame.Regions.Where(r => r.Result is HitResult.ButtonHit { Action: Pilot.Ui.NotificationsHost.OutsideAction }).OrderBy(r => r.Order).Select(r => (int?)r.Order).FirstOrDefault() is not { } outside)
        {
            return null;
        }
        var after = frame.Frame.Fills.Where(f => f.Order > outside).ToArray();
        if (after.Length == 0)
        {
            return null;
        }
        var surface = after.OrderByDescending(f => f.Rect.Width * f.Rect.Height).First();
        var first = Math.Min(after.Min(f => f.Order), Math.Min(
            frame.Frame.Texts.Where(t => t.Order > outside).Select(t => t.Order).DefaultIfEmpty(int.MaxValue).Min(),
            frame.Frame.Regions.Where(r => r.Order > outside).Select(r => r.Order).DefaultIfEmpty(int.MaxValue).Min()));
        // The bar's own node is the last fact whose bounds are its surface: the page cannot share them, and the cards in it are smaller.
        var at = -1;
        for (var i = 0; i < frame.Facts.Length; i++)
        {
            var b = frame.Facts[i].Bounds;
            if (Math.Abs(b.X - surface.Rect.X) < 0.5f && Math.Abs(b.Y - surface.Rect.Y) < 0.5f && Math.Abs(b.Width - surface.Rect.Width) < 0.5f && Math.Abs(b.Height - surface.Rect.Height) < 0.5f)
            {
                at = i;
            }
        }
        return new OpenBarSurface(first, surface.Rect, at);
    }

    // Painted before the bar and under it: covered.
    private static bool Under(OpenBarSurface? bar, int order, RectF32 visible) => bar is { } b && order < b.Order && Overlaps(b.Rect, visible);

    private static bool Overlaps(RectF32 a, RectF32 b) =>
        a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;

    private static bool Overlaps(RectF32 a, Rect<int> b) => Overlaps(a, new RectF32(b.X, b.Y, b.Width, b.Height));

    /// <summary>
    /// A cell finding of what the page painted under the open bar. Each finding is mapped back to the fact it came from (the facts are in paint
    /// order): a CutWithRoom starts at the fact's clipped right edge on its row, EmptyRows and SolidStrip carry the clipped rect, DoubledRow and
    /// VanishedFill the bounds. It is covered when such a fact lies before the bar and under it (a CutWithRoom also where the page's text is cut at the
    /// bar's left edge), and not when a fact of the bar fits the finding as well.
    /// </summary>
    private static bool Covered(CellWireframeFrame frame, OpenBarSurface? bar, CellWireframeFinding f)
    {
        if (bar is not { FactAt: >= 0 } b)
        {
            return false;
        }
        var matches = Enumerable.Range(0, frame.Facts.Length).Where(i => Fits(frame.Facts[i], f)).ToArray();
        if (matches.Any(i => i >= b.FactAt))
        {
            return false;
        }
        return matches.Any(i => f.Rule == CellWireframeRules.CutWithRoom
            ? Overlaps(b.Rect, frame.Facts[i].Clipped) || Math.Abs(f.Where.X - b.Rect.X) < 0.5f && f.Where.Y >= b.Rect.Y && f.Where.Y < b.Rect.Y + b.Rect.Height
            : Overlaps(b.Rect, f.Rule is CellWireframeRules.EmptyRows or CellWireframeRules.SolidStrip ? frame.Facts[i].Clipped : frame.Facts[i].Bounds));
    }

    private static bool Fits(CellFact fact, CellWireframeFinding f)
    {
        static bool Same(RectF32 where, Rect<int> r) => Math.Abs(where.X - r.X) < 0.5f && Math.Abs(where.Y - r.Y) < 0.5f && Math.Abs(where.Width - r.Width) < 0.5f && Math.Abs(where.Height - r.Height) < 0.5f;
        return f.Rule switch
        {
            CellWireframeRules.CutWithRoom => Math.Abs(f.Where.X - (fact.Clipped.X + fact.Clipped.Width)) < 0.5f && Math.Abs(f.Where.Y - fact.Row) < 0.5f,
            CellWireframeRules.EmptyRows or CellWireframeRules.SolidStrip => Same(f.Where, fact.Clipped),
            _ => Same(f.Where, fact.Bounds),
        };
    }

    /// <summary>A finding as the baseline lists it: the rule and the message it carries.</summary>
    internal static IEnumerable<(string Rule, string What)> Findings(CellWireframeResult result) =>
        result.Findings.Select(f => (f.Rule.ToString(), f.Message)).Concat(result.CellFindings.Select(f => (f.Rule.ToString(), f.Message)));

    /// <summary>
    /// The page drawn with the For you bar docked, as a window opens it (PIL1205): the page has the columns the bar leaves, and a terminal too narrow for that
    /// opens the bar over the page. A finding fails the case unless the baseline already owns its cause on this page: the same page and rule
    /// and the same message with its numbers (rows, cells, which differ at another size) left out, so a docked size the baseline never drew
    /// is held to the baseline's causes and nothing new passes.
    /// </summary>
    internal static async Task RunDocked(string page, string state, int columns, int rows)
    {
        var key = Key(page, state, columns, rows) + " | docked";
        var buffer = new CellBuffer { ColorMode = ColorMode.TrueColor };
        var frame = await RecordCase(page, state, columns, rows, buffer, docked: true);
        frame.Frame.Texts.IsEmpty.ShouldBeFalse($"{key}: the frame recorded no text");
        var result = Check(frame);
        var found = Findings(result).Where(f => !Baseline.Any(b => b.Case.StartsWith(page + " | ", StringComparison.Ordinal) && b.Rule == f.Rule && Shape(f.What) == Shape(b.What))).ToList();
        var capture = CaptureOf(buffer, columns, rows, key, failed: found.Count > 0);
        found.Count.ShouldBe(0, $"{key}: {string.Join("; ", found.Select(f => $"[{f.Rule}] {f.What}"))}\n{CellWireframe.Describe(result)}\ncapture: {capture}");
    }

    // A finding's message with its numbers left out: the cause, whatever size drew it.
    private static string Shape(string what) => System.Text.RegularExpressions.Regex.Replace(what, @"\d+", "#");

    internal static async Task Run(string page, string state, int columns, int rows)
    {
        var key = Key(page, state, columns, rows);
        var buffer = new CellBuffer { ColorMode = ColorMode.TrueColor };
        var frame = await RecordCase(page, state, columns, rows, buffer);
        frame.Frame.Texts.IsEmpty.ShouldBeFalse($"{key}: the frame recorded no text (a frame painted outside CellLayout.Paint records empty and would pass unjudged)");
        var result = Check(frame);
        var expected = Baseline.Where(b => b.Case == key).ToList();
        var unknown = new List<(string Rule, string What)>();
        foreach (var f in Findings(result))
        {
            var at = expected.FindIndex(b => b.Rule == f.Rule && f.What.Contains(b.What, StringComparison.Ordinal));
            if (at < 0)
            {
                unknown.Add(f);
            }
            else
            {
                expected.RemoveAt(at);
            }
        }
        var message = new System.Text.StringBuilder();
        var capture = CaptureOf(buffer, columns, rows, key, failed: unknown.Count > 0);
        if (unknown.Count > 0)
        {
            message.AppendLine($"{key}: {unknown.Count} finding(s) not in the baseline:");
            foreach (var u in unknown) { message.AppendLine($"  [{u.Rule}] {u.What}"); }
            message.AppendLine(CellWireframe.Describe(result));
            message.AppendLine($"  capture: {capture}");
        }
        if (expected.Count > 0)
        {
            message.AppendLine($"{key}: {expected.Count} baseline entr(ies) no longer occur: remove them from TerminalWireframeSweepTests.Baseline:");
            foreach (var e in expected) { message.AppendLine($"  [{e.Rule}] {e.What}"); }
        }
        message.Length.ShouldBe(0, message.ToString());
    }

    /// <summary>
    /// The findings on main, grouped by cause: the case, the rule, and a part of the finding's message. It is empty: Console.Lib 6.5 fixed #78 (EmptyRows
    /// on a scroll viewport) and #108 (SolidStrip on what a viewport cuts), which owned every entry it held, and pilot #1262's framing and the clip kept
    /// whole ended the rest. Add to it only a finding that is the rule's fault rather than the page's, with a comment saying why; a real fault in pilot's own page is fixed, not listed.
    /// A listed entry that no longer occurs fails its case, so the list can only shrink.
    /// </summary>
    internal static readonly (string Case, string Rule, string What)[] Baseline = [];
}

// One class a size and state, so xunit runs them in parallel.

public sealed class TerminalWireframeSweep80LongTests { public static IEnumerable<TheoryDataRow<string, string, int, int>> Cases() => TerminalWireframeSweepTests.RowsOf(80, 24, "long"); [Theory, MemberData(nameof(Cases))] public Task Sweep(string page, string state, int c, int r) => TerminalWireframeSweepTests.Run(page, state, c, r); }
public sealed class TerminalWireframeSweep80ManyTests { public static IEnumerable<TheoryDataRow<string, string, int, int>> Cases() => TerminalWireframeSweepTests.RowsOf(80, 24, "many"); [Theory, MemberData(nameof(Cases))] public Task Sweep(string page, string state, int c, int r) => TerminalWireframeSweepTests.Run(page, state, c, r); }
public sealed class TerminalWireframeSweep100LongTests { public static IEnumerable<TheoryDataRow<string, string, int, int>> Cases() => TerminalWireframeSweepTests.RowsOf(100, 30, "long"); [Theory, MemberData(nameof(Cases))] public Task Sweep(string page, string state, int c, int r) => TerminalWireframeSweepTests.Run(page, state, c, r); }
public sealed class TerminalWireframeSweep100ManyTests { public static IEnumerable<TheoryDataRow<string, string, int, int>> Cases() => TerminalWireframeSweepTests.RowsOf(100, 30, "many"); [Theory, MemberData(nameof(Cases))] public Task Sweep(string page, string state, int c, int r) => TerminalWireframeSweepTests.Run(page, state, c, r); }
public sealed class TerminalWireframeSweep160LongTests { public static IEnumerable<TheoryDataRow<string, string, int, int>> Cases() => TerminalWireframeSweepTests.RowsOf(160, 44, "long"); [Theory, MemberData(nameof(Cases))] public Task Sweep(string page, string state, int c, int r) => TerminalWireframeSweepTests.Run(page, state, c, r); }
public sealed class TerminalWireframeSweep160ManyTests { public static IEnumerable<TheoryDataRow<string, string, int, int>> Cases() => TerminalWireframeSweepTests.RowsOf(160, 44, "many"); [Theory, MemberData(nameof(Cases))] public Task Sweep(string page, string state, int c, int r) => TerminalWireframeSweepTests.Run(page, state, c, r); }
public sealed class TerminalWireframeSweep250LongTests { public static IEnumerable<TheoryDataRow<string, string, int, int>> Cases() => TerminalWireframeSweepTests.RowsOf(250, 60, "long"); [Theory, MemberData(nameof(Cases))] public Task Sweep(string page, string state, int c, int r) => TerminalWireframeSweepTests.Run(page, state, c, r); }
public sealed class TerminalWireframeSweep250ManyTests { public static IEnumerable<TheoryDataRow<string, string, int, int>> Cases() => TerminalWireframeSweepTests.RowsOf(250, 60, "many"); [Theory, MemberData(nameof(Cases))] public Task Sweep(string page, string state, int c, int r) => TerminalWireframeSweepTests.Run(page, state, c, r); }

/// <summary>The sweep's own tests: the defects that were fixed, built again, fail the same check.</summary>
public sealed class TerminalWireframeRegressionTests
{
    private static string Describe(CellWireframeResult r) => string.Join('\n', TerminalWireframeSweepTests.Findings(r).Select(f => $"[{f.Rule}] {f.What}")) + "\n" + CellWireframe.Describe(r) + "\n" + _tree;

    private static Layout.Node Page() => Layout.Builder.VStack(
        Layout.Builder.Text("A page title", 14f, Palette.Current.Bright).WStar().RowH(16f),
        Layout.Builder.Text("A line of the page body", 14f, Palette.Current.Bright).WStar().RowH(16f)).Bg(Palette.Current.Ground).WStar().HStar();

    [ThreadStatic] private static string? _tree;
    [ThreadStatic] private static ImmutableArray<Layout.ArrangedNode<int>> _arranged;

    private static CellWireframeResult Judge(Layout.Node rail, Layout.Node page, int columns = 80, int rows = 24)
    {
        var arranged = TerminalFrame.Build(rail, page, null, columns, rows, CellMeasureContext.PixelAuthored);
        _arranged = arranged;
        _tree = string.Join('\n', arranged.Select(a => $"{new string(' ', a.Depth)}{a.Bounds.X},{a.Bounds.Y} {a.Bounds.Width}x{a.Bounds.Height} {((a.Node as Layout.Node.Leaf)?.Content as Layout.Content.Text)?.Value}"));
        return TerminalWireframeSweepTests.Check(TerminalWireframeSweepTests.Record(arranged, columns, rows));
    }

    private static Layout.Node Entries() => Layout.Builder.HStack(
        Layout.Builder.Text("Home", 14f, Palette.Current.Bright), Layout.Builder.Text("Sessions", 14f, Palette.Current.Bright));

    // CellWireframe judges text and fills, not a container or a text-less strip (SharpAstro/Console.Lib#69 and #70), so these two assert on the
    // arranged bounds, which fail on the defect now. Once those issues ship, add the CellWireframe finding here as well.
    [Fact]
    public void ThePageBarGivenHFixedAndStretchIsCaught()
    {
        // PIL1027 (the flight that fixed it was PIL1032): Stretch() sets the height to Star as well and overwrote the HFixed, so the bar took the screen.
        var rail = Entries().HFixed(16f).Stretch().Bg(Palette.Current.Ground);
        var result = Judge(rail, Page());
        var total = _arranged.Max(a => a.Bounds.Y + a.Bounds.Height);
        var bar = _arranged.First(a => ReferenceEquals(a.Node, rail));
        // The defect's signature: the bar takes a quarter of the screen or more, though one row was declared. TheRealPageBarIsOneRowTall holds the real bar to the opposite.
        (bar.Bounds.Height * 4).ShouldBeGreaterThanOrEqualTo(total, Describe(result));
    }

    [Fact]
    public void TheRealPageBarIsOneRowTall()
    {
        var rail = TerminalRail.Tree(PilotPage.Home, GlyphMode.Emoji, PageData.For("long").Jobs, null, PageData.Now, _ => { }, null, 80);
        Judge(rail, Page());
        var total = _arranged.Max(a => a.Bounds.Y + a.Bounds.Height);
        var bar = _arranged.First(a => ReferenceEquals(a.Node, rail));
        (bar.Bounds.Height * 4).ShouldBeLessThan(total, _tree);
    }

    [Fact]
    public void TheComposerRulesDrawnAsGreyBarsAreCaught()
    {
        // PIL1049: the rule was a Spacer with a fill on a 16-unit row: a grey bar, no text on it.
        var composer = Layout.Builder.VStack(
            Layout.Builder.Spacer().Bg(Palette.Current.Faint).WStar().RowH(16f),
            Layout.Builder.Text("❯ Message the fleet chat", 14f, Palette.Current.Bright).WStar().RowH(16f),
            Layout.Builder.Spacer().Bg(Palette.Current.Faint).WStar().RowH(16f)).WStar().HAuto();
        var result = Judge(Entries().RowH(16f), Layout.Builder.VStack(Layout.Builder.Spacer().HStar(), composer).Bg(Palette.Current.Ground).WStar().HStar());
        var bars = _arranged.Count(a => a.Node is Layout.Node.Leaf { Content: not Layout.Content.Text } && a.Bounds.Height <= 20);
        // The defect's signature: text-less one-row leaves (the filled spacers) in the page. The real composer's rules are text (ChatView.Rule),.
        bars.ShouldBeGreaterThan(0, Describe(result));
    }

    [Fact]
    public void AOneLineRowGivenTwoRowsOfHeightIsCaught()
    {
        // A row whose container is taller than its one line: the text leaf stretches to it, so the second row is empty inside the fill.
        // PixelAuthored cells are about 20 units high, so 28 units still arrange as one row; 32 is the first height that gives two.
        var row = Layout.Builder.HStack(Layout.Builder.Text("A one-line row given too much height", 14f, Palette.Current.Bright).WStar().HStar().Bg(Palette.Current.Faint)).WStar().HFixed(32f).Bg(Palette.Current.Faint);
        var result = Judge(Entries().RowH(16f), Layout.Builder.VStack(row, Page()).Bg(Palette.Current.Ground).WStar().HStar());
        TerminalWireframeSweepTests.Findings(result).Any(f => f.Rule == nameof(CellWireframeRules.DoubledRow)).ShouldBeTrue(Describe(result));
    }

    // A one-line row given two rows of height: the DoubledRow fault the sweep judges, as wide as asked.
    private static Layout.Node Faulty(float width) =>
        Layout.Builder.HStack(Layout.Builder.Text("Too tall", 14f, Palette.Current.Bright).WStar().HStar().Bg(Palette.Current.Faint)).WFixed(width).HFixed(32f).Bg(Palette.Current.Faint);

    // The page with its fault on the right (under the open bar) or on the left (clear of it), four rows below the bar's top so the two are told apart by row,
    // and a line of text that runs on under the bar.
    private static Layout.Node PageWithFault(bool onRight) => Layout.Builder.VStack(
        Layout.Builder.Text("A page title with a body line that runs on under the open For you bar and is cut where the bar begins, far past the page", 14f, Palette.Current.Bright).WStar().RowH(16f),
        Layout.Builder.Spacer().HFixed(64f),
        onRight ? Layout.Builder.HStack(Layout.Builder.Spacer().WStar().HStar(), Faulty(160f)).WStar().HAuto() : Layout.Builder.HStack(Faulty(160f), Layout.Builder.Spacer().WStar().HStar()).WStar().HAuto(),
        Layout.Builder.Spacer().HStar()).Bg(Palette.Current.Ground).WStar().HStar();

    // The bar's own panel: a fault of its own at the top, in the rows the bar lays after the page.
    private static Layout.Node PanelWithFault() => Layout.Builder.VStack(Faulty(200f), Layout.Builder.Spacer().HStar()).WStar().HStar();

    private static (CellWireframeFrame Frame, CellWireframeResult Raw, CellWireframeResult Judged) JudgeBar(BarStates state, bool pageFaultOnRight, bool panelFault)
    {
        var host = new NotificationsHost { State = state };
        var rail = Entries().RowH(16f).Bg(Palette.Current.Ground);
        var panel = panelFault ? PanelWithFault() : Layout.Builder.VStack(Layout.Builder.Text("Nothing for you", 14f, Palette.Current.Bright).WStar().RowH(16f), Layout.Builder.Spacer().HStar()).WStar().HStar();
        var arranged = TerminalFrame.Build(rail, PageWithFault(pageFaultOnRight), panel, 80, 24, CellMeasureContext.PixelAuthored, null, (host, PilotPage.Home));
        _arranged = arranged;
        _tree = string.Join('\n', arranged.Select(a => $"{new string(' ', a.Depth)}{a.Bounds.X},{a.Bounds.Y} {a.Bounds.Width}x{a.Bounds.Height} {((a.Node as Layout.Node.Leaf)?.Content as Layout.Content.Text)?.Value}"));
        var frame = TerminalWireframeSweepTests.Record(arranged, 80, 24);
        return (frame, CellWireframe.CheckCells(frame), TerminalWireframeSweepTests.Check(frame));
    }

    private static CellWireframeFinding[] Doubled(CellWireframeResult r) => [.. r.CellFindings.Where(f => f.Rule == CellWireframeRules.DoubledRow)];

    [Fact]
    public void ThePageUnderTheOpenBarIsCoveredAndTheBarsOwnRowsStayJudged()
    {
        // The page's fault lies under the bar (at the right), which was laid after it: without the rule the check finds it, with the rule it does not.
        var covered = JudgeBar(BarStates.Over, pageFaultOnRight: true, panelFault: false);
        TerminalWireframeSweepTests.OpenBar(covered.Frame).ShouldNotBeNull(_tree);
        Doubled(covered.Raw).Any(f => f.Where.Y >= 4).ShouldBeTrue("without the rule the fault under the bar is found: " + Describe(covered.Judged));
        Doubled(covered.Judged).ShouldBeEmpty(Describe(covered.Judged));

        // A fault of the bar's own panel, painted after the bar's surface, is still found.
        var own = JudgeBar(BarStates.Over, pageFaultOnRight: true, panelFault: true);
        Doubled(own.Judged).Any(f => f.Where.Y < 4).ShouldBeTrue("the bar's own fault stays judged: " + Describe(own.Judged));
        Doubled(own.Judged).Any(f => f.Where.Y >= 4).ShouldBeFalse("the page's fault under the bar stays covered: " + Describe(own.Judged));
    }

    [Fact]
    public void AFaultOfThePageClearOfTheOpenBarIsStillFound()
    {
        var clear = JudgeBar(BarStates.Over, pageFaultOnRight: false, panelFault: false);
        TerminalWireframeSweepTests.OpenBar(clear.Frame).ShouldNotBeNull(_tree);
        Doubled(clear.Judged).Any(f => f.Where.Y >= 4 && f.Where.X < 30).ShouldBeTrue(Describe(clear.Judged));
    }

    // A page whose fault (Faulty, 160 units wide) starts at the given cell column, four rows below the bar's top.
    private static Layout.Node PageWithFaultAt(int column) => Layout.Builder.VStack(
        Layout.Builder.Text("A page title", 14f, Palette.Current.Bright).WStar().RowH(16f),
        Layout.Builder.Spacer().HFixed(64f),
        Layout.Builder.HStack(Layout.Builder.Spacer().WFixed(column * 8f).HStar(), Faulty(160f), Layout.Builder.Spacer().WStar().HStar()).WStar().HAuto(),
        Layout.Builder.Spacer().HStar()).Bg(Palette.Current.Ground).WStar().HStar();

    private static CellWireframeResult JudgeBarWith(Layout.Node page, out CellWireframeFrame frame)
    {
        var host = new NotificationsHost { State = BarStates.Over };
        var arranged = TerminalFrame.Build(Entries().RowH(16f).Bg(Palette.Current.Ground), page, Layout.Builder.VStack(Layout.Builder.Text("Nothing for you", 14f, Palette.Current.Bright).WStar().RowH(16f), Layout.Builder.Spacer().HStar()).WStar().HStar(), 80, 24, CellMeasureContext.PixelAuthored, null, (host, PilotPage.Home));
        _tree = string.Join('\n', arranged.Select(a => $"{new string(' ', a.Depth)}{a.Bounds.X},{a.Bounds.Y} {a.Bounds.Width}x{a.Bounds.Height} {((a.Node as Layout.Node.Leaf)?.Content as Layout.Content.Text)?.Value}"));
        frame = TerminalWireframeSweepTests.Record(arranged, 80, 24);
        return TerminalWireframeSweepTests.Check(frame);
    }

    [Fact]
    public void TheCoverRuleAtTheBarsEdgeHidesAFaultThatReachesUnderItAndKeepsOneThatEndsAtIt()
    {
        JudgeBarWith(PageWithFaultAt(0), out var probe);
        var barX = (int)(TerminalWireframeSweepTests.OpenBar(probe) ?? throw new InvalidOperationException("the open bar was not found")).Rect.X;
        // The fault's own width in cells, as the raw check finds it (not assumed from the units).
        var width = (int)Doubled(CellWireframe.CheckCells(probe)).First(f => f.Where.Y >= 4).Where.Width;
        barX.ShouldBeGreaterThan(width, "the bar leaves room for the fault left of it: " + _tree);

        // Ends exactly at the bar's left edge: nothing of it is under the bar, so the rule must not hide it.
        var flush = JudgeBarWith(PageWithFaultAt(barX - width), out _);
        Doubled(flush).Any(f => f.Where.Y >= 4).ShouldBeTrue("a fault ending at the bar's edge stays judged: " + Describe(flush));

        // Reaches one cell under the bar: its bounds overlap the bar, so the rule hides it (coarse by design: the fact is the page's, laid before the bar).
        var under = JudgeBarWith(PageWithFaultAt(barX - width + 1), out _);
        Doubled(under).Any(f => f.Where.Y >= 4).ShouldBeFalse("a fault reaching under the bar is covered: " + Describe(under));
    }

    [Fact]
    public void ACollapsedBarCoversNothingSoThePagesFaultIsFound()
    {
        var shut = JudgeBar(BarStates.Collapsed, pageFaultOnRight: true, panelFault: false);
        TerminalWireframeSweepTests.OpenBar(shut.Frame).ShouldBeNull(_tree);
        Doubled(shut.Judged).Any(f => f.Where.Y >= 4).ShouldBeTrue(Describe(shut.Judged));
    }
}

/// <summary>
/// PIL1205: a window opens with the For you bar docked, so the page-wide rules also run on the terminal's narrowest sizes with the bar pinned: the page has the
/// columns the bar leaves. 80 and 100 columns are too narrow for that and open the bar over the page, as the GUI does; 101 is the narrowest that docks (a page of 63 columns), 120 docks it with a page of 82 and 160 is the wide one. At 101 six pages cut a header line at their content edge, which CutWithRoom read as cut with the page's padding cell to spare until Console.Lib 5.43 (pilot #1215). Not a RowsOf class: its cases are its own.
/// </summary>
public sealed class TerminalDockedBarSweepTests
{
    public static IEnumerable<TheoryDataRow<string, string, int, int>> DockedCases() =>
        from size in new[] { (80, 24), (100, 30), (101, 30), (120, 30), (160, 44) }
        from page in TerminalWireframeSweepTests.Cases.Where(c => c != "tooltip open")
        select new TheoryDataRow<string, string, int, int>(page, "long", size.Item1, size.Item2) { TestDisplayName = TerminalWireframeSweepTests.Key(page, "long", size.Item1, size.Item2) + " | docked" };

    [Theory, MemberData(nameof(DockedCases))]
    public Task Docked(string page, string state, int columns, int rows) => TerminalWireframeSweepTests.RunDocked(page, state, columns, rows);
}
