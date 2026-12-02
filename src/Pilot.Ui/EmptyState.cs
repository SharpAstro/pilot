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
}
