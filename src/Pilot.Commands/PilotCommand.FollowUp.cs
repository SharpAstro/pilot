using System.CommandLine;
using Pilot.Contracts;

namespace Pilot.Commands;

public static partial class PilotCommand
{
    private sealed partial class BuildContext
    {
        /// <summary>
        /// <c>pilot follow-up &lt;owner/name&gt; --title --body [--package] [--flight code]</c> (PIL1340): opens an issue in another repo for what the flight
        /// cannot do in its own, and keeps it on the flight. From a flight's plane it finds the flight; elsewhere it takes --flight.
        /// </summary>
        internal Command FollowUpCommand()
        {
            var repo = Arg("repo", "The other repo, as owner/name; cloned beside the flight's own repo or under a repo root");
            var title = new Option<string?>("--title") { Description = "The issue's title (with --issue: optional, read from the issue when left out)" };
            var body = new Option<string?>("--body") { Description = "What to do there and why; the node adds the flight and its issue and PR (not used with --issue)" };
            var issue = new Option<int?>("--issue") { Description = "An issue that already exists in that repo: it is recorded on the flight (with --point) and no issue is opened" };
            var package = new Option<bool>("--package") { Description = "This flight waits for the other repo's release of the change as a package: that repo's flight is made now and this flight is connected to it, so it flies once the package is on nuget.org (else the other repo's flight is made when this one lands)" };
            var flight = new Option<string?>("--flight") { Description = "The flight's code; inside a plane, that plane's flight" };
            var point = new Option<string?>("--point") { Description = "The key of the review point this is for (R1.6), when it is one: the point is filed once, and the merge links it here instead of filing it again" };
            return Action(new Command("follow-up", "Open an issue in another repo for a follow-up this flight cannot do itself, and list it on the flight, in status and in its PR. The flight's own repo is refused: a same-repo finding is done in the flight")
                {
                    Arguments = { repo },
                    Options = { title, body, issue, package, flight, point },
                },
                async (p, client, ct) =>
                {
                    var existing = p.GetValue(issue);
                    if (existing is null && (string.IsNullOrWhiteSpace(p.GetValue(title)) || string.IsNullOrWhiteSpace(p.GetValue(body))))
                    {
                        await error.WriteLineAsync("pilot: --title and --body are needed to open an issue; to tie one that already exists, give --issue <n>");
                        return 2;
                    }
                    if (existing is not null && FollowUpIssueWire.WireProblem(await client.GetNodeAsync(ct)) is { } old)
                    {
                        await error.WriteLineAsync($"pilot: {old}");
                        return 2;
                    }
                    if (existing is not null && !string.IsNullOrWhiteSpace(p.GetValue(body)))
                    {
                        await error.WriteLineAsync("pilot: --body is not used with --issue (the issue already has its text); it is ignored");
                    }
                    var (target, sender) = p.GetValue(flight) is { } named
                        ? (Verbs.FlightTarget(named), who)
                        : FlightHere(await SnapshotAsync(client, ct), cwd, who);
                    string[] args = [p.GetRequiredValue(repo), p.GetValue(title) ?? "", p.GetValue(body) ?? "", .. p.GetValue(package) ? new[] { Verbs.PackageFlag } : [],
                        .. p.GetValue(point) is { Length: > 0 } key ? new[] { Verbs.PointFlag, key } : [],
                        .. existing is { } number ? new[] { Verbs.IssueFlag, number.ToString(System.Globalization.CultureInfo.InvariantCulture) } : []];
                    return await Send(client, Verbs.FlightFollowUp, target, args, sender, ct);
                });
        }
    }
}
