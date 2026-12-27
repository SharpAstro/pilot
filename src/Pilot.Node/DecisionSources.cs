using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// What the node's decision sources share (PIL583): which kind a choice's verb makes, which verbs are decisions when given
/// straight, and the one line a choice is recorded as.
/// </summary>
internal static class DecisionSources
{
    private static readonly string[] AcceptWords = ["accepted", "verified", "pushed-with-lease", "merged-with-origin"];

    // The words a direct flight-order call is kept as, written by ChoiceOf and read back by TryOrderLevel.
    private const string OrderAt = "Order at";

    /// <summary>The <see cref="DecisionKinds"/> a command makes, or null when its verb is no decision.</summary>
    public static string? KindOf(string verb, string[]? args)
    {
        var first = args is { Length: > 0 } ? args[0] : "";
        return verb switch
        {
            Verbs.Merge => DecisionKinds.Merge,
            Verbs.GoAround => DecisionKinds.GoAround,
            Verbs.CreateFlight when args?.Contains(Verbs.AnywayFlag, StringComparer.Ordinal) == true => DecisionKinds.CreateAnyway,
            Verbs.PlanIdea when args?.Contains(Verbs.AnywayFlag, StringComparer.Ordinal) == true => DecisionKinds.PlanAnyway,
            Verbs.FinishLeg when AcceptWords.Contains(first, StringComparer.OrdinalIgnoreCase) => DecisionKinds.AcceptLeg,
            Verbs.Review when string.Equals(first, "pass", StringComparison.OrdinalIgnoreCase) => DecisionKinds.PassWithNotes,
            Verbs.Fold or Verbs.Separate or Verbs.ConnectOverlap => DecisionKinds.Overlap,
            Verbs.FlightPriority or Verbs.FlightOrder => DecisionKinds.Priority,
            Verbs.FixPr => DecisionKinds.Design,
            _ => null,
        };
    }

    /// <summary>Whether a command given straight is a decision to keep (a card's choice is kept by the card's answer, and the design answer by the review fix).</summary>
    public static bool IsDirect(string verb, string[]? args) =>
        KindOf(verb, args) is { } kind && kind != DecisionKinds.Design && kind != DecisionKinds.PassWithNotes;

    /// <summary>What a command given straight was, in a few words.</summary>
    public static string ChoiceOf(CommandRequest command) => command.Verb switch
    {
        Verbs.Merge => "Merge",
        Verbs.GoAround => "Go around",
        Verbs.CreateFlight => "Create it anyway",
        Verbs.PlanIdea => "Plan it anyway",
        Verbs.FinishLeg => "Mark done anyway",
        Verbs.Fold => $"Fold into {command.Args.FirstOrDefault()}".Trim(),
        Verbs.Separate => "Plan on its own",
        Verbs.ConnectOverlap => $"Connect to {command.Args.FirstOrDefault()}".Trim(),
        Verbs.FlightPriority => $"Priority {command.Args.FirstOrDefault()}".Trim(),
        Verbs.FlightOrder => $"{OrderAt} {command.Args.FirstOrDefault()}".Trim(),
        _ => command.Verb,
    };

    /// <summary>
    /// The level a <c>flight-order</c> call kept as <paramref name="choice"/> put its flight at, the words matched as
    /// <c>FlightCommander.ParseLevel</c> matches them (<c>none</c> is the unset level). False when the choice is no such call.
    /// </summary>
    public static bool TryOrderLevel(string choice, out IssuePriority? level)
    {
        level = null;
        if (!choice.StartsWith(OrderAt + " ", StringComparison.Ordinal))
        {
            return false;
        }
        var word = choice[OrderAt.Length..].Trim();
        if (string.Equals(word, "none", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!IssuePriorities.TryParse(word, out var parsed))
        {
            return false;
        }
        level = parsed;
        return true;
    }

    /// <summary>The question a command given straight answers.</summary>
    public static string QuestionOf(CommandRequest command) => command.Verb switch
    {
        Verbs.Merge => $"Merge {command.Target}?",
        Verbs.GoAround => $"Send {command.Target} round again?",
        Verbs.CreateFlight => $"Create a flight in {command.Target} although another node's label is on its work item?",
        Verbs.PlanIdea => $"Plan {command.Target} although its design has no published version?",
        Verbs.FinishLeg => $"Take {command.Target} as done as it stands?",
        Verbs.FlightPriority => $"What priority is {command.Target}?",
        Verbs.FlightOrder => $"Where does {command.Target} go in the queue?",
        _ => $"What of {command.Target}, overlapping another flight?",
    };

    /// <summary>
    /// Whether a command is a gate override (PIL702): leg finish accepted, create-flight --anyway, a review pass from anyone but
    /// the flight's reviewer (<paramref name="reviewer"/>, null when it has no review), and a merge as-is over a holding pattern.
    /// </summary>
    public static bool IsOverride(CommandRequest command, string? reviewer)
    {
        var args = command.Args ?? [];
        var first = args.Length > 0 ? args[0] : "";
        return command.Verb switch
        {
            Verbs.FinishLeg => string.Equals(first, "accepted", StringComparison.OrdinalIgnoreCase),
            Verbs.CreateFlight => args.Contains(Verbs.AnywayFlag, StringComparer.Ordinal),
            Verbs.Review => reviewer is not null && string.Equals(first, "pass", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(command.Who, reviewer, StringComparison.Ordinal),
            Verbs.Merge => args.Length > 2 && args[2] == Flights.LegCommander.MergeAsIs,
            _ => false,
        };
    }

    /// <summary>The one line the node refuses the watchtower's override with (PIL1229): whose it is, whatever --why it gave.</summary>
    public static string OverrideIsThePersons(CommandRequest command)
    {
        var what = command.Verb switch
        {
            Verbs.FinishLeg => "Mark done anyway",
            Verbs.Review => "Pass with notes",
            Verbs.Merge => "Merge as it is",
            _ => command.Verb,
        };
        if (command.Verb == Verbs.FinishLeg)
        {
            var leg = command.Target.StartsWith("flight/", StringComparison.Ordinal) ? command.Target["flight/".Length..] : command.Target;
            return $"{what} over {command.Target} is the person's call: the leg-failed card has no button for it. The watchtower, at the person's word in its chat, quotes it as --why: `mcp__pilot__leg_finish accepted --leg {leg} --why \"<their words>\"`; any other session leaves it, and the person runs `pilot leg finish accepted \"<why>\" --leg {leg}`";
        }

        return $"{what} over {command.Target} is the person's call: leave the card for them";
    }

    /// <summary>
    /// The reason the sending session gave of its own: its Why, else, given straight, the words after the outcome of an accepted
    /// finish. A card choice's canned Args never count (<paramref name="fromCard"/>). Empty when none.
    /// </summary>
    public static string OwnReasonOf(CommandRequest command, bool fromCard)
    {
        if (command.Why?.Trim() is { Length: > 0 } why)
        {
            return why;
        }
        return !fromCard && command.Verb == Verbs.FinishLeg ? string.Join(' ', (command.Args ?? []).Skip(1)).Trim() : "";
    }

    /// <summary>The reason a command given straight gave: its Why, else its words (a go-around's are why it goes round).</summary>
    public static string ReasonOf(CommandRequest command)
    {
        if (OwnReasonOf(command, fromCard: false) is { Length: > 0 } own)
        {
            return own;
        }
        var words = command.Verb == Verbs.GoAround ? string.Join(' ', command.Args ?? []).Trim() : "";
        if (words.Length > 0)
        {
            return words;
        }
        return IsOverride(command, null) ? $"pressed by {command.Who}, no words given" : "no reason given";
    }
}
