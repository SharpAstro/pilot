using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A plan-leg sent as a named sender, for the tests whose answer turns on who planned the leg (PIL1493: the person owes no leg-cap
/// card, the flight's planner does). One request shape for every test base that holds a <see cref="LegCommander"/>.
/// </summary>
internal static class LegPlanning
{
    /// <summary>The planner session the node names for <paramref name="flight"/> on the tests' machine, DU1: <c>du1-tia1-plan</c>.</summary>
    internal static string PlannerOf(string flight) => $"du1-{flight.ToLowerInvariant()}-plan";

    /// <summary>Plans leg <paramref name="name"/> on <paramref name="flight"/> as <paramref name="who"/>, and expects it planned.</summary>
    internal static async Task PlanAs(this LegCommander legs, string who, string flight, string name) =>
        (await legs.RunAsync(new CommandRequest
        {
            Verb = Verbs.PlanLeg, Target = Verbs.FlightTarget(flight), Who = who,
            Args = [$"name={name}", $"goal=Do the {name} part", "done-when=Its tests pass"],
        }, TestContext.Current.CancellationToken)).Ok.ShouldBeTrue();
}
