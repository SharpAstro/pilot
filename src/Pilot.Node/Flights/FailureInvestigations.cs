using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Where a failure was seen: the repo and PR it hit, the flight if there is one, and the head and place it failed at.
/// </summary>
/// <param name="Repo">The repo's folder name, or <c>owner/name</c> (its last part is kept).</param>
/// <param name="RepoPath">A checkout of the repo to ask GitHub through; the issue is filed there.</param>
/// <param name="Pr">The PR it hit; null for a leg check that ran before its flight had one.</param>
/// <param name="Flight">The flight whose PR or leg it hit; null for a hand PR.</param>
/// <param name="Head">The head or queue entry it failed at.</param>
/// <param name="Where">A <see cref="FailureWhere"/>.</param>
/// <param name="PrUrl">The PR's page, to link the issue's page from; may be null.</param>
public sealed record FailureSite(string Repo, string RepoPath, int? Pr, string? Flight, string Head, string Where, string? PrUrl = null)
{
    /// <summary>The repo by its folder name, the key a signature is kept under.</summary>
    public string Name => Repo[(Repo.LastIndexOfAny(['/', '\\']) + 1)..];
}

/// <summary>One failure of a test the PR does not touch, as a look found it: its investigation, and whether another PR or flight hit it before.</summary>
/// <param name="Test">The full name of the failed test; empty for an error with no test in it.</param>
/// <param name="Message">The assertion message, or the error line.</param>
/// <param name="Signature">What makes it the same failure as another (<see cref="FailureSignature"/>).</param>
/// <param name="Investigation">The code of the flight made to find its cause; empty when none could be made.</param>
/// <param name="Issue">The issue that carries the investigation.</param>
/// <param name="RunId">The run it was read from; 0 for a leg check.</param>
/// <param name="Others">Whether a PR or flight other than this site's has hit the same signature before this look.</param>
public sealed record FailureFinding(string Test, string Message, string Signature, string Investigation, int Issue, long RunId, bool Others)
{
    /// <summary>
    /// The investigation is over, but this failure may lack its fix (an older run, a leg check): it joined as a comment, with no new flight,
    /// and no alert is to open on it (not a stored record).
    /// </summary>
    public bool Over { get; init; }
}

/// <summary>
/// What one look into a failure found. <see cref="Read"/> is false when no failure could be read (no failed run, a build the PR broke,
/// the changed files unreadable). With it, <see cref="Untouched"/> are the failures in tests the PR does not touch, and when there
/// are none the failed tests are the PR's own to fix. <see cref="Own"/> are the PR's own failures (tests it touches, and ones the base's
/// latest run passed): a run with any is decided on those, even when it also has base-confirmed failures, which are filed all the same.
/// </summary>
public sealed record FailureLook(bool Read, IReadOnlyList<FailureFinding> Untouched)
{
    /// <summary>The full names of the PR's own failed tests; empty when there are none (not a stored record).</summary>
    public IReadOnlyList<string> Own { get; init; } = [];

    /// <summary>A look that read nothing.</summary>
    public static FailureLook Nothing { get; } = new(false, []);

    /// <summary>Whether it read failures it could not file (GitHub would not answer), so a later look is to try again (not a stored record).</summary>
    public bool Unfiled { get; init; }
}

/// <summary>How an investigation stands (<see cref="FailureInvestigations.StandingOfAsync"/>).</summary>
public enum InvestigationStanding
{
    /// <summary>Its flight is here and has not landed.</summary>
    Flying,

    /// <summary>Not flown here and its issue is open, or GitHub would not say: it counts as still investigating.</summary>
    Elsewhere,

    /// <summary>Its flight landed, or a PR closed its issue.</summary>
    Landed,

    /// <summary>Its issue was closed with no PR: nobody looks for the cause any more.</summary>
    Dropped,
}

/// <summary>An investigation's standing, and for <see cref="InvestigationStanding.Landed"/> when, null when that is not known.</summary>
public sealed record InvestigationState(InvestigationStanding Standing, DateTimeOffset? LandedAt = null);

/// <summary>
/// A failure in a test the PR does not touch is a bug with a cause to find, never chance: filed at once, from its first occurrence,
/// as an investigation (an issue of priority high carrying the run, the test, its assertion message and the PRs it hit, and a flight
/// started on it) and a For-you card. One investigation per signature (<see cref="FailureSignature"/>): a later occurrence comments
/// its run and PR on that issue. Looking never throws (bar a cancellation) and never stops the look that called it: a read GitHub
/// would not answer files nothing.
/// </summary>
public sealed class FailureInvestigations(NodeState state, IGitHub github, FailureLedger ledger, TimeProvider time)
{
    /// <summary>The For-you card that names an investigation made for a failure.</summary>
    public const string CardKind = "failure-investigation";

    // The most investigations one run opens: a run that fails dozens of tests has one cause behind most of them.
    private const int MostPerRun = 5;

    /// <summary>Where this says what it would have said on stderr; nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>Makes the flight of an investigation (create-flight, as a person's would); the node sets it to its flights. Null makes none.</summary>
    public Func<CommandRequest, CancellationToken, Task<CommandResult>>? CreateFlight { get; set; }

    /// <summary>Asks whether the repo flies before a Priority or a flight is made for it (pilot #2089); null asks nothing.</summary>
    public Planes? Planes { get; init; }

    /// <summary>The failures kept so far.</summary>
    public FailureLedger Ledger => ledger;

    /// <summary>
    /// How the investigation flown as <paramref name="code"/> for <paramref name="issue"/> stands. A flight here says it itself, followed
    /// through the flights it was folded into. With no live row here (never here, moved, or no code) its issue's closing says it, from
    /// GitHub. A missing row alone is never read as withdrawn.
    /// </summary>
    public async Task<InvestigationState> StandingOfAsync(string repoPath, string code, int issue, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var at = code;
        while (at.Length > 0 && seen.Add(at))
        {
            if (state.Flights().FirstOrDefault(f => string.Equals(f.Code, at, StringComparison.OrdinalIgnoreCase)) is { } row)
            {
                if (row.State != FlightState.Landed)
                {
                    return new InvestigationState(InvestigationStanding.Flying);
                }
                if (row.FoldedInto is { Length: > 0 } into)
                {
                    at = into;
                    continue;
                }
                if (row.MovedTo is null)
                {
                    return new InvestigationState(InvestigationStanding.Landed, row.LandedAt);
                }
            }
            else if (state.ArchivedRow(at) is { } archived)
            {
                if (archived.FoldedInto is { Length: > 0 } into)
                {
                    at = into;
                    continue;
                }
                if (archived.MovedTo is null)
                {
                    return new InvestigationState(InvestigationStanding.Landed, archived.LandedAt);
                }
            }
            break;
        }
        try
        {
            if (await github.IssueClosureAsync(repoPath, issue, cancellationToken) is { Closed: true } closure)
            {
                return closure.ClosedBy.Count > 0
                    ? new InvestigationState(InvestigationStanding.Landed, closure.ClosedAt)
                    : new InvestigationState(InvestigationStanding.Dropped);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Error.WriteLineAsync($"failures: the closing of #{issue} could not be read, so its investigation counts as still looking: {ex.Message}");
        }
        return new InvestigationState(InvestigationStanding.Elsewhere);
    }

    /// <summary>
    /// A PR's failed run, read now (a PR's own checks, or with <paramref name="mergeGroup"/> its merge queue run) and looked into. Called
    /// before the failed jobs are run again, which replaces their logs.
    /// </summary>
    public async Task<FailureLook> LookAtRunAsync(FailureSite site, bool mergeGroup, CancellationToken cancellationToken)
    {
        using var ghScope = Pilot.Node.Flights.GhCallCounter.Scope("FailureInvestigations");
        try
        {
            if (site.Pr is not { } number || await github.FailedRunAsync(site.RepoPath, number, mergeGroup, cancellationToken) is not { } run)
            {
                return FailureLook.Nothing;
            }
            return await LookAsync(site, run.Id, run.Url, run.FailedJobs, run.Log, run.Workflow, () => github.PullRequestFilesAsync(site.RepoPath, number, cancellationToken), cancellationToken, run.ForceCancelled, run.CreatedAt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Error.WriteLineAsync($"failures: {site.Name} #{site.Pr}: could not look into the failed run: {ex.Message}");
            return FailureLook.Nothing;
        }
    }

    /// <summary>A leg's check that failed, looked into from its output; <paramref name="changedFiles"/> says what the leg's work changes.</summary>
    public async Task<FailureLook> LookAtCheckAsync(FailureSite site, string output, Func<Task<string[]>> changedFiles, CancellationToken cancellationToken)
    {
        using var ghScope = Pilot.Node.Flights.GhCallCounter.Scope("FailureInvestigations");
        try
        {
            return await LookAsync(site, 0, null, [], output, null, changedFiles, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Error.WriteLineAsync($"failures: {site.Name}: could not look into the failed check: {ex.Message}");
            return FailureLook.Nothing;
        }
    }

    /// <summary>
    /// One failing test of a leg check that the finish (#752) found outside the flight's change, filed as an investigation as a failure
    /// read from a run is: one per signature, so a later failure of it in CI or the merge queue joins it. <paramref name="open"/> is an
    /// open issue already named for the test (one #752 filed earlier): it becomes the investigation, with no second issue filed. Null
    /// when nothing could be filed (GitHub not answering); never throws bar a cancellation.
    /// </summary>
    public async Task<FailureFinding?> InvestigateTestAsync(FailureSite site, string test, string output, IssueInfo? open, CancellationToken cancellationToken)
    {
        using var ghScope = Pilot.Node.Flights.GhCallCounter.Scope("FailureInvestigations");
        try
        {
            var name = FailureSignature.NameOf(test);
            var read = FailureSignature.Tests(output).FirstOrDefault(t => FailureSignature.NameOf(t.Test) is var n && (n == name || n.EndsWith("." + name, StringComparison.Ordinal)));
            var full = read?.Test ?? test;
            var message = read?.Message is { Length: > 0 } said ? said : "its output named no assertion message";
            var failure = new Found(full, message, FailureSignature.Of(new FailureSignature.TestFailure(full, message)), read is null ? [] : [.. read.Jobs]);
            var over = await EndOverAsync(site, failure.Signature, null, cancellationToken);
            var others = ledger.OnAnother(site.Name, failure.Signature, site.Flight, site.Pr);
            if (ledger.Has(site.Name, site.Pr, site.Flight, site.Head, site.Where, failure.Signature))
            {
                return ledger.InvestigationOf(site.Name, failure.Signature) is { } known
                    ? new FailureFinding(failure.Test, failure.Message, failure.Signature, known.Investigation, known.Issue, 0, others) { Over = over == known.Issue } : null;
            }
            return await FileAsync(site, 0, null, [failure], cancellationToken, open) is { } filed
                ? new FailureFinding(failure.Test, failure.Message, failure.Signature, filed.Code, filed.Issue, 0, others) { Over = over == filed.Issue } : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Error.WriteLineAsync($"failures: {site.Name}: could not file {test} as an investigation: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The open issues titled as the finish (#752) files one for <paramref name="test"/> (<see cref="UnrelatedFailures.IssueTitle"/>): the failure is already
    /// filed in such a one, so it becomes the investigation instead of a second issue, when it is the node's own (<see cref="RepoVoices"/>).
    /// </summary>
    internal static IEnumerable<IssueInfo> TitledAsFiled(IEnumerable<IssueInfo> open, string test)
    {
        var name = FailureSignature.NameOf(test);
        return open.Where(i => i.Title.IndexOf(UnrelatedFailures.TitleMark, StringComparison.Ordinal) is > 0 and var at
            && i.Title[..at].Trim() is var named && named.Length > 0 && (named == name || name.EndsWith("." + named, StringComparison.Ordinal)));
    }

    /// <summary>One failure found in a log, ready to be filed.</summary>
    private sealed record Found(string Test, string Message, string Signature, string[] Jobs)
    {
        public bool CiFault => Signature.StartsWith(CiFaultMark, StringComparison.Ordinal);
    }

    private async Task<FailureLook> LookAsync(FailureSite site, long runId, string? runUrl, string[] jobs, string log, string? workflow, Func<Task<string[]>> changedFiles, CancellationToken cancellationToken,
        IReadOnlyList<ForceCancelledJob>? forceCancelled = null, DateTimeOffset? runMade = null)
    {
        var look = await LookAtTestsAsync(site, runId, runUrl, jobs, log, workflow, changedFiles, cancellationToken, forceCancelled is { Count: > 0 }, runMade);
        if (forceCancelled is not { Count: > 0 })
        {
            return look;
        }
        // A force-cancelled job is a fault of CI, not of any test: filed at its first occurrence with no base-run evidence, since it claims
        // nothing about whose the failure is. Test failures read from the same run are decided as ever.
        var faults = new List<FailureFinding>();
        var unfiled = false;
        foreach (var job in forceCancelled.Take(MostPerRun))
        {
            var signature = $"{CiFaultMark}{workflow ?? "workflow"} / {job.Name} force-cancelled";
            var failure = new Found("", CiFaultMessage(runId, runUrl, job), signature, [job.Name]);
            var over = await EndOverAsync(site, signature, runMade, cancellationToken);
            var others = ledger.OnAnother(site.Name, signature, site.Flight, site.Pr);
            if (ledger.Has(site.Name, site.Pr, site.Flight, site.Head, site.Where, signature))
            {
                if (ledger.InvestigationOf(site.Name, signature) is { } known)
                {
                    faults.Add(new FailureFinding("", failure.Message, signature, known.Investigation, known.Issue, runId, others) { Over = over == known.Issue });
                }
                continue;
            }
            if (await FileAsync(site, runId, runUrl, [failure], cancellationToken, runMade: runMade) is { } filed)
            {
                faults.Add(new FailureFinding("", failure.Message, signature, filed.Code, filed.Issue, runId, others) { Over = over == filed.Issue });
            }
            else
            {
                unfiled = true;
            }
        }
        if (unfiled && faults.Count == 0 && !look.Read)
        {
            return new FailureLook(false, []) { Unfiled = true };
        }
        return faults.Count == 0 ? look : new FailureLook(true, [.. faults, .. look.Untouched]) { Own = look.Own };
    }

    /// <summary>What a signature of a force-cancelled CI job starts with.</summary>
    internal const string CiFaultMark = "ci-fault: ";

    private static string CiFaultMessage(long runId, string? runUrl, ForceCancelledJob job)
    {
        var started = job.Started is { } s ? s.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC" : "an unknown time";
        var ended = job.Cancelled is { } c ? c.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC" : "an unknown time";
        var after = job.Started is { } a && job.Cancelled is { } b ? $" after {Math.Round((b - a).TotalMinutes, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)} minutes" : "";
        return $"Run {runId}{(runUrl is { Length: > 0 } ? $" ({runUrl})" : "")}: the job {job.Name} was cancelled while its step \"{job.Step}\" was still running, started {started}, cancelled {ended}{after}. Its step and job timeouts did not act and GitHub kept no log.";
    }

    private async Task<FailureLook> LookAtTestsAsync(FailureSite site, long runId, string? runUrl, string[] jobs, string log, string? workflow, Func<Task<string[]>> changedFiles, CancellationToken cancellationToken, bool ciFault = false, DateTimeOffset? runMade = null)
    {
        var tests = FailureSignature.Tests(log);
        var found = new List<Found>();
        if (tests.Count > 0)
        {
            // The jobs a test failed in are the ones whose lines carry it; a log with no job prefix says only which jobs failed.
            found.AddRange(tests.Select(t => new Found(t.Test, t.Message, FailureSignature.Of(t), t.Jobs.Count > 0 ? [.. t.Jobs] : jobs)));
        }
        else
        {
            // No failed test: a build the PR broke is its own to fix; any other error is the same failure when its line reads the same.
            if (FailureSignature.IsBuildError(log) || FailureSignature.ForError(log) is not { } signature)
            {
                return FailureLook.Nothing;
            }
            // A log that names no failed test and no error past a step's exit code says nothing of whose the failure is (pilot #1217: a
            // passing test's "Error output" heading was filed as another's failure, and the base's run misread the same way stood as proof).
            if (!FailureSignature.NamesAFailure(log))
            {
                if (ciFault)
                {
                    // The run's one fault is a force-cancelled job, filed as a CI fault: its gate's exit line names nothing more.
                    return FailureLook.Nothing;
                }
                await Error.WriteLineAsync($"failures: {site.Name}{(site.Pr is { } pr ? $" #{pr}" : "")}: the failed run's log names no failed test and no error past a step's exit code, so it could not be read and nothing was filed as not the PR's");
                return FailureLook.Nothing;
            }
            found.Add(new Found("", FailureSignature.ErrorText(log) ?? signature, signature, jobs));
        }
        string[] files;
        try
        {
            files = await changedFiles();
        }
        catch (Exception ex) when (ex is FlightException or IOException)
        {
            // Which files the PR changes is not known: nothing says the test is not the PR's.
            await Error.WriteLineAsync($"failures: {site.Name}: the changed files could not be read, so nothing was filed: {ex.Message}");
            return FailureLook.Nothing;
        }
        // The PR's own: a test of a class it changes, or a failure whose message names a file it changes (pilot #1217: the assertion of
        // OrderStatisticBySortTests named CoreStars.cs, the PR's file, and was filed as another's).
        bool Owns(Found f) => (f.Test.Length > 0 && FailureSignature.Touches(f.Test, files)) || FailureSignature.NamesAChangedFile(f.Message, files);
        var own = found.Where(Owns).Select(f => f.Test.Length > 0 ? f.Test : f.Message).ToList();
        // A test the log names with no class (a display-named theory row) cannot be held against the changed files, so it is never
        // proven another's (pilot #1258: a GUI capture row of the notifications page failed in the PR that changed that page).
        var classless = found.Where(f => f.Test.Length > 0 && FailureSignature.ClassOf(f.Test).Length == 0 && !Owns(f)).ToList();
        if (classless.Count > 0)
        {
            await Error.WriteLineAsync($"failures: {site.Name}{(site.Pr is { } at ? $" #{at}" : "")}: {string.Join("; ", classless.Select(f => f.Test))} named with no class, so whose it is cannot be told and nothing was filed for it");
        }
        var untouched = found.Where(f => !Owns(f) && !classless.Contains(f))
            .GroupBy(f => f.Signature, StringComparer.Ordinal).Select(g => g.First()).ToList();
        // Ended first, so the evidence below does not count an investigation whose fix this run already has.
        var over = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var f in untouched)
        {
            if (await EndOverAsync(site, f.Signature, runMade, cancellationToken) is { } issue)
            {
                over[f.Signature] = issue;
            }
        }
        if (site.Pr is not null && site.Where is FailureWhere.Ci or FailureWhere.Queue && untouched.Count > 0)
        {
            // A PR's failure is filed as another's only with evidence: the ledger holds it from elsewhere, or the base's latest run failed it too.
            // A withdrawn investigation's records count too: nothing was fixed. What was seen before a landing does not count for a run made since.
            var unproven = untouched.Where(f => !ledger.EvidenceFor(site.Name, f.Signature, runMade)
                .Any(r => r.Issue > 0 || FailureLedger.IdentityOf(r.Flight, r.Pr) != FailureLedger.IdentityOf(site.Flight, site.Pr))).ToList();
            if (unproven.Count > 0)
            {
                var baseRun = await github.BaseRunAsync(site.RepoPath, await BaseBranchAsync(site, cancellationToken), workflow, cancellationToken);
                if (baseRun is null)
                {
                    await Error.WriteLineAsync($"failures: {site.Name} #{site.Pr}: the base branch's run could not be read, so nothing was filed as not the PR's");
                    return FailureLook.Nothing;
                }
                var onBase = baseRun.Passed ? [] : FailureSignature.Tests(baseRun.Log).Select(t => FailureSignature.NameOf(t.Test)).ToHashSet(StringComparer.Ordinal);
                var baseError = baseRun.Passed ? null : FailureSignature.ForError(baseRun.Log);
                var dropped = untouched.Where(f => unproven.Contains(f) && !(f.Test.Length > 0 ? onBase.Contains(FailureSignature.NameOf(f.Test)) : f.Signature == baseError)).ToList();
                untouched.RemoveAll(dropped.Contains);
                own.AddRange(dropped.Where(f => f.Test.Length > 0).Select(f => f.Test));
            }
        }
        // One investigation per test class: the failures of one class in a run share a cause until shown otherwise. An error line with no
        // test stays one each. MostPerRun counts these groups, not tests.
        var groups = untouched.GroupBy(f => f.Test.Length > 0 && FailureSignature.ClassOf(f.Test) is { Length: > 0 } cls ? "class:" + cls : "sig:" + f.Signature, StringComparer.Ordinal)
            .Take(MostPerRun).Select(g => g.ToList()).ToList();
        var findings = new List<FailureFinding>();
        var unfiled = false;
        foreach (var group in groups)
        {
            var first = group[0];
            var overIssues = group.Where(f => over.ContainsKey(f.Signature)).Select(f => over[f.Signature]).ToHashSet();
            var others = group.Any(f => ledger.OnAnother(site.Name, f.Signature, site.Flight, site.Pr));
            // The tests of the group not yet on record at this place.
            var fresh = group.Where(f => !ledger.Has(site.Name, site.Pr, site.Flight, site.Head, site.Where, f.Signature)).ToList();
            if (fresh.Count == 0)
            {
                // Seen at this place already: nothing more to file, but the look still says what it found.
                if (group.Select(f => ledger.InvestigationOf(site.Name, f.Signature)).FirstOrDefault(r => r is not null) is { } known)
                {
                    findings.Add(new FailureFinding(first.Test, first.Message, first.Signature, known.Investigation, known.Issue, runId, others) { Over = overIssues.Contains(known.Issue) });
                }
                continue;
            }
            if (await FileAsync(site, runId, runUrl, fresh, cancellationToken, runMade: runMade) is { } filed)
            {
                findings.Add(new FailureFinding(first.Test, first.Message, first.Signature, filed.Code, filed.Issue, runId, others) { Over = overIssues.Contains(filed.Issue) });
            }
            else
            {
                unfiled = true;
            }
        }
        // Nothing to decide on but failures that could not be filed: not the PR's own, so the look says it read nothing.
        return unfiled && findings.Count == 0 && own.Count == 0 ? new FailureLook(false, []) { Unfiled = true }
            : new FailureLook(true, findings) { Own = own.Distinct(StringComparer.Ordinal).ToList() };
    }

    // Ends the signature's investigation when it is over, so this failure is filed anew: any failure for a dropped one; for a landed one only
    // a run made after it landed, or a leg check the finish passed (it just saw the test fail on the base). One that may lack the fix is kept,
    // and its issue is returned: the failure joins it, and nothing alerts on it.
    private async Task<int?> EndOverAsync(FailureSite site, string signature, DateTimeOffset? runMade, CancellationToken cancellationToken)
    {
        while (ledger.InvestigationOf(site.Name, signature) is { } known)
        {
            var standing = await StandingOfAsync(site.RepoPath, known.Investigation, known.Issue, cancellationToken);
            var ends = standing.Standing == InvestigationStanding.Dropped
                || standing.Standing == InvestigationStanding.Landed && (site.Where == FailureWhere.PassedLegCheck
                    || site.Where != FailureWhere.LegCheck && runMade is { } made && standing.LandedAt is { } landed && made > landed);
            if (!ends)
            {
                return standing.Standing == InvestigationStanding.Landed ? known.Issue : null;
            }
            // A leg check the finish passed saw the test fail on the base, so the landing did not fix it.
            var fixedAt = standing.Standing == InvestigationStanding.Landed && site.Where != FailureWhere.PassedLegCheck ? standing.LandedAt : null;
            ledger.End(site.Name, known.Investigation, known.Issue, time.GetUtcNow(), fixedAt);
        }
        return null;
    }

    // The branch the PR merges into: its PR's base when the flight's PR can be read, else main.
    private async Task<string> BaseBranchAsync(FailureSite site, CancellationToken cancellationToken)
    {
        try
        {
            var flight = site.Flight is { Length: > 0 } code ? state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)) : null;
            if (flight is not null && await github.PullRequestAsync(site.RepoPath, flight.Branch, cancellationToken) is { Base: { Length: > 0 } baseName })
            {
                return baseName;
            }
        }
        catch (FlightException)
        {
        }
        return "main";
    }

    // What GitHub says of the issue's closing; null when it would not say.
    private async Task<IssueClosure?> ClosureOfAsync(string repoPath, int issue, CancellationToken cancellationToken)
    {
        try
        {
            return await github.IssueClosureAsync(repoPath, issue, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Error.WriteLineAsync($"failures: the closing of #{issue} could not be read: {ex.Message}");
            return null;
        }
    }

    private async Task<(string Code, int Issue)?> FileAsync(FailureSite site, long runId, string? runUrl, IReadOnlyList<Found> group, CancellationToken cancellationToken, IssueInfo? open = null,
        DateTimeOffset? runMade = null)
    {
        var failure = group[0];
        var cls = failure.Test.Length > 0 ? FailureSignature.ClassOf(failure.Test) : "";
        // A group joins an investigation any of its signatures already has. A class-name match alone does not
        // join (the ledger holds no open state, and a short class name can be a long-fixed one).
        var existing = group.Select(f => ledger.InvestigationOf(site.Name, f.Signature)).FirstOrDefault(r => r is not null);
        var run = runId > 0 ? $"run {runId}{(runUrl is { Length: > 0 } ? $" ({runUrl})" : "")}" : "its leg check";
        if (existing is not null)
        {
            try
            {
                await github.CommentIssueAsync(site.RepoPath, existing.Issue,
                    $"Seen again in {Place(site)}: {run}, {WhereWords(site.Where)}{InJobs(failure.Jobs)}.\n\n{(failure.CiFault ? failure.Message : group.Count > 1 ? $"{group.Count} tests of {cls} failed:\n{TestLines(group)}" : $"Test: {(failure.Test.Length > 0 ? failure.Test : "none, an error line")}\nAssertion message: {failure.Message}")}", cancellationToken);
            }
            catch (FlightException ex)
            {
                await Error.WriteLineAsync($"failures: could not comment on {site.Name}#{existing.Issue}: {ex.Message}");
                return null;
            }
            foreach (var f in group)
            {
                Keep(site, runId, f, existing.Investigation, existing.Issue, runMade);
            }
            return (existing.Investigation, existing.Issue);
        }
        var title = failure.CiFault
            ? $"{failure.Signature[CiFaultMark.Length..]} by GitHub, a CI fault, cause unknown"
            : group.Count > 1
            ? $"{cls}: {group.Count} tests failed {WhereWords(site.Where)}, cause unknown"
            : failure.Test.Length > 0
            ? $"{FailureSignature.ShortOf(FailureSignature.NameOf(failure.Test))} failed {WhereWords(site.Where)}, cause unknown"
            : $"{LegCommander.OneLine(failure.Message)}: failed {WhereWords(site.Where)}, cause unknown";
        // An investigation that is over, with none live: it comes again after that one, which is named.
        var ended = group.Select(f => ledger.LastEndedOf(site.Name, f.Signature)).Where(r => r is not null).OrderByDescending(r => r?.Ended).FirstOrDefault();
        var again = "";
        if (ended is not null)
        {
            var standing = (await StandingOfAsync(site.RepoPath, ended.Investigation, ended.Issue, cancellationToken)).Standing;
            var how = standing switch { InvestigationStanding.Landed => "landed", InvestigationStanding.Dropped => "was withdrawn", _ => "is over" };
            again = $"It came again after {site.Name}#{ended.Issue}{(ended.Investigation.Length > 0 ? $" ({ended.Investigation})" : "")}, whose investigation {how}.";
        }
        if (open is null && (ended is not null || failure.Test.Length > 0))
        {
            IssueInfo[]? issues = null;
            try
            {
                issues = await github.IssuesAsync(site.RepoPath, cancellationToken);
            }
            catch (FlightException ex)
            {
                await Error.WriteLineAsync($"failures: {site.Name}: the open issues could not be read: {ex.Message}");
            }
            if (ended is not null)
            {
                open = issues?.FirstOrDefault(i => i.Number == ended.Issue);
                if (open is null)
                {
                    // The list holds only the newest open issues, so the old one is read by itself.
                    var closure = await ClosureOfAsync(site.RepoPath, ended.Issue, cancellationToken);
                    if (closure is null)
                    {
                        // Whether the old issue is open is not known, and a second issue beside an open one is worse than filing on a later look.
                        await Error.WriteLineAsync($"failures: {site.Name}: #{ended.Issue} could not be read, so {title} was not filed again");
                        return null;
                    }
                    open = closure.Closed ? null : new IssueInfo { Number = ended.Issue, Title = title };
                }
            }
            // An issue the finish (#752) filed for the test before: the failure is filed already, so that issue is the investigation.
            if (open is null && issues is not null && failure.Test.Length > 0)
            {
                try
                {
                    // Anybody may give an issue that title. The finish's own was opened by somebody with a say in the repo; any other is left alone and one is filed beside it.
                    open = await RepoVoices.FirstOpenedAsync(github, site.RepoPath, TitledAsFiled(issues, failure.Test), cancellationToken);
                }
                catch (FlightException ex)
                {
                    await Error.WriteLineAsync($"failures: {site.Name}: who opened the issue about {failure.Test} could not be read, so another is filed: {ex.Message}");
                }
            }
        }
        var body = again.Length > 0 ? $"{Body(site, run, group)}\n\n{again}" : Body(site, run, group);
        // A repo without a PILOT.md does not fly (pilot #2089): a plain issue, with no Priority and no flight. Asked before anything is written; an
        // unread file files nothing, as an issue GitHub would not take, so a later look tries again.
        string? never = null;
        if (Planes is { } planes)
        {
            try
            {
                never = await PilotMd.WhyNotAsync(planes, site.RepoPath, cancellationToken);
            }
            catch (FlightException ex)
            {
                await Error.WriteLineAsync($"failures: could not file the investigation of {title}: {ex.Message}");
                return null;
            }
        }
        var high = never is null ? " with priority high" : "";
        IssueInfo issue;
        try
        {
            if (open is { } adopted)
            {
                issue = adopted;
                await github.CommentIssueAsync(site.RepoPath, issue.Number, $"{body}\n\nThis issue is now the investigation of this failure{(never is null ? ", with priority high" : "")}.", cancellationToken);
            }
            else
            {
                issue = await github.CreateIssueAsync(site.RepoPath, title, body, cancellationToken);
            }
        }
        catch (FlightException ex)
        {
            await Error.WriteLineAsync($"failures: could not file the investigation of {title}: {ex.Message}");
            return null;
        }
        var notes = new List<string>();
        if (never is null)
        {
            try
            {
                await github.SetIssuePriorityAsync(site.RepoPath, issue.Number, IssuePriority.High, cancellationToken);
                state.NotePriorityWritten(site.Name, issue.Number);
            }
            catch (FlightException ex)
            {
                notes.Add($"its priority could not be set to high: {ex.Message}");
            }
        }
        var code = "";
        // An issue adopted as the investigation may be flown already (a person's, or a flight made for it earlier): its flight is the
        // investigation, as create-flight would make a second one beside it.
        if (open is not null && state.Flights().FirstOrDefault(f => f.Issue == issue.Number && f.Tracker == TrackerKind.GitHub
            && string.Equals(f.Repo, site.Name, StringComparison.OrdinalIgnoreCase) && f.State != FlightState.Landed) is { } flying)
        {
            code = flying.Code;
        }
        else if (never is not null)
        {
            notes.Add($"no flight was made, as {never}");
        }
        else if (CreateFlight is { } create)
        {
            try
            {
                var made = await create(new CommandRequest
                {
                    Verb = Verbs.CreateFlight,
                    Target = Verbs.RepoTarget(site.RepoPath),
                    Args = [issue.Number.ToString(CultureInfo.InvariantCulture), title],
                    Who = "node",
                }, cancellationToken);
                if (made is { Ok: true, Made: { Length: > 0 } flight })
                {
                    code = flight;
                }
                else
                {
                    notes.Add($"its flight was refused: {made.Error ?? "no reason given"}");
                }
            }
            catch (FlightException ex)
            {
                notes.Add($"its flight was refused: {ex.Message}");
            }
        }
        foreach (var f in group)
        {
            Keep(site, runId, f, code, issue.Number, runMade);
        }
        var test = group.Count > 1 ? $"{cls}: {group.Count} tests" : failure.Test.Length > 0 ? FailureSignature.ShortOf(FailureSignature.NameOf(failure.Test)) : LegCommander.OneLine(failure.Message);
        var subject = code.Length > 0 ? Verbs.FlightTarget(code) : $"{Verbs.RepoTargetPrefix}{site.RepoPath}";
        var head = $"{site.Name}#{issue.Number}: ";
        var tail = failure.CiFault
            ? $", a CI fault, {(code.Length > 0 ? $"{code} investigates" : "no flight made")}"
            : $" failed{(group.Count > 1 ? "" : " in a PR that does not touch it")}, {(code.Length > 0 ? $"{code} investigates" : "no flight could be made for it")}";
        if (failure.CiFault)
        {
            var room = LegFailure.ClipAt - head.Length - tail.Length;
            var named = failure.Signature[CiFaultMark.Length..];
            test = named.Length <= room ? named : room > 3 ? named[..(room - 3)] + "..." : "";
        }
        if (group.Count > 1)
        {
            // A class group's title stays under the card's 70 characters whatever the repo, class and counts are: the class name gives way.
            var count = $": {group.Count} tests";
            var room = LegFailure.ClipAt - head.Length - count.Length - tail.Length;
            test = (cls.Length <= room ? cls : room > 3 ? cls[..(room - 3)] + "..." : "") + count;
        }
        state.RaiseCard(CardBin.ForYou, CardKind, subject,
            $"{head}{test}{tail}",
            failure.CiFault ? $"{Place(site)}: {failure.Message}\n\nIt is a CI fault with a cause to find, not a test: a rerun that passes does not settle it. Filed as {site.Name}#{issue.Number}{high}."
            + (again.Length > 0 ? $"\n\n{again}" : "") + (notes.Count > 0 ? $"\n\nNot done: {string.Join("; ", notes)}." : "") :
            $"{Place(site)}: {run}, {WhereWords(site.Where)}.\n\n{(group.Count > 1 ? $"{group.Count} tests of {FailureSignature.ClassOf(failure.Test)} failed:\n{TestLines(group)}" : $"Test: {(failure.Test.Length > 0 ? failure.Test : "none, an error line")}\nAssertion message: {failure.Message}")}\n\nIt is a bug with a cause to find, filed as {site.Name}#{issue.Number}{high}."
            + (again.Length > 0 ? $"\n\n{again}" : "") + (notes.Count > 0 ? $"\n\nNot done: {string.Join("; ", notes)}." : ""),
            link: IssueLink(site, issue.Number));
        return (code, issue.Number);
    }

    private static string TestLines(IReadOnlyList<Found> group) => string.Join("\n", group.Select(f => $"- {f.Test}: {f.Message}"));

    private static string Body(FailureSite site, string run, IReadOnlyList<Found> group)
    {
        var failure = group[0];
        if (failure.CiFault)
        {
            return $"""
            A CI job was force-cancelled while a step was still running. This is a fault of CI with a cause to find; a rerun that passes does not settle it.

            - {failure.Message}
            - Seen: {WhereWords(site.Where)}
            - PRs hit: {Place(site)}

            Later occurrences of this fault are added to this issue as comments.
            """;
        }
        var what = group.Count > 1
            ? $"- Tests: {group.Count} of {FailureSignature.ClassOf(failure.Test)}, each with its message\n{TestLines(group)}"
            : $"- Test: {(failure.Test.Length > 0 ? failure.Test : "none, an error line")}\n- Assertion message: {failure.Message}";
        return $"""
        A test the PR does not touch failed. This is a bug with a cause to find.

        - Run: {run}
        - Seen: {WhereWords(site.Where)}{InJobs(failure.Jobs)}
        {what}
        - PRs hit: {Place(site)}

        Later occurrences of this failure are added to this issue as comments.
        """;
    }

    // ", in a, b" for the jobs a failure was seen in; nothing when none are known.
    private static string InJobs(string[] jobs) => jobs.Length > 0 ? $", in {string.Join(", ", jobs)}" : "";

    private static string Place(FailureSite site) =>
        (site.Pr, site.Flight) switch
        {
            ({ } pr, { Length: > 0 } flight) => $"{site.Name}#{pr} ({flight})",
            ({ } pr, _) => $"{site.Name}#{pr}",
            (_, { Length: > 0 } flight) => $"{flight}'s work, before it had a PR",
            _ => site.Name,
        };

    private static string WhereWords(string where) => where switch
    {
        FailureWhere.Queue => "in the merge queue",
        FailureWhere.LegCheck or FailureWhere.PassedLegCheck => "in a leg check",
        _ => "in the PR's checks",
    };

    private static string? IssueLink(FailureSite site, int number) =>
        site.PrUrl is { } url && url.LastIndexOf("/pull/", StringComparison.Ordinal) is var at and > 0
            ? $"{url[..at]}/issues/{number.ToString(CultureInfo.InvariantCulture)}" : null;

    private void Keep(FailureSite site, long runId, Found failure, string investigation, int issue, DateTimeOffset? runMade) =>
        ledger.Add(new FailureRecord(site.Name, site.Pr, site.Flight, site.Head, site.Where, runId, failure.Test, failure.Message, failure.Signature, investigation, issue, time.GetUtcNow(), Made: runMade));
}
