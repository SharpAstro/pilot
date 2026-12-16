using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A push the watchtower asked for and Claude Code did not send (#1861). Claude Code answers a PushNotification call that it did not send
/// ("Mobile push not sent (Remote Control inactive).", "Not sent: this terminal is active ...") as an ordinary result, so only the stream
/// shows it: on SE1 all 41 pushes since 2026-11-17 were refused so and nobody knew. The node reads each result and says so on one For-you card
/// per reason and fresh watchtower, naming Claude Code's own words and the push's message; a repeat updates it, and a push that goes through
/// closes the cards. Once closed (dismissed, or by a push that went through) the same reason raises no second card until a fresh watchtower starts;
/// the node's log has every refusal. The card is the person's, never said to the watchtower (<see cref="Untold"/>).
/// </summary>
public sealed partial class Watchtower
{
    /// <summary>The For-you card saying a push the watchtower asked for was not sent.</summary>
    public const string PushUnsentKind = "push-unsent";

    /// <summary>The tool whose result is read.</summary>
    public const string PushTool = "PushNotification";

    // How many times each reason has refused a push of this watchtower, per card subject; cleared when a fresh one starts.
    private readonly ConcurrentDictionary<string, int> _unsent = new(StringComparer.Ordinal);

    // Claude Code's refusal texts both say the push was "not sent"; a sent one never does.
    [GeneratedRegex(@"\bnot sent\b", RegexOptions.IgnoreCase)]
    private static partial Regex NotSent();

    private void PushFinished(string result, string? message)
    {
        var words = result.Trim();
        if (!NotSent().IsMatch(words))
        {
            // It went through: whatever said otherwise is no longer true.
            foreach (var open in state.Cards(openOnly: true).Where(c => c.Kind == PushUnsentKind).ToArray())
            {
                state.CloseCard(open.Id, "a push was sent", "node");
            }
            return;
        }
        var slug = Regex.Replace(words.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        slug = slug.Length > 48 ? slug[..48].TrimEnd('-') : slug;
        var subject = $"{Verbs.WatchtowerTarget}/push-unsent/{slug}";
        var times = _unsent.AddOrUpdate(subject, 1, (_, n) => n + 1);
        var pushed = string.IsNullOrWhiteSpace(message) ? "" : $"\n\nThe push it asked for:\n{message.Trim()}";
        var detail = $"Claude Code did not send it and said: {words}{pushed}\n\nThe person's phone heard nothing of it"
            + (times > 1 ? $" ({times} times for this reason since the watchtower started)." : ".");
        LogStream($"a push the watchtower asked for was not sent by Claude Code: {words}");
        var cards = state.CardsOf(PushUnsentKind, subject);
        if (cards.FirstOrDefault(c => c.State == CardState.Open) is { } card)
        {
            state.UpdateCard(card.Id, card.Title, detail, card.Choices, card.Link);
            return;
        }
        // Read from the cards and the row's own start, which a crash-resume, a compaction and a node restart all keep.
        if (Current() is { } row && cards.Any(c => c.At >= row.StartedAt))
        {
            return;
        }
        state.RaiseCard(CardBin.ForYou, PushUnsentKind, subject, "A push the watchtower asked for was not sent", detail,
            [new CardChoice { Label = "Dismiss it", Verb = Verbs.Dismiss, Target = "" }]);
    }
}
