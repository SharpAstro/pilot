namespace Pilot.Contracts;

/// <summary>
/// When a card's choices are a choice list with one action and when they are buttons (#953, #955): the one rule every client reads, so the
/// GUI and a later client cannot disagree. A card that asks questions with options is a list; so is one with more than two choices, or with
/// two of which a label, or its explanation with its cost, takes more than a line. One choice alone is always a button, its whole explanation
/// under it.
/// </summary>
public static class ChoiceListRule
{
    /// <summary>The longest label that stays on one line of a button at the narrowest panel (420 px).</summary>
    public const int LabelLine = 32;

    /// <summary>The longest explanation with its cost that stays on one line under a button at the narrowest panel.</summary>
    public const int ExplanationLine = 56;

    /// <summary>
    /// What a small surface (a toast, the desktop cat's bubble) shows of a list card in place of its choices (#953): one way to open the card, so a stray
    /// click there never sends a choice of a list. Other cards keep their buttons.
    /// </summary>
    public const string ChooseLabel = "Choose an answer";

    /// <summary>
    /// What every surface shows of the card of a pairing (<see cref="CardRow.Pairing"/>) in place of its choices: the way into the pairing's own window, where the codes are typed. A stray click on it answers nothing.
    /// </summary>
    public const string OpenLabel = "Open";

    /// <summary>Whether <paramref name="card"/> draws its choices as a list with one action. A pairing's card draws none of them (<see cref="OpenLabel"/>).</summary>
    public static bool IsList(CardRow card)
    {
        if (card.Pairing is not null)
        {
            return false;
        }
        if (card.Questions is { Length: > 0 } questions && questions.Any(q => q.Options.Length > 0))
        {
            return true;
        }
        var choices = card.Choices;
        if (choices.Length > 2)
        {
            return true;
        }
        return choices.Length == 2 && choices.Any(c => c.Label.Length > LabelLine || ExplanationOf(c).Length > ExplanationLine);
    }

    /// <summary>What a choice says under its label: its hint (the whole of a cut label), consequence and cost, as one text.</summary>
    public static string ExplanationOf(CardChoice choice) =>
        string.Join(' ', new[] { choice.Hint, choice.Consequence, choice.Cost }.Where(s => !string.IsNullOrWhiteSpace(s)));
}
