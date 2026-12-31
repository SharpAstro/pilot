namespace Pilot.Contracts;

/// <summary>
/// What somebody is called who acts over a remote connection (#774), wherever the node says who did something: on a card, in the decisions, in the log. It is what a paired machine is called on the LAN
/// (<c>LE1/gui</c>) with the word that it was remotely, so a client that knows nothing of it still shows it.
/// </summary>
public static class RemoteWho
{
    private const string Mark = " (remote)";

    /// <summary>The name of <paramref name="who"/> on <paramref name="device"/>.</summary>
    public static string Of(string device, string who) => $"{device}/{who}{Mark}";

    /// <summary>Whether <paramref name="by"/> did it over a remote connection, and on which device.</summary>
    public static bool TryRead(string? by, out string device)
    {
        device = by is not null && by.EndsWith(Mark, StringComparison.Ordinal) && by.IndexOf('/') is > 0 and var end ? by[..end] : "";
        return device.Length > 0;
    }
}
