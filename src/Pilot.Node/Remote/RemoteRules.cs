using Pilot.Contracts;
using Pilot.Node.Updates;

namespace Pilot.Node.Remote;

/// <summary>What becomes of a command that came remotely.</summary>
internal enum RemoteVerdict
{
    /// <summary>It is done.</summary>
    Done,

    /// <summary>It is done once the person approved it (<see cref="RemoteApprovals"/>).</summary>
    Waits,

    /// <summary>It is not done.</summary>
    Refused,
}

/// <summary>What the person is asked about a command that waits, all of it in the node's own words.</summary>
/// <param name="Does">What it does, as it follows "LE1 asks remotely to".</param>
/// <param name="Card">The card it answers or dismisses.</param>
/// <param name="Button">The button of that card that it presses.</param>
internal sealed record RemoteQuestion(string Does, CardRow? Card = null, CardChoice? Button = null);

/// <summary>What becomes of a command that came remotely: why, for one that is refused, and what the person is asked, for one that waits.</summary>
internal readonly record struct RemoteRuling(RemoteVerdict Verdict, string? Why = null, RemoteQuestion? Question = null);

/// <summary>
/// What a device may have done remotely (#774). These are lists of what is allowed: whatever is on none of them is refused, a new command too. What a device may look at is said at the routes
/// (<see cref="RemoteGate.OpenRemotely"/>), in the same way.
/// <para>A device that was stolen, or a page that talked its person into something, is on the other end of this one day. So nothing here runs a command, changes who may do what, or opens a file, and what is
/// the person's alone waits for their approval, which the device cannot give.</para>
/// </summary>
internal static class RemoteRules
{
    /// <summary>What a button of a card may run that is pressed remotely, on a card that is not the person's alone: what goes on with the work that the card is about, in the node's own words.</summary>
    internal static readonly IReadOnlySet<string> Buttons = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.Dismiss, Verbs.Say, Verbs.GoAround, Verbs.FixPr, Verbs.PlanFlight, Verbs.StartLeg, Verbs.StartReview, Verbs.ReviewPr, Verbs.OpenPr, Verbs.KeepPr, Verbs.KeepFixPatch, Verbs.HoldForFollowUp,
        Verbs.Separate, Verbs.ConnectOverlap, Verbs.Fold, Verbs.NoteIdea,
    };

    /// <summary>What may be done remotely once the person approved it, by itself or by a card's button. Never on this list: what runs a command, the settings and the setup, a pairing, and who may connect.</summary>
    internal static readonly IReadOnlySet<string> Approvable = new HashSet<string>(StringComparer.Ordinal) { Verbs.Merge, Verbs.Land, Verbs.RerunChecks, Verbs.Update, Verbs.RestartNode };

    /// <summary>What is said of a command that is done here and nowhere else.</summary>
    internal const string OnlyHere = "it is only possible at this computer";

    /// <summary>What is said of words that would go along with what the person is asked to approve.</summary>
    internal const string NoWords = "it needs your approval, and nothing can be added to it remotely";

    /// <summary>What becomes of <paramref name="command"/> as a device sent it.</summary>
    public static RemoteRuling Of(CommandRequest command, NodeState state)
    {
        if (command.Agent)
        {
            return Refused("only a person may use a remote connection, and an assistant sent this");
        }
        if (command.Attachment is not null)
        {
            return Refused("no files are taken remotely");
        }
        var card = CardOf(command, state);
        // Whether a device's request is approved is never said by a device.
        if (card is { Kind: CardKinds.RemoteAsk })
        {
            return Refused(OnlyHere);
        }
        return command.Verb switch
        {
            Verbs.Tell or Verbs.CardShow => new RemoteRuling(RemoteVerdict.Done),
            Verbs.Answer => OfAnswer(command, card, state),
            Verbs.Dismiss when !Standing.YourOnly(command, state) => new RemoteRuling(RemoteVerdict.Done),
            Verbs.Dismiss => command.Args.Length > 0 ? Refused(NoWords) : Waits(new RemoteQuestion("dismiss a card", card)),
            _ when !Approvable.Contains(command.Verb) => Refused(WhyNot(command.Verb)),
            _ => DoesPlainly(command, state) is { } does ? Waits(new RemoteQuestion(does)) : Refused($"{command.Verb} can only be approved without options, and for what this computer has"),
        };
    }

    private static RemoteRuling OfAnswer(CommandRequest command, CardRow? card, NodeState state)
    {
        // What there is no such card or button for is said by the node, as to anybody.
        if (card is not { State: CardState.Open } || NodeCommands.ChoiceOf(card, command.Args) is not { } button)
        {
            return new RemoteRuling(RemoteVerdict.Done);
        }
        if (!Buttons.Contains(button.Verb) && !Approvable.Contains(button.Verb))
        {
            return Refused(WhyNot(button.Verb));
        }
        return !Approvable.Contains(button.Verb) && !Standing.YourOnly(command, state) && !Standing.OverrulesOrAnswersForYou(command, state) ? new RemoteRuling(RemoteVerdict.Done)
            : button.AsksFor is not null ? Refused(NoWords)
            : Waits(new RemoteQuestion($"press \"{button.Label}\"", card, button));
    }

    // The person is asked in the node's own words, so nothing of the device's goes along: no option but the commit it means, and nothing that is not here.
    private static string? DoesPlainly(CommandRequest command, NodeState state)
    {
        var flight = state.Flights().FirstOrDefault(f => Verbs.FlightTarget(f.Code) == command.Target);
        var called = flight?.PullRequest is { } number ? $"#{number} ({flight.Code})" : flight?.Code;
        return (command.Verb, command.Target, command.Args) switch
        {
            (Verbs.Merge, _, var args) when called is not null && IsCommit(args) => $"merge {called}",
            (Verbs.RerunChecks, _, var args) when called is not null && IsCommit(args) => $"run the failed checks of {called} again",
            (Verbs.Land, _, []) when called is not null => $"land {called}",
            (Verbs.Update, Verbs.NodeTarget, [] or [UpdateArgs.Install]) => "install the new version of pilot",
            (Verbs.RestartNode, Verbs.NodeTarget, []) => "restart pilot",
            _ => null,
        };
    }

    // The commit that a merge or a rerun is meant for, and how it is merged.
    private static bool IsCommit(string[] args) =>
        args is [var commit, .. var how] && commit.Length is >= 7 and <= 64 && commit.All(char.IsAsciiHexDigit) && how is [] or ["squash" or "rebase" or "merge"];

    private static RemoteRuling Refused(string why) => new(RemoteVerdict.Refused, why);

    private static RemoteRuling Waits(RemoteQuestion question) => new(RemoteVerdict.Waits, Question: question);

    /// <summary>
    /// Why <paramref name="command"/>, which came remotely, is not carried out where every command is; null when it is. <see cref="Of"/> has looked at what the device sent; this one looks at what runs in the
    /// end, a card's button too, so that nothing gets past the lists on another way.
    /// </summary>
    /// <param name="fromCard">Whether it is what a card's button runs, and not what the device sent.</param>
    public static string? Refusal(CommandRequest command, bool fromCard, NodeState state)
    {
        if (fromCard)
        {
            return Buttons.Contains(command.Verb) && !command.Agent && !Standing.YourOnly(command, state) ? null : WhyNot(command.Verb);
        }
        var ruling = Of(command, state);
        return ruling.Verdict == RemoteVerdict.Done ? null : ruling.Why ?? "it needs your approval";
    }

    private static string WhyNot(string verb) => Standing.YourOnlyVerbs.Contains(verb) ? OnlyHere : $"{verb} is not possible remotely";

    private static CardRow? CardOf(CommandRequest command, NodeState state) =>
        command.Target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal) ? state.FindCard(command.Target[Verbs.CardTargetPrefix.Length..]) : null;

    /// <summary>What <paramref name="command"/> does, in words for the audit log.</summary>
    public static string WordsOf(CommandRequest command, NodeState state)
    {
        var said = string.Join(' ', command.Args).Trim();
        var card = CardOf(command, state);
        var about = card?.Title ?? command.Target;
        return command.Verb switch
        {
            Verbs.Tell when card is null => $"Message to the watchtower: {said}",
            Verbs.Tell => $"Message about the card {about}: {said}",
            Verbs.Answer => $"Answered a card: {about} ({said})",
            Verbs.Dismiss => $"Dismissed a card: {about}",
            Verbs.CardShow => $"Read a card: {about}",
            _ => $"{command.Verb} {command.Target} {said}".TrimEnd(),
        };
    }
}
