using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>What a move for a reboot carries and learns (#916): the flight's reboot files, the bound, and whether the receiver took the files.</summary>
public sealed class RebootMove
{
    /// <summary>The flight's reboot files, each cut as <see cref="RebootPrep.MaxBriefText"/> cuts a brief.</summary>
    public IReadOnlyList<RebootFileText> Files { get; init; } = [];

    /// <summary>How long the whole move has: a peer silent past it is a move whose outcome is not known.</summary>
    public TimeSpan Bound { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Null while the receiver is believed to hold the files; else why the sender keeps its own copies.</summary>
    public string? FilesNote { get; private set; }

    internal void FilesWere(string? note) => FilesNote = note;
}

/// <summary>What a reboot made of one flight in the air: moved to a node, or stays with why. Unknown: it is not known whether the other node took it.</summary>
public sealed record RebootMoveOutcome(string Flight, string? MovedTo, string? Stays, bool Unknown = false, string? FilesNote = null);

public sealed partial class LegCommander
{
    /// <summary>
    /// Moves the flight <paramref name="code"/> for a reboot made ready, through <see cref="MoveAsync"/>: to any willing node (also one on this node's account),
    /// with <paramref name="reboot"/>'s files. A flight that cannot move says why and stays: no failure on the flight, no card, nothing tried again.
    /// </summary>
    public async Task<RebootMoveOutcome> RebootMoveAsync(string code, RebootMove reboot, CancellationToken cancellationToken)
    {
        try
        {
            var (moved, failure) = await MoveAsync(code, cancellationToken, reboot: reboot);
            if (moved is not null)
            {
                var to = state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase))?.MovedTo?.To ?? "another node";
                return new RebootMoveOutcome(code, to, null, FilesNote: reboot.FilesNote);
            }
            var unknown = state.Flights().Any(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase) && f.MoveUnknown is not null);
            return new RebootMoveOutcome(code, null, failure ?? $"{code} did not move", unknown);
        }
        catch (FlightException ex)
        {
            return new RebootMoveOutcome(code, null, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RebootMoveOutcome(code, null, $"{code} did not move within {reboot.Bound.TotalMinutes:0} minutes: the other node did not answer in time");
        }
    }
}
