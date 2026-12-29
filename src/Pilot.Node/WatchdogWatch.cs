using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// Looks on a timer whether the node's watchdog lives (#2240): after <see cref="Looks"/> looks in a row with none, one For you card says the node
/// stays down when it dies, and offers the setup row's fix. It closes the card once a watchdog lives or the logon entry is gone.
/// </summary>
public sealed class WatchdogWatch(NodeState state, NodeSetup setup, TimeProvider time, TextWriter error) : BackgroundService
{
    public const string Kind = "watchdog-missing";

    /// <summary>How many looks in a row with no watchdog raise the card: one can fall between a watchdog's end and the next one's start.</summary>
    public const int Looks = 2;

    public static readonly TimeSpan FirstAfter = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private int _missing;

    /// <summary>
    /// Only the machine's own node on Windows looks: not a local-only one, not one on another socket, and not one a test builds (which samples nothing of
    /// the machine).
    /// </summary>
    public static bool Applies(NodeOptions options, bool windows) =>
        windows && !options.LocalOnly && options.MachineSampling && WatchdogFinder.SamePath(options.SocketPath, NodeSocket.DefaultPath);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            await Task.Delay(FirstAfter, time, stopping);
            using var timer = new PeriodicTimer(Interval, time);
            do
            {
                try
                {
                    await Task.Run(Look, stopping);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
                {
                    await error.WriteLineAsync($"watchdog watch: failed, looking again next time: {ex.Message}");
                }
            }
            while (await timer.WaitForNextTickAsync(stopping));
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // The node is stopping.
        }
    }

    /// <summary>One look.</summary>
    internal void Look()
    {
        switch (setup.Watchdog())
        {
            case null:
                Close("the logon entry that starts a watchdog is gone");
                break;
            case { Presence: WatchdogPresence.Alive }:
                Close("a watchdog runs");
                break;
            case { Presence: WatchdogPresence.Unknown }:
                _missing = 0;
                break;
            default:
                if (++_missing >= Looks)
                {
                    Raise();
                }
                break;
        }
    }

    private void Close(string why)
    {
        _missing = 0;
        state.CloseCardsAbout(Verbs.NodeTarget, why, Kind);
    }

    private void Raise() => state.RaiseCard(CardBin.ForYou, Kind, Verbs.NodeTarget, "No watchdog: a node that dies stays down until the next logon",
        "No watchdog runs on this machine, though the node starts at logon. When the node dies, nothing starts it again until the next logon. The card closes once a watchdog runs.",
        [new CardChoice { Label = "Start the watchdog", Verb = Verbs.Setup, Target = Verbs.NodeTarget, Args = [NodeSetup.WatchdogKey] }]);
}
