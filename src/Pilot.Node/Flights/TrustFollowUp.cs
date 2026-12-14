using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// What follows a Trust press (PIL191): once setup's trust fix answered ok and the folder reads trusted, the node starts every start the cause card
/// lists, each through its own Start again choice as the node by the same command path <see cref="NodePress"/> uses, so each start's guards still
/// apply. Where only the trust window opened, the card says so and the starts wait; <see cref="LookAsync"/>, run at <see cref="NodePress"/>'s
/// existing look, starts them once the folder reads trusted, never before. The watchtower's card follows with its restart.
/// </summary>
public sealed class TrustFollowUp(LegCommander legs, Func<CommandRequest, CancellationToken, Task<CommandResult>> run, Func<string, string?> trusted)
{
    /// <summary>The Trust of a cause card was answered ok for <paramref name="folder"/>: start now, or wait for the window.</summary>
    public async Task AfterTrustAsync(string folder, CancellationToken cancellationToken)
    {
        if (trusted(folder) is null)
        {
            legs.NoteWindowOpen(folder, true);
            return;
        }
        await StartAsync(folder, cancellationToken);
    }

    /// <summary>The watchtower card's Trust was answered ok: its restart follows once its folder reads trusted (its own retry covers the window).</summary>
    public async Task AfterWatchtowerTrustAsync(string folder, CancellationToken cancellationToken)
    {
        if (trusted(folder) is not null)
        {
            await run(new CommandRequest { Verb = Verbs.RestartWatchtower, Target = Verbs.WatchtowerTarget, Args = ["trusted from its card"], Who = NodePress.Who }, cancellationToken);
        }
    }

    /// <summary>One look: starts the blocked starts of each folder whose window was opened and that reads trusted now.</summary>
    public async Task LookAsync(CancellationToken cancellationToken)
    {
        foreach (var folder in legs.FoldersAwaitingTrust())
        {
            if (trusted(folder) is not null)
            {
                await StartAsync(folder, cancellationToken);
            }
        }
    }

    private async Task StartAsync(string folder, CancellationToken cancellationToken)
    {
        foreach (var again in legs.TakeBlockedStarts(folder))
        {
            // A refusal (the start is under way already, the flight moved on) leaves that line as it is; the card keeps its own choice.
            await run(new CommandRequest { Verb = again.Verb, Target = again.Target, Args = again.Args, Who = NodePress.Who }, cancellationToken);
        }
    }
}
