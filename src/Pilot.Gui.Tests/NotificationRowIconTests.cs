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
            var word = inside.Where(IsWord).OrderBy(a => a.Bounds.Y).ThenBy(a => a.Bounds.X).First();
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
}
