using Microsoft.Extensions.Hosting;

namespace Pilot.Node.Sessions;

/// <summary>
/// The node's stop waits here for the say-resumes still in flight, so an update's handover does not cut a stop-and-resume of a
/// background session in half (PIL1543). It waits until <see cref="Budget"/> after the
/// stop began, below the host's 30 s shutdown timeout: the web server's own stop, before this one, waits for the commands that run them.
/// </summary>
public sealed class ResumeDrain(SessionMessenger messenger, RunningCommands running) : IHostedService
{
    /// <summary>How long the stop waits for the resumes in flight (<see cref="RunningCommands.ResumeLimit"/>).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => messenger.DrainResumesAsync(running.ResumeLeft(), cancellationToken);
}
