using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Keeps the fleet summary current while a client is attached to the node's feed. When what the summary reads has changed since the kept
/// row was made, it waits for <see cref="Quiet"/> without a further change, and asks at most once per <see cref="MinGap"/>. It asks the
/// one-off no-tools call of the summary model and reads nothing of the watchtower: a summary ask kept in the watchtower's long-lived
/// context was 96% of what it read (400 asks of a median 18k to 19k characters in 26 h on SE1, 36 compactions, one every 43 minutes; #1412).
/// It asks nothing with no client attached, nor while a usage hold is open (<see cref="Held"/>). A failed ask is said on the kept row
/// (<see cref="SummaryRow.NotFollowing"/>) until the next made summary replaces it. <c>pilot summarise</c> and the GUI's Refresh are not
/// held to any of this: they ask at once.
/// </summary>
public sealed class SummaryFollower(NodeState state, Summaries summaries, TimeProvider time) : BackgroundService
{
    /// <summary>How long what the summary reads must hold still before it is asked again.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(30);

    /// <summary>The least time between two asks.</summary>
    public static readonly TimeSpan MinGap = TimeSpan.FromMinutes(3);

    /// <summary>How often it looks at the node for a change: a timer on the node's clock, never a spin.</summary>
    public static readonly TimeSpan Look = TimeSpan.FromSeconds(5);

    /// <summary>The bounds past which work is stale (#736); the defaults unless the node wires its settings.</summary>
    public Func<StaleBounds> Bounds { get; set; } = () => new StaleBounds();

    /// <summary>Where this says what it would have said on stderr: the node's log; nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>Whether a usage hold is open (sessions cannot take turns, or an account limit is on); nothing is asked while it is.</summary>
    public Func<bool> Held { get; set; } = () => false;

    private bool _cleared;
    private long _seenSeq = -1;
    private string? _seenFingerprint;
    private DateTimeOffset _changedAt;
    private DateTimeOffset? _lastAsk;

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Look, time, stopping);
                await LookAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>
    /// One look that outlives anything the step throws (a card check, the model, a state call): the follower runs for the node's
    /// whole lifetime, and a throw that ended it would stop the host, or silently stop the following while the card still says it
    /// follows. The failure goes to the log and the next look goes on.
    /// </summary>
    public async Task LookAsync(CancellationToken cancellationToken)
    {
        try
        {
            await StepAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await Error.WriteLineAsync($"summary follower: one look failed, looking again: {ex.Message}");
        }
    }

    /// <summary>One look at the node: notes a change, and makes the summary by the one-off call when the change has been quiet long enough and the last ask is far enough back.</summary>
    public async Task StepAsync(CancellationToken cancellationToken)
    {
        // Nobody is looking: nothing is asked, and a change made now starts its quiet spell when someone attaches.
        if (state.ClientsAttached == 0)
        {
            _seenSeq = -1;
            return;
        }

        // An older node said on the kept rows that the watchtower is down; this one never asks it, so the notice is cleared at the first look.
        if (!_cleared)
        {
            _cleared = true;
            foreach (var row in state.Summaries().Where(r => r.NotFollowing is { } said && said.StartsWith(OldNotice, StringComparison.Ordinal)).ToList())
            {
                state.PutSummary(row with { NotFollowing = null });
            }
        }

        var now = time.GetUtcNow();
        // The node's number moves with every change it makes; only then is the fingerprint worth taking.
        if (state.Seq != _seenSeq)
        {
            _seenSeq = state.Seq;
            var fingerprint = SummaryRecords.Fingerprint(state, Bounds());
            if (fingerprint != _seenFingerprint)
            {
                _seenFingerprint = fingerprint;
                _changedAt = now;
            }
        }

        var kept = state.Summaries().Any(s => s.Scope == SummaryRow.FleetScope);
        // Nothing in play and nothing kept: there is no summary to keep current, and none is made for the empty node.
        if (_seenFingerprint is null || _seenFingerprint == summaries.FleetMadeFrom || _seenFingerprint.Length == 0 && !kept)
        {
            return;
        }
        if (now - _changedAt < Quiet || Held())
        {
            return;
        }
        if (_lastAsk is { } last && now - last < MinGap || summaries.IsMaking(SummaryRow.FleetScope))
        {
            return;
        }

        _lastAsk = now;
        // A failed ask is said on the kept fleet row (nothing when there is none); the next ask comes after the gap, and a made row
        // carries no notice, so it clears it.
        var (_, error) = await summaries.MakeAsync(SummaryRow.FleetScope, cancellationToken);
        if (error is not null)
        {
            await Error.WriteLineAsync($"summary follower: the summary call did not make one: {error}");
            if (state.Summaries().FirstOrDefault(s => s.Scope == SummaryRow.FleetScope) is { } fleet)
            {
                state.PutSummary(fleet with { NotFollowing = $"the summary call failed: {(error.StartsWith(Summaries.FailurePrefix, StringComparison.Ordinal) ? error[Summaries.FailurePrefix.Length..] : error)}" });
            }
        }
    }

    private const string OldNotice = "the watchtower is down";
}
