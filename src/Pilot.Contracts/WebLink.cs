namespace Pilot.Contracts;

/// <summary>
/// What a link opens: a web page. The one rule for every link that a window, the terminal or the cat shows, wherever its text comes from (GitHub, a session, this node or another).
/// </summary>
public static class WebLink
{
    /// <summary>The address in <paramref name="text"/> when it is a web address: an absolute <c>https</c> or <c>http</c> one with a host. Null for anything else.</summary>
    public static string? Of(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.Host.Length > 0 ? uri.AbsoluteUri : null;
}
