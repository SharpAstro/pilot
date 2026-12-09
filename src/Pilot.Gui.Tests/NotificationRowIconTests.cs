using Console.Lib;
using DIR.Lib;
using DIR.Lib.Notifications;
using Pilot.Ui;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1750: every row of the Notifications page places its severity icon by one rule. CPU-rendered, List and Grid, a narrow page and wide ones.
/// </summary>
public sealed class NotificationRowIconTests
{
    private static readonly DateTimeOffset T0 = PageData.Now;

    private const string LongTitle = "Job j1290 finished with a title that is long enough to wrap onto a second line on a narrow page of the notifications list";

    /// <summary>History rows (one line, a wrapped summary, a wrapped title; succeeded and failed) and the open Need you rows.</summary>
    internal static NotificationsToastPageTests.Window Build(int width, bool grid)
    {
        var w = new NotificationsToastPageTests.Window(width, 3000, grid ? NotificationsViewMode.Grid : NotificationsViewMode.List);
        w.Frame(T0, CardsScreen.Empty);
        w.Chrome.Notifications.Open = true;
        var post = (string id, string title, string text, NotificationSeverity severity, int minute) =>
            w.Chrome.Notifications.PostEvent(NotificationsToastPageTests.Event(id, title, text, severity), null, T0.AddMinutes(minute));
        post("k1", "Job one finished", "took 4 min", NotificationSeverity.Success, 1);
        post("k2", "Job two failed", "1 failed, 437 passed", NotificationSeverity.Error, 2);
        post("k3", "Job three finished", PageData.LongFilterCommand, NotificationSeverity.Success, 3);
        post("k4", "Job four failed", PageData.LongFilterCommand, NotificationSeverity.Error, 4);
        post("k5", LongTitle, "took 2 min", NotificationSeverity.Success, 5);
        post("k6", LongTitle + " and failed", "exit 1", NotificationSeverity.Error, 6);
        w.Chrome.Notifications.Open = false;
        w.Chrome.Show(PilotPage.Notifications);
        w.Frame(T0.AddMinutes(7), NotificationsToastPageTests.Cards());
        return w;
    }

    [Theory]
    [InlineData(800, false)]
    [InlineData(1600, false)]
    [InlineData(2000, false)]
    [InlineData(800, true)]
    [InlineData(1600, true)]
    [InlineData(2000, true)]
    public void TheRowsAreCaptured(int width, bool grid)
    {
        var mode = grid ? NotificationsViewMode.Grid : NotificationsViewMode.List;
        using var w = Build(width, grid);
        var name = $"notification-row-icon-{mode.ToString().ToLowerInvariant()}-{width}";
        w.Save(name);
        File.Exists(Path.Combine(NotificationsToastPageTests.ArtifactDir(), name + ".png")).ShouldBeTrue();
        TextOverlap.Faults(w.Arranged).Select(f => f.Line).ShouldBeEmpty();
    }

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

    private static bool IsSeverityIcon(Layout.ArrangedNode<float> a) =>
        a.Node is Layout.Node.Leaf { Content: Layout.Content.Icon { Kind: var k } } && k is not Layout.IconKind.Close;

    private static bool IsWord(Layout.ArrangedNode<float> a) => NotificationsToastPageTests.TextOf(a).Trim().Length > 0;

    [Theory]
    [InlineData(800, false)]
    [InlineData(1600, false)]
    [InlineData(2000, false)]
    [InlineData(800, true)]
    [InlineData(1600, true)]
    [InlineData(2000, true)]
    public void EveryRowPlacesItsIconByOneRule(int width, bool grid)
    {
        using var w = Build(width, grid);
        var radius = NotificationsHost.Colors().CornerRadius;
        // Grid cards are columns, so narrower than the page: a row is any toast-framed node with a severity icon in it, outermost first.
        var rows = w.Arranged.Where(a => a.Node.BorderStyle is { } b && b.Radius == radius && a.Bounds.Width > 200f && a.Bounds.Height > 20f
                && NotificationsToastPageTests.Inside(w, a).Any(IsSeverityIcon))
            .OrderBy(a => a.Bounds.Y).ThenBy(a => a.Bounds.X).ToList();
        rows.Count.ShouldBeGreaterThanOrEqualTo(9, "six history rows and three open ones");
        float? iconX = null;
        foreach (var row in rows)
        {
            var inside = NotificationsToastPageTests.Inside(w, row).ToList();
            var icon = inside.Where(IsSeverityIcon).OrderBy(a => a.Bounds.X).First();
            var words = inside.Where(IsWord).ToList();
            var firstLineY = words.Min(a => a.Bounds.Y);
            var word = words.Where(a => a.Bounds.Y < firstLineY + 4f).OrderBy(a => a.Bounds.X).First();
            var iconOffset = icon.Bounds.X - row.Bounds.X;
            iconX ??= iconOffset;
            iconOffset.ShouldBe(iconX.Value, 0.5f, "one icon X, from the row's left edge, for every row");
            word.Bounds.X.ShouldBe(icon.Bounds.X + icon.Bounds.Width + NotificationToast.IconGap, 0.5f,
                $"the title '{NotificationsToastPageTests.TextOf(word)}' starts IconGap after the icon");
            var iconMiddle = icon.Bounds.Y + icon.Bounds.Height / 2f;
            var wordMiddle = word.Bounds.Y + word.Bounds.Height / 2f;
            iconMiddle.ShouldBe(wordMiddle, 1f, $"the icon's middle is the first line's middle on '{NotificationsToastPageTests.TextOf(word)}' (icon {icon.Bounds}, word {word.Bounds}, row {row.Bounds}; leaves {string.Join(" | ", inside.Where(a => a.Bounds.Y < word.Bounds.Y + 30f).Select(a => $"{a.Node.GetType().Name}:{NotificationsToastPageTests.TextOf(a)}@{a.Bounds}"))})");
        }
    }

    [Fact]
    public void TheTerminalDrawsEachIconOnItsTitlesFirstRow()
    {
        const int columns = 160, rows = 60;
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel));
        chrome.Notifications.Open = true;
        chrome.ForTerminal();
        var longTitle = "Zulu " + string.Join(' ', Enumerable.Repeat("wrapping title words that run past one terminal line", 4));
        chrome.Notifications.PostEvent(NotificationsToastPageTests.Event("t1", "Alpha job finished", "took 4 min", NotificationSeverity.Success), null, T0.AddMinutes(1));
        chrome.Notifications.PostEvent(NotificationsToastPageTests.Event("t2", "Bravo job failed", "exit 1", NotificationSeverity.Error), null, T0.AddMinutes(2));
        chrome.Notifications.PostEvent(NotificationsToastPageTests.Event("t3", longTitle, "exit 0", NotificationSeverity.Success), null, T0.AddMinutes(3));
        chrome.Notifications.Sync(NotificationsToastPageTests.Cards().Open, _ => "DE1", T0.AddMinutes(5));

        var page = chrome.NotificationsPage.Tree("sample", T0.AddMinutes(5), TerminalFrame.PageColumnsWithBar(columns) * 8f);
        var rail = TerminalRail.Tree(PilotPage.Notifications, GlyphMode.Emoji, null, null, Live.At, _ => { }, null, columns);
        var arranged = TerminalFrame.Build(rail, page, null, columns, rows, CellMeasureContext.PixelAuthored, null, (chrome.Notifications, PilotPage.Notifications));
        var buffer = new CellBuffer { ColorMode = ColorMode.TrueColor };
        buffer.Resize(columns, rows);
        CellLayout.Paint(new BufferedViewport(buffer, columns, rows), arranged);
        var lines = Enumerable.Range(0, rows).Select(y => string.Concat(Enumerable.Range(0, columns).Select(x => buffer.BackAt(x, y).Glyph))).ToList();

        // Between the row's border and the title's first word stands exactly that row's severity glyph, on the
        // title's own buffer row: the border alone (icon gone) or the glyph a row lower fails this.
        var titles = new (string First, NotificationSeverity Severity)[]
        {
            ("Alpha", NotificationSeverity.Success), ("Bravo", NotificationSeverity.Error),
            ("Zulu", NotificationSeverity.Success), ("PIL795", NotificationSeverity.Info),
        };
        foreach (var (first, severity) in titles)
        {
            var row = lines.FindIndex(l => l.Contains(first, StringComparison.Ordinal));
            row.ShouldBeGreaterThanOrEqualTo(0, $"'{first}' is drawn");
            var start = lines[row].IndexOf(first, StringComparison.Ordinal);
            var glyph = GlyphOf(NotificationToast.IconOf(severity), arranged, row);
            glyph.ShouldNotBeNullOrWhiteSpace($"the terminal draws an icon leaf on '{first}''s row {row}");
            BetweenBorderAnd(lines[row], start).ShouldBe(glyph, $"the {severity} glyph, and nothing else, left of '{first}' on its row: '{lines[row].TrimEnd()}'");
        }

        // The wrapped Zulu title goes on below its first row with no glyph left of the continuation.
        var zulu = lines.FindIndex(l => l.Contains("Zulu", StringComparison.Ordinal));
        var next = lines[zulu + 1];
        var text = lines[zulu].IndexOf("Zulu", StringComparison.Ordinal);
        next[text..].Trim().Length.ShouldBeGreaterThan(0, $"the Zulu title wraps onto the next row: '{next.TrimEnd()}'");
        BetweenBorderAnd(next, text).ShouldBeEmpty($"no glyph left of the Zulu title's continuation: '{next.TrimEnd()}'");
    }

    /// <summary>The text of a buffer row after its first border glyph and before <paramref name="end"/>, trimmed.</summary>
    private static string BetweenBorderAnd(string line, int end)
    {
        var border = line.IndexOf('│');
        border.ShouldBeGreaterThanOrEqualTo(0, $"the row is drawn inside a border: '{line.TrimEnd()}'");
        border.ShouldBeLessThan(end);
        return line[(border + 1)..end].Trim();
    }

    /// <summary>
    /// The glyph the terminal's own painter draws for <paramref name="kind"/>, read by painting that icon alone into a cell
    /// buffer at the size of the page's icon leaf on <paramref name="row"/>; null when no such leaf is on that row.
    /// </summary>
    private static string? GlyphOf(Layout.IconKind kind, IEnumerable<Layout.ArrangedNode<int>> arranged, int row)
    {
        var leaf = arranged.Where(a => a.Bounds.Y == row && a.Node is Layout.Node.Leaf { Content: Layout.Content.Icon { Kind: var k } } && k == kind)
            .Select(a => (Layout.ArrangedNode<int>?)a).FirstOrDefault();
        if (leaf is not { } found)
        {
            return null;
        }
        var width = found.Bounds.Width + 2;
        var probe = new CellBuffer { ColorMode = ColorMode.TrueColor };
        probe.Resize(width, 1);
        CellLayout.Paint(new BufferedViewport(probe, width, 1),
            [new Layout.ArrangedNode<int>(found.Node, new Rect<int>(1, 0, found.Bounds.Width, 1))]);
        return string.Concat(Enumerable.Range(0, width).Select(x => probe.BackAt(x, 0).Glyph)).Trim();
    }
}
