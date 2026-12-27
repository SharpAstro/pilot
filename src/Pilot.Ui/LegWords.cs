using System.Collections.Immutable;
using System.Text.RegularExpressions;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>What the rule for a word in text (<see cref="LegWords"/>) asks of the legs it knows: the book of the window, or a card's own leg beside it.</summary>
internal interface ILegLookup
{
    /// <summary>Whether flight <paramref name="code"/> has a leg called <paramref name="leg"/>.</summary>
    bool Has(string code, string leg);

    /// <summary>Whether exactly one leg of all has the name <paramref name="leg"/>, and the code of its flight.</summary>
    bool OnlyOne(string leg, out string code);

    /// <summary>How many legs of all have the name <paramref name="leg"/>.</summary>
    int Named(string leg);

    /// <summary>The leg a session of this lower-case name works for.</summary>
    bool Session(string name, out string code, out string leg);

    /// <summary>Whether <paramref name="code"/> is a flight the lookup knows.</summary>
    bool KnowsFlight(string code);
}

/// <summary>A leg a word of text names: its flight's code and its name.</summary>
internal readonly record struct LegNamed(string Code, string Leg);

/// <summary>
/// The one rule for a word in running text (#954). <c>CODE/leg</c> and a session's name (<c>se1-pil716-failure-investigation</c>) always name
/// their leg; a bare name does right after or before the word "leg", or when it has a dash and either the flight last named in the same
/// paragraph has such a leg or only one leg has that name. Anything else is an ordinary word of the sentence (a leg called <c>review</c> in
/// "the review of ..."), and gets no tip. Punctuation, quotes and backticks around a word do not matter. Pure: it reads no surface, so a card's
/// link, a Markdown word and a chat's tip all say the same.
/// </summary>
internal static partial class LegWords
{
    private static readonly char[] Around = ['\'', '"', '`', '(', ')', '[', ']', '{', '}', '<', '>', ',', '.', ':', ';', '!', '?', '*', '“', '”', '‘', '’',
        // Chinese and Japanese ones too: DIR.Lib's Markdown keeps a mark with the word before it, with no space between.
        '，', '。', '、', '：', '；', '！', '？', '（', '）', '「', '」', '『', '』', '【', '】', '《', '》'];

    [GeneratedRegex(@"^(?<code>[A-Za-z]+\d+)/(?<leg>[a-z0-9][a-z0-9-]*)$")]
    private static partial Regex Qualified();

    [GeneratedRegex(@"^[A-Za-z]+\d+$")]
    private static partial Regex FlightCode();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex BareName();

    /// <summary><paramref name="word"/> without the punctuation, quotes and backticks around it.</summary>
    public static string Bare(string? word) => word is null ? "" : word.Trim().Trim(Around);

    private static bool IsLegWord(string? word) => string.Equals(Bare(word), "leg", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The leg <paramref name="word"/> names, or null for an ordinary word. <paramref name="previous"/> and <paramref name="next"/> are its
    /// neighbours in the paragraph, <paramref name="flight"/> the flight last named in it (or the card's own).
    /// </summary>
    public static LegNamed? Names(string word, string? previous, string? next, string? flight, ILegLookup lookup)
    {
        var bare = Bare(word);
        if (bare.Length == 0)
        {
            return null;
        }
        if (Qualified().Match(bare) is { Success: true } q)
        {
            var code = q.Groups["code"].Value;
            var leg = q.Groups["leg"].Value;
            return lookup.Has(code, leg) ? new LegNamed(code, leg) : null;
        }
        if (bare.Contains('-') && lookup.Session(bare.ToLowerInvariant(), out var sessionCode, out var sessionLeg))
        {
            return new LegNamed(sessionCode, sessionLeg);
        }
        if (!BareName().IsMatch(bare) || IsLegWord(bare))
        {
            return null;
        }
        // A bare name names a leg only beside the word "leg", or with a dash; which leg it is the flight in view says, else the one leg of the name.
        if (!(IsLegWord(previous) || IsLegWord(next) || bare.Contains('-')))
        {
            return null;
        }
        if (flight is not null && lookup.Has(flight, bare))
        {
            return new LegNamed(flight, bare);
        }
        return lookup.OnlyOne(bare, out var only) ? new LegNamed(only, bare) : null;
    }

    /// <summary>
    /// What each word of one paragraph names, in order (null for an ordinary word). The flight in view starts as <paramref name="flight"/> and
    /// becomes the flight each word that names a leg or a flight of its own belongs to, for the words after it.
    /// </summary>
    public static LegNamed?[] Scan(IReadOnlyList<string> words, ILegLookup lookup, string? flight = null)
    {
        var result = new LegNamed?[words.Count];
        for (var i = 0; i < words.Count; i++)
        {
            var named = Names(words[i], i > 0 ? words[i - 1] : null, i + 1 < words.Count ? words[i + 1] : null, flight, lookup);
            result[i] = named;
            if (named is { } hit)
            {
                flight = hit.Code;
            }
            else if (FlightCode().IsMatch(Bare(words[i])) && lookup.KnowsFlight(Bare(words[i])))
            {
                flight = Bare(words[i]);
            }
        }
        return result;
    }

    /// <summary>
    /// Whether <paramref name="text"/> has a word that could name a leg at all (a <c>/</c>, a dash or the word "leg"): a text with none is never
    /// scanned, whatever the book holds, so a message that names no leg costs nothing when a leg elsewhere changes.
    /// </summary>
    public static bool MayName(string? text) =>
        text is { Length: > 0 } && (text.Contains('-') || text.Contains('/') || text.Contains("leg", StringComparison.OrdinalIgnoreCase));
}

/// <summary>A card's own leg beside the book: the leg it is about is known to its flight whether or not the book holds it yet.</summary>
internal sealed class CardLegLookup(ILegLookup book, CardLeg own) : ILegLookup
{
    public bool Has(string code, string leg) => (code == own.Code && leg == own.Leg) || book.Has(code, leg);

    // The card's own leg counts whether or not the book has it yet: one of that name in another flight is then a second leg, not the only one.
    public bool OnlyOne(string leg, out string code)
    {
        if (leg != own.Leg)
        {
            return book.OnlyOne(leg, out code);
        }
        code = own.Code;
        return Named(leg) == 1;
    }

    public int Named(string leg) => book.Named(leg) + (leg == own.Leg && !book.Has(own.Code, leg) ? 1 : 0);

    public bool Session(string name, out string code, out string leg) => book.Session(name, out code, out leg);

    public bool KnowsFlight(string code) => code == own.Code || book.KnowsFlight(code);
}

/// <summary>
/// Puts the leg tip on the words of text that name a leg: for a paragraph built from words (<see cref="WrappedProse"/>) and for a Markdown tree already
/// built (<see cref="Walk"/>). One per text: <see cref="Flight"/> is the flight the text is about, the context its first words have.
/// </summary>
internal sealed class LegText(LegBook book, string? flight = null, Layout.DockSide? side = null, ILegLookup? lookup = null)
{
    private readonly ILegLookup _lookup = lookup ?? book;

    /// <summary>The book the tips come from.</summary>
    public LegBook Book => book;

    /// <summary>The flight a paragraph starts in (a card's own), or null.</summary>
    public string? Flight => flight;

    /// <summary>The side a tip opens on.</summary>
    public Layout.DockSide? Side => side;

    /// <summary>The leg each of <paramref name="words"/> names, in order (a paragraph's words).</summary>
    public LegNamed?[] Scan(IReadOnlyList<string> words) => LegWords.Scan(words, _lookup, flight);

    /// <summary><paramref name="leaf"/> with the tip of <paramref name="named"/>, the whole of <paramref name="whole"/> leading it; as it was where the book holds no tip for it.</summary>
    public Layout.Node Tip(Layout.Node leaf, LegNamed named, string whole) => leaf.WithLegTip(whole, book.Tip(named.Code, named.Leg), side);

    /// <summary>
    /// <paramref name="node"/> with the tip on every word of it that names a leg: a walk over the built tree that works on a paragraph's words (a word is
    /// one leaf, or a row of differently styled leaves, and a long one is cut into pieces, each of which carries the tip), so it runs before the long words
    /// are broken. A tree that is no paragraph (a code block, a table cell) is walked for the leaves that are one word.
    /// </summary>
    public Layout.Node Walk(Layout.Node node) => node switch
    {
        Layout.Node.Leaf { Content: Layout.Content.Text } leaf => Alone(leaf),
        Layout.Node.Wrap wrap => wrap with { Children = Paragraph(wrap.Children) },
        Layout.Node.Stack stack => stack with { Children = Each(stack.Children) },
        Layout.Node.Grid grid => grid with { Cells = Each(grid.Cells) },
        Layout.Node.Dock dock => dock with { Docked = [.. dock.Docked.Select(d => d with { Child = Walk(d.Child) })], Fill = Walk(dock.Fill) },
        Layout.Node.Overlay overlay => overlay with { Base = Walk(overlay.Base), Top = Walk(overlay.Top) },
        Layout.Node.Split split => split with { First = Walk(split.First), Second = Walk(split.Second) },
        Layout.Node.Anchored anchored => anchored with { Child = Walk(anchored.Child) },
        _ => node,
    };

    private ImmutableArray<Layout.Node> Each(ImmutableArray<Layout.Node> nodes) => [.. nodes.Select(Walk)];

    // A leaf of its own (a code line, a cell, a heading): a leaf of one word is a paragraph of one.
    private Layout.Node Alone(Layout.Node.Leaf leaf)
    {
        var text = ((Layout.Content.Text)leaf.Content).Value.Trim();
        if (text.Length == 0 || text.Any(char.IsWhiteSpace) || Scan([text])[0] is not { } named)
        {
            return leaf;
        }
        return Tip(leaf, named, text);
    }

    // The words of a paragraph: each child is a word when it is a text leaf or a row of text leaves; any other child is walked on its own.
    private ImmutableArray<Layout.Node> Paragraph(ImmutableArray<Layout.Node> children)
    {
        var words = new List<string>(children.Length);
        var parts = new ImmutableArray<Layout.Node.Leaf>[children.Length];
        for (var i = 0; i < children.Length; i++)
        {
            parts[i] = children[i] switch
            {
                Layout.Node.Leaf { Content: Layout.Content.Text } leaf => [leaf],
                Layout.Node.Stack { Axis: Layout.Axis.Horizontal } row when row.Children.Length > 0 && row.Children.All(c => c is Layout.Node.Leaf { Content: Layout.Content.Text }) =>
                    [.. row.Children.Cast<Layout.Node.Leaf>()],
                _ => default,
            };
            words.Add(parts[i].IsDefault ? "" : string.Concat(parts[i].Select(p => ((Layout.Content.Text)p.Content).Value)).Trim());
        }
        // A word is cut in pieces by the page (a long name); the paragraph's words are the pieces joined up to a space, so a name run on across leaves is one word.
        var named = Scan(words);
        var result = ImmutableArray.CreateBuilder<Layout.Node>(children.Length);
        for (var i = 0; i < children.Length; i++)
        {
            if (parts[i].IsDefault)
            {
                result.Add(Walk(children[i]));
            }
            else if (named[i] is { } hit)
            {
                result.Add(children[i] switch
                {
                    Layout.Node.Stack row => row with { Children = [.. row.Children.Select(c => Tip(c, hit, words[i]))] },
                    var leaf => Tip(leaf, hit, words[i]),
                });
            }
            else
            {
                result.Add(children[i]);
            }
        }
        return result.ToImmutable();
    }
}
