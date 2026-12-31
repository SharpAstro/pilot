using Pilot.Contracts;

namespace Pilot.Node.Remote;

/// <summary>
/// What a device may have done remotely (#774). It is a list of what is allowed: whatever is not on it is refused, a new command too. What a device may look at is said at the routes
/// (<see cref="RemoteGate.OpenRemotely"/>), in the same way.
/// <para>A device that was stolen, or a page that talked its person into something, is on the other end of this one day. So nothing here runs a command, changes who may do what, or stops pilot, and what
/// is the person's alone waits for them at the computer until a device can prove that it was them (a fingerprint or a PIN, #774).</para>
/// </summary>
internal static class RemoteRules
{
    /// <summary>What a device may send.</summary>
    private static readonly HashSet<string> Sends = new(StringComparer.Ordinal) { Verbs.Tell, Verbs.Answer, Verbs.Dismiss, Verbs.CardShow };

    /// <summary>What a button of a card may run that is pressed remotely, on a card that is not the person's alone: what goes on with the work that the card is about, in the node's own words.</summary>
    internal static readonly IReadOnlySet<string> Buttons = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.Dismiss, Verbs.Say, Verbs.GoAround, Verbs.FixPr, Verbs.PlanFlight, Verbs.StartLeg, Verbs.StartReview, Verbs.ReviewPr, Verbs.OpenPr, Verbs.KeepPr, Verbs.KeepFixPatch, Verbs.HoldForFollowUp,
        Verbs.Separate, Verbs.ConnectOverlap, Verbs.Fold, Verbs.NoteIdea,
    };

    /// <summary>Why <paramref name="command"/>, which came remotely, is not carried out; null when it is.</summary>
    /// <param name="fromCard">Whether it is what a card's button runs, and not what the device sent.</param>
    public static string? Refusal(CommandRequest command, bool fromCard, NodeState state)
    {
        if (command.Agent)
        {
            return "only a person may use a remote connection, and an assistant sent this";
        }
        if (!(fromCard ? Buttons : Sends).Contains(command.Verb))
        {
            return Standing.YourOnlyVerbs.Contains(command.Verb) ? NeedsYou : $"{command.Verb} is not possible remotely";
        }
        if (Standing.YourOnly(command, state) || !fromCard && Standing.OverrulesOrAnswersForYou(command, state))
        {
            return NeedsYou;
        }
        return command.Attachment is null ? null : "no files are taken remotely";
    }

    /// <summary>What is said of a command that is the person's alone.</summary>
    internal const string NeedsYou = "it needs your confirmation at this computer";

    /// <summary>What <paramref name="command"/> does, in words for the audit log.</summary>
    public static string WordsOf(CommandRequest command, NodeState state)
    {
        var said = string.Join(' ', command.Args).Trim();
        var card = command.Target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal) ? state.FindCard(command.Target[Verbs.CardTargetPrefix.Length..]) : null;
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
