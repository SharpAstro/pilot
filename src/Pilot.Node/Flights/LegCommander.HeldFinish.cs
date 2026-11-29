using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>A finish that only GitHub's pause refused, held for the node to run (pilot #1414).</summary>
public sealed partial class LegCommander
{
    /// <summary>
    /// A <c>finish-leg done</c> from the leg's own worker or ticker that was refused only by GitHub's pause, on a leg still flying, is
    /// recorded on the leg (<see cref="LegRow.HeldFinish"/>) and answered ok in <see cref="StartGate"/>'s held shape: the leg watch runs the
    /// same finish once the pause is over, so the worker has nothing to schedule. Null (the refusal stands) for any other caller or leg.
    /// </summary>
    private string? HoldFinish(CommandRequest command, DateTimeOffset? resetAt)
    {
        if (command.Verb != Verbs.FinishLeg || (command.Args ?? []).FirstOrDefault() != "done")
        {
            return null;
        }
        FlightRow flight;
        LegRow leg;
        try
        {
            (flight, leg) = LegOf(command.Target);
        }
        catch (FlightException)
        {
            return null;
        }
        var ticker = leg.TickerJob is not null && string.Equals(command.Who, TickerName(flight, leg), StringComparison.Ordinal);
        if (leg.State != LegState.Flying || !(string.Equals(command.Who, leg.Worker, StringComparison.Ordinal) || ticker))
        {
            return null;
        }
        var now = time.GetUtcNow();
        var until = resetAt is { } reset && reset > now ? reset : GhBudget.HeldUntil() is { } budget ? budget : now + GhBudget.UnknownReset;
        var report = string.Join(' ', (command.Args ?? []).Skip(1)).Trim();
        state.PutLeg(leg with { HeldFinish = new HeldFinish { By = command.Who, Report = report, Since = now, Until = until } });
        var minutes = Math.Max(1, (int)Math.Ceiling((until - now).TotalMinutes));
        return string.Create(CultureInfo.InvariantCulture,
            $"held until {until.UtcDateTime:yyyy-MM-dd HH:mm}Z (in {minutes} min): GitHub refuses the node, so the node runs this same finish itself then and tells you only if it is refused; schedule nothing and end your turn");
    }
}
