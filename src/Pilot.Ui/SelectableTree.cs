using System.Collections.Immutable;
using DIR.Lib;

namespace Pilot.Ui;

/// <summary>Marks the text of a tree built elsewhere (a Markdown document) selectable, as <see cref="Layout.Node.Selectable"/> does for one leaf.</summary>
internal static class SelectableTree
{
    /// <summary>
    /// <paramref name="node"/> with every text leaf in it marked selectable, and the rest of it as it was: DIR.Lib's Markdown builds
    /// its paragraphs, list items and code blocks from plain text leaves and has no switch for it, so the page marks them after.
    /// <paramref name="breakLongWords"/> also cuts a long word of a paragraph (a path, a check's name, a code span) after its
    /// separators, as <see cref="WrappedProse"/> does: Markdown wraps at white space only, so such a word would run past the box.
    /// <paramref name="selectable"/> false leaves the text as it was marked, for a page whose selection is its own and wants only the cut.
    /// </summary>
    /// <paramref name="longWord"/> is how long a word is before it is cut (<see cref="WrappedProse.LongWord"/>, a line of the page's): a card's
    /// markdown gives a shorter one, as a table's cell in the cards panel holds some fifteen characters (#1441).
    public static Layout.Node Of(Layout.Node node, bool breakLongWords = false, bool selectable = true, int longWord = WrappedProse.LongWord) => node switch
    {
        // A code block of Markdown keeps its tabs for the copy, but where they would be looked for in every face.
        Layout.Node.Leaf { Content: Layout.Content.Text run } leaf => Marked(DrawnText.Code(run.Value) is var plain && ReferenceEquals(plain, run.Value) ? leaf : leaf with { Content = run with { Value = plain } }, selectable),
        Layout.Node.Stack stack => stack with { Children = Each(stack.Children, breakLongWords, selectable, longWord) },
        Layout.Node.Wrap wrap => wrap with { Children = breakLongWords ? BreakLong(Each(wrap.Children, breakLongWords, selectable, longWord), longWord) : Each(wrap.Children, breakLongWords, selectable, longWord) },
        Layout.Node.Grid grid => grid with { Cells = Each(grid.Cells, breakLongWords, selectable, longWord) },
        Layout.Node.Dock dock => dock with
        {
            Docked = [.. dock.Docked.Select(d => d with { Child = Of(d.Child, breakLongWords, selectable, longWord) })],
            Fill = Of(dock.Fill, breakLongWords, selectable, longWord),
        },
        Layout.Node.Overlay overlay => overlay with { Base = Of(overlay.Base, breakLongWords, selectable, longWord), Top = Of(overlay.Top, breakLongWords, selectable, longWord) },
        Layout.Node.Split split => split with { First = Of(split.First, breakLongWords, selectable, longWord), Second = Of(split.Second, breakLongWords, selectable, longWord) },
        Layout.Node.Anchored anchored => anchored with { Child = Of(anchored.Child, breakLongWords, selectable, longWord) },
        _ => node,
    };

    private static Layout.Node Marked(Layout.Node.Leaf leaf, bool selectable) => selectable ? leaf.Selectable() : leaf;

    private static ImmutableArray<Layout.Node> Each(ImmutableArray<Layout.Node> nodes, bool breakLongWords, bool selectable, int longWord) =>
        [.. nodes.Select(n => Of(n, breakLongWords, selectable, longWord))];

    /// <summary>
    /// The words of a paragraph's line, a long one (<see cref="WrappedProse.LongWord"/> characters or more, its styled parts
    /// together) in pieces the wrap can break between: a word is one leaf, or a row of leaves for parts styled differently, and
    /// each leaf is cut into one leaf per piece with its colour, size and link kept, so the pieces run on with no space the word
    /// did not have and the copy of them is the word. A sentence in Chinese or Japanese is one such word and is cut whatever its length (<see cref="UnspacedText"/>).
    /// </summary>
    private static ImmutableArray<Layout.Node> BreakLong(ImmutableArray<Layout.Node> words, int longWord)
    {
        var result = ImmutableArray.CreateBuilder<Layout.Node>(words.Length);
        foreach (var word in words)
        {
            ImmutableArray<Layout.Node> parts = word switch
            {
                Layout.Node.Leaf { Content: Layout.Content.Text } leaf => [leaf],
                Layout.Node.Stack { Axis: Layout.Axis.Horizontal } row when row.Children.All(c => c is Layout.Node.Leaf { Content: Layout.Content.Text }) => row.Children,
                _ => default,
            };
            var isLong = !parts.IsDefaultOrEmpty && parts.Sum(p => ((Layout.Content.Text)((Layout.Node.Leaf)p).Content).Value.TrimEnd().Length) >= longWord;
            if (parts.IsDefaultOrEmpty || (!isLong && !parts.Any(p => UnspacedText.In(((Layout.Content.Text)((Layout.Node.Leaf)p).Content).Value))))
            {
                result.Add(word);
                continue;
            }
            var before = "";
            foreach (var part in parts)
            {
                var leaf = (Layout.Node.Leaf)part;
                var run = (Layout.Content.Text)leaf.Content;
                // A name or a code span in a short Chinese word stays whole, as it does alone.
                string[] pieces = isLong || UnspacedText.In(run.Value) ? [.. WrappedProse.Break(run.Value, longWord)] : [run.Value];
                for (var i = 0; i < pieces.Length; i++)
                {
                    var next = leaf with { Content = run with { Value = pieces[i] } };
                    // The parts are styled apart but read as one: a comma after a code span stays on its line.
                    if (i == 0 && before.Length > 0 && (UnspacedText.In(before) || UnspacedText.In(pieces[i])) && !UnspacedText.MayBreak(before, pieces[i]))
                    {
                        result[^1] = Together(result[^1], next);
                    }
                    else
                    {
                        result.Add(next);
                    }
                    before = pieces[i];
                }
            }
        }
        return result.ToImmutable();
    }

    // Two leaves the wrap does not part, as Markdown makes a word of parts styled differently.
    private static Layout.Node Together(Layout.Node first, Layout.Node second) => first is Layout.Node.Stack { Axis: Layout.Axis.Horizontal } row
        ? row with { Children = row.Children.Add(second) }
        : Layout.Builder.HStack(first, second).WAuto();
}
