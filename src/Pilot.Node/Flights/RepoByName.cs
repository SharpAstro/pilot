using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A repo a verb names by what <c>pilot repos</c> lists: its folder name or its GitHub <c>owner/name</c>. A session outside every repo
/// (the watchtower) has no checkout to resolve a path against, so create-issue and create-flight take a name and the node, which knows
/// its own repos, finds the checkout. A rooted path stays a path (<see cref="Planes.MainCheckoutAsync"/>), here and over the LAN.
/// </summary>
internal static class RepoByName
{
    /// <summary>
    /// The checkout the target's repo part names: the catalog's repo of that name or owner/name when <paramref name="given"/> is not a
    /// rooted path, else <paramref name="given"/> unchanged (the caller resolves a path as before). A name that no repo has is refused
    /// naming the repos the node knows.
    /// </summary>
    public static string PathOf(string given, RepoCatalog? catalog)
    {
        given = given.Trim();
        if (Path.IsPathRooted(given))
        {
            return given;
        }
        var repos = catalog?.Repos() ?? [];
        return Find(repos, given)?.Path ?? throw new FlightException(Unknown(given, repos));
    }

    /// <summary>The repo among <paramref name="repos"/> whose folder name or GitHub owner/name is <paramref name="name"/> (any case), else null.</summary>
    public static RepoInfo? Find(IReadOnlyList<RepoInfo> repos, string name)
    {
        var byName = repos.Where(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (byName.Length > 1)
        {
            // Two clones of one folder name (under two roots): picking the first would send an issue or a flight to the wrong one.
            var each = string.Join(", ", byName.Select(r => r.GitHub ?? r.Path));
            throw new FlightException($"{name} names {byName.Length} repos this node knows ({each}); name the one you mean by its owner/name");
        }
        return byName.FirstOrDefault()
            ?? repos.FirstOrDefault(r => r.GitHub is { } gitHub && string.Equals(gitHub, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The refusal for a name no repo has, naming the ones the node knows.</summary>
    public static string Unknown(string given, IReadOnlyList<RepoInfo> repos) =>
        $"{given} is no repo this node knows and no path to a checkout; the repos it knows are {(repos.Count == 0 ? "none" : string.Join(", ", repos.Select(r => r.Name)))}";
}
