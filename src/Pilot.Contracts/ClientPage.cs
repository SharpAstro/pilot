namespace Pilot.Contracts;

/// <summary>
/// What a client says to the node over its own event stream (a text message, JSON): the page it shows now, or none. The node
/// keeps it for as long as that stream is open and forgets it when the stream closes, so a client that sends nothing, as an older
/// one does, shows no page. An optional message: it does not raise <see cref="NodeWire.Version"/>, since a node that does not
/// know it ignores what a client sends.
/// </summary>
public sealed record ClientPage
{
    /// <summary>The page shown (<see cref="ClientPages"/>), or null for one the node has no use of knowing.</summary>
    public string? Page { get; init; }

    /// <summary>
    /// Whether the client shows the cards now (its For you bar or the Notifications page is open), so the node skips the normal desktop toasts
    /// meanwhile (#1356). Null says nothing (an older client), which keeps what the client said before; sent with <see cref="Page"/> every time.
    /// </summary>
    public bool? ShowsCards { get; init; }

    /// <summary>
    /// True asks for the history an in-play snapshot left out, as paged <see cref="SnapshotHistoryEvent"/>s (NodeWire 35). A message with it
    /// says no page: the node leaves the client's page as it was.
    /// </summary>
    public bool? History { get; init; }
}

/// <summary>What the first snapshot of an event stream holds (the <c>scope</c> query value).</summary>
public static class SnapshotScopes
{
    /// <summary>Only what is in play; the history comes on request (<see cref="ClientPage.History"/>).</summary>
    public const string InPlay = "inplay";

    /// <summary>Everything a client can show, as every client got before NodeWire 35: the absent value.</summary>
    public const string Full = "full";
}

/// <summary>How long a finished row stays in play. The GUI's In play and the node's in-play snapshot both read these, so they agree.</summary>
public static class InPlayWindows
{
    /// <summary>How long a finished job stays in play, counted back from the moment.</summary>
    public static readonly TimeSpan JobsFinished = TimeSpan.FromMinutes(10);

    /// <summary>How long an ended session of a landed flight, or of no flight, stays in the in-play snapshot.</summary>
    public static readonly TimeSpan SessionsEnded = TimeSpan.FromHours(1);

    /// <summary>How long a closed card stays in the in-play snapshot.</summary>
    public static readonly TimeSpan CardsClosed = TimeSpan.FromDays(1);
}

/// <summary>The client kinds an event stream names (the <c>client</c> query value), so snapshots per hour by kind can be counted from node.log.</summary>
public static class ClientKinds
{
    public const string Gui = "gui";
    public const string Tui = "tui";
    public const string Cli = "cli";
    public const string Mcp = "mcp";
    public const string Buddy = "buddy";
    public const string Peer = "peer";
    public const string Watchtower = "watchtower";
    public const string Unknown = "unknown";

    private static readonly string[] All = [Gui, Tui, Cli, Mcp, Buddy, Peer, Watchtower, Unknown];

    /// <summary>The kind a query value names; anything else is <see cref="Unknown"/>.</summary>
    public static string Parse(string? value) => value is { Length: > 0 } && Array.IndexOf(All, value) >= 0 ? value : Unknown;
}

/// <summary>The pages a client may say it shows, where the node does more while someone looks.</summary>
public static class ClientPages
{
    /// <summary>The Pull requests page: the node reads the open PRs every minute while a client shows it.</summary>
    public const string PullRequests = "prs";

    /// <summary>The Home page, where the machine is drawn: the node samples it every 5 s while a client shows it, every 15 s otherwise.</summary>
    public const string Home = "home";
}
