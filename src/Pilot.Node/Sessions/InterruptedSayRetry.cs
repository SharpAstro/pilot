using Microsoft.Extensions.Hosting;

namespace Pilot.Node.Sessions;

/// <summary>
/// Once the tracker has made its first poll, the node retries each say the previous node's stop cut (a ledger resume mark with no
/// process behind it), once (PIL1543). A stop during it leaves the marks for the next node.
/// </summary>
public sealed class InterruptedSayRetry(SessionMessenger messenger, SessionTracker tracker) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await tracker.FirstPoll.WaitAsync(stoppingToken);
            await messenger.RetryInterruptedAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
