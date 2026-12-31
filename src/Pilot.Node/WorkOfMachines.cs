using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>What another machine has this node go on with by itself, which ends when that machine may not command it any more (<see cref="NodeLan"/>).</summary>
public interface IWorkOfMachines
{
    /// <summary>Ends what the machine with the key <paramref name="machine"/> asked for, called <paramref name="name"/>: the ids of the jobs and of the schedules.</summary>
    (IReadOnlyList<string> Jobs, IReadOnlyList<string> Schedules) End(string machine, string name);

    /// <summary>Ends the jobs alone, for a machine that may not connect remotely any more and stays paired: their ids.</summary>
    /// <param name="why">What ended them, as their rows say it.</param>
    IReadOnlyList<string> EndJobs(string machine, string why);
}

/// <summary>The jobs that wait or run, kept ones among them, and the schedules.</summary>
/// <param name="jobs">Asked for when there is something to end, as the jobs need more of the node than its grants do.</param>
internal sealed class WorkOfMachines(Func<JobRunner> jobs, Func<StandingJobs> schedules) : IWorkOfMachines
{
    public (IReadOnlyList<string> Jobs, IReadOnlyList<string> Schedules) End(string machine, string name) => (jobs().CancelFrom(machine, $"the end of {name}'s grant"), schedules().StopFrom(machine));

    public IReadOnlyList<string> EndJobs(string machine, string why) => jobs().CancelFrom(machine, why);
}
