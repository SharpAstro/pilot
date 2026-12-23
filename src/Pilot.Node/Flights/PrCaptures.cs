using System.Text;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The Captures section of a flight's PR: every picture its legs recorded (<c>pilot artifact</c>), under the leg's name and the picture's title. It is the
/// node's own, between two markers, and is written whole each time; the rest of the body is kept as it is.
/// </summary>
internal static class PrCaptures
{
    /// <summary>Opens the section in a PR body.</summary>
    public const string SectionStart = "<!-- pilot:captures -->";

    /// <summary>Closes it.</summary>
    public const string SectionEnd = "<!-- /pilot:captures -->";

    /// <summary>
    /// The section for <paramref name="legs"/>, block markers included; empty with nothing to show. <paramref name="link"/> says where a picture points, or null
    /// for one that is not to be shown (a page, a file that is no picture, a copy that is gone).
    /// </summary>
    public static string Section(IReadOnlyList<LegRow> legs, Func<Artifact, string?> link)
    {
        var text = new StringBuilder();
        foreach (var leg in legs)
        {
            foreach (var artifact in leg.Artifacts)
            {
                if (link(artifact) is { } url)
                {
                    // On one line: a title is free text, and a break in it would end the paragraph or the alt text.
                    var title = string.Join(' ', artifact.Title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace("[", "", StringComparison.Ordinal).Replace("]", "", StringComparison.Ordinal);
                    text.Append(leg.Name).Append(": ").Append(title).Append("\n\n![").Append(title).Append("](").Append(url).Append(")\n\n");
                }
            }
        }
        return text.Length == 0 ? "" : $"{SectionStart}\n## Captures\n\n{text}{SectionEnd}";
    }

    /// <summary>
    /// <paramref name="body"/> with <paramref name="section"/> in the place of the section it has, or at its end when it has none. An empty section takes the old one away.
    /// The same text comes back when nothing differs, whatever line endings a person's edit in the browser left.
    /// </summary>
    public static string Splice(string body, string section)
    {
        var start = body.IndexOf(SectionStart, StringComparison.Ordinal);
        var end = start < 0 ? -1 : body.IndexOf(SectionEnd, start, StringComparison.Ordinal);
        if (end < 0)
        {
            return section.Length == 0 ? body : $"{body.TrimEnd()}\n\n{section}";
        }
        end += SectionEnd.Length;
        return body[start..end].ReplaceLineEndings("\n") == section
            ? body
            : section.Length == 0 ? $"{body[..start].TrimEnd()}{body[end..]}" : body[..start] + section + body[end..];
    }
}
