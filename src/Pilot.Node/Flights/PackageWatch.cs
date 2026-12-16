using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The node's watch on the packages held flights wait for (<see cref="FlightRow.PackageWaits"/>): a flight that landed with a
/// release has its consumers held until the package can be fetched from nuget.org. Each wait is looked at on a backoff
/// (<see cref="FirstDelay"/>, doubling to <see cref="MaxDelay"/>); one that is met is dropped, and the flight flies when
/// nothing else holds it. A package that does not come is one ring card, once per wait: <see cref="PublishGrace"/> after the
/// producer's publish run on the merge commit succeeded, at once when that run failed, and after <see cref="NoRunGrace"/>
/// when it never ran. The card names the run, its conclusion and the version expected against the latest published, and
/// offers the way out: <c>fly anyway</c> (<see cref="Verbs.FlyAnyway"/>) drops the wait and lets the flight fly.
/// A leg held for a package its restore could not find (<see cref="LegRow.Hold"/>) is watched the same way, on the same
/// backoff and with the same one card, and is started afresh once the package is up.
/// </summary>
/// <remarks>
/// The backoff is kept in memory: a node restarted mid-wait looks at once and backs off afresh, which costs a call. The wait
/// and whether it was said to be late are the flight's, so a restart loses neither.
/// </remarks>
public sealed class PackageWatch(NodeState state, FlightCommander flights, INuGetFeed feed, IGitHub github, TimeProvider time, LegCommander? legs = null) : BackgroundService
{
    /// <summary>Where this says what it would have said on stderr: the node's log (pilot #416), nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The kind of ring card raised for a package that did not come.</summary>
    public const string LateKind = "package-late";

    /// <summary>How often the watch looks for a wait that is due.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The delay before a wait is looked at again after its first look; it doubles each look.</summary>
    public TimeSpan FirstDelay { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>The longest the delay between looks gets.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long after the publish run succeeded the package may take to show on nuget.org before it is late.</summary>
    public TimeSpan PublishGrace { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long after the land the push may take to start its run before it is said never to have run. As long as
    /// <see cref="PublishGrace"/>: GitHub has created a push run 12 minutes after its commit (DIR.Lib), and the card escalates the wait,
    /// so a card rung too early would leave a later failing run without the card that names its conclusion.
    /// </summary>
    public TimeSpan NoRunGrace { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>How long after the land a publish run may stay unfinished before it is rung for.</summary>
    public TimeSpan RunStuckAfter { get; init; } = TimeSpan.FromHours(2);

    // By flight, package and producer: how often it was looked at, and when it is next due.
    private readonly Dictionary<(string Flight, string Id, string Producer), (int Looks, DateTimeOffset Next)> _due = [];

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, time, stopping);
                await LookAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Outlive anything one look throws: a dead watch holds a flight for good, silently.
                await Error.WriteLineAsync($"package watch: one look failed, looking again: {ex.Message}");
            }
        }
    }

    /// <summary>One look at every wait that is due: the met are dropped, the late are rung for.</summary>
    public async Task LookAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var listed = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.OrdinalIgnoreCase);
        var live = new HashSet<(string, string, string)>();

        async Task<IReadOnlyList<string>?> VersionsAsync(string id)
        {
            if (!listed.TryGetValue(id, out var versions))
            {
                try
                {
                    versions = await feed.VersionsAsync(id, cancellationToken);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException && !cancellationToken.IsCancellationRequested)
                {
                    // nuget.org not answering is no news about the package: the next look asks again.
                    versions = null;
                }
                listed[id] = versions;
            }
            return versions;
        }

        // One wait, a flight's or a leg's: the version that met it, or null while it is not met, in which case it is looked at
        // again on its backoff and rung for once when it is late. A met wait is dropped by the caller.
        async Task<string?> LookAtAsync(string subject, string target, string verb, PackageWait wait, CardChoice way, Func<Task> markLate)
        {
            var key = (subject, wait.Id, wait.Producer);
            live.Add(key);
            if (_due.TryGetValue(key, out var known) && known.Next > now)
            {
                return null;
            }
            var versions = await VersionsAsync(wait.Id);
            if (versions is not null && await UpAsync(wait, versions, cancellationToken) is { } up)
            {
                return up;
            }
            var looks = known.Looks + 1;
            var delay = TimeSpan.FromTicks(Math.Min(MaxDelay.Ticks, FirstDelay.Ticks << Math.Min(looks - 1, 20)));
            _due[key] = (looks, now + delay);
            if (!wait.Escalated && await LateAsync(subject, verb, wait, versions, now, cancellationToken) is { } late)
            {
                // The card first: a node that stops between the two says it twice, never not at all.
                state.RaiseCard(CardBin.Ring, LateKind, target, late.Title, late.Detail, [way]);
                await markLate();
            }
            return null;
        }

        foreach (var flight in state.Flights().Where(f => f.State != FlightState.Landed && f.PackageWaits.Length > 0))
        {
            var met = new List<(string Id, string Producer)>();
            var found = new Dictionary<(string Id, string Producer), string>();
            foreach (var wait in flight.PackageWaits)
            {
                if (await LookAtAsync(flight.Code, Verbs.FlightTarget(flight.Code), "waits for", wait,
                        new CardChoice { Label = "Fly without the package", Verb = Verbs.FlyAnyway, Target = Verbs.FlightTarget(flight.Code) },
                        () => flights.MarkPackageWaitLateAsync(flight.Code, wait.Id, wait.Producer, cancellationToken)) is { } up)
                {
                    met.Add((wait.Id, wait.Producer));
                    found[(wait.Id, wait.Producer)] = up;
                }
            }
            if (met.Count > 0)
            {
                // The version that met each wait goes on the flight, so its next leg bumps the pin to it (PIL802).
                await flights.DropPackageWaitsAsync(flight.Code, met, cancellationToken, found);
            }
        }

        // A leg held for a package its restore could not find: the same look, the same backoff, the same one card; once the
        // version is up the hold is cleared and the leg starts afresh.
        if (legs is not null)
        {
            foreach (var leg in state.Legs().Where(l => l.State == LegState.Planned))
            {
                if (leg.Hold is not { } legHold)
                {
                    continue;
                }
                var subject = $"{leg.Flight}/{leg.Name}";
                if (await LookAtAsync(subject, Verbs.LegTarget(leg.Flight, leg.Name), "holds for", legHold,
                        new CardChoice { Label = "Start without the package", Verb = Verbs.StartLeg, Target = Verbs.LegTarget(leg.Flight, leg.Name), Args = ["anyway"] },
                        () => legs.MarkHoldLateAsync(leg.Flight, leg.Name, cancellationToken)) is { } up)
                {
                    await legs.ResumeHeldAsync(leg.Flight, leg.Name, up, cancellationToken);
                }
            }
        }
        foreach (var key in _due.Keys.Where(k => !live.Contains(k)).ToList())
        {
            _due.Remove(key);
        }
    }

    /// <summary>
    /// The version of the wait's line that is newer than its floor (<see cref="PackageWait.Above"/>) and at least the one a
    /// restore asked for (<see cref="PackageWait.Wanted"/>), listed and with its .nupkg fetchable; null while there is none.
    /// </summary>
    private async Task<string?> UpAsync(PackageWait wait, IReadOnlyList<string> versions, CancellationToken cancellationToken)
    {
        int[]? floor = null;
        if (wait.Above is { } above && !PackageVersions.TryParse(above, out floor))
        {
            floor = null;
        }
        int[]? wanted = null;
        if (wait.Wanted is { } asked && !PackageVersions.TryParse(asked, out wanted))
        {
            wanted = null;
        }
        foreach (var version in PackageVersions.InLine(versions, wait.Line).Take(3))
        {
            PackageVersions.TryParse(version, out var parts);
            if (floor is not null && PackageVersions.Compare(parts, floor) <= 0)
            {
                // Newest first: nothing further down is newer than the floor either.
                return null;
            }
            if (wanted is not null && PackageVersions.Compare(parts, wanted) < 0)
            {
                return null;
            }
            try
            {
                if (await feed.HasPackageAsync(wait.Id, version, cancellationToken))
                {
                    return version;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }
        return null;
    }

    private sealed record Late(string Title, string Detail);

    /// <summary>
    /// Why the package is late, when it is: read from the producer's runs on the merge commit. Null while it is not yet late: the
    /// publish run is still going, or succeeded less than <see cref="PublishGrace"/> ago.
    /// </summary>
    private async Task<Late?> LateAsync(string subject, string verb, PackageWait wait, IReadOnlyList<string>? versions, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var inv = CultureInfo.InvariantCulture;
        // A producer that is a repo, not a flight (a sibling's merged release a leg holds for), carries its clone on the wait.
        var producerRepo = state.Flights().FirstOrDefault(f => f.Code == wait.Producer)?.RepoPath ?? wait.RepoPath;
        var waited = now - wait.Since;

        // A hold nobody is known to publish: no run to read, late once the grace is up, and the card says so.
        if (wait.HasNoProducer)
        {
            return waited < NoRunGrace ? null : Card(subject, verb, wait, versions, $"no producer is known for {wait.Id} {wait.Wanted ?? wait.Line} (no flight, release or sibling clone publishes it), so no publish run can be looked for; start the leg anyway or fix the pin");
        }

        string? run = null;
        if (wait.Commit is { Length: > 0 } commit && producerRepo is not null)
        {
            WorkflowRun[] runs;
            try
            {
                runs = await github.WorkflowRunsAsync(producerRepo, commit, cancellationToken);
            }
            catch (FlightException ex)
            {
                // GitHub not answering: the package is late all the same once the grace is up, and the card says what could not be read.
                if (waited < PublishGrace)
                {
                    return null;
                }
                return Card(subject, verb, wait, versions, $"{wait.Producer}'s publish run could not be read ({ex.Message})");
            }
            // The run of the workflow that pushes packages, when it is known: another workflow's fast push run says nothing of the package.
            if (runs.FirstOrDefault(r => r.Event == "push" && (wait.Workflow is null || string.Equals(r.Name, wait.Workflow, StringComparison.Ordinal))) is not { } publish)
            {
                // A push starts its run within seconds; none by now means it never ran.
                return waited < NoRunGrace ? null : Card(subject, verb, wait, versions, $"no {(wait.Workflow is null ? "workflow run" : $"{wait.Workflow} run")} on {CommitRefs.Short(commit)} was started by its push, so {wait.Producer}'s publish never ran");
            }
            run = $"{wait.Producer}'s publish run {publish.Name} #{publish.Id.ToString(inv)} ({publish.Url})";
            if (publish.Status != "completed")
            {
                return waited < RunStuckAfter ? null : Card(subject, verb, wait, versions, $"{run} is still {publish.Status.Replace('_', ' ')} after {Span(waited)}");
            }
            var conclusion = publish.Conclusion ?? "unknown";
            if (conclusion == "success")
            {
                var since = now - (publish.CompletedAt ?? wait.Since);
                if (since < PublishGrace)
                {
                    return null;
                }
                // An id nuget.org has never had at any version, past the grace after its run succeeded, is not slow to index: the
                // run does not push it (pilot #1544: DIR345 waited for eight ids nothing packs, and its ring was judged quiet as
                // "most likely just slow to be indexed").
                return versions is { Count: 0 }
                    ? Card(subject, verb, wait, versions, $"{run} concluded success {Span(since)} ago, and nuget.org has never had {wait.Id} at any version, so that run most likely does not push it and this wait will not end by itself: let {subject} go without it, or make the publish push it", never: true)
                    : Card(subject, verb, wait, versions, $"{run} concluded success {Span(since)} ago");
            }
            return Card(subject, verb, wait, versions, $"{run} concluded {conclusion}");
        }

        // No merge commit known, so no run to read: late by the clock alone.
        return waited < PublishGrace ? null : Card(subject, verb, wait, versions, $"{wait.Producer} landed {Span(waited)} ago, and GitHub did not say which commit its PR merged as, so its publish run is unknown");
    }

    private static Late Card(string subject, string verb, PackageWait wait, IReadOnlyList<string>? versions, string why, bool never = false)
    {
        var latest = versions is null ? "unreadable: nuget.org did not answer"
            : PackageVersions.InLine(versions, wait.Line).FirstOrDefault() is { } newest ? newest : $"none of {wait.Line}";
        var expected = wait.Wanted is { } wanted ? $"{wait.Id} {wanted} or a later version of {wait.Line}"
            : wait.Above is { } above ? $"a version of {wait.Line} newer than {above}" : $"a version of {wait.Line}";
        return new Late(
            $"{subject} {verb} {wait.Id} {wait.Wanted ?? wait.Line}, which {(never ? "nuget.org has never had: its publish does not push it" : "is not on nuget.org")}",
            $"{why}; expected {expected} on nuget.org, latest published: {latest}. {subject} stays held until it appears");
    }

    private static string Span(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{span.TotalHours:0.#} h" : $"{Math.Max(1, (int)span.TotalMinutes)} min";
}
