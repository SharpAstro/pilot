using Pilot.Contracts;

namespace Pilot.Node;

public sealed partial class NodeState
{
    /// <summary>
    /// Closes every open card about <paramref name="subject"/> or anything under it (a flight's cards include its legs'),
    /// of the given kinds or all: its thing is done, so its card leaves.
    /// </summary>
    public void CloseCardsAbout(string subject, string outcome, params string[] kinds)
        => CloseCardsAboutBy("node", subject, outcome, kinds);

    /// <summary>Closes every open card about <paramref name="subject"/> (and its legs) except those of the kinds in <paramref name="keep"/>, which stay open.</summary>
    public void CloseCardsAboutExcept(string subject, string outcome, params string[] keep)
    {
        string[] kinds;
        lock (_gate)
        {
            var under = subject + "/";
            kinds = OpenCards().Where(c => IsAbout(c, subject, under) && !keep.Contains(c.Kind))
                .Select(c => c.Kind).Distinct(StringComparer.Ordinal).ToArray();
            if (kinds.Length > 0)
            {
                CloseCardsAboutCore("node", subject, outcome, kinds);
            }
        }
        TellClosed(subject, kinds.Length > 0);
    }

    /// <summary>As above, closed by <paramref name="closedBy"/> (an override names its session, not the node).</summary>
    public void CloseCardsAboutBy(string closedBy, string subject, string outcome, params string[] kinds)
    {
        CloseCardsAboutCore(closedBy, subject, outcome, kinds);
        TellClosed(subject, true);
    }

    // The listener rewrites cards and takes its own lock first, so it never runs under _gate (PIL191): a caller that holds the gate (PutLeg)
    // would invert the lock order against the listener's holders, which take their lock and then wait for the gate. Called under the gate, it runs once the gate is free.
    private void TellClosed(string subject, bool closedAny)
    {
        if (!closedAny || CardsAboutClosed is not { } listener)
        {
            return;
        }
        if (!_gate.IsHeldByCurrentThread)
        {
            listener(subject);
            return;
        }
        _ = Task.Run(() =>
        {
            try
            {
                listener(subject);
            }
            catch (Exception)
            {
                // A listener that fails leaves its lines for the next look to drop; it must not take the node's thread pool down.
            }
        });
    }

    private void CloseCardsAboutCore(string closedBy, string subject, string outcome, string[] kinds)
    {
        lock (_gate)
        {
            var under = subject + "/";
            foreach (var listed in OpenCards().Where(c => IsAbout(c, subject, under) && (kinds.Length == 0 || kinds.Contains(c.Kind))).ToList())
            {
                // Re-read: closing an earlier card may have closed this one (a ring about it) already, with its own outcome.
                if (_cards[listed.Id] is not { State: CardState.Open } card)
                {
                    continue;
                }
                var now = _time.GetUtcNow();
                Publish(new CardChangedEvent { Seq = _seq + 1, At = now, Card = card with { State = CardState.Closed, Outcome = outcome, ClosedBy = closedBy, ClosedAt = now, Answering = null } });
            }
        }
    }

    /// <summary>Told, with the subject, each time <see cref="CloseCardsAbout"/> ran (a flight's thing is done: the start-cause card drops its lines).</summary>
    public event Action<string>? CardsAboutClosed;
}
