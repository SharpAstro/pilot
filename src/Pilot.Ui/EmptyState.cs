using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// What a page's empty list says, in one place (#518): a list the node has not sent yet is loading, and says where it waits (the feed's own
/// line: "connecting to the node on …", "waiting for the node on …; retrying every 5s"); only a list the node has sent and found empty says
/// "No …" and what to do. Right after a restart the pages said "No flights yet" while the first snapshot was on its way.
/// </summary>
internal static class EmptyState
{
    /// <summary>The line an empty list shows: <paramref name="none"/> once <paramref name="read"/>, else loading with <paramref name="source"/>.</summary>
    public static string Line(bool read, string source, string none) => read ? none : $"Loading: {source}";

    /// <summary>
    /// An empty list that is empty only under the window's choice (#1894): what is true (<c>Nothing is in play; 48 flights are planned</c>), and under it a
    /// link that takes the other choice, so the page never ends in a dead end. A line longer than the page ends in an ellipsis and carries its whole on hover.
    /// </summary>
    public static Layout.Node Choice(string text, string link, string action, Action onClick, Palette palette) =>
        Layout.Builder.VStack(
            Layout.Builder.Spacer().HStar(1f),
            WrappedProse.OneLine(text, 16f, palette.Dim, TextAlign.Center, TextAlign.Center).RowH(28f),
            Layout.Builder.Text(link, 16f, palette.Bright, TextAlign.Center, TextAlign.Center).WAuto().RowH(32f).BgHover(palette.RowHoverBg).WithCursor(CursorKind.Pointer)
                .Follows(new HitResult.ButtonHit(action), _ => onClick()),
            Layout.Builder.Spacer().HStar(1f)).Stretch();
}
