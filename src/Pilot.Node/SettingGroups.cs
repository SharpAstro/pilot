using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// The groups of the node's settings (PIL1896), in the order every client shows them. A setting names its group where it is described
/// (<c>NodeSettingsCommands.BuildRows</c>, a required argument), so a setting without one does not compile, and the answer is ordered by
/// group, then by the order of <see cref="NodeSettings.Keys"/> inside it.
/// </summary>
public static class SettingGroups
{
    public const string Machine = "machine";
    public const string Remote = "remote";
    public const string Usage = "usage";
    public const string Models = "models";
    public const string Flights = "flights";
    public const string Trackers = "trackers";
    public const string Jobs = "jobs";
    public const string Autopilot = "autopilot";
    public const string Stale = "stale";
    public const string CleanUp = "clean-up";
    public const string Cloud = "cloud";

    /// <summary>Every group, in order, with its title and a short hint of what it holds.</summary>
    public static IReadOnlyList<SettingGroup> All { get; } =
    [
        new(Machine, "This machine", "How this node is reached, updated and shown on this computer"),
        new(Remote, "Remote connections", "Reach this computer from another network"),
        new(Usage, "Usage limits", "How much of the account's 5-hour and 7-day windows the node may spend"),
        new(Models, "Models", "The model and effort each role of a session runs on"),
        new(Flights, "Flights and merging", "How flights are taken, reviewed and merged"),
        new(Trackers, "Trackers", "Where a bare number or a story is read from and written to"),
        new(Jobs, "Jobs", "How many builds and tests run at once, and what they may use"),
        new(Autopilot, "Autopilot and watchtower", "The standing goal of the watchtower and when its context is compacted"),
        new(Stale, "When something counts as stale", "How long a flight, PR, leg or card may wait before it is called stale"),
        new(CleanUp, "Clean-up", "What the node removes, and when, to keep disk space"),
        new(Cloud, "Cloud benches", "Whether a bench may run on an Azure VM, and which"),
    ];

    /// <summary>The place of <paramref name="group"/> in <see cref="All"/>; past the end for a name that is none.</summary>
    public static int Order(string? group)
    {
        for (var i = 0; i < All.Count; i++)
        {
            if (All[i].Key == group)
            {
                return i;
            }
        }
        return All.Count;
    }
}
