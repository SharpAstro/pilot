using System.Globalization;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class FlightCommander
{
    [GeneratedRegex(@"github\.com[:/]([^/\s]+)/([^/\s]+?)(?:\.git)?/?\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex GitHubRemote();

    // A review point's key in a follow-up's words (R1.6, or TIA2580:R1.6).
    [GeneratedRegex(@"(?<![\w.])R\d+\.\d+\b", RegexOptions.CultureInvariant)]
    private static partial Regex PointKey();

    // The follow-ups being filed now, by flight, repo and point (or title): a second call while the first waits on GitHub is answered, not filed (pilot #1507).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _filingFollowUps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The review point a follow-up is for: the key given with <c>--point</c> (its flight's prefix left off), else the one point key its title and body name,
    /// else null (none, or several).
    /// </summary>
    internal static string? PointOf(string? given, string title, string text)
    {
        if (given is { Length: > 0 })
        {
            var key = given.Trim();
            return key[(key.LastIndexOf(':') + 1)..].ToUpperInvariant();
        }
        var named = PointKey().Matches($"{title}\n{text}").Select(m => m.Value.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToList();
        return named is [var only] ? only : null;
    }

    /// <summary>The heading of the PR body's list of the follow-ups a flight recorded in other repos (PIL1340).</summary>
    internal const string FollowUpsHeading = "### Follow-ups in other repos";

    /// <summary>
    /// <c>flight-follow-up flight/&lt;code&gt; &lt;repo&gt; &lt;title&gt; &lt;body&gt; [--package]</c> (PIL1340): opens an issue in a sibling repo for a finding this flight
    /// cannot do itself, records it on the flight as soon as it exists, and brings an open PR's body up to date. The same repo and title again files nothing.
    /// </summary>
    private async Task<string> FollowUpAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var flight = Find(command.Target);
        if (flight.State == FlightState.Landed)
        {
            throw new FlightException($"{flight.Code} has landed: a follow-up is recorded while a flight flies, so file it as an issue of its own and fly that");
        }
        if (github is null)
        {
            throw new FlightException("this node has no GitHub to open an issue with");
        }
        var named = command.Args.ElementAtOrDefault(0)?.Trim() ?? "";
        var title = command.Args.ElementAtOrDefault(1)?.Trim() ?? "";
        var text = command.Args.ElementAtOrDefault(2) ?? "";
        var rest = command.Args.Skip(3).ToList();
        var package = rest.Contains(Verbs.PackageFlag, StringComparer.Ordinal);
        var at = rest.IndexOf(Verbs.PointFlag);
        var point = PointOf(at >= 0 && at + 1 < rest.Count ? rest[at + 1] : null, title, text);
        var issueAt = rest.IndexOf(Verbs.IssueFlag);
        int? existing = null;
        if (issueAt >= 0)
        {
            existing = issueAt + 1 < rest.Count && int.TryParse(rest[issueAt + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var given) && given > 0
                ? given
                : throw new FlightException($"{Verbs.IssueFlag} needs the number of an issue that exists in {(named.Length > 0 ? named : "the repo")}");
        }
        if (named.Length == 0 || (title.Length == 0 && existing is null))
        {
            throw new FlightException("a follow-up needs the repo (owner/name) and a title");
        }

        // The flight's own repo is known by its GitHub name (its origin) and by its folder, and both are refused.
        var origin = await GitHubNameOfAsync(flight.RepoPath, cancellationToken);
        var name = named[(named.LastIndexOf('/') + 1)..];
        var repo = named.Contains('/') ? named : origin is { } own ? $"{own[..own.IndexOf('/')]}/{named}" : throw new FlightException($"name the repo as owner/name, not {named}");
        if (string.Equals(repo, origin, StringComparison.OrdinalIgnoreCase) || string.Equals(name, flight.Repo, StringComparison.OrdinalIgnoreCase))
        {
            throw new FlightException($"{repo} is {flight.Code}'s own repo: a same-repo finding is done in the flight itself (a leg, or a fix on its PR), never filed as a follow-up");
        }

        if (existing is { } tied)
        {
            return await TieIssueAsync(command, flight, repo, tied, title, point, package, cancellationToken);
        }

        // The same title, or the same review point under another title (pilot #1507: two sessions filed TIA2580's R1.6 in Node.Lib as #6 and #7, two minutes apart).
        var already = flight.RepoFollowUps.FirstOrDefault(f => string.Equals(f.Repo, repo, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(f.Title, title, StringComparison.Ordinal) || (point is not null && string.Equals(f.Point, point, StringComparison.OrdinalIgnoreCase))));
        if (already is not null)
        {
            var notTaken = package && !already.Package && already.NoFlight is null
                ? $"; {Verbs.PackageFlag} was not taken, as that record is not a package follow-up: the earlier record stays as it is (its flight is made when {flight.Code} lands), so name {already.Repo}#{already.Issue.ToString(CultureInfo.InvariantCulture)} in your report instead of filing it again"
                : "";
            // Another row of the repo already holding the point is that point's record: the point is never given to a second row.
            var holder = point is null ? null : flight.RepoFollowUps.FirstOrDefault(f => string.Equals(f.Repo, repo, StringComparison.OrdinalIgnoreCase)
                && string.Equals(f.Point, point, StringComparison.OrdinalIgnoreCase));
            if (point is not null && holder is null && !string.Equals(already.Point, point, StringComparison.OrdinalIgnoreCase))
            {
                return await GivePointAsync(flight, already, point, cancellationToken) + notTaken + NeverFlownSaid(already, flight.Code, package);
            }
            return $"{flight.Code} already recorded {(holder ?? already).Repo}#{(holder ?? already).Issue.ToString(CultureInfo.InvariantCulture)} for this: nothing filed{notTaken}{NeverFlownSaid(holder ?? already, flight.Code, package)}";
        }

        // One filing at a time per point (or title): the record is written only once GitHub has made the issue, so a second call meanwhile would pass the check above.
        var filing = $"{flight.Code}|{repo}|{point ?? title}";
        if (!_filingFollowUps.TryAdd(filing, 0))
        {
            return $"{flight.Code} is filing this follow-up in {repo} right now: nothing filed again";
        }
        IssueInfo issue;
        CrossRepoFollowUp row;
        FlightRow recorded;
        try
        {
            var path = RepoCatalog.Locate(github, Repos, flight.RepoPath, repo)
                ?? throw new FlightException($"{repo} is not cloned on this machine (looked {RepoCatalog.LookedIn(flight.RepoPath, Repos)}): clone it under a repo root, or name another repo, so the issue is opened from it");
            var ours = origin ?? flight.Repo;
            var pr = flight.PullRequest is { } n ? $", its PR {ours}#{n.ToString(CultureInfo.InvariantCulture)}" : "";
            var about = point is null ? "" : $" Review point {ReviewFollowUp.KeyOf(flight.Code)}:{point}.";
            // A repo without a PILOT.md does not fly (pilot #2089): its follow-up is a plain issue, with no label and no flight. Asked before the issue is opened.
            var never = await OffLockAsync(() => PilotMd.WhyNotAsync(planes, path, cancellationToken));
            var body = $"Follow-up of flight {flight.Code} ({ours}#{flight.Issue.ToString(CultureInfo.InvariantCulture)}{pr}), which cannot make this change in its own repo{(package ? " and needs it as a published package" : "")}.{about}\n\n{text}".TrimEnd();
            issue = never is null
                ? await github.CreateIssueWithLabelsAsync(path, title, body, [DeferredRoutes.FrameworkLabel], cancellationToken)
                : await github.CreateIssueAsync(path, title, body, cancellationToken);

            // Recorded as soon as the issue exists, so a failure after it never opens it twice.
            row = new CrossRepoFollowUp { Repo = repo, Issue = issue.Number, Title = title, Package = package, At = time.GetUtcNow(), Point = point, NoFlight = never };
            recorded = state.UpdateFlight(flight.Code, f => f with { RepoFollowUps = [.. f.RepoFollowUps, row] }) ?? flight with { RepoFollowUps = [.. flight.RepoFollowUps, row] };
        }
        finally
        {
            _filingFollowUps.TryRemove(filing, out _);
        }
        await RefreshFollowUpsInPrAsync(recorded, cancellationToken);
        var said = $"{flight.Code} recorded {repo}#{issue.Number.ToString(CultureInfo.InvariantCulture)}";
        return await FinishFollowUpAsync(command, flight, recorded, row, said, package, cancellationToken);
    }

    // The tail both a new issue and a tied one share: with --package the follow-up's flight is made now and this flight waits for it (PIL1552).
    private async Task<string> FinishFollowUpAsync(CommandRequest command, FlightRow flight, FlightRow recorded, CrossRepoFollowUp row, string said, bool package, CancellationToken cancellationToken)
    {
        if (row.NoFlight is not null)
        {
            return said + NeverFlownSaid(row, flight.Code, package);
        }
        if (!package)
        {
            return said;
        }
        // Needed as a package (PIL1552): its flight is made now and this flight waits for it. A failure is on the row and stderr, never a refusal.
        try
        {
            await EnsureFollowUpFlightsLockedAsync(recorded, cancellationToken);
        }
        catch (Exception ex) when (ex is FlightException or IOException or InvalidOperationException or HttpRequestException)
        {
            await Error.WriteLineAsync($"follow-up: {flight.Code}'s {row.Repo}#{row.Issue.ToString(CultureInfo.InvariantCulture)} has no flight yet: {ex.Message}");
        }
        // A leg-failed card already open for this flight gets the hold for it added (PIL1552).
        LegCommander.OfferHoldOnOpenFailedCards(state, Find(command.Target));
        var now = Find(command.Target).RepoFollowUps.FirstOrDefault(f => Same(f, row));
        // A peer that holds the repo refused it for having no PILOT.md.
        if (now is { NoFlight: not null })
        {
            return said + NeverFlownSaid(now, flight.Code, package);
        }
        return now is { Flight: { } madeButNot, Problem.Length: > 0 }
            ? $"{said}; flight {madeButNot} on {now.Node} was made for it but {flight.Code} is not connected to it ({now.Problem}), the next sweep tries again"
            : now?.Flight is { } made
            ? $"{said}; flight {made} on {now.Node} was made for it and {flight.Code} waits for it"
            : $"{said}; its flight is not made yet ({now?.Problem ?? "not tried"}), the next sweep tries again";
    }

    /// <summary>What the answer adds for a follow-up no flight will make (pilot #2089); with --package, what the worker does instead of waiting. Empty otherwise.</summary>
    private static string NeverFlownSaid(CrossRepoFollowUp row, string code, bool package) =>
        row.NoFlight is not { } why ? ""
        : $"; it is a plain issue and no flight will make this change, as {why}"
            + (package ? $". {code} does not wait for it: finish what this repo can do, or report blocked" : "");

    /// <summary>
    /// <c>--issue</c> (PIL1783, pilot #1783 cause 3): an issue that already exists in <paramref name="repo"/> is recorded on the flight for its point and none is
    /// opened, so the merge links the point there instead of filing it again. The title is <paramref name="title"/>, else read from the issue at the clone the lookup finds.
    /// </summary>
    private async Task<string> TieIssueAsync(CommandRequest command, FlightRow flight, string repo, int number, string title, string? point, bool package, CancellationToken cancellationToken)
    {
        var numberText = number.ToString(CultureInfo.InvariantCulture);
        var byPoint = point is null ? null : flight.RepoFollowUps.FirstOrDefault(f => string.Equals(f.Repo, repo, StringComparison.OrdinalIgnoreCase)
            && string.Equals(f.Point, point, StringComparison.OrdinalIgnoreCase));
        var already = byPoint ?? flight.RepoFollowUps.FirstOrDefault(f => string.Equals(f.Repo, repo, StringComparison.OrdinalIgnoreCase) && f.Issue == number);
        if (already is not null)
        {
            // pilot #1963: a tie on an issue recorded with no point gives it the point, so the merge links it there.
            if (byPoint is null && point is not null)
            {
                return await GivePointAsync(flight, already, point, cancellationToken) + NeverFlownSaid(already, flight.Code, package);
            }
            return $"{flight.Code} already recorded {already.Repo}#{already.Issue.ToString(CultureInfo.InvariantCulture)} for this: nothing recorded{NeverFlownSaid(already, flight.Code, package)}";
        }
        var filing = $"{flight.Code}|{repo}|{point ?? $"#{numberText}"}";
        if (!_filingFollowUps.TryAdd(filing, 0))
        {
            return $"{flight.Code} is recording this follow-up in {repo} right now: nothing recorded again";
        }
        CrossRepoFollowUp row;
        FlightRow recorded;
        try
        {
            var path = github is null ? null : RepoCatalog.Locate(github, Repos, flight.RepoPath, repo);
            // Asked where there is a clone to ask (pilot #2089), before anything is recorded; with none the row is recorded as before.
            var never = path is null ? null : await OffLockAsync(() => PilotMd.WhyNotAsync(planes, path, cancellationToken));
            if (title.Length == 0)
            {
                var titleGithub = github ?? throw new FlightException($"this node reads no GitHub, so issue #{numberText}'s title cannot be read: give --title");
                var clone = path
                    ?? throw new FlightException($"{repo} is not cloned on this machine (looked {RepoCatalog.LookedIn(flight.RepoPath, Repos)}), so issue #{numberText}'s title cannot be read: give --title");
                title = (await titleGithub.IssueTitleAsync(clone, number, cancellationToken))?.Trim() ?? "";
                if (title.Length == 0)
                {
                    throw new FlightException($"{repo}#{numberText} has no title to read: give --title");
                }
            }
            row = new CrossRepoFollowUp { Repo = repo, Issue = number, Title = title, Package = package, At = time.GetUtcNow(), Point = point, NoFlight = never };
            recorded = state.UpdateFlight(flight.Code, f => f with { RepoFollowUps = [.. f.RepoFollowUps, row] }) ?? flight with { RepoFollowUps = [.. flight.RepoFollowUps, row] };
        }
        finally
        {
            _filingFollowUps.TryRemove(filing, out _);
        }
        await RefreshFollowUpsInPrAsync(recorded, cancellationToken);
        return await FinishFollowUpAsync(command, flight, recorded, row, $"{flight.Code} recorded {repo}#{numberText} (no issue opened)", package, cancellationToken);
    }

    /// <summary>
    /// A row recorded with no point takes <paramref name="point"/> (pilot #1963); a row holding another point is left as it is and the answer says which
    /// point holds the issue and how to link this one (naming the issue in its answer, which <c>DeferredRoutes.FiledAs</c> reads). Never a second row for one issue.
    /// </summary>
    private async Task<string> GivePointAsync(FlightRow flight, CrossRepoFollowUp row, string point, CancellationToken cancellationToken)
    {
        var issue = $"{row.Repo}#{row.Issue.ToString(CultureInfo.InvariantCulture)}";
        if (row.Point is { Length: > 0 } holds)
        {
            return $"{flight.Code} already recorded {issue} for point {holds}: nothing recorded for {point}; name {issue} in {point}'s answer and the merge links it there";
        }
        var recorded = state.UpdateFlight(flight.Code, f => f with
        {
            RepoFollowUps = [.. f.RepoFollowUps.Select(r => Same(r, row) && r.Point is not { Length: > 0 } ? r with { Point = point } : r)],
        }) ?? flight with { RepoFollowUps = [.. flight.RepoFollowUps.Select(r => Same(r, row) ? r with { Point = point } : r)] };
        await RefreshFollowUpsInPrAsync(recorded, cancellationToken);
        return $"{flight.Code} recorded point {point} on {issue} (no issue opened)";
    }

    /// <summary>The flight's own repo as <c>owner/name</c> from its origin; null where it has none or it is not on GitHub.</summary>
    private async Task<string?> GitHubNameOfAsync(string repoPath, CancellationToken cancellationToken)
    {
        var run = await planes.Git.RunAsync(["remote", "get-url", "origin"], repoPath, cancellationToken);
        return run.Ok && GitHubRemote().Match(run.Output.Trim()) is { Success: true } m ? $"{m.Groups[1].Value}/{m.Groups[2].Value}" : null;
    }

    /// <summary>An open PR's body lists a follow-up recorded after it opened; GitHub's refusal is said on stderr and never refuses the record.</summary>
    private async Task RefreshFollowUpsInPrAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        if (flight.PullRequest is not { } number || github is null)
        {
            return;
        }
        try
        {
            if (await github.PullRequestBodyAsync(flight.RepoPath, number, cancellationToken) is { Length: > 0 } body && PrBodyWithFollowUps(body, flight.RepoFollowUps) is { } next)
            {
                await github.EditPullRequestBodyAsync(flight.RepoPath, number, next, cancellationToken);
            }
        }
        catch (FlightException ex)
        {
            await Error.WriteLineAsync($"follow-up: {flight.Code}'s PR #{number.ToString(CultureInfo.InvariantCulture)} body was not given the follow-up: {ex.Message}");
        }
    }

    /// <summary>The section of a PR body that lists <paramref name="followUps"/> (heading and one line each); empty for none.</summary>
    internal static string PrFollowUpsSection(IReadOnlyList<CrossRepoFollowUp> followUps) =>
        followUps.Count == 0 ? "" : $"{FollowUpsHeading}\n{string.Concat(followUps.Select(f => $"- {f.Line()}\n"))}";

    /// <summary>
    /// The body with its follow-ups section as <paramref name="followUps"/> reads now (added at the end when there is none, its list of
    /// lines replaced when there is); null when nothing differs. Every other line, a person's own included, is kept.
    /// </summary>
    internal static string? PrBodyWithFollowUps(string body, IReadOnlyList<CrossRepoFollowUp> followUps)
    {
        if (followUps.Count == 0)
        {
            return null;
        }
        var section = PrFollowUpsSection(followUps);
        var plain = body.Replace("\r\n", "\n");
        var lines = plain.Split('\n').ToList();
        var at = lines.FindIndex(l => l.TrimEnd() == FollowUpsHeading);
        if (at < 0)
        {
            return $"{plain.TrimEnd()}\n\n{section}";
        }
        var end = at + 1;
        while (end < lines.Count && lines[end].StartsWith("- ", StringComparison.Ordinal))
        {
            end++;
        }
        lines.RemoveRange(at, end - at);
        lines.InsertRange(at, section.TrimEnd('\n').Split('\n'));
        var next = string.Join('\n', lines);
        return next == plain ? null : next;
    }
}
