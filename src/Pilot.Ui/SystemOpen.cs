using System.Diagnostics;

namespace Pilot.Ui;

/// <summary>
/// What a link opens: a web page. The one rule for every link that a window, the terminal or the cat shows, wherever its text comes from (GitHub, a session, this node or another).
/// </summary>
internal static class WebLink
{
    /// <summary>The address in <paramref name="text"/> when it is a web address: an absolute <c>https</c> or <c>http</c> one with a host. Null for anything else.</summary>
    public static string? Of(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.Host.Length > 0 ? uri.AbsoluteUri : null;
}

/// <summary>
/// A file or a folder on this machine, as a row of the window's own node names it: a log, a plane, what a leg made. A row of another node names one on that node's machine, so none is made of it. It is a type of its
/// own so that a link's text is never taken for one.
/// </summary>
internal sealed class OwnPath
{
    private OwnPath(string path) => Path = path;

    public string Path { get; }

    /// <summary><paramref name="path"/> as a row of <paramref name="node"/> names it; null for a row of another node, and where there is no path.</summary>
    public static OwnPath? Of(NodeMark? node, string? path) => PlaneLink.IsHere(node) && path is { Length: > 0 } ? new(path) : null;
}

/// <summary>Why something did not open, as a toast says it.</summary>
internal sealed record OpenMissed(string Title, string Said);

/// <summary>
/// The one place where a click has the system open something the platform's way: a web page in the browser, and a file or a folder of this machine in the program it belongs to (the file manager, the image viewer).
/// Each answers null, or why nothing opened. A browser can take seconds to start, so a window calls these off its render thread.
/// </summary>
internal static class SystemOpen
{
    /// <summary>The words over a toast about a link that did not open.</summary>
    public const string LinkTitle = "That link did not open";

    /// <summary>The words over a toast about a file or a folder that did not open.</summary>
    public const string PathTitle = "That file or folder did not open";

    /// <summary>What is said of a link that names something else than a web page.</summary>
    public const string NotWeb = "It is no web address (https or http), so nothing was opened.";

    /// <summary>Opens the web page <paramref name="link"/> names, and nothing for any other text.</summary>
    /// <param name="start">Has the system open a text, and says whether it could; a test passes its own, so nothing starts.</param>
    public static OpenMissed? Link(string? link, Func<string, bool>? start = null) =>
        WebLink.Of(link) is not { } web ? new(LinkTitle, NotWeb)
        : (start ?? Start)(web) ? null
        : new(LinkTitle, $"{web} did not open.");

    /// <summary>Opens the file or folder <paramref name="path"/>: a whole path, to something that is there. A name alone, or a path that is not whole, opens nothing.</summary>
    /// <param name="start">As for <see cref="Link"/>.</param>
    public static OpenMissed? Path(OwnPath path, Func<string, bool>? start = null) =>
        !System.IO.Path.IsPathFullyQualified(path.Path) || !System.IO.Path.Exists(path.Path) ? new(PathTitle, $"{path.Path} is not on this machine, or no longer there.")
        : (start ?? Start)(path.Path) ? null
        : new(PathTitle, $"{path.Path} did not open.");

    private static bool Start(string what)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(what) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return false;
        }
    }
}
