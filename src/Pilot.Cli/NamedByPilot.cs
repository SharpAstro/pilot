using Console.Lib;
using Pilot.Contracts;

namespace Pilot.Cli;

/// <summary>
/// What a text that is rendered in the terminal gets of what it names: the files that pilot itself named there (<see cref="Pilot.Commands.RichOutput"/>), web pages and the pages of pilot's own window. The rest of the text was
/// written by a session, on GitHub or on another machine, and a path in it is words: nothing is read there, nor looked for.
/// </summary>
/// <param name="files">The files pilot named, as they stand in the text.</param>
public sealed class NamedByPilot(IReadOnlySet<string> files)
{
    /// <summary>The picture at <paramref name="source"/>, read by <paramref name="read"/>; null for one that is not read, which shows its words instead.</summary>
    public byte[]? Picture(string source, Func<string, byte[]?> read) => Bare(source) is var file && files.Contains(file) ? read(file) : null;

    /// <summary>Where a link to <paramref name="url"/> leads: a web page, a page of pilot's own window, or a file that pilot named. Empty when it leads nowhere, and is only words.</summary>
    public string Link(string url, string folder) =>
        Bare(url) is var target && files.Contains(target) ? MarkdownOutput.ResolveLocalLink(target, folder)
        : target.StartsWith($"{ToastLink.Scheme}://", StringComparison.Ordinal) ? target
        : WebLink.Of(target) ?? "";

    // The renderer hands on what is written, with the angle brackets that a destination with a space has.
    private static string Bare(string destination) => destination is ['<', .. var bare, '>'] ? bare : destination;
}
