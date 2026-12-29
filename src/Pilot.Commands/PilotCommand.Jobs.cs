using System.CommandLine;
using System.Globalization;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

public static partial class PilotCommand
{
    /// <summary>Whether <paramref name="folder"/> is <paramref name="root"/> or lies under it, by real paths (a junction is judged by where it lands), ignoring case on Windows.</summary>
    public static bool IsUnder(string folder, string root)
    {
        static string Slashed(string path) => Path.TrimEndingDirectorySeparator(RealPath(path)) + Path.DirectorySeparatorChar;
        return Slashed(folder).StartsWith(Slashed(root), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>The full path with every existing junction or symlink along it followed, so two names for one folder compare equal.</summary>
    public static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        var current = root;
        foreach (var part in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                if (new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true) is { } target)
                {
                    current = target.FullName;
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return current;
    }

    /// <summary>
    /// A job in a line: <c>j3  running  dotnet test  (se1-tia1-parser, 4m)  [pwsh]</c>, the shell that ran it, then its step or how it ended.
    /// A pause says since when (<see cref="LocalMoment.Of"/> against <paramref name="now"/>, in <paramref name="zone"/>), who and why, the
    /// reason whole only with <paramref name="whole"/>.
    /// </summary>
    internal static string JobLine(JobRow job, IEnumerable<LegRow>? legs = null, DateTimeOffset? now = null, TimeZoneInfo? zone = null, bool whole = false)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var state = job.State.ToString().ToLowerInvariant();
        if (job.Kind == JobKind.Bench)
        {
            state += " bench";
        }
        if (job.Kept is not null)
        {
            state += " kept";
            if (job.Kept is { Restarts: > 0 and var restarted, MaxRestarts: { } of })
            {
                state += $" (restart {restarted} of {of})";
            }
            if (job.Kept.StopAskedBy is { } stopBy && job.State == JobState.Running)
            {
                state += $" (stop asked by {stopBy})";
            }
        }
        if (job.State == JobState.Running && job.PausedAt is { } pausedAt)
        {
            state = $"paused since {LocalMoment.Of(pausedAt, at, zone)}{job.PausedByWords(whole)}";
        }
        var end = job.Error is { } error ? $": {error}"
            : job.State == JobState.Running ? string.Concat(job.ProgressSoFar() is { } done ? $" · {done}" : "", job.FailuresSoFar() is { } failing ? $" · {failing}" : "")
            : "";
        var took = job.RanWords(at);
        var told = job.EndedAt is not null && job.Owner is not null && !job.Told ? ", owner not told" : "";
        var vm = job.Kind == JobKind.Bench && BenchText.Vm(job.BenchVm) is { } where ? $"  · {where}" : "";
        var onNode = job.RunsOn is { } runsOn ? $"  {runsOn}" : "";
        return $"{job.Id}{onNode}  {state}{end}  {ScriptText.CutLine(job.Command)}  ({job.OwnerName ?? "terminal"}, {took}{told}){(job.Shell is { Length: > 0 } shell ? $"  [{shell}]" : "")}{(job.Step is { } step ? $"  · {step}" : "")}{vm}{(CheckSides.Words(job, legs ?? []) is { } side ? $"  · {side}" : "")}{(CheckSides.RunUrl(job) is { } runUrl ? $"  {runUrl}" : "")}";
    }

    /// <summary>What <c>pilot job</c> says of a kept job's last wake: <c>; last woken at 09:14 for "done: 3"</c>, or that it was not woken.</summary>
    internal static string WokeWords(KeptJob kept, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        kept.WokeLine is { } line ? $"; last woken at {(kept.WokeAt is { } at ? LocalMoment.Of(at, now, zone) : "")} for \"{line}\"" : "; not woken yet";

    /// <summary><c>  stop asked by owner at 09:14: ...</c> for a kept job somebody asked to stop.</summary>
    internal static string StopAskedWords(KeptJob kept, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        $"  stop asked by {kept.StopAskedBy}{(kept.StopAskedAt is { } at ? $" at {LocalMoment.Of(at, now, zone)}" : "")}: it ends at its safe point and is not restarted";

    /// <summary>The progress line of <c>pilot job</c>: the reading, who read it and when it last moved.</summary>
    internal static string ProgressLine(JobProgress reading, string words, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        $"  progress: {words} (read by {reading.Source ?? "the node"}{(reading.MovedAt is { } at ? $", last moved {LocalMoment.Of(at, now, zone)}" : "")})";

    /// <summary>
    /// A merge queue entry in a line: <c>TIA61  #63  tianwen  1  abc1234  checks  · merging when checks pass</c>: flight, PR, repo, place, head, state,
    /// then why; and while its PR is in GitHub's queue, how long against the queue's check timeout (<c>· in GitHub's queue 14 of 20 min</c>, #867),
    /// so an entry heading for a timeout drop shows before it happens.
    /// </summary>
    /// <remarks>A why that begins with the state's own word stands in for it: <c>merging #63 (squash)</c>, never <c>merging  · merging #63</c> (#1802).</remarks>
    internal static string MergeLine(MergeRow merge, DateTimeOffset? now = null) =>
        $"{merge.Flight}  {(merge.Pr is { } pr ? $"#{pr}" : "no PR")}  {merge.Repo}  {(merge.Place is { } place ? place.ToString(CultureInfo.InvariantCulture) : "-")}  {merge.Head[..Math.Min(9, merge.Head.Length)]}  {StateAndWhy(MergeStateWord(merge.State), merge.Why)}"
        + (merge.InQueueSince is { } since
            ? string.Create(CultureInfo.InvariantCulture, $"  · in GitHub's queue {Math.Max(0, (int)((now ?? DateTimeOffset.UtcNow) - since).TotalMinutes)}{(merge.QueueTimeoutMinutes is { } limit ? $" of {limit}" : "")} min")
            : "");

    // The word a line says for a state. A taken entry is looked at and only updated where the node really merges the base in, so
    // the line says "taken", not "updating"; the enum member and its wire and store name stay.
    private static string MergeStateWord(MergeEntryState state) =>
        state == MergeEntryState.Updating ? "taken" : state.ToString().ToLowerInvariant();

    // An entry's state, then its why; a why that opens with the state's own word is said alone, so the word is not said twice.
    private static string StateAndWhy(string state, string? why) =>
        why is null ? state
        : why.StartsWith(state, StringComparison.OrdinalIgnoreCase) && (why.Length == state.Length || !char.IsLetter(why[state.Length])) ? why
        : $"{state}  · {why}";

    /// <summary>Whether <paramref name="path"/> is a full path on some machine (a drive, a UNC share or a rooted Unix path), whichever machine this is: a folder of another node is not resolved against this one.</summary>
    internal static bool IsFullPath(string path) =>
        path.Length > 0 && (path[0] == '/' || path.StartsWith(@"\\", StringComparison.Ordinal) || (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/'));

    /// <summary>A duration as people write it: <c>90m</c>, <c>2h</c>, <c>45s</c>.</summary>
    internal static bool TryDuration(string text, out TimeSpan span)
    {
        span = default;
        if (text.Length < 2 || !long.TryParse(text[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0)
        {
            return false;
        }
        span = text[^1] switch { 's' => TimeSpan.FromSeconds(n), 'm' => TimeSpan.FromMinutes(n), 'h' => TimeSpan.FromHours(n), _ => default };
        return span > TimeSpan.Zero;
    }
    /// <summary>A <c>--since</c> as a moment: a span back from <paramref name="now"/> (<c>30m</c>, <c>2h</c>, <c>3d</c>), else a time as <see cref="DateTimeOffset"/> reads it (a bare time is today, local); null when it is neither.</summary>
    internal static DateTimeOffset? ParseSince(string text, DateTimeOffset now)
    {
        text = text.Trim();
        if (text.Length > 1 && char.ToLowerInvariant(text[^1]) is var unit and ('m' or 'h' or 'd')
            && double.TryParse(text.AsSpan(0, text.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) && amount >= 0)
        {
            return now - (unit switch { 'm' => TimeSpan.FromMinutes(amount), 'h' => TimeSpan.FromHours(amount), _ => TimeSpan.FromDays(amount) });
        }
        if (TimeSpan.TryParseExact(text, ["h\\:mm", "hh\\:mm", "h\\:mm\\:ss", "hh\\:mm\\:ss"], CultureInfo.InvariantCulture, out var clock))
        {
            return new DateTimeOffset(now.Date + clock, now.Offset);
        }
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at) ? at : null;
    }

    // A run or bench the node had not answered by its reply deadline (two reviewed scripts in one command can take that long): it goes on there,
    // so it is not refused and must not be sent again.
    private static string StillAtIt(string verb, string waiting) =>
        $"queued: {verb}: {waiting}; do not send it again: the job appears in pilot jobs, or a card says why not";

    private sealed partial class BuildContext
    {
        /// <summary>Makes the run, jobs, merges, spend, decisions and job: the node's jobs and ledgers.</summary>
        internal (Command, Command, Command, Command, Command, Command, Command) JobCommands()
        {
            // run, jobs, job: a long run handed to the node, which wakes the session that handed it over
            var runTimeout = new Option<string?>("--timeout") { Description = "How long it may run: 90m, 2h, 45s; 2h by default, 8h at most (a kept job, --keep: 24h by default, 72h at most)" };
            var runAlone = new Option<bool>("--alone") { Description = "Run with the node to itself (a benchmark): waits for no other job and a quiet CPU, and holds every other job (not new legs) until it ends" };
            var runLocal = new Option<bool>("--local") { Description = "With --alone: keep the benchmark on this node's own machine (it needs its hardware: a camera, a GPU kernel test), never on a cloud VM" };
            var runFailFast = new Option<bool>("--fail-fast") { Description = "End the job at its first failed test, so a run whose first failure is all you need frees the queue (a check does this by itself)" };
            var runWholeSuite = new Option<string?>("--whole-suite") { Description = "Why this run is a dotnet test over a whole project or solution with no filter, neither --filter nor --filter-class and its siblings (refused otherwise: the whole suite is CI's, on the PR). A flight's session also needs its leg planned with whole-suite" };
            var runGui = new Option<bool>("--gui") { Description = "The job opens a window: it waits for the machine's one GUI slot (across repos) as well as an ordinary slot; refused on a node with no interactive desktop or with gui-slots 0. Not with --alone" };
            var runKeep = new Option<bool>("--keep") { Description = "Make a kept job, for an overnight chain: it takes no job slot, outlives this session, is never rung for as a runaway and may run up to 72h (24h by default). Only 'pilot job <id> cancel' or its timeout ends it. Not with --alone or --gui, and not from a flight's or PR's session" };
            var runRestartIf = new Option<string?>("--restart-if") { Description = "With --keep: after each run of the line, run this command in the job's folder and run the line again while it exits 0 (the night is not done), up to --restarts times; the wrapper pauses 30 s between runs and stops at once when a stop was asked" };
            var runRestarts = new Option<string?>("--restarts") { Description = "With --restart-if: the most restarts, 1 to 20 (3 by default), so a crash loop ends" };
            var runStopFile = new Option<string?>("--stop-file") { Description = "With --keep: a file, relative to the job's folder, that 'pilot job <id> stop' writes for the line to read at its safe points; refused when it exists already" };
            var runWakeWhen = new Option<string?>("--wake-when") { Description = "With --keep: a regular expression; while the job runs the node reads the last non-empty line of the wake file every 15 s and wakes this session once for each new line that matches, say \"^(done:|FAILED)\" (an invalid pattern is refused)" };
            var runWakeFile = new Option<string?>("--wake-file") { Description = "With --wake-when: the file whose last line is matched, relative to the job's folder (the job's own log when left out)" };
            var runCwd = new Option<string?>("--cwd") { Description = "The folder the job runs in, relative to this one; inside a flight's plane it must stay in the plane" };
            var runWords = new Argument<string[]>("command") { Description = "The command, after --: pilot run -- dotnet test", Arity = ArgumentArity.OneOrMore };
            var runCommand = Action(new Command("run", "Hand a long run to the node as a job, then end your turn: the node wakes this session with how it ended")
                {
                    Arguments = { runWords },
                    Options = { runTimeout, runAlone, runLocal, runFailFast, runWholeSuite, runGui, runKeep, runRestartIf, runRestarts, runStopFile, runWakeWhen, runWakeFile, runCwd },
                },
                async (p, client, ct) =>
                {
                    if (p.GetValue(runLocal) && !p.GetValue(runAlone))
                    {
                        throw new UsageException("--local is for a benchmark: use it with --alone");
                    }
                    if (p.GetValue(runGui) && p.GetValue(runAlone))
                    {
                        throw new UsageException("--gui is for a job with a window: it can't run with --alone");
                    }
                    if (p.GetValue(runKeep) && (p.GetValue(runAlone) || p.GetValue(runGui)))
                    {
                        throw new UsageException("--keep is for a job that holds all night: it can't run with --alone or --gui");
                    }
                    if (!p.GetValue(runKeep) && (p.GetValue(runRestartIf) is not null || p.GetValue(runRestarts) is not null || p.GetValue(runStopFile) is not null))
                    {
                        throw new UsageException("--restart-if, --restarts and --stop-file are for a kept job: use them with --keep");
                    }
                    if (!p.GetValue(runKeep) && (p.GetValue(runWakeWhen) is not null || p.GetValue(runWakeFile) is not null))
                    {
                        throw new UsageException("--wake-when and --wake-file are for a kept job: use them with --keep");
                    }
                    if (p.GetValue(runWakeFile) is not null && p.GetValue(runWakeWhen) is null)
                    {
                        throw new UsageException("--wake-file names the file --wake-when reads: it is refused without it");
                    }
                    if (p.GetValue(runRestarts) is not null && p.GetValue(runRestartIf) is null)
                    {
                        throw new UsageException("--restarts says how often --restart-if may run the line again: it is refused without it");
                    }
                    var seconds = p.GetValue(runTimeout) is { } given
                        ? (TryDuration(given, out var span) ? (long)span.TotalSeconds : throw new UsageException($"--timeout takes 90m, 2h or 45s, not {given}"))
                        : 0;
                    if (p.GetValue(runKeep) && KeptJobWire.WireProblem(await client.GetNodeAsync(ct)) is { } oldNode)
                    {
                        throw new UsageException(oldNode);
                    }
                    // A session of this machine's node that runs for another node (--node X): its own node hands the run to X, which runs it as a node-owned job
                    // (it holds no such session to wake), and keeps a mirror row for it (pilot #229). A terminal's --node run goes to X directly, as ever.
                    var peerNamed = client.IsRemote ? OtherNode(p) : null;
                    using var hereClient = peerNamed is not null && sessionId is { Length: > 0 } caller && await NamedHereAsync(hereSocket, caller, ct) is not null
                        ? new NodeClient(NodeSocket.Resolve(hereSocket))
                        : null;
                    var runClient = hereClient ?? client;
                    if (hereClient is not null && p.GetValue(runCwd) is { Length: > 0 } remoteCwd && !IsFullPath(remoteCwd))
                    {
                        throw new UsageException($"--cwd is a folder on {peerNamed}, taken as given, so it must be a full path there, not {remoteCwd}: a path relative to this folder means nothing on another machine");
                    }
                    // The session to wake: the Claude session running this, by its row on the node; from a terminal, none.
                    // One in-play stream serves the whole command: the owner and the plane are read from its snapshot, and its deltas say when the
                    // job leaves Queued, where this once connected up to 22 times (a snapshot per look, every 100 ms).
                    await using var events = await runClient.OpenEventsAsync(since: null, stream: null, ct, scope: SnapshotScopes.InPlay, client: ClientKinds.Cli);
                    var snapshot = await events.ReadAsync(ct) as SnapshotEvent ?? throw new IOException("the node's stream did not start with a snapshot");
                    var owner = OwnRow(snapshot, sessionId);
                    var target = owner is null ? Verbs.NodeTarget : Verbs.SessionTarget(owner.Id);
                    var runIn = cwd;
                    // A PR's fixer or reviewer runs where its change is (pilot #1933): called from the repo's main checkout, a relative --cwd (or none) is
                    // taken from its own worktree, so the job tests the PR and not main. A caller already inside the worktree is left as it is.
                    var prFolder = owner is not null && hereClient is null && peerNamed is null
                        ? PrReviewRow.WorktreeOfSession(snapshot.PrReviews ?? [], owner.Name) : null;
                    var prBase = prFolder is { Length: > 0 } && Directory.Exists(prFolder)
                        && !IsUnder(cwd, prFolder)
                        ? prFolder : null;
                    if (prBase is not null && p.GetValue(runCwd) is not { Length: > 0 })
                    {
                        runIn = prBase;
                    }
                    else if (hereClient is not null && p.GetValue(runCwd) is { Length: > 0 } onPeer)
                    {
                        // A folder of the other machine: not resolved against this one, and not held to a plane here (#1088's rule is for this machine's folders).
                        runIn = onPeer;
                    }
                    else if (p.GetValue(runCwd) is { Length: > 0 } givenCwd)
                    {
                        runIn = Path.GetFullPath(givenCwd, prBase ?? cwd);
                        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                        // Real paths, so a junction or symlink into or out of a plane is judged by where it lands, not by its name.
                        static string Slashed(string path) => Path.TrimEndingDirectorySeparator(RealPath(path)) + Path.DirectorySeparatorChar;
                        var here = Slashed(cwd);
                        // The rule keys on the caller's folder, as #1088 says: a caller standing in a plane stays in it,
                        // whatever session owns the job. Each worktree is resolved once, and only those that exist.
                        var plane = snapshot.Flights
                            .Where(f => f.State != FlightState.Landed && Directory.Exists(f.Worktree))
                            .Select(f => (Flight: f, Root: Slashed(f.Worktree)))
                            .FirstOrDefault(x => here.StartsWith(x.Root, comparison));
                        if (plane.Flight is not null && !Slashed(runIn).StartsWith(plane.Root, comparison))
                        {
                            throw new UsageException($"the job runs in the plane of {plane.Flight.Code} ({plane.Flight.Worktree}): {runIn} is outside it");
                        }
                    }
                    var sent = await SendCommandAsync(runClient, new CommandRequest
                    {
                        Verb = Verbs.Run,
                        Target = target,
                        Args = [.. hereClient is not null && peerNamed is { } peer ? new[] { Verbs.PeerArg, peer } : [], .. p.GetValue(runFailFast) ? new[] { Verbs.FailFastArg } : [], .. p.GetValue(runWholeSuite) is { Length: > 0 } suiteWhy ? new[] { Verbs.WholeSuiteArg, suiteWhy } : [], .. p.GetValue(runGui) ? new[] { Verbs.GuiArg } : [], .. p.GetValue(runKeep) ? new[] { Verbs.KeepArg } : [], .. p.GetValue(runRestartIf) is { } restartIf ? new[] { Verbs.RestartIfArg, restartIf } : [], .. p.GetValue(runRestarts) is { } restarts ? new[] { Verbs.RestartsArg, restarts } : [], .. p.GetValue(runStopFile) is { } stopFile ? new[] { Verbs.StopFileArg, stopFile } : [], .. p.GetValue(runWakeWhen) is { } wakeWhen ? new[] { Verbs.WakeWhenArg, wakeWhen } : [], .. p.GetValue(runWakeFile) is { } wakeFile ? new[] { Verbs.WakeFileArg, wakeFile } : [], .. p.GetValue(runAlone) ? new[] { Verbs.AloneArg } : [], .. p.GetValue(runLocal) ? new[] { Verbs.LocalArg } : [], runIn, seconds.ToString(CultureInfo.InvariantCulture), .. p.GetValue(runWords) ?? []],
                        Who = owner?.Name ?? who,
                        Agent = byAgent,
                        RequestId = requestId,
                    }, deadline, ct);
                    if (sent is { Success: true, Response: { Ok: true, Made: null, Waiting: { Length: > 0 } stillRunning } })
                    {
                        await output.WriteLineAsync(StillAtIt("run", stillRunning));
                        return ExitQueued;
                    }
                    if (sent is not { Success: true, Response: { Ok: true, Made: { } job } })
                    {
                        await output.WriteLineAsync($"refused: run: {sent.Response?.Error ?? sent.Error}");
                        return 1;
                    }
                    // A job may have to wait its turn (the machine is shared between flights): say so, and where it stands. The
                    // node's dispatcher answers a moment after the run, so look for up to two seconds until it has.
                    var made = snapshot.Jobs.FirstOrDefault(j => j.Id == job);
                    using var looking = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    looking.CancelAfter(TimeSpan.FromSeconds(2));
                    try
                    {
                        // The job is not in the snapshot when the dispatcher added it after; its deltas on the open stream say where it stands.
                        while ((made is null || made is { State: JobState.Queued, Step: null }) && await events.ReadAsync(looking.Token) is { } next)
                        {
                            made = next switch
                            {
                                JobAddedEvent { Job: var added } when added.Id == job => added,
                                JobChangedEvent { Job: var changed } when changed.Id == job => changed,
                                _ => made,
                            };
                        }
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && (ex is System.Net.WebSockets.WebSocketException or IOException || (ex is OperationCanceledException && looking.IsCancellationRequested)))
                    {
                        // Two seconds spent, or the stream went (a cancelled read aborts its socket): the job is handed over, so it is said as it stands.
                    }
                    var how = (made is { State: JobState.Queued } ? $"queued ({made.Step})" : "started") + $" in {runIn}";
                    await output.WriteLineAsync(owner is null
                        ? $"job {job} {how}; pilot job {job} shows how it stands"
                        : $"job {job} {how}. End your turn now: the node tells you how it ended, with its last lines. Do not wait for it or poll it.");
                    return 0;
                });
            var benchRepo = new Argument<string>("repo") { Description = "The repo (a clone the node knows: pilot repos)" };
            var benchRef = new Option<string?>("--ref") { Description = "Measure this one ref (a branch, tag or commit)" };
            var benchBaseline = new Option<string?>("--baseline") { Description = "The baseline ref of an A/B, measured first" };
            var benchCandidate = new Option<string?>("--candidate") { Description = "The candidate ref of an A/B, measured after the baseline" };
            var benchFetch = new Option<string?>("--fetch") { Description = "The repo's fetch step, run in each worktree before the command (fetch-webp-external.sh)" };
            var benchPr = new Option<int?>("--pr") { Description = "Also post the tables as a comment on this PR" };
            var benchLocal = new Option<bool>("--local") { Description = "Keep the benchmark on this node's own machine (it needs its hardware: a camera, a GPU kernel test), never on a cloud VM" };
            var benchTimeout = new Option<string?>("--timeout") { Description = "How long the whole job may run: 90m, 2h; 2h by default, 8h at most" };
            var benchWords = new Argument<string[]>("command") { Description = "The benchmark command, after --: pilot bench codecs --ref main -- dotnet run -c Release", Arity = ArgumentArity.OneOrMore };
            var benchCommand = Action(new Command("bench", "Run a benchmark alone on the node, on a ref or a baseline and a candidate, and post the tables on a card (and a PR)")
                {
                    Arguments = { benchRepo, benchWords },
                    Options = { benchRef, benchBaseline, benchCandidate, benchFetch, benchPr, benchLocal, benchTimeout },
                },
                async (p, client, ct) =>
                {
                    var (@ref, baseline, candidate) = (p.GetValue(benchRef), p.GetValue(benchBaseline), p.GetValue(benchCandidate));
                    var pair = baseline is not null && candidate is not null;
                    if (@ref is not null == pair || (baseline is null) != (candidate is null))
                    {
                        throw new UsageException("bench takes one --ref, or a --baseline and a --candidate together, not both and not neither");
                    }
                    var seconds = p.GetValue(benchTimeout) is { } given
                        ? (TryDuration(given, out var span) ? (long)span.TotalSeconds : throw new UsageException($"--timeout takes 90m, 2h or 45s, not {given}"))
                        : 0;
                    var owner = sessionId is { Length: > 0 } ? OwnRow(await SnapshotAsync(client, ct), sessionId) : null;
                    List<string> args = [p.GetRequiredValue(benchRepo)];
                    foreach (var (flag, value) in new[] { ("--ref", @ref), ("--baseline", baseline), ("--candidate", candidate), ("--fetch", p.GetValue(benchFetch)), ("--pr", p.GetValue(benchPr)?.ToString(CultureInfo.InvariantCulture)) })
                    {
                        if (value is not null)
                        {
                            args.AddRange([flag, value]);
                        }
                    }
                    if (p.GetValue(benchLocal))
                    {
                        args.Add(Verbs.LocalArg);
                    }
                    args.AddRange(["--timeout", seconds.ToString(CultureInfo.InvariantCulture), "--", .. p.GetValue(benchWords) ?? []]);
                    var sent = await SendCommandAsync(client, new CommandRequest
                    {
                        Verb = Verbs.Bench,
                        Target = owner is null ? Verbs.NodeTarget : Verbs.SessionTarget(owner.Id),
                        Args = [.. args],
                        Who = owner?.Name ?? who,
                        Agent = byAgent,
                        RequestId = requestId,
                    }, deadline, ct);
                    if (sent is { Success: true, Response: { Ok: true, Made: null, Waiting: { Length: > 0 } stillBenching } })
                    {
                        await output.WriteLineAsync(StillAtIt("bench", stillBenching));
                        return ExitQueued;
                    }
                    if (sent is not { Success: true, Response: { Ok: true, Made: { } job } })
                    {
                        await output.WriteLineAsync($"refused: bench: {sent.Response?.Error ?? sent.Error}");
                        return 1;
                    }
                    await output.WriteLineAsync(owner is null
                        ? $"bench job {job} queued: it waits for the node to go quiet and holds other jobs while it runs; pilot job {job} shows how it stands, and a card carries the tables"
                        : $"bench job {job} queued. End your turn now: it waits for the node to go quiet, then the node wakes you when it ends, and a card carries the tables. Do not wait for it or poll it.");
                    return 0;
                });
            var jobsCommand = Action(new Command("jobs", "The node's jobs, running first"), async (_, client, ct) =>
            {
                // The list shows the finished jobs too (the newest 20), so the history is asked for.
                var listed = await SnapshotAsync(client, ct, history: true);
                var all = listed.Jobs;
                var jobs = all.OrderBy(j => j.State switch { JobState.Running => 0, JobState.Queued => 1, _ => 2 })
                .ThenByDescending(j => j.StartedAt).Take(20).ToList();
                await output.WriteAsync(jobs.Count == 0 ? "No jobs.\n" : string.Concat(jobs.Select(j => JobLine(j, listed.Legs) + "\n")));
                if (JobQueue.HolderLine(all, DateTimeOffset.UtcNow) is { } holder)
                {
                    await output.WriteLineAsync(holder);
                }
                if (JobQueue.SlotsLine(all) is { } slots)
                {
                    await output.WriteLineAsync(slots);
                }
                return 0;
            });
            var mergesCommand = Action(new Command("merges", "The node's merge queue: a row per flight waiting to merge, per repo in order"), async (_, client, ct) =>
            {
                var merges = (await SnapshotAsync(client, ct)).Merges
                    .OrderBy(m => m.Open ? 0 : 1).ThenBy(m => m.Repo, StringComparer.Ordinal).ThenBy(m => m.Place ?? int.MaxValue).ThenByDescending(m => m.ChangedAt ?? m.AddedAt).Take(30).ToList();
                await output.WriteAsync(merges.Count == 0 ? "No merges.\n" : string.Concat(merges.Select(m => MergeLine(m) + "\n")));
                return 0;
            });
            var spendWindow = new Option<string>("--window") { Description = "5h, today or week: the account's 5-hour or 7-day window when its reset is known, else counted back from now; today is the local day", DefaultValueFactory = _ => "today" };
            spendWindow.AcceptOnlyFromAmong("5h", "today", "week");
            var spendBy = new Option<string?>("--by") { Description = "flight or role; both when left out" };
            spendBy.AcceptOnlyFromAmong("flight", "role");
            var spendWaste = new Option<bool>("--waste") { Description = "Only what bought nothing kept, worst first: later rounds of a leg, base-merge re-reviews, sessions that ended without a result, replanned plans, failed starts again" };
            var spendCommand = Action(new Command("spend", "Tokens spent over a window, by flight and by role, from the node's ledger") { Options = { spendWindow, spendBy, spendWaste } }, async (p, client, ct) =>
            {
                var window = p.GetRequiredValue(spendWindow);
                if (p.GetValue(spendWaste))
                {
                    var wasted = await client.GetSpendWasteAsync(window, ct);
                    if (wasted is not { Success: true, Response: { } waste })
                    {
                        await output.WriteLineAsync($"refused: {await ReadRefusalAsync(p, client, wasted, ct)}");
                        return 1;
                    }
                    var culture = CultureInfo.InvariantCulture;
                    var span = $"{waste.From.ToLocalTime().ToString("yyyy-MM-dd HH:mm", culture)} to {waste.To.ToLocalTime().ToString("yyyy-MM-dd HH:mm", culture)}";
                    var name = window switch { "5h" => "5h window", "week" => "7-day window", _ => "today" };
                    await output.WriteLineAsync($"spend waste, {name}: {span} (local time){(waste.FromAccount ? ", the account's own window" : "")}");
                    await output.WriteLineAsync($"{waste.WasteWeighted.ToString("N0", culture)} of {waste.WindowWeighted.ToString("N0", culture)} weighted tokens spent for nothing kept ({waste.WasteShare.ToString("0.0", culture)} %), {span}");
                    if (waste.Rows.Length == 0)
                    {
                        await output.WriteLineAsync("  no waste");
                        return 0;
                    }
                    foreach (var row in waste.Rows)
                    {
                        var where = string.Join('/', new[] { row.Flight, row.Leg }.Where(x => x is { Length: > 0 }));
                        await output.WriteLineAsync($"  {row.Kind}: {row.Reason}  {(where.Length > 0 ? where : "-")}  {row.Role}  {row.Model ?? "-"}  {row.Tokens.ToString("N0", culture),14} tokens  {row.Weighted.ToString("N0", culture),14} weighted  {row.Share.ToString("0.0", culture),5} %");
                    }
                    return 0;
                }
                var envelope = await client.GetSpendAsync(window, ct);
                if (envelope is not { Success: true, Response: { } report })
                {
                    await output.WriteLineAsync($"refused: {await ReadRefusalAsync(p, client, envelope, ct)}");
                    return 1;
                }

                var inv = CultureInfo.InvariantCulture;
                var range = $"{report.From.ToLocalTime().ToString("yyyy-MM-dd HH:mm", inv)} to {report.To.ToLocalTime().ToString("yyyy-MM-dd HH:mm", inv)}";
                var label = window switch { "5h" => "5h window", "week" => "7-day window", _ => "today" };
                await output.WriteLineAsync($"spend, {label}: {range} (local time){(report.FromAccount ? ", the account's own window" : "")}");
                await output.WriteLineAsync($"{report.Messages.ToString("N0", inv)} messages, {report.Tokens.ToString("N0", inv)} tokens, {report.Weighted.ToString("N0", inv)} weighted, {range}");
                var by = p.GetValue(spendBy);
                foreach (var (name, rows) in new[] { ("flight", report.Flights), ("role", report.Roles) })
                {
                    if (by is not null && by != name)
                    {
                        continue;
                    }
                    await output.WriteLineAsync();
                    await output.WriteLineAsync($"by {name}, {range}:");
                    if (rows.Length == 0)
                    {
                        await output.WriteLineAsync("  nothing spent");
                        continue;
                    }
                    var width = rows.Max(r => r.Key.Length);
                    foreach (var row in rows)
                    {
                        await output.WriteLineAsync($"  {row.Key.PadRight(width)}  {row.Tokens.ToString("N0", inv),14} tokens  {row.Weighted.ToString("N0", inv),14} weighted  {row.Share.ToString("0.0", inv),5} %");
                    }
                }
                if (report.Bench is { } bench)
                {
                    await output.WriteLineAsync();
                    await output.WriteLineAsync($"bench VMs, {BenchText.Month(bench)}");
                }
                return 0;
            });
            var decisionFlight = new Option<string?>("--flight") { Description = "Only this flight's decisions (its code, as PIL583), with those of its cards and PRs" };
            var decisionKind = new Option<string?>("--kind") { Description = "Only this kind: design, merge, go-around, accept-leg, pass-with-notes, overlap, priority, dismiss or card" };
            var decisionSince = new Option<string?>("--since") { Description = "Only decisions at or after this: a time (14:30, 2026-10-27T09:00) or a span back from now (30m, 2h, 3d)" };
            var decisionJson = new Option<bool>("--json") { Description = "The decisions as JSON, whole" };
            var decisionsCommand = Action(new Command("decisions", "The decisions in the black box, oldest first: what was asked, the options, the choice, who chose and why") { Options = { decisionFlight, decisionKind, decisionSince, decisionJson } }, async (p, client, ct) =>
            {
                DateTimeOffset? since = null;
                if (p.GetValue(decisionSince) is { Length: > 0 } sinceText)
                {
                    since = ParseSince(sinceText, DateTimeOffset.Now) ?? throw new UsageException($"--since {sinceText} is neither a time nor a span like 2h");
                }
                var envelope = await client.GetDecisionsAsync(p.GetValue(decisionFlight), p.GetValue(decisionKind), since, ct);
                if (envelope is not { Success: true, Response: { } report })
                {
                    await output.WriteLineAsync($"refused: {await ReadRefusalAsync(p, client, envelope, ct)}");
                    return 1;
                }
                if (p.GetValue(decisionJson))
                {
                    await output.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(report, PilotJsonContext.Default.DecisionReport));
                    return 0;
                }
                if (report.Decisions.Length == 0)
                {
                    await output.WriteAsync("No decisions.\n");
                    return 0;
                }
                foreach (var d in report.Decisions)
                {
                    var options = d.Options.Length > 0 ? $" of [{string.Join(", ", d.Options)}]" : "";
                    var reason = d.Reason.Length > 0 ? $": {d.Reason}" : "";
                    await output.WriteLineAsync($"{d.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}  {d.Subject}  {d.Kind}  {d.Choice}{options}  by {DecisionByKinds.Shown(d.By)} ({DecisionByKinds.Shown(d.ByKind)}){reason}");
                }
                return 0;
            });
            var jobId = Arg("job", "The job's id, as j3");
            var jobShow = Action(new Command("job", "One job: how it stands, and where its whole output is") { Arguments = { jobId } }, async (p, client, ct) =>
            {
                // A job still running or ended within the hour is in the in-play snapshot; one ended longer ago is history, asked for only then.
                var wanted = p.GetValue(jobId);
                var asked = await SnapshotAsync(client, ct, historyIf: s => s.Jobs.All(j => j.Id != wanted));
                var job = asked.Jobs.FirstOrDefault(j => j.Id == wanted);
                if (job is null)
                {
                    // The node took an ended job out of its live state (forget-ended-after) and keeps its row on disk beside the log.
                    var kept = await client.GetJobAsync(wanted ?? "", ct);
                    if (kept is { Success: true, Response: { } row })
                    {
                        job = row;
                    }
                    else if (kept.StatusCode != 404)
                    {
                        // Only the node's own "not found" says there is none: any other refusal is what it is.
                        await output.WriteLineAsync($"refused: {await ReadRefusalAsync(p, client, kept, ct)}");
                        return 1;
                    }
                }
                if (job is null)
                {
                    await output.WriteLineAsync($"refused: there is no job {p.GetValue(jobId)}");
                    return 1;
                }
                // The commands below are printed to be copied: with another node named, they name it, since the same id here is another job.
                var other = OtherNode(p);
                var there = other is null ? "" : $" --node {other}";
                await output.WriteLineAsync(JobLine(job, asked.Legs, whole: true));
                // What the node's script review said before it ran (#224): verdict and source, the line, the reason, the evidence it relied on.
                foreach (var review in ScriptReviewWords.Lines(job.Review))
                {
                    await output.WriteLineAsync(review);
                }
                if (job.IsMirror)
                {
                    // A mirror row holds no log or process here: say where the job is and how to read it there, and stop.
                    await output.WriteLineAsync($"  in {job.Cwd}, for {job.OwnerName ?? "a terminal"}; runs {job.RunsOn}, so this node has no log of it");
                    await output.WriteLineAsync($"  details: `pilot job {job.RemoteId} --node {job.Node}`");
                    await output.WriteLineAsync($"  {JobLog.ReadWith(job, "its whole output")}");
                    return 0;
                }
                await output.WriteLineAsync($"  in {job.Cwd}, for {job.OwnerName ?? "a terminal"}; log {job.LogPath}");
                if (job.Kept is not null)
                {
                    await output.WriteLineAsync($"  kept: may run {JobQueue.Duration(job.Timeout)}, takes no job slot, outlives its owner");
                    if (job.Kept is { RestartIf: { } restartIf, MaxRestarts: { } most } restarting)
                    {
                        await output.WriteLineAsync($"  restarts while `{restartIf}` exits 0: {restarting.Restarts ?? 0} of {most} made");
                    }
                    await output.WriteLineAsync(job.EndedAt is null
                        ? $"  follower: {job.OwnerName ?? "none"}{(job.Owner is null ? ": nobody is woken, so it raises a card when it ends; `pilot job " + job.Id + " follow" + there + "` from a session takes it over" : "")}"
                        : $"  followed by {job.OwnerName ?? "nobody"}{(job.Told ? $" (told: {job.ToldWay})" : "")}");
                    if (job.Kept is { WakeWhen: { } wakeWhen })
                    {
                        await output.WriteLineAsync($"  wakes when the last line of {job.Kept.WakeFile ?? job.LogPath} matches {wakeWhen}"
                            + WokeWords(job.Kept, DateTimeOffset.UtcNow));
                    }
                    if (job.Kept is { StopFile: { } stopFile })
                    {
                        await output.WriteLineAsync($"  stop file {stopFile}");
                    }
                    if (job.Kept is { StopAskedBy: not null })
                    {
                        await output.WriteLineAsync(StopAskedWords(job.Kept, DateTimeOffset.UtcNow));
                    }
                }
                if (job.Progress is { } reading && reading.Words() is { } readingWords)
                {
                    await output.WriteLineAsync(ProgressLine(reading, readingWords, DateTimeOffset.UtcNow));
                    if (job.TimeLeftWords(DateTimeOffset.UtcNow) is { } leftWords)
                    {
                        await output.WriteLineAsync($"  {leftWords}");
                    }
                }
                await output.WriteLineAsync($"  {(other is null ? JobLog.ReadWith(job.Id, "its whole output") : JobLog.ReadWith(job.Id, "its whole output", other))}");
                if (job.ArtifactsNote is { } artifactsNote)
                {
                    await output.WriteLineAsync($"  artifacts: {artifactsNote}");
                }
                foreach (var held in job.Held ?? [])
                {
                    await output.WriteLineAsync($"  held: {held}");
                }
                foreach (var artifact in job.Artifacts ?? [])
                {
                    // The name is the job's, on whichever machine it ran: in a line to copy only as a shell reads it, one word.
                    await output.WriteLineAsync($"  artifact {PlainText.Field(artifact.Name)} ({artifact.Bytes} bytes); "
                        + (CopyWord.Of(artifact.Name) is { } word ? $"pilot job {job.Id} artifact {word} --out <path>{there} fetches it" : $"pilot job {job.Id} artifact{there} fetches it by that name, which has to be quoted as your shell needs it"));
                }
                // Through the node's job log route, as the GUI reads it: the node opens a running job's log alongside its
                // writer, where a plain read of the file here was refused while the job ran, and it works from the LAN too.
                if (await client.GetJobLogAsync(job.Id, ct) is { Success: true, Response: { } log })
                {
                    if (log.Pid is { } pid)
                    {
                        await output.WriteLineAsync($"  pid {pid}");
                    }
                    foreach (var process in log.Tree ?? [])
                    {
                        await output.WriteLineAsync($"  {new string(' ', process.Depth * 2)}{process.Name} {process.Pid}");
                    }
                    if (log.Stuck is { } stuck)
                    {
                        await output.WriteLineAsync($"  stuck: {stuck}; pilot job {job.Id} cancel --force{there} ends it");
                    }
                    foreach (var line in log.Lines.TakeLast(15))
                    {
                        await output.WriteLineAsync($"  | {line}");
                    }
                }
                return 0;
            });
            var cancelForce = new Option<bool>("--force") { Description = "Kill the job's wrapper and every process under it at once, including ones that outlived the wrapper and hold its output" };
            var cancelJob = Action(new Command("cancel", "Stop a running job; its owner is told") { Arguments = { jobId }, Options = { cancelForce } },
                (p, client, ct) => Send(client, Verbs.CancelJob, Verbs.JobTarget(p.GetRequiredValue(jobId)), p.GetValue(cancelForce) ? [Verbs.ForceArg] : [], who, ct));
            jobShow.Subcommands.Add(cancelJob);
            var stopJob = Action(new Command("stop", "Ask a running kept job to stop at its next safe point (its stop file and the node's marker are written, and it is not restarted); 'cancel' is the hard stop") { Arguments = { jobId } },
                (p, client, ct) => Send(client, Verbs.StopJob, Verbs.JobTarget(p.GetRequiredValue(jobId)), [], who, ct));
            jobShow.Subcommands.Add(stopJob);
            var followJob = Action(new Command("follow", "Make this session the kept job's follower: its end, restarts and wakes come to you, and a job that ended untold says how it ended. Not from a terminal") { Arguments = { jobId } },
                async (p, client, ct) =>
                {
                    var owner = sessionId is { Length: > 0 } ? OwnRow(await SnapshotAsync(client, ct), sessionId) : null;
                    if (owner is null)
                    {
                        await output.WriteLineAsync($"refused: a terminal has no session to wake: run `pilot job {p.GetValue(jobId)} follow{(OtherNode(p) is { } there ? $" --node {there}" : "")}` from the Claude session that takes the work over");
                        return 1;
                    }
                    return await Send(client, Verbs.FollowJob, Verbs.JobTarget(p.GetRequiredValue(jobId)), [owner.Id], owner.Name, ct);
                });
            jobShow.Subcommands.Add(followJob);
            var pauseWhy = new Option<string?>("--why") { Description = "Why it waits and what would let it go on: kept on the job and shown beside \"paused\"" };
            var pauseJob = Action(new Command("pause", "Freeze a running job's processes; it keeps its slot and its timeout stops") { Arguments = { jobId }, Options = { pauseWhy } },
                (p, client, ct) => Send(client, Verbs.PauseJob, Verbs.JobTarget(p.GetRequiredValue(jobId)), [], who, ct, p.GetValue(pauseWhy)));
            jobShow.Subcommands.Add(pauseJob);
            var resumeJob = Action(new Command("resume", "Let a paused job run on") { Arguments = { jobId } },
                (p, client, ct) => Send(client, Verbs.ResumeJob, Verbs.JobTarget(p.GetRequiredValue(jobId)), [], who, ct));
            jobShow.Subcommands.Add(resumeJob);
            var artifactName = new Argument<string>("name") { Description = "The file's name in the job's artifacts directory" };
            var artifactOut = new Option<string>("--out") { Description = "Where to write it (default: its name, in the current folder)" };
            var artifactJob = Action(new Command("artifact", "Fetch one file a job left in its artifacts directory, from the node (works from the LAN)") { Arguments = { artifactName }, Options = { artifactOut } },
                async (p, client, ct) =>
                {
                    var name = p.GetRequiredValue(artifactName);
                    var (status, _, bytes) = await client.GetJobArtifactAsync(p.GetRequiredValue(jobId), name, ct);
                    if (status != System.Net.HttpStatusCode.OK)
                    {
                        await output.WriteLineAsync($"refused: no artifact {name} on job {p.GetValue(jobId)} (status {(int)status})");
                        return 1;
                    }
                    var target = Path.GetFullPath(p.GetValue(artifactOut) ?? name, cwd);
                    await File.WriteAllBytesAsync(target, bytes, ct);
                    await output.WriteLineAsync($"wrote {bytes.Length} bytes to {target}");
                    return 0;
                });
            jobShow.Subcommands.Add(artifactJob);
            var logGrep = new Option<string>("--grep") { Description = "Print only the lines matching this regular expression, as <n>: text" };
            var logContext = new Option<int>("--context", "-C") { Description = "With --grep, this many lines around each match" };
            var logJob = Action(new Command("log", "Print a job's whole output through the node: all of it, or only the lines matching --grep (the log file itself is outside a plane)") { Options = { logGrep, logContext } },
                async (p, client, ct) =>
                {
                    var id = p.GetRequiredValue(jobId);
                    var grep = p.GetValue(logGrep);
                    // A mirror row has no log on this node: say where to read it rather than ask for one it lacks.
                    if ((await SnapshotAsync(client, ct, historyIf: s => s.Jobs.All(j => j.Id != id))).Jobs.FirstOrDefault(j => j.Id == id) is { IsMirror: true } mirror)
                    {
                        await output.WriteLineAsync($"job {id} runs {mirror.RunsOn}; this node has no log of it. {JobLog.ReadWith(mirror, "its whole output")}");
                        return 1;
                    }
                    if (p.GetValue(logContext) != 0 && grep is not { Length: > 0 })
                    {
                        // -C sets the lines around each match: with no --grep there is no match to put them around.
                        await output.WriteLineAsync("refused: -C <n> needs --grep <pattern>: it sets how many lines are shown around each match");
                        return 1;
                    }
                    var envelope = await client.GetJobLogWholeAsync(id, grep, p.GetValue(logContext), ct);
                    if (envelope is not { Success: true, Response: { } log })
                    {
                        await output.WriteLineAsync($"refused: {envelope.Error}");
                        return 1;
                    }
                    if (log.Length == 0)
                    {
                        await output.WriteLineAsync($"job {id} has no output yet");
                        return 0;
                    }
                    if (log.Lines.Length == 0 && grep is { Length: > 0 })
                    {
                        await output.WriteLineAsync($"no line of job {id}'s output matches {grep}");
                        return 0;
                    }
                    foreach (var line in log.Lines)
                    {
                        await output.WriteLineAsync(line);
                    }
                    if (log.Note is { } note)
                    {
                        await output.WriteLineAsync($"[{note}]");
                    }
                    return 0;
                });
            jobShow.Subcommands.Add(logJob);

            return (runCommand, jobsCommand, mergesCommand, spendCommand, decisionsCommand, jobShow, benchCommand);
        }
    }
}
