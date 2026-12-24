using Microsoft.Extensions.Hosting;

namespace Pilot.Node;

/// <summary>
/// Records the commands the node's stop cuts off (#2126): those answered "still running" or queued behind a lock have no request left
/// to say it. It starts with the stop itself, so the grace runs beside the other services' stopping, and the stop waits for it before the journal closes.
/// </summary>
internal sealed class CutOffCommands(RunningCommands running, NodeState state, IHostApplicationLifetime lifetime) : IHostedService
{
    private readonly CancellationTokenSource _outOfTime = new();
    private Task _recording = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lifetime.ApplicationStopping.Register(() => _recording = running.CutOffRemainingAsync(state, _outOfTime.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        using var overdue = cancellationToken.Register(_outOfTime.Cancel);
        await _recording;
    }
}
