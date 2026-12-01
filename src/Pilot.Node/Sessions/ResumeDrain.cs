using Microsoft.Extensions.Hosting;

namespace Pilot.Node.Sessions;

/// <summary>
/// The node's stop waits here for the say-resumes still in flight, so an update's handover does not cut a stop-and-resume of a
/// background session in half (PIL1543). It waits up to <see cref="Budget"/>, below the host's 30 s shutdown timeout.
/// </summary>
public sealed class ResumeDrain(SessionMessenger messenger) : IHostedService
{
    /// <summary>How long the stop waits for the resumes in flight.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => messenger.DrainResumesAsync(Budget, cancellationToken);
}
