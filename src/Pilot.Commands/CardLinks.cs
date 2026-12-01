using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// Card ids as links in terminal output (#1484): each id becomes <c>pilot://card/&lt;id&gt;</c> (<see cref="ToastLink.ForCard"/>, the one place
/// the link is made), as a Markdown link for the rich renderer (which writes it as an OSC 8 hyperlink) or as an OSC 8 sequence for a reply line.
/// </summary>
public static partial class CardLinks
{
    private const string Esc = "\u001b";
    private const string Bel = "\u0007";

    // An id is c<digits>, or a flight code followed by c<digits>, on word boundaries: "abc12" is not one, "PIL1410c3" and "TIA1611cc3" are.
    // In free text the flight code is taken in capitals only (as the node writes it), so a lower-case hash such as "deadbeef1c3" is not
    // linked; CardIds.Pattern, which reads an id the person typed, takes either case.
    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:[A-Z]+[0-9]+[a-e]?)?c[0-9]+(?![A-Za-z0-9_])")]
    private static partial Regex CardId();

    /// <summary>
    /// Whether a terminal can take an OSC 8 link: <paramref name="streamTakesEscapes"/> (standard output is a terminal, not redirected, NO_COLOR
    /// unset and, on Windows, its console takes virtual-terminal escapes) and <paramref name="term"/> is not <c>dumb</c>, which says it takes none.
    /// </summary>
    public static bool TerminalTakesLinks(bool streamTakesEscapes, string? term) =>
        streamTakesEscapes && !string.Equals(term, "dumb", StringComparison.OrdinalIgnoreCase);

    /// <summary>One id as a Markdown link; <paramref name="node"/> is another node's name, for <c>?node=</c>.</summary>
    internal static string MarkdownLink(string id, string? node) => $"[{id}]({ToastLink.ForCard(id, node)})";

    /// <summary>
    /// Wraps each card id in <paramref name="text"/> as a Markdown link. For text already escaped for Markdown, as an id holds
    /// nothing that escaping touches.
    /// </summary>
    internal static string Markdown(string text, string? node) => CardId().Replace(text, m => MarkdownLink(m.Value, node));

    /// <summary>
    /// Wraps each card id in <paramref name="line"/> in an OSC 8 hyperlink (ESC ] 8 ;; url BEL text ESC ] 8 ;; BEL) when
    /// <paramref name="enabled"/>, else gives the line back unchanged byte for byte.
    /// </summary>
    internal static string Osc8(string line, bool enabled, string? node = null) =>
        enabled ? CardId().Replace(line, m => $"{Esc}]8;;{ToastLink.ForCard(m.Value, node)}{Bel}{m.Value}{Esc}]8;;{Bel}") : line;
}

/// <summary>
/// Wraps the host's output for the node's reply lines: each card id in a string written through it becomes an OSC 8 link
/// (<see cref="CardLinks.Osc8"/>). Only strings are rewritten, as the reply lines are written as strings.
/// </summary>
internal sealed class CardLinkWriter(TextWriter inner, Func<string?>? node = null) : TextWriter
{
    public override System.Text.Encoding Encoding => inner.Encoding;

    public override void Write(char value) => inner.Write(value);

    public override void Write(string? value) => inner.Write(value is null ? null : CardLinks.Osc8(value, true, node?.Invoke()));

    public override void WriteLine(string? value) => inner.WriteLine(value is null ? null : CardLinks.Osc8(value, true, node?.Invoke()));

    public override Task WriteAsync(string? value) => inner.WriteAsync(value is null ? null : CardLinks.Osc8(value, true, node?.Invoke()));

    public override Task WriteLineAsync(string? value) => inner.WriteLineAsync(value is null ? null : CardLinks.Osc8(value, true, node?.Invoke()));

    public override Task FlushAsync() => inner.FlushAsync();

    public override void Flush() => inner.Flush();
}
