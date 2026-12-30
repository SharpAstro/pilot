using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// Claude Code refusing the watchtower Remote Control (#2242). The refusal was only in node.log, so the phone heard nothing and nobody knew.
/// One For-you card says so in Claude Code's words; the reason is the card's cause, so a person's dismissal holds for it, another reason
/// replaces the open card and a grant closes it. The card is the person's, never said to the watchtower (<see cref="Untold"/>).
/// </summary>
public sealed partial class Watchtower
{
    /// <summary>The For-you card saying Claude Code did not give the watchtower Remote Control.</summary>
    public const string RemoteRefusedKind = "watchtower-remote-refused";

    private void RemoteControlAnswered(StreamSession session)
    {
        var open = state.Cards(openOnly: true).Where(c => c.Kind == RemoteRefusedKind).ToArray();
        if (session.RemoteControlRefused is not { } refused)
        {
            foreach (var card in open.Where(_ => session.RemoteControlUrl is not null))
            {
                state.CloseCard(card.Id, "Remote Control was given", "node");
            }
            return;
        }
        var reason = refused.Trim();
        foreach (var card in open.Where(c => c.Cause != reason))
        {
            state.CloseCard(card.Id, "Claude Code gave another reason", "node");
        }
        state.RaiseCard(CardBin.ForYou, RemoteRefusedKind, $"{Verbs.WatchtowerTarget}/remote-refused", "The watchtower was refused Remote Control",
            $"Claude Code did not give it and said: {reason}\n\nThe person's phone hears nothing from the watchtower until it is given. "
                + "Log in with `claude auth login` on this machine, then start a fresh watchtower.",
            [
                new CardChoice { Label = "Start a fresh watchtower", Verb = Verbs.RestartWatchtower, Target = Verbs.WatchtowerTarget, Args = ["Remote Control was refused"] },
                new CardChoice { Label = "Dismiss it", Verb = Verbs.Dismiss, Target = "" },
            ], cause: reason);
    }
}
