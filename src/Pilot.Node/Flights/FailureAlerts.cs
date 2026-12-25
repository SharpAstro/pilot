using System.Globalization;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>What a look into a failed run says should be done about the PR it hit.</summary>
public enum FailureAnswer
{
    /// <summary>Nothing was read, or nothing can be done about it here: today's handling goes on.</summary>
    Unknown,

    /// <summary>
    /// The PR has failures of its own (a test it touches, or one the base passed), alone or beside base-confirmed ones, which are filed
    /// all the same: nothing is retried, requeued or held and its handling is today's (the leg goes around).
    /// </summary>
    Touched,

    /// <summary>A first failure of a test the PR does not touch: retry it once (a queue removal re-queued, a failed CI job rerun).</summary>
    Retry,

    /// <summary>The retry has been made and its result is not in yet: wait for it.</summary>
    Retrying,

    /// <summary>The failure is on the alert and this flight is held for its investigation: no go-around, re-queue or rerun.</summary>
    Held,

    /// <summary>The failure is on the alert and this hand PR is named on it, not held.</summary>
    Listed,
}

/// <summary>What <see cref="FailureAlerts"/> decided for one look.</summary>
/// <param name="Answer">What to do about the PR.</param>
/// <param name="Finding">The failure the decision is about; null when none was read.</param>
public sealed record FailureDecision(FailureAnswer Answer, FailureFinding? Finding = null)
{
    /// <summary>Whether the failure is the one the investigation is for: the PR's own handling is not to go on.</summary>
    public bool Held => Answer == FailureAnswer.Held;
}

/// <summary>A flight held for an investigation: what it was held in, and why.</summary>
/// <param name="Flight">The held flight's code.</param>
/// <param name="Pr">Its PR; null for a leg check that ran before it had one.</param>
/// <param name="Where">Where it failed (<see cref="FailureWhere"/>), which says how it is released.</param>
/// <param name="Head">The head or queue entry it failed at.</param>
/// <param name="Reason">What the flight reads: <c>held for &lt;investigation code&gt;: &lt;test&gt;</c>.</param>
public sealed record FailureHold(string Flight, int? Pr, string Where, string Head, string Reason, DateTimeOffset At);

/// <summary>
/// The tower on alert for one failure (one signature in one repo): the investigation that looks for its cause, the flights held for it
/// and the hand PRs it is named on. Opened by the first repeat, joined by every later one, closed when its investigation is over: it
/// landed, it was withdrawn, or its issue closed. A failure that comes again after that moves it to the new investigation.
/// </summary>
public sealed class FailureAlert
{
    /// <summary>The repo's folder name.</summary>
    public required string Repo { get; init; }

    /// <summary>The failure's signature (<see cref="FailureSignature"/>).</summary>
    public required string Signature { get; init; }

    /// <summary>The failed test's full name; empty for an error with no test.</summary>
    public required string Test { get; init; }

    /// <summary>The assertion message, or the error line.</summary>
    public required string Message { get; init; }

    /// <summary>The investigation flight's code.</summary>
    public required string Investigation { get; set; }

    /// <summary>The investigation's issue.</summary>
    public required int Issue { get; set; }

    /// <summary>A checkout of the repo, to ask GitHub about the issue through; empty on an alert written before it was kept.</summary>
    public string RepoPath { get; set; } = "";

    /// <summary>Where the latest failure that opened or joined it was seen (<see cref="FailureWhere"/>).</summary>
    public string Where { get; set; } = "";

    /// <summary>The investigation's issue page; empty when no PR page said where.</summary>
    public string Link { get; set; } = "";

    /// <summary>What its holds and card call the investigation; empty on an alert written before, which used its code.</summary>
    public string Named { get; set; } = "";

    /// <summary>When the alert opened.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>The Ring card that says it; empty once it is gone.</summary>
    public string Card { get; set; } = "";

    /// <summary>The flights held for it.</summary>
    public List<FailureHold> Holds { get; } = [];

    /// <summary>The hand PRs it is named on (<c>repo#number</c>), which are listed, not held.</summary>
    public List<string> Listed { get; } = [];

    /// <summary>The latest run that showed it, 0 for none.</summary>
    public long Run { get; set; }

    /// <summary>How the failure reads on a card: the test's short name, or the error line.</summary>
    public string Short => Test.Length > 0 ? FailureSignature.ShortOf(FailureSignature.NameOf(Test))
        : CiFault ? Signature[FailureInvestigations.CiFaultMark.Length..] : LegCommander.OneLine(Message);

    /// <summary>True for a fault of CI itself (a force-cancelled job), whose signature carries the CI-fault mark.</summary>
    public bool CiFault => Signature.StartsWith(FailureInvestigations.CiFaultMark, StringComparison.Ordinal);
}

/// <summary>
/// What a PR does once its failure is under investigation (PIL716, rules 1 and 2). A first failure in a test the PR does not touch
/// is retried once, so the PR is not blocked: a queue removal re-queues through the landing routine, a failed CI job runs again, for
/// a flight's PR and a reviewed hand PR, a line saying so and naming the investigation. A repeat of the same signature, in the same
/// PR after its retry or in another flight, puts the tower on alert: one Ring card to the watchtower (every open card that is not a
/// Handled line is told to it by the node's own messaging) naming the failure, its investigation and the flights, each flight held
/// (no go-around, no re-queue, no rerun) until the investigation is over, a hand PR listed and not held. A later match joins the open
/// alert. The holds are released when the investigation lands, is withdrawn or has its issue closed (<see cref="ReleaseLandedAsync"/>):
/// re-queued, CI rerun, or the leg check run again, as each was held from. A failure that comes again after that alerts on its new
/// investigation. The card and the holds name a flight only while this node has its row, else the issue. Kept in
/// <c>failure-alerts.json</c> in the node's data folder, so a restart keeps the holds.
/// </summary>
public sealed class FailureAlerts(NodeState state, IGitHub github, FailureInvestigations investigations, TimeProvider time, string? file = null)
{
    /// <summary>The Ring card of the tower on alert for a failure.</summary>
    public const string AlertKind = "failure-alert";

    /// <summary>The Handled line of a failure retried once while its investigation runs.</summary>
    public const string RetriedKind = "failure-retried";

    /// <summary>The Handled line of a flight released from its hold when the investigation was over.</summary>
    public const string ReleasedKind = "failure-released";

    /// <summary>How long after a retry the failed run is read again: the retry's own result, not the failure it replaced.</summary>
    public TimeSpan RetryLookAfter { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The leg commander, to run a held leg check again; null for one built without.</summary>
    public LegCommander? Legs { get; set; }

    /// <summary>Runs a held flight's failed leg check again and says how it went; the commander's by default, a test's own to see it asked.</summary>
    public Func<string, CancellationToken, Task<string>>? RerunLegCheck { get; set; }

    /// <summary>Where this says what it would have said on stderr; nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The checkout of a repo by its folder name, for an alert that kept none; null finds none.</summary>
    public Func<string, string?>? RepoPathOf { get; set; }

    /// <summary>How long GitHub is not asked again about an investigation with no row here.</summary>
    private static readonly TimeSpan AskEvery = TimeSpan.FromMinutes(10);

    // When GitHub was last asked about each open alert's investigation.
    private readonly Dictionary<FailureAlert, DateTimeOffset> _asked = [];

    /// <summary>The failures the node looks into.</summary>
    public FailureInvestigations Investigations => investigations;

    private readonly object _lock = new();
    private Store? _store;

    // What the first look at a place decided (not a Retry, which the caller acts on), and what the look after its retry did.
    private readonly Dictionary<string, FailureDecision> _first = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FailureDecision> _after = new(StringComparer.Ordinal);

    /// <summary>The alerts file, in <paramref name="dataFolder"/>.</summary>
    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "failure-alerts.json");

    private sealed class Store
    {
        public List<FailureAlert> Alerts { get; } = [];

        // A place's retry: when it was made and for which failure, by the place's key.
        public Dictionary<string, (DateTimeOffset At, string Signature)> Retried { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>The alerts that are open now.</summary>
    public FailureAlert[] Open()
    {
        lock (_lock)
        {
            return [.. Load().Alerts];
        }
    }

    /// <summary>What holds <paramref name="flight"/>, or null when nothing does.</summary>
    public FailureHold? HoldOf(string flight)
    {
        lock (_lock)
        {
            return Load().Alerts.SelectMany(a => a.Holds).FirstOrDefault(h => h.Flight == flight);
        }
    }

    private static string PlaceKey(FailureSite site) => $"{site.Name}|{FailureLedger.IdentityOf(site.Flight, site.Pr)}|{site.Head}|{site.Where}";

    /// <summary>
    /// A PR's failed run, looked into (<see cref="FailureInvestigations.LookAtRunAsync"/>) and answered: at most once a place and head
    /// while nothing was retried, and once more after the retry, when its own result is read. A flight already held is not looked at.
    /// <paramref name="removedAt"/> says which removal a merge queue look is about: one after the retry is its result at once.
    /// </summary>
    public async Task<FailureDecision> LookAtRunAsync(FailureSite site, bool mergeGroup, CancellationToken cancellationToken, DateTimeOffset? removedAt = null)
    {
        if (site.Flight is { } flight && HoldOf(flight) is not null)
        {
            return new FailureDecision(FailureAnswer.Held);
        }
        var key = PlaceKey(site);
        (DateTimeOffset At, string Signature)? retried;
        lock (_lock)
        {
            retried = Load().Retried.TryGetValue(key, out var made) ? made : null;
            if (retried is null && _first.TryGetValue(key, out var first))
            {
                return first;
            }
            if (retried is not null && _after.TryGetValue(key, out var after))
            {
                return after;
            }
        }
        if (retried is { } was && (removedAt is { } removed ? removed <= was.At : time.GetUtcNow() - was.At < RetryLookAfter))
        {
            return new FailureDecision(FailureAnswer.Retrying);
        }
        var look = await investigations.LookAtRunAsync(site, mergeGroup, cancellationToken);
        return Settle(site, key, look, retried?.Signature);
    }

    /// <summary>A leg's failed check, looked into and answered: a leg check is never retried here, so it is held or not.</summary>
    public async Task<FailureDecision> LookAtCheckAsync(FailureSite site, string output, Func<Task<string[]>> changedFiles, CancellationToken cancellationToken)
    {
        if (site.Flight is { } flight && HoldOf(flight) is not null)
        {
            return new FailureDecision(FailureAnswer.Held);
        }
        var look = await investigations.LookAtCheckAsync(site, output, changedFiles, cancellationToken);
        return Settle(site, PlaceKey(site), look, null, cache: false);
    }

    private FailureDecision Settle(FailureSite site, string key, FailureLook look, string? retriedSignature, bool cache = true)
    {
        FailureDecision decision;
        if (!look.Read)
        {
            // Nothing read: after a retry its run may not have failed yet; before one, today's handling goes on.
            decision = retriedSignature is not null ? new FailureDecision(FailureAnswer.Retrying) : new FailureDecision(FailureAnswer.Unknown);
            if (retriedSignature is not null)
            {
                return decision;
            }
        }
        else if (look.Own.Count > 0 || look.Untouched.Count == 0)
        {
            // A mixed run is decided on the PR's own failures; the base-confirmed ones are already filed by the look.
            decision = new FailureDecision(FailureAnswer.Touched, look.Untouched.FirstOrDefault());
        }
        else if (retriedSignature is not null)
        {
            decision = look.Untouched.FirstOrDefault(f => f.Signature == retriedSignature) is { } again ? Alert(site, again) : new FailureDecision(FailureAnswer.Unknown);
        }
        else
        {
            decision = FirstOf(site, look);
        }
        // A look that could not file is not kept, so the next one files.
        if (cache && !look.Unfiled && decision.Answer != FailureAnswer.Retry)
        {
            lock (_lock)
            {
                (retriedSignature is null ? _first : _after)[key] = decision;
            }
        }
        return decision;
    }

    private FailureDecision FirstOf(FailureSite site, FailureLook look)
    {
        // An open alert for any of its failures: this PR joins it.
        foreach (var finding in look.Untouched)
        {
            if (OpenAlertFor(site.Name, finding.Signature) is not null)
            {
                return Alert(site, finding);
            }
        }
        // Another flight or PR hit the same failure before: the second occurrence is the repeat.
        if (look.Untouched.FirstOrDefault(f => f.Others) is { } other)
        {
            return Alert(site, other);
        }
        // A leg check has nothing to retry here: the first failure only files the investigation, as before.
        return new FailureDecision(site.Where == FailureWhere.LegCheck ? FailureAnswer.Unknown : FailureAnswer.Retry, look.Untouched[0]);
    }

    /// <summary>
    /// A failure of a leg check that the finish passed (#752: a test the leg does not touch), told to the tower when it is a repeat: an
    /// alert is open for it, or another flight or PR hit it before. The alert opens or is joined, holding the flights it hit before, but
    /// not this one: its leg passed, so there is nothing of it to hold or to run again. No alert when nobody live would be named on it.
    /// </summary>
    public FailureDecision AlertOnPassedCheck(FailureSite site, FailureFinding finding)
    {
        if (OpenAlertFor(site.Name, finding.Signature) is null)
        {
            // A first alert names the flights and hand PRs the failure hit before; with none of them still live it would ring for nothing.
            // Another flight's passed leg check is an occurrence but no hit (Alert leaves it off the holds), so it does not count: an alert
            // opened for those alone would hold nothing.
            if (!finding.Others || !investigations.Ledger.Of(site.Name, finding.Signature).Any(r =>
                r.Ended is null && r.Where != FailureWhere.PassedLegCheck
                && (r.Flight is { Length: > 0 } code
                    ? code != finding.Investigation && code != site.Flight && state.Flights().FirstOrDefault(f => f.Code == code) is { State: not FlightState.Landed }
                    : r.Pr is not null)))
            {
                return new FailureDecision(FailureAnswer.Unknown, finding);
            }
        }
        return Alert(site, finding, holdSite: false);
    }

    /// <summary>Whether an alert is open for <paramref name="signature"/> in <paramref name="repo"/>.</summary>
    public bool HasOpenAlert(string repo, string signature) => OpenAlertFor(repo, signature) is not null;

    private FailureAlert? OpenAlertFor(string repo, string signature)
    {
        lock (_lock)
        {
            return Load().Alerts.FirstOrDefault(a => string.Equals(a.Repo, repo, StringComparison.OrdinalIgnoreCase) && a.Signature == signature);
        }
    }

    /// <summary>Notes that the retry of <paramref name="finding"/> at this place was made: a second failure of it there is the repeat.</summary>
    public void MarkRetried(FailureSite site, FailureFinding finding)
    {
        lock (_lock)
        {
            var store = Load();
            store.Retried[PlaceKey(site)] = (time.GetUtcNow(), finding.Signature);
            Save(store);
        }
    }

    /// <summary>
    /// The Handled line of a failure retried once, naming its investigation and the test; a flight's PR under its flight, a hand PR
    /// under its PR. <paramref name="what"/> says what was done (<c>queued again at 1234567</c>, <c>its failed checks run again</c>).
    /// </summary>
    public void SayRetried(FailureSite site, FailureFinding finding, string what)
    {
        var test = ShortOf(finding);
        var (name, row) = Naming(finding.Investigation, site.Name, finding.Issue);
        var named = $"{name} investigates";
        var flown = row is null ? "" : $" and flown as {row.Code}";
        var until = row is null ? "the investigation" : row.Code;
        var place = site.Flight is { Length: > 0 } flight ? $"{flight}'s PR #{site.Pr}" : $"{site.Name}#{site.Pr}";
        var subject = site.Flight is { Length: > 0 } code ? Verbs.FlightTarget(code) : Verbs.PrTarget(site.Repo, site.Pr ?? 0);
        if (finding.Signature.StartsWith(FailureInvestigations.CiFaultMark, StringComparison.Ordinal))
        {
            state.RaiseCard(CardBin.Handled, RetriedKind, subject, $"{place}: {what} once; CI cancelled a job",
                $"{test} {Where(site.Where)} at {CommitRefs.Short(site.Head)}, a CI fault, and {named}. The cause is to be found, filed as {site.Name}#{finding.Issue}{flown}"
                + $". The PR is retried once so it is not blocked; a rerun that passes does not settle it, and if it comes again the tower goes on alert and the flights hit by it are held until {until} lands or is withdrawn.",
                link: site.PrUrl);
            return;
        }
        state.RaiseCard(CardBin.Handled, RetriedKind, subject, $"{place}: {what} once; the failing test is not its own",
            $"{test} failed {Where(site.Where)} at {CommitRefs.Short(site.Head)}, a test the PR does not touch, and {named}. It is a bug with a cause to find, filed as {site.Name}#{finding.Issue}{flown}"
            + $". The PR is retried once so it is not blocked; if the same failure comes again the tower goes on alert and the flights hit by it are held until {until} lands or is withdrawn.",
            link: site.PrUrl);
    }

    private static string Where(string where) => where switch
    {
        FailureWhere.Queue => "in the merge queue",
        FailureWhere.LegCheck or FailureWhere.PassedLegCheck => "in a leg check",
        _ => "in the PR's checks",
    };

    private static string ShortOf(FailureFinding finding) =>
        finding.Test.Length > 0 ? FailureSignature.ShortOf(FailureSignature.NameOf(finding.Test))
        : finding.Signature.StartsWith(FailureInvestigations.CiFaultMark, StringComparison.Ordinal) ? finding.Signature[FailureInvestigations.CiFaultMark.Length..]
        : LegCommander.OneLine(finding.Message);

    /// <summary>
    /// A re-queue of a flight's PR through the landing routine (<see cref="LegCommander.LandPrAsync"/>) at <paramref name="head"/>, by the
    /// repo's merge method.
    /// </summary>
    public Task<LandOutcome> RequeueAsync(string repoPath, int number, string head, CancellationToken cancellationToken) =>
        LegCommander.LandPrAsync(github, repoPath, number, head, Legs?.Models.MergeMethod ?? "squash", cancellationToken);

    // What a card and a hold call an investigation: its flight's code while this node has the row (following the flights it was folded
    // into), else its issue, with the node it was moved to when the row says one. A flight this node does not know is never named.
    private (string Name, FlightRow? Row) Naming(string investigation, string repo, int issue)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var at = investigation;
        string? moved = null;
        while (at.Length > 0 && seen.Add(at))
        {
            if (state.Flights().FirstOrDefault(f => string.Equals(f.Code, at, StringComparison.OrdinalIgnoreCase)) is { } row)
            {
                if (row is { State: FlightState.Landed, FoldedInto: { Length: > 0 } into })
                {
                    at = into;
                    continue;
                }
                if (row.MovedTo is null)
                {
                    return (row.Code, row);
                }
                moved = row.MovedTo.To;
            }
            else if (state.ArchivedRow(at) is { } archived)
            {
                if (archived.FoldedInto is { Length: > 0 } into)
                {
                    at = into;
                    continue;
                }
                moved = archived.MovedTo;
            }
            break;
        }
        return (moved is null ? $"{repo}#{issue}" : $"{repo}#{issue} on {moved}", null);
    }

    private (string Name, FlightRow? Row) Naming(FailureAlert alert) => Naming(alert.Investigation, alert.Repo, alert.Issue);

    // The alert's checkout: what it kept, else a flight's of the repo (a held one first), else what the node's own repos say.
    private string? PathOf(FailureAlert alert)
    {
        if (alert.RepoPath.Length > 0)
        {
            return alert.RepoPath;
        }
        var flights = state.Flights();
        var held = alert.Holds.Select(h => flights.FirstOrDefault(f => f.Code == h.Flight)).FirstOrDefault(f => f is not null);
        return held?.RepoPath
            ?? flights.FirstOrDefault(f => string.Equals(f.Repo, alert.Repo, StringComparison.OrdinalIgnoreCase))?.RepoPath
            ?? RepoPathOf?.Invoke(alert.Repo);
    }

    private string SubjectOf(FailureAlert alert) =>
        Naming(alert).Row is { } row ? Verbs.FlightTarget(row.Code) : Verbs.RepoTarget(PathOf(alert) ?? alert.Repo);

    private CardRow? OpenCard(string id) => id.Length == 0 ? null : state.Cards(openOnly: true).FirstOrDefault(c => c.Id == id);

    private FailureDecision Alert(FailureSite site, FailureFinding finding, bool holdSite = true)
    {
        var flightSite = site.Flight is { Length: > 0 };
        var investigating = Naming(finding.Investigation, site.Name, finding.Issue).Row;
        // Nothing to hold the flights for: no investigation flight could be made, or it is over. Today's handling goes on.
        if (finding.Investigation.Length == 0 || finding.Over || investigating is { State: FlightState.Landed }
            || site.Flight == finding.Investigation || (flightSite && site.Flight == investigating?.Code))
        {
            return new FailureDecision(FailureAnswer.Unknown, finding);
        }
        lock (_lock)
        {
            var store = Load();
            var alert = store.Alerts.FirstOrDefault(a => string.Equals(a.Repo, site.Name, StringComparison.OrdinalIgnoreCase) && a.Signature == finding.Signature);
            var opened = alert is null;
            alert ??= new FailureAlert
            {
                Repo = site.Name, Signature = finding.Signature, Test = finding.Test, Message = finding.Message, Investigation = finding.Investigation, Issue = finding.Issue, At = time.GetUtcNow(),
            };
            var before = "";
            if (!opened && (!string.Equals(alert.Investigation, finding.Investigation, StringComparison.OrdinalIgnoreCase) || alert.Issue != finding.Issue)
                && (investigations.Ledger.IsOver(alert.Repo, alert.Investigation, alert.Issue) || Naming(alert).Row is not { State: not FlightState.Landed }))
            {
                before = Naming(alert).Name;
                alert.Investigation = finding.Investigation;
                alert.Issue = finding.Issue;
                alert.Link = "";
                _asked.Remove(alert);
            }
            alert.RepoPath = site.RepoPath;
            alert.Where = site.Where;
            if (site.PrUrl is { } url && url.LastIndexOf("/pull/", StringComparison.Ordinal) is var slash and > 0)
            {
                alert.Link = $"{url[..slash]}/issues/{alert.Issue.ToString(CultureInfo.InvariantCulture)}";
            }
            if (opened)
            {
                store.Alerts.Add(alert);
                // Every flight and hand PR the failure hit before this one, under an investigation still counting, is on the alert from the start.
                foreach (var record in investigations.Ledger.Of(site.Name, finding.Signature))
                {
                    // A leg check the finish passed is in the ledger as an occurrence, but its flight was not hit: it is not on the alert.
                    if (record.Where == FailureWhere.PassedLegCheck || record.Ended is not null)
                    {
                        continue;
                    }
                    Add(alert, record.Flight, record.Pr, record.Where, record.Head, site.Name);
                }
            }
            if (holdSite)
            {
                Add(alert, site.Flight, site.Pr, site.Where, site.Head, site.Name);
            }
            if (finding.RunId > 0)
            {
                alert.Run = finding.RunId;
            }
            Rename(alert);
            if (before.Length > 0 && OpenCard(alert.Card) is { } old)
            {
                alert.Card = "";
                Leave(old, alert, $"the investigation of {before} is over and the failure came again: {alert.Named} investigates it now");
            }
            Say(alert, raise: true);
            Save(store);
        }
        return new FailureDecision(!holdSite ? FailureAnswer.Unknown : flightSite ? FailureAnswer.Held : FailureAnswer.Listed, finding);
    }

    // A flight that is still flying is held; a hand PR is listed. The alert's investigation flight is neither.
    private void Add(FailureAlert alert, string? flight, int? pr, string where, string head, string repo)
    {
        if (flight is { Length: > 0 })
        {
            if (flight == alert.Investigation || flight == Naming(alert).Row?.Code
                || state.Flights().FirstOrDefault(f => f.Code == flight) is not { State: not FlightState.Landed })
            {
                return;
            }
            var hold = new FailureHold(flight, pr, where, head, ReasonFor(alert), time.GetUtcNow());
            var at = alert.Holds.FindIndex(h => h.Flight == flight);
            if (at >= 0)
            {
                alert.Holds[at] = hold with { At = alert.Holds[at].At };
            }
            else
            {
                alert.Holds.Add(hold);
            }
        }
        else if (pr is { } number && $"{repo}#{number}" is var listed && !alert.Listed.Contains(listed))
        {
            alert.Listed.Add(listed);
        }
    }

    private string ReasonFor(FailureAlert alert) => $"held for {Naming(alert).Name}: {alert.Short}";

    // Keeps the holds' words on what the investigation is called now; says whether anything changed.
    private bool Rename(FailureAlert alert)
    {
        var name = Naming(alert).Name;
        var was = alert.Named.Length > 0 ? alert.Named : alert.Investigation;
        alert.Named = name;
        for (var i = 0; i < alert.Holds.Count; i++)
        {
            alert.Holds[i] = alert.Holds[i] with { Reason = ReasonFor(alert) };
        }
        return was != name;
    }

    // A card that <paramref name="leaving"/> is no longer on: rewritten for the alerts still about its subject, else closed.
    private void Leave(CardRow card, FailureAlert leaving, string outcome)
    {
        var rest = Load().Alerts.Where(a => !ReferenceEquals(a, leaving) && SubjectOf(a) == card.Subject).ToArray();
        if (rest.Length > 0)
        {
            var (title, detail, choices, summary, link) = Compose(rest);
            state.UpdateCard(card.Id, title, detail, choices, link, summary: summary);
        }
        else
        {
            state.CloseCard(card.Id, outcome, "node");
        }
    }

    // One Ring card a subject: raised when the alert opens, kept up to date as flights join. Alerts whose investigation shares a subject
    // (one flight, or one repo's issues when none has a row here) share the card. The watchtower is told it by the node's own messaging,
    // as every open card that is not a Handled line is. With raise false an open card is rewritten and a dismissed one stays dismissed.
    private void Say(FailureAlert alert, bool raise)
    {
        var subject = SubjectOf(alert);
        if (OpenCard(alert.Card) is { } old && old.Subject != subject)
        {
            alert.Card = "";
            var (now, _) = Naming(alert);
            Leave(old, alert, $"{now} is what is looking now: the alert is said on its own card");
            raise = true;
        }
        var group = Load().Alerts.Where(a => SubjectOf(a) == subject).ToArray();
        var (title, detail, choices, summary, link) = Compose(group);
        if (state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == AlertKind && c.Subject == subject) is { } card)
        {
            state.UpdateCard(card.Id, title, detail, choices, card.Link ?? link, summary: summary);
            alert.Card = card.Id;
        }
        else if (raise)
        {
            alert.Card = state.RaiseCard(CardBin.Ring, AlertKind, subject, title, detail, choices, summary: summary, link: link).Id;
        }
    }

    private (string Title, string Detail, CardChoice[] Choices, string Summary, string? Link) Compose(FailureAlert[] group)
    {
        var alert = group[0];
        var (name, row) = Naming(alert);
        var held = group.Sum(a => a.Holds.Count);
        var listed = group.Sum(a => a.Listed.Count);
        var counts = (held > 0 ? $", {held} {(held == 1 ? "flight" : "flights")} held" : "")
            + (listed > 0 ? $", {listed} hand {(listed == 1 ? "PR" : "PRs")} listed" : "");
        var urgent = row is null ? "Nothing to do." : "Nothing to do unless the investigation should come first: Make it urgent says so.";
        CardChoice[] choices = row is null ? []
            : [new CardChoice { Label = $"Make {row.Code} urgent", Verb = Verbs.FlightPriority, Target = Verbs.FlightTarget(row.Code), Args = ["urgent"] }];
        var link = alert.Link.Length > 0 ? alert.Link : null;
        if (group.Length == 1)
        {
            var title = $"{alert.Short} {(alert.CiFault ? "again, a CI fault" : "fails again")}: the tower is on alert, {name} investigates{counts}";
            var summary = $"{alert.Short} {(alert.CiFault ? "has happened in more than one PR, a CI fault" : "has failed in more than one PR that does not touch it")}. {name} looks for the cause; the flights it hit are held, with no go-around, re-queue or rerun, until it lands or is withdrawn. {urgent}";
            return (title, Detail(alert), choices, summary, link);
        }
        var names = string.Join(", ", group.Select(a => Naming(a).Name).Distinct(StringComparer.Ordinal));
        return ($"{group.Length} failures have the tower on alert: {names} {(names.Contains(',') ? "investigate" : "investigates")}{counts}",
            string.Join("\n\n", group.Select(Detail)), choices,
            $"{group.Length} failures came again in more than one PR. {names} look for the causes; the flights they hit are held until each lands or is withdrawn. {urgent}", link);
    }

    private string Detail(FailureAlert alert)
    {
        var (name, row) = Naming(alert);
        var looking = row is null ? $"{name} (priority high)" : $"{name} ({alert.Repo}#{alert.Issue}, priority high)";
        var where = Where(alert.Where.Length > 0 ? alert.Where : alert.Holds.FirstOrDefault()?.Where ?? "");
        var lines = new List<string>
        {
            alert.CiFault
                ? $"{alert.Short} happened a second time ({where}): a CI fault, not a test, so the tower is on alert and the cause is being looked for in {looking}. A rerun that passes does not settle it."
                : $"{alert.Short} failed a second time in a PR that does not touch it ({where}), so the tower is on alert: the cause is being looked for in {looking}.",
            "",
        };
        if (!alert.CiFault)
        {
            lines.Add($"Test: {(alert.Test.Length > 0 ? alert.Test : "none, an error line")}");
            lines.Add($"Assertion message: {alert.Message}");
            lines.Add("");
        }
        lines.Add(alert.Holds.Count > 0 ? "Held, with no go-around, re-queue or rerun until the investigation lands or is withdrawn:" : "Held: none.");
        lines.AddRange(alert.Holds.Select(h => $"- {h.Flight}{(h.Pr is { } pr ? $" (PR #{pr})" : "")}, failed {Where(h.Where)} at {CommitRefs.Short(h.Head)}"));
        if (alert.Listed.Count > 0)
        {
            lines.Add("");
            lines.Add($"Hand PRs it hit, listed and not held: {string.Join(", ", alert.Listed)}.");
        }
        lines.Add("");
        lines.Add($"When {name} lands, or its investigation is withdrawn, each hold is released: a queue removal is re-queued, failed CI is run again, a leg check is run again. A failure that comes again after that gets a new investigation.");
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Releases the holds of every alert whose investigation is over (its flight landed here, its ledger records ended by a withdrawal, or,
    /// with no row here, its issue closed), each with a Handled line saying which, and does what each was held from: a queue removal is
    /// re-queued through the landing routine, failed CI is run again, a leg check is run again. Closes the alert and its card. An alert
    /// still investigating has its card and holds brought up to date with what the investigation is called now. Run at every look.
    /// </summary>
    public async Task ReleaseLandedAsync(CancellationToken cancellationToken)
    {
        FailureAlert[] open;
        lock (_lock)
        {
            open = [.. Load().Alerts];
        }
        foreach (var alert in open)
        {
            var (investigation, issue) = (alert.Investigation, alert.Issue);
            var over = await OverAsync(alert, cancellationToken);
            FailureHold[] holds;
            lock (_lock)
            {
                // Moved to a new investigation while GitHub was asked: it is judged at the next look.
                if (!Load().Alerts.Contains(alert) || alert.Investigation != investigation || alert.Issue != issue)
                {
                    continue;
                }
                if (over is null)
                {
                    if (Rename(alert))
                    {
                        // Only a card still open is rewritten: a dismissed one is not raised again for a new name.
                        Say(alert, raise: false);
                        Save(Load());
                    }
                    continue;
                }
                holds = [.. alert.Holds];
                // The holds are let go first, so nothing below is refused as held.
                alert.Holds.Clear();
                Save(Load());
            }
            foreach (var hold in holds)
            {
                string said;
                try
                {
                    said = await ReleaseAsync(alert, hold, cancellationToken);
                }
                catch (Exception ex) when (ex is FlightException or IOException)
                {
                    said = $"it could not be redone: {ex.Message}";
                }
                state.RaiseCard(CardBin.Handled, ReleasedKind, Verbs.FlightTarget(hold.Flight), $"{hold.Flight} is released from its hold: {over}, {said}",
                    $"{hold.Flight} was {hold.Reason}, its failure {Where(hold.Where)} at {CommitRefs.Short(hold.Head)}. {char.ToUpperInvariant(over[0])}{over[1..]}, so the hold is released and {said}.");
            }
            lock (_lock)
            {
                var store = Load();
                // A flight that joined while the others were released keeps the alert, to be released at the next look; one that moved it keeps it too.
                if (alert.Holds.Count == 0 && alert.Investigation == investigation && alert.Issue == issue)
                {
                    store.Alerts.Remove(alert);
                    _asked.Remove(alert);
                    Retire(alert, $"{over}: the holds are released");
                }
                // What each was held from was just done again, which is its retry: a failure of it again is read after the time a retry is given.
                foreach (var hold in holds)
                {
                    var key = PlaceKey(new FailureSite(alert.Repo, "", hold.Pr, hold.Flight, hold.Head, hold.Where));
                    store.Retried[key] = (time.GetUtcNow(), alert.Signature);
                    _first.Remove(key);
                    _after.Remove(key);
                }
                Save(store);
            }
        }
    }

    // The card of an alert just taken off the list, and any other alert card about its subject that no alert is left for.
    private void Retire(FailureAlert alert, string outcome)
    {
        // A card a person dismissed may have been raised again by another alert on the subject, so the alert's own id is not the only way.
        var card = OpenCard(alert.Card) ?? state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == AlertKind && c.Subject == SubjectOf(alert));
        var subject = card?.Subject ?? SubjectOf(alert);
        if (card is not null)
        {
            Leave(card, alert, outcome);
        }
        if (!Load().Alerts.Any(a => SubjectOf(a) == subject))
        {
            state.CloseCardsAbout(subject, outcome, AlertKind);
        }
    }

    // How the alert's investigation ended, as its release says it; null while it is still looking. A row here costs no GitHub read; without
    // one GitHub is asked at most once in AskEvery, and no answer or an open issue keeps the holds.
    private async Task<string?> OverAsync(FailureAlert alert, CancellationToken cancellationToken)
    {
        var (name, row) = Naming(alert);
        var ended = investigations.Ledger.IsOver(alert.Repo, alert.Investigation, alert.Issue);
        var withdrawn = $"the investigation of {name} was withdrawn";
        if (row is { State: FlightState.Landed })
        {
            return $"{name} landed";
        }
        if (row is not null || PathOf(alert) is not { } path)
        {
            return ended ? withdrawn : null;
        }
        lock (_lock)
        {
            if (!ended && _asked.TryGetValue(alert, out var at) && time.GetUtcNow() - at < AskEvery)
            {
                return null;
            }
            _asked[alert] = time.GetUtcNow();
        }
        var standing = await investigations.StandingOfAsync(path, alert.Investigation, alert.Issue, cancellationToken);
        return standing.Standing switch
        {
            InvestigationStanding.Landed => $"{name} landed",
            _ when ended => withdrawn,
            InvestigationStanding.Dropped => $"{alert.Repo}#{alert.Issue} was closed",
            _ => null,
        };
    }

    private async Task<string> ReleaseAsync(FailureAlert alert, FailureHold hold, CancellationToken cancellationToken)
    {
        if (state.Flights().FirstOrDefault(f => f.Code == hold.Flight) is not { State: FlightState.Flying } flight)
        {
            return "its flight is not flying any more, so there is nothing to redo";
        }
        switch (hold.Where)
        {
            case FailureWhere.Queue:
            {
                var pr = await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken);
                if (pr is not { State: "OPEN" } || (hold.Pr is { } held && pr.Number != held))
                {
                    return "its PR is not open any more, so it is not queued again";
                }
                var outcome = await RequeueAsync(flight.RepoPath, pr.Number, pr.Head, cancellationToken);
                return outcome.Kind switch
                {
                    LandKind.Queued => $"#{pr.Number} is queued again at {CommitRefs.Short(outcome.Head)}",
                    LandKind.Merged => $"#{pr.Number} merged at {CommitRefs.Short(outcome.Head)}",
                    LandKind.Armed => $"#{pr.Number}'s merge is armed at {CommitRefs.Short(outcome.Head)}",
                    LandKind.RetryLater => $"GitHub did not answer, so #{pr.Number} is queued again by its card",
                    _ => $"GitHub refused to queue #{pr.Number} again: {LegCommander.OneLine(outcome.Said ?? "no reason given")}",
                };
            }
            case FailureWhere.Ci:
            {
                if (hold.Pr is not { } number)
                {
                    return "it has no PR to run checks of";
                }
                if (Legs is not null && await Legs.UnpushedHeadAsync(flight, cancellationToken) is { } unpushed)
                {
                    return $"{unpushed}, so #{number}'s failed checks are not run again on a head without them";
                }
                var runs = await github.RerunFailedChecksAsync(flight.RepoPath, number, cancellationToken);
                return runs > 0 ? $"#{number}'s failed checks run again" : $"#{number} had no failed run to run again";
            }
            default:
                return RerunLegCheck is { } rerun ? await rerun(flight.Code, cancellationToken)
                    : Legs is null ? "its leg check is run again by its card" : await Legs.RerunHeldCheckAsync(flight.Code, cancellationToken);
        }
    }

    // ---- the file: alerts and retries, kept so a restart keeps the holds ----

    private Store Load()
    {
        if (_store is not null)
        {
            return _store;
        }
        var store = new Store();
        try
        {
            if (file is not null && File.Exists(file))
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
                var root = doc.RootElement;
                if (root.TryGetProperty("retried", out var retried))
                {
                    foreach (var item in retried.EnumerateArray())
                    {
                        if (Text(item, "key") is { } key && Text(item, "signature") is { } signature && Time(item, "at") is { } at)
                        {
                            store.Retried[key] = (at, signature);
                        }
                    }
                }
                if (root.TryGetProperty("alerts", out var alerts))
                {
                    foreach (var item in alerts.EnumerateArray())
                    {
                        if (ReadAlert(item) is { } alert)
                        {
                            store.Alerts.Add(alert);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // A broken or unreadable file is an empty store: the next failure writes it afresh.
        }
        return _store = store;
    }

    private static string? Text(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Time(JsonElement item, string name) =>
        Text(item, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;

    private static FailureAlert? ReadAlert(JsonElement item)
    {
        if (Text(item, "repo") is not { } repo || Text(item, "signature") is not { } signature || Text(item, "investigation") is not { } investigation || Time(item, "at") is not { } at)
        {
            return null;
        }
        var alert = new FailureAlert
        {
            Repo = repo, Signature = signature, Test = Text(item, "test") ?? "", Message = Text(item, "message") ?? "", Investigation = investigation,
            Issue = item.TryGetProperty("issue", out var issue) && issue.TryGetInt32(out var number) ? number : 0, At = at,
            Card = Text(item, "card") ?? "", Run = item.TryGetProperty("run", out var run) && run.TryGetInt64(out var id) ? id : 0,
            RepoPath = Text(item, "repoPath") ?? "", Where = Text(item, "seen") ?? "", Link = Text(item, "link") ?? "", Named = Text(item, "named") ?? "",
        };
        if (item.TryGetProperty("holds", out var holds))
        {
            foreach (var hold in holds.EnumerateArray())
            {
                if (Text(hold, "flight") is { } flight && Time(hold, "at") is { } held)
                {
                    alert.Holds.Add(new FailureHold(flight, hold.TryGetProperty("pr", out var pr) && pr.TryGetInt32(out var n) ? n : null, Text(hold, "where") ?? "", Text(hold, "head") ?? "", Text(hold, "reason") ?? "", held));
                }
            }
        }
        if (item.TryGetProperty("listed", out var listed))
        {
            alert.Listed.AddRange(listed.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.String).Select(l => l.GetString()).OfType<string>());
        }
        return alert;
    }

    private void Save(Store store)
    {
        if (file is null)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(file)));
            var temp = file + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                json.WriteStartObject();
                json.WriteStartArray("retried");
                foreach (var (key, made) in store.Retried)
                {
                    json.WriteStartObject();
                    json.WriteString("key", key);
                    json.WriteString("signature", made.Signature);
                    json.WriteString("at", made.At.ToString("O", CultureInfo.InvariantCulture));
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteStartArray("alerts");
                foreach (var a in store.Alerts)
                {
                    json.WriteStartObject();
                    json.WriteString("repo", a.Repo);
                    json.WriteString("signature", a.Signature);
                    json.WriteString("test", a.Test);
                    json.WriteString("message", a.Message);
                    json.WriteString("investigation", a.Investigation);
                    json.WriteNumber("issue", a.Issue);
                    json.WriteString("at", a.At.ToString("O", CultureInfo.InvariantCulture));
                    json.WriteString("card", a.Card);
                    json.WriteNumber("run", a.Run);
                    json.WriteString("repoPath", a.RepoPath);
                    json.WriteString("seen", a.Where);
                    json.WriteString("link", a.Link);
                    json.WriteString("named", a.Named);
                    json.WriteStartArray("holds");
                    foreach (var h in a.Holds)
                    {
                        json.WriteStartObject();
                        json.WriteString("flight", h.Flight);
                        if (h.Pr is { } pr)
                        {
                            json.WriteNumber("pr", pr);
                        }
                        json.WriteString("where", h.Where);
                        json.WriteString("head", h.Head);
                        json.WriteString("reason", h.Reason);
                        json.WriteString("at", h.At.ToString("O", CultureInfo.InvariantCulture));
                        json.WriteEndObject();
                    }
                    json.WriteEndArray();
                    json.WriteStartArray("listed");
                    foreach (var l in a.Listed)
                    {
                        json.WriteStringValue(l);
                    }
                    json.WriteEndArray();
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            AtomicFile.Replace(temp, file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error.WriteLine($"failures: could not write {file}: {ex.Message}");
        }
    }
}
