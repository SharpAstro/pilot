namespace Pilot.Ui;

/// <summary>
/// One number of a page's counts line, said two ways from the one value: in the bar as an icon and the number (<c>⏳ 42</c>),
/// and in words (<see cref="Text"/>, <c>42 queued</c>) for the tooltip and the plain line.
/// </summary>
/// <param name="Icon">What stands for <paramref name="Words"/> in the bar; null where the words stay (the total, <c>44 flights</c>).</param>
internal sealed record CountMark(int Count, string Words, CountIcon? Icon = null)
{
    /// <summary>The number and its words: <c>42 queued</c>.</summary>
    public string Text => $"{Count} {Words}";
}

/// <summary>
/// An icon of a counts line: a colour emoji, and the mark of the UI's own face that stands for it at night (<see cref="Palette.Glyph"/>). The emoji is
/// one Unicode shows as an emoji by itself, or a mark the UI face has: a text-style one (⏸) has no glyph in either and draws nothing.
/// </summary>
/// <param name="Word">What it means, as the ? card's list of marks says it.</param>
internal sealed record CountIcon(string Emoji, string Plain, string Word)
{
    /// <summary>The icon as the window's palette paints it now.</summary>
    public string Glyph => Palette.Glyph(Emoji, Plain);

    public static readonly CountIcon Flying = new("✈", "✈", "flying");
    public static readonly CountIcon Queued = new("⏳", "◷", "queued");
    public static readonly CountIcon Held = new("🚦", "‖", "held");
    public static readonly CountIcon OnHold = new("✋", "⚑", "on hold");
    public static readonly CountIcon FixRounds = new("🔧", "⚒", "fix rounds");
    public static readonly CountIcon Landed = new("🛬", "↧", "landed");

    /// <summary>The Flights header's icons in its order.</summary>
    public static readonly IReadOnlyList<CountIcon> Flights = [Flying, Queued, Held, OnHold, FixRounds, Landed];
}
