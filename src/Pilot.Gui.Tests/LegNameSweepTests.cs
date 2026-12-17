using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The page-wide guard of #954: every page the overlap sweep walks, in its sample, long and many states, at one narrow and one wide size, arranged as that
/// sweep arranges it. A text leaf that names a leg of the page's book, by the rule the component itself uses (<see cref="LegWords"/>, the pieces of a broken
/// word joined up to the space that ends it), carries the leg's first goal sentence in its own tooltip or in its innermost ancestor's. A failure names the page,
/// the state, the text and the leg; there is no allow-list: the page is fixed. It must also find leg names on the pages that have them, so it cannot pass empty.
/// </summary>
public sealed class LegNameSweepTests
{
    private static readonly string[] SweptStates = ["sample", "long", "many"];

    /// <summary>One narrow and one wide window, as the overlap sweep's: the narrow one cuts and wraps, the wide one leaves room.</summary>
    private static readonly int[] Widths = [700, 1900];

    /// <summary>The pages that name legs in the sample data: the sweep finds at least one on each of them, or it is not looking.</summary>
    private static readonly string[] PagesWithLegNames = ["sessions", "jobs", "flights table", "flight page", "cards panel", "transcript"];

    /// <summary>
    /// The narrow size alone, every page and state: about 5 s, so it rides along with a leg's filtered check as an Invariant (the full sweep takes
    /// about 9 s, more than the few seconds the cheap guards cost, so it is CI's).
    /// </summary>
    [Fact]
    [Trait("Category", GuiInvariantTraitTests.Invariant)]
    public Task EveryKnownLegNameOnEveryPageCarriesItsDescriptionInItsTooltipAtTheNarrowSize() => Sweep([Widths[0]]);

    /// <summary>The narrow and the wide size.</summary>
    [Fact]
    public Task EveryKnownLegNameOnEveryPageCarriesItsDescriptionInItsTooltip() => Sweep(Widths);

    private static async Task Sweep(int[] widths)
    {
        var failures = new List<string>();
        var foundOn = new Dictionary<string, int>();
        foreach (var page in PageTextOverlapTests.SweptPages)
        {
            foreach (var state in SweptStates)
            {
                foreach (var width in widths)
                {
                    var key = PageTextOverlapTests.Key(page, state, width, 1f);
                    foreach (var found in await FoundOn(page, state, width))
                    {
                        foundOn[page] = foundOn.GetValueOrDefault(page) + 1;
                        if (found.Tooltip is null || !found.Tooltip.Contains(found.Goal, StringComparison.Ordinal))
                        {
                            failures.Add($"{key}: \"{found.Text}\" names {found.Leg.Code}/{found.Leg.Leg}, whose tooltip is {(found.Tooltip is null ? "missing" : $"\"{found.Tooltip.ReplaceLineEndings(" | ")}\"")}, not holding \"{found.Goal}\"");
                        }
                    }
                }
            }
        }

        failures.ShouldBeEmpty("a leg name carries its leg's tip (LegName.Text or LegText), the page fixed rather than listed here:\n" + string.Join('\n', failures));
        PagesWithLegNames.Where(p => foundOn.GetValueOrDefault(p) == 0).ShouldBeEmpty("the sweep found no leg name on these pages, so it checked nothing there");
    }

    /// <summary>A leg name found in a page's text: the word, the leg it names, the tooltip it has (the first piece lacking the goal, else the first) and the goal's first sentence it must hold.</summary>
    private sealed record FoundHit(string Text, LegNamed Leg, string? Tooltip, string Goal);

    // The leg names of one case: the arranged page walked in order, each paragraph's words scanned by the component's own rule.
    private static async Task<List<FoundHit>> FoundOn(string page, string state, int width)
    {
        using var prepared = await PageTextOverlapTests.Prepare(page, state, width, 1f);
        var book = prepared.Chrome.Legs;
        var ctx = new PixelMeasureContext<RgbaImage>(prepared.Renderer, SessionsCapture.FontPath, 1f);
        var arranged = Layout.Engine.Arrange(prepared.Tree, prepared.Rect, ctx);

        // The nearest tooltip at or above each entry: the stack holds the tooltip of each open ancestor, by depth.
        var tooltips = new List<string?>();
        var paragraphs = new List<(object Key, List<(string Text, string? Tooltip)> Leaves)>();
        var wraps = new List<object?>();
        foreach (var entry in arranged)
        {
            while (tooltips.Count > entry.Depth)
            {
                tooltips.RemoveAt(tooltips.Count - 1);
                wraps.RemoveAt(wraps.Count - 1);
            }
            var own = entry.Node.Tooltip ?? (tooltips.Count > 0 ? tooltips[^1] : null);
            tooltips.Add(own);
            wraps.Add(entry.Node is Layout.Node.Wrap ? entry.Node : wraps.Count > 0 ? wraps[^1] : null);
            if (entry.Node is not Layout.Node.Leaf { Content: Layout.Content.Text text })
            {
                continue;
            }
            // A paragraph is a wrap's words, or a leaf on its own (the arranged list is pre-order, so a wrap's leaves follow it in a run).
            if (wraps[^1] is not { } wrap)
            {
                paragraphs.Add((entry.Node, []));
            }
            else if (paragraphs.Count == 0 || !ReferenceEquals(paragraphs[^1].Key, wrap))
            {
                paragraphs.Add((wrap, []));
            }
            paragraphs[^1].Leaves.Add((text.Value, own));
        }

        var result = new List<FoundHit>();
        foreach (var (_, leaves) in paragraphs)
        {
            // Words: the leaves joined up to the one that ends in white space (a long word is cut in pieces, only its last piece ends in a space).
            var words = new List<string>();
            var tips = new List<List<string?>>();
            var open = "";
            var openTips = new List<string?>();
            foreach (var (value, tip) in leaves)
            {
                var parts = value.Split((char[]?)null, StringSplitOptions.None);
                for (var i = 0; i < parts.Length; i++)
                {
                    open += parts[i];
                    if (i == 0 || parts[i].Length > 0)
                    {
                        openTips.Add(tip);
                    }
                    var ends = i < parts.Length - 1 || (value.Length > 0 && char.IsWhiteSpace(value[^1]));
                    if (ends)
                    {
                        if (open.Length > 0)
                        {
                            words.Add(open);
                            tips.Add(openTips);
                        }
                        open = "";
                        openTips = [];
                    }
                }
            }
            if (open.Length > 0)
            {
                words.Add(open);
                tips.Add(openTips);
            }
            var named = LegWords.Scan(words, book);
            for (var i = 0; i < words.Count; i++)
            {
                // A leaf that is a leg's name and nothing else (a label on a flight's panel, a row of its legs) names the leg of whichever flight the panel is
                // about, which the leaf itself does not say: it carries the tip of a flight that has a leg of that name.
                // "2. leg-name" (a flight page's leg heading) is the same: the ordinal is no word of the sentence.
                var ordinal = words.Count == 2 && i == 1 && words[0].Length > 1 && words[0][^1] == '.' && words[0][..^1].All(char.IsAsciiDigit);
                if (named[i] is null && (words.Count == 1 || ordinal) && LegWords.Bare(words[i]) is { Length: > 0 } alone && book.TipsNamed(alone) is { Count: > 0 } any)
                {
                    var tooltip = tips[i].FirstOrDefault(t => t is null || !any.Any(a => t.Contains(a.Goal, StringComparison.Ordinal))) ?? tips[i].FirstOrDefault();
                    var held = any.FirstOrDefault(a => tooltip?.Contains(a.Goal, StringComparison.Ordinal) == true) ?? any[0];
                    result.Add(new FoundHit(words[i], new LegNamed("?", alone), tooltip, held.Goal));
                    continue;
                }
                if (named[i] is { } leg && book.Tip(leg.Code, leg.Leg) is { } tip)
                {
                    // Every piece of the word must carry it; the first one that does not is the one reported.
                    var tooltip = tips[i].FirstOrDefault(t => t is null || !t.Contains(tip.Goal, StringComparison.Ordinal)) ?? tips[i].FirstOrDefault();
                    result.Add(new FoundHit(words[i], leg, tooltip, tip.Goal));
                }
            }
        }
        return result;
    }
}
