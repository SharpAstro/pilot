namespace Pilot.Ui;

/// <summary>
/// One number of a page's counts line, said two ways from the one value: in the bar as an icon and the number (<c>🕒 42</c>),
/// and in words (<see cref="Text"/>, <c>42 queued</c>) for the tooltip and the plain line.
/// </summary>
/// <param name="Icon">What stands for <paramref name="Words"/> in the bar; null where the words stay (the total, <c>44 flights</c>).</param>
internal sealed record CountMark(int Count, string Words, CountIcon? Icon = null)
{
    /// <summary>The number and its words: <c>42 queued</c>.</summary>
    public string Text => $"{Count} {Words}";

    /// <summary>A count of an icon's own, its words taken from the icon so the bar and the ? card cannot say them differently.</summary>
    public static CountMark Of(int count, CountIcon icon) => new(count, WordsOf(icon, count), icon);

    /// <summary>The words of <paramref name="icon"/> for <paramref name="count"/>: <c>fix round</c> for one, and <c>landed hidden</c> for the landed.</summary>
    public static string WordsOf(CountIcon icon, int count) =>
        icon == CountIcon.Landed ? icon.Word + " hidden"
        : icon == CountIcon.FixRounds && count == 1 ? icon.Word.TrimEnd('s')
        : icon.Word;
}

/// <summary>
/// An icon of a counts line: a colour emoji, and the mark of the UI's own face that stands for it at night (<see cref="Palette.Glyph"/>). The emoji is
/// one past U+FFFF, or a mark the UI face has: the window takes only those from the emoji font, so ⏳, ⏸ and ✋ draw nothing.
/// </summary>
/// <param name="Word">What it means, as the ? card's list of marks says it.</param>
internal sealed record CountIcon(string Emoji, string Plain, string Word)
{
    /// <summary>The icon as the window's palette paints it now.</summary>
    public string Glyph => Palette.Glyph(Emoji, Plain);

    public static readonly CountIcon Flying = new("✈", "✈", "flying");
    public static readonly CountIcon InReview = new("🔎", "◎", "in review");
    public static readonly CountIcon AtTheGate = new("🕒", "◷", "at the gate");
    public static readonly CountIcon Layover = new("🚦", "‖", "on layover");
    public static readonly CountIcon Circling = new("🔄", "↻", "circling");
    public static readonly CountIcon OnHold = new("🛑", "⚑", "on hold");
    public static readonly CountIcon FixRounds = new("🔧", "⚒", "fix rounds");
    public static readonly CountIcon Landed = new("🛬", "↧", "landed");

    /// <summary>The Flights header's icons in its order.</summary>
    public static readonly IReadOnlyList<CountIcon> Flights = [Flying, InReview, AtTheGate, Layover, Circling, OnHold, FixRounds, Landed];
}
