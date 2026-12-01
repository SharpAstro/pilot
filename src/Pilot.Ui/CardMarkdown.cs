using System.Collections.Immutable;
using System.Text.RegularExpressions;
using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// A card's detail drawn as markdown when it is written so (#1441): review findings carry headings, <c>| Point | Answer |</c> tables and code
/// fences, and the cards drew them flattened, as raw text, which the owner called "super hard to read". The renderer is the one the flight page
/// draws a review report with (<see cref="TranscriptEntryView.Prose"/>). Only a detail with markdown's structure is drawn so: a plain sentence
/// with an underscore or an asterisk in it stays plain text, as it was written.
/// </summary>
internal static partial class CardMarkdown
{
    /// <summary>Whether <paramref name="detail"/> has markdown's structure: a heading, a table (a row and its separator), a code fence, or a list of two items or more.</summary>
    public static bool Has(string detail)
    {
        var lines = detail.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).ToArray();
        return lines.Any(l => Heading().IsMatch(l) || l.StartsWith("```", StringComparison.Ordinal))
            || lines.Any(l => TableSeparator().IsMatch(l)) && lines.Any(l => l.Length > 1 && l[0] == '|' && l[^1] == '|')
            || lines.Count(l => ListItem().IsMatch(l)) >= 2;
    }

    /// <summary>
    /// A view's details as trees, parsed once per text: the panel builds its rows every frame, and a node is immutable. The map is swapped whole,
    /// never locked, so the render thread never waits; two frames that parse the same text at once each keep a tree, and either is right.
    /// </summary>
    internal sealed class Cache(Func<Action<string>?> open)
    {
        private const int Kept = 16;
        private const int CellWord = 12;
        private ImmutableDictionary<string, Layout.Node> _trees = ImmutableDictionary<string, Layout.Node>.Empty;

        /// <summary>The detail's markdown tree, selectable, long words broken to the width, its web links opened through the view's opener.</summary>
        public Layout.Node Of(string detail)
        {
            if (Volatile.Read(ref _trees).TryGetValue(detail, out var tree))
            {
                return tree;
            }
            var style = TranscriptEntryView.Prose with
            {
                OnLink = url =>
                {
                    if (TranscriptEntryView.WebLink(url) is { } web)
                    {
                        open()?.Invoke(web);
                    }
                },
            };
            // A table's cell in the cards panel holds some fifteen characters: a word of twelve is cut at its separators and humps, where a
            // page's line cuts one of twenty-four, or a file:line in the last column ran past the card's edge, cut (the 420 px capture).
            tree = SelectableTree.Of(Layout.Builder.Markdown(detail, style), breakLongWords: true, longWord: CellWord);
            ImmutableInterlocked.Update(ref _trees, trees => (trees.Count >= Kept ? trees.Clear() : trees).SetItem(detail, tree));
            return tree;
        }
    }

    [GeneratedRegex(@"^#{1,6} \S")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)*\|?$")]
    private static partial Regex TableSeparator();

    [GeneratedRegex(@"^([-*]|\d+\.) \S")]
    private static partial Regex ListItem();
}
