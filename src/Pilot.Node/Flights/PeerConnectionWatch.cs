namespace Pilot.Node.Flights;

/// <summary>
/// The node's watch on the flights held for a flight of another node (<see cref="Pilot.Contracts.FlightRow.PeerConnections"/>, #375): on a
/// cycle it asks each peer what it flies, drops each wait whose flight landed (or whose PR merged) so the flight flies, and keeps a flight
/// held, with the reason on the wait, while its node cannot be asked. It also sweeps connections to landed flights of this node (#590). See <see cref="FlightCommander.LookAtPeerConnectionsAsync"/>.
/// </summary>
public sealed class PeerConnectionWatch(FlightCommander flights, TimeProvider time) : BackgroundService
{
    /// <summary>Where this says what it would have said on stderr: the node's log (pilot #416), nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The <see cref="Interval"/> a node runs with. <see cref="Staleness.ReleaseGrace"/> is counted in it.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(60);

    /// <summary>How often the peers are asked while a flight waits on one.</summary>
    public TimeSpan Interval { get; init; } = DefaultInterval;

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            // Once at start: a row stuck on a landed flight (a restart between a land and its release) is released without a disconnect.
            await flights.ReleaseLandedConnectionsAsync(stopping);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            await Error.WriteLineAsync($"peer connection watch: releasing landed connections failed: {ex.Message}");
        }
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, time, stopping);
                try
                {
                    await flights.ReleaseLandedConnectionsAsync(stopping);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
                {
                    await Error.WriteLineAsync($"peer connection watch: releasing landed connections failed: {ex.Message}");
                }
                await flights.LookAtPeerConnectionsAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Outlive anything one look throws: a dead watch holds a flight for good, silently.
                await Error.WriteLineAsync($"peer connection watch: one look failed, looking again: {ex.Message}");
            }
        }
    }
}
