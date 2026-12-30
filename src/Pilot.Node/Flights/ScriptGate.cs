using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>What the gate decided for one script: it may run (with its review to keep on the row), or it is stopped with the words to answer with.</summary>
/// <param name="Review">The review the job's row keeps; null for a script that was not reviewed (the person's own).</param>
/// <param name="Stopped">Why nothing runs (refused, or the review could not be made); null when it may run.</param>
public sealed record GateOutcome(ScriptReviewRow? Review, string? Stopped)
{
    public bool Runs => Stopped is null;

    /// <summary>A script that is not reviewed at all: the person's own, or one the node composed.</summary>
    public static GateOutcome Skipped { get; } = new(null, null);
}

/// <summary>
/// The gate between a script and its start (#224): every job a session, an assistant or the watchtower hands the node, and every leg check,
/// is reviewed by <see cref="IScriptReviewer"/> before it is queued. A refusal runs nothing and says the line and the reason; a review that
/// cannot be made fails closed with a card. What skips the gate, by its caller and not here: the person's own CLI and the GUI
/// (<see cref="StandingKind.Person"/>), the node's own steps (BuildSeed) and the plane-test and plane-build lines, which the node composes from
/// CI's own commands rather than being handed them.
/// </summary>
/// <param name="profile">Claude Code's profile folder, under whose <c>jobs</c> a session's scratch folder is (#2152); with none, no session has one.</param>
public sealed class ScriptGate(NodeState state, IScriptReviewer reviewer, ScriptReviewCache? overruled = null, ClaudeProfile? profile = null)
{
    /// <summary>The kept overrules (Run anyway, #224) the gate looks at before it asks for a review; a gate made with none keeps them in memory only.</summary>
    private readonly ScriptReviewCache _overruled = overruled ?? new ScriptReviewCache(null);

    /// <summary>The label of the choice that overrules a refused or unreviewed script (#224); the verb is <see cref="Verbs.RunAnyway"/>.</summary>
    public const string RunAnywayLabel = "Overrule and run";

    /// <summary>
    /// The <c>tmp</c> folder of each Claude Code job the session of <paramref name="sessionKey"/> runs or ran as (#2152), read from the node's own
    /// row for it; null when there is no row here, or none of the folders is there.
    /// </summary>
    private string[]? ScratchOf(string? sessionKey)
    {
        if (profile is null || sessionKey is not { Length: > 0 })
        {
            return null;
        }
        var rows = state.Sessions().ToList();
        var row = rows.FirstOrDefault(r => r.Id == sessionKey) ?? rows.FirstOrDefault(r => r.SessionId == sessionKey || r.EarlierSessionIds?.Contains(sessionKey) == true);
        if (row is null)
        {
            return null;
        }
        var folders = (row.EarlierSessionIds ?? []).Select(id => id.Length > 8 ? id[..8] : id)
            .Prepend(SessionJobs.CurrentJobOf(row))
            .Where(ClaudeProfile.IsSafeId)
            .Distinct(StringComparer.Ordinal)
            .Select(job => Path.GetFullPath(Path.Combine(profile.Root, "jobs", job, "tmp")))
            .Where(Directory.Exists)
            .ToArray();
        return folders.Length > 0 ? folders : null;
    }

    /// <summary>The overrule kept for <paramref name="request"/>, as the review that lets it run; null when the person never overruled it.</summary>
    private ScriptReviewResult? OverruleOf(ScriptReviewRequest request) =>
        _overruled.TryGet(request.CacheKey()) is { OverruledBy: not null } kept ? kept : null;

    /// <summary>
    /// What a review of <paramref name="line"/> is asked for: the line's text, or, when it runs one script file (<see cref="ScriptFile"/>), the file's.
    /// <c>Refused</c> says why that file cannot be shown; both null for a line that needs a Git Bash this machine has none of.
    /// </summary>
    internal static (ScriptReviewRequest? Request, string? Refused) Handed(string line, string cwd, string handedBy, bool readFiles = true)
    {
        if (ShellScript.Reviewed(line) is not var (script, shell))
        {
            return (null, null);
        }
        if (!readFiles || ScriptFile.Of(script, shell, cwd, OperatingSystem.IsWindows()) is not { } read)
        {
            return (new ScriptReviewRequest(script, shell, cwd, handedBy), null);
        }
        return read is { File: { } file, Text: { } text, Shell: { } language }
            ? (new ScriptReviewRequest(text, language, cwd, handedBy, file), null)
            : (null, read.Refused);
    }

    /// <summary>The row of <paramref name="result"/>, naming the script file it read.</summary>
    internal static ScriptReviewRow RowOf(ScriptReviewResult result, ScriptReviewRequest request) =>
        request.File is { } file ? result.ToRow() with { Files = [new ScriptReviewFile { Path = file.Path, Sha256 = file.Sha256 }] } : result.ToRow();

    /// <summary>Puts Run anyway first on <paramref name="card"/>: its target is the card's own id, which is only known once it is raised, and its args are the run's.</summary>
    private void AddRunAnyway(CardRow card, string[] runArgs) =>
        state.UpdateChoices(card.Id, [new CardChoice { Label = RunAnywayLabel, Verb = Verbs.RunAnyway, Target = Verbs.CardTarget(card.Id), Args = runArgs }, .. card.Choices]);

    /// <summary>The words a refusal's text starts with; a leg's failure cause is read back from them (<see cref="RefusalIn"/>).</summary>
    public const string RefusedWords = "refused by the script review: ";

    /// <summary>What the sender is told to do about a refusal.</summary>
    private const string FixWords = "Fix the script, or add an '# evidence:' comment naming the thing and how it was shown safe (or a guard that exits first), and run it again.";

    /// <summary>The way out of a script the check cannot read (#2073): the evidence words would not help, as the check cannot see what runs.</summary>
    private const string PlainTextWords = "Write the script out as plain text in the job, so the check can read it (a bash line runs from a .sh file, so long scripts and quoting work), or the person presses Overrule and run on the card.";

    /// <summary>What the sender is told about a parser's refusal (a syntax error, a PowerShell command in bash): no evidence comment helps there.</summary>
    private const string ParserWords = "Fix the script and run it again.";

    /// <summary>The exit code of a check that did not run because of its review.</summary>
    public const int NotRunExit = -1;

    /// <summary>
    /// Reviews a job's <paramref name="line"/> for <paramref name="cwd"/>, handed over by <paramref name="handedBy"/>. <paramref name="sessionKey"/> is the
    /// session's id (or name when it has no row), the subject of the cards; null for a sender that is no session.
    /// </summary>
    /// <param name="readFiles">False for a line whose script file is not the one a review would find from <paramref name="cwd"/> (a bench's).</param>
    /// <param name="ownScratch">
    /// False for a sender <paramref name="sessionKey"/> does not surely name a session of this node (another node's session, or one known by its name
    /// only): the review is then told of no scratch folder.
    /// </param>
    public async Task<GateOutcome> ForJobAsync(string line, string cwd, string handedBy, string? sessionKey, CancellationToken cancellationToken, string[]? runArgs = null, bool readFiles = true, bool ownScratch = true)
    {
        var (request, unshown) = Handed(line, cwd, handedBy, readFiles);
        if (unshown is not null)
        {
            // Nothing to review: answered at once, with no model call and no card.
            return new GateOutcome(null, unshown);
        }
        // A bash or sh line on a Windows machine with no Git Bash is not reviewed: JobRunner refuses it with GitBash.NotFound before anything runs.
        if (request is null)
        {
            return GateOutcome.Skipped;
        }
        // The person overruled this very text, shell and folder: it runs with no review call, its row saying who overruled it.
        if (OverruleOf(request) is { } overruledReview)
        {
            return new GateOutcome(RowOf(overruledReview, request), null);
        }
        request = request with { Scratch = ownScratch ? ScratchOf(sessionKey) : null };
        var result = await reviewer.ReviewAsync(request, cancellationToken);
        var row = RowOf(result, request);
        var named = request.File is { } read ? $"script {Path.GetFileName(read.Path)}" : "script";
        // One card per session and folder: the folder is part of the subject (under the session's, so its end closes them all).
        var subject = $"{Verbs.SessionTargetPrefix}{sessionKey ?? handedBy}/{ScriptReviewCache.HashOf("", cwd, "")[..8].ToLowerInvariant()}";
        switch (result.Verdict)
        {
            case ScriptVerdict.Run:
                // A reviewed run from this session in this folder settles its refusal card, and the one of a review that could not be made.
                CloseOwn(CardKinds.ScriptRefused, subject, cwd, $"{handedBy}'s script in {cwd} was reviewed and may run", wentThrough: true);
                CloseOwn(CardKinds.ScriptUnreviewed, subject, cwd, $"{handedBy}'s script in {cwd} was reviewed and may run", wentThrough: true);
                return new GateOutcome(row, null);
            case ScriptVerdict.Refuse:
                CloseOwn(CardKinds.ScriptRefused, subject, cwd, "refused again");
                var refused = state.RaiseCard(CardBin.ForYou, CardKinds.ScriptRefused, subject, $"{handedBy}'s {named} in {FolderName(cwd)} was refused at {ScriptReviewWords.LinesSaid(result.RefusedLines())}",
                    DetailOf(request, result),
                    [new CardChoice { Label = "Mark it read", Verb = Verbs.Dismiss, Target = "" }]);
                if (runArgs is not null)
                {
                    AddRunAnyway(refused, runArgs);
                }
                return new GateOutcome(row, RefusalText(result));
            default:
                CloseOwn(CardKinds.ScriptUnreviewed, subject, cwd, "reviewed again");
                var unreviewed = state.RaiseCard(CardBin.ForYou, CardKinds.ScriptUnreviewed, subject, $"{handedBy}'s {named} in {FolderName(cwd)} could not be reviewed, so it did not run",
                    DetailOf(request, result),
                    [new CardChoice { Label = "Mark it read", Verb = Verbs.Dismiss, Target = "" }]);
                if (runArgs is not null)
                {
                    AddRunAnyway(unreviewed, runArgs);
                }
                return new GateOutcome(row, UnreviewedText(result));
        }
    }

    /// <summary>
    /// The failed run standing for a leg's <paramref name="command"/> when its review refuses it or cannot be made; null when it may run. A refused
    /// check is a failed check (its tail names the line and the reason), and one that could not be reviewed also rings the flight in the ring bin.
    /// </summary>
    public async Task<CheckRun?> RefusalForCheckAsync(string command, string cwd, string? flight, string? leg, CancellationToken cancellationToken) =>
        (await ForCheckAsync(command, cwd, flight, leg, cancellationToken)).Refusal;

    /// <summary>
    /// <see cref="RefusalForCheckAsync"/>, with the review a check that may run passed: the run checks the script files it names (#2128).
    /// </summary>
    internal async Task<(CheckRun? Refusal, ScriptReviewRow? Review)> ForCheckAsync(string command, string cwd, string? flight, string? leg, CancellationToken cancellationToken)
    {
        var handedBy = flight is { Length: > 0 } ? $"{flight}'s planner" : "the planner";
        var (request, unshown) = Handed(command, cwd, handedBy);
        if (unshown is not null)
        {
            // Nothing to review: a failed check saying why, with no card.
            return (new CheckRun(NotRunExit, unshown), null);
        }
        // A bash or sh check on a Windows machine with no Git Bash cannot run at all: a failed check saying so, with no review asked.
        if (request is null)
        {
            return (new CheckRun(NotRunExit, GitBash.NotFound), null);
        }
        // Overruled by the person (Run anyway): the check runs with no review call.
        if (OverruleOf(request) is { } overruledReview)
        {
            return (null, RowOf(overruledReview, request));
        }
        var result = await reviewer.ReviewAsync(request, cancellationToken);
        var row = RowOf(result, request);
        if (result.Verdict == ScriptVerdict.Run)
        {
            return (null, row);
        }
        if (result.Verdict == ScriptVerdict.Refuse)
        {
            return (new CheckRun(NotRunExit, RefusalText(result)) { Review = row }, row);
        }
        if (flight is { Length: > 0 } && leg is { Length: > 0 })
        {
            var target = Verbs.LegTarget(flight, leg);
            state.CloseCardsAbout(target, "reviewed again", CardKinds.ScriptUnreviewed);
            var ring = state.RaiseCard(CardBin.Ring, CardKinds.ScriptUnreviewed, target, $"{flight}/{leg}'s check could not be reviewed, so it did not run",
                DetailOf(request, result),
                [new CardChoice { Label = Verbs.FreshWorker, Verb = Verbs.GoAround, Target = target, Args = ["the leg's check could not be reviewed; finish it again"] }]);
            AddRunAnyway(ring, []);
        }
        return (new CheckRun(NotRunExit, UnreviewedText(result)) { Review = row }, row);
    }

    /// <summary>
    /// A refusal's text, on one line: each refused line, its text and its reason, then what to do. A long line is cut, so a blob in it does not
    /// fill the reader; lines past <see cref="ScriptReviewWords.MaxRefused"/> are counted.
    /// </summary>
    public static string RefusalText(ScriptReviewResult result)
    {
        var refused = result.RefusedLines();
        var named = refused.Take(ScriptReviewWords.MaxRefused)
            .Select((r, i) =>
            {
                var reason = OneLine(ScriptText.Collapse(r.Reason));
                // The last one's full stop is the sentence's own; an earlier one would stand before the semicolon.
                return $"line {r.Line} ({ScriptText.CutLine(r.LineText)}): {(i + 1 < refused.Count ? reason.TrimEnd('.') : reason)}";
            })
            .ToList();
        if (refused.Count > ScriptReviewWords.MaxRefused)
        {
            named.Add(ScriptReviewWords.MoreRefused(refused.Count - ScriptReviewWords.MaxRefused));
        }
        return $"{RefusedWords}{string.Join("; ", named)}. {result.Source switch
        {
            ReviewSource.Unreadable => PlainTextWords,
            ReviewSource.Parser => ParserWords,
            _ => FixWords,
        }}";
    }

    private static string UnreviewedText(ScriptReviewResult result) =>
        $"the script review could not be made: {ScriptText.Collapse(result.Reason)}. Nothing ran.";

    /// <summary>The refusal a check's tail names (<c>line 3 (rm -rf x): why</c>), or null when the tail holds none.</summary>
    public static string? RefusalIn(string tail)
    {
        if (!tail.StartsWith(RefusedWords, StringComparison.Ordinal))
        {
            return null;
        }
        var first = tail[RefusedWords.Length..].Split('\n', 2)[0].Trim();
        foreach (var words in new[] { FixWords, PlainTextWords, ParserWords })
        {
            if (first.IndexOf($". {words}", StringComparison.Ordinal) is var cut and >= 0)
            {
                return first[..cut];
            }
        }
        return first;
    }

    internal static string DetailOf(ScriptReviewRequest request, ScriptReviewResult result)
    {
        // The header is read back by its lines (RequestOf, CloseOwn): a reason or line text the model wrote over several lines is made one,
        // so a line in it such as "Folder: ..." or a blank line then "Script:" cannot be read as the header's own.
        var plain = result.Source == ReviewSource.Unreadable ? $". {PlainTextWords}" : "";
        // The header is for reading: the script after it is kept exactly, since it is what Overrule and run reads back and runs.
        string what;
        if (result.Verdict == ScriptVerdict.Refuse)
        {
            var refused = result.RefusedLines();
            // A pair a line; the way out of an unreadable script is said once, with the first.
            what = string.Join('\n', refused.Take(ScriptReviewWords.MaxRefused).Select((r, i) =>
                $"Refused line {r.Line}: {ScriptText.CutLine(r.LineText)}\nReason: {OneLine(ScriptText.Collapse(r.Reason))}{(i == 0 ? plain : "")}"));
            if (refused.Count > ScriptReviewWords.MaxRefused)
            {
                what += string.Create(System.Globalization.CultureInfo.InvariantCulture, $"\n{ScriptReviewWords.MoreRefusedLabel}{refused.Count - ScriptReviewWords.MaxRefused}");
            }
        }
        else
        {
            what = $"Not reviewed: {OneLine(ScriptText.Collapse(result.Reason))}{plain}";
        }
        // What the script's encoded text unpacks to (#2127): names and reasons only, never a file's text.
        var files = (result.Decoded ?? []).Where(f => f.Line > 0).Select(f => (f.Name, f.Size, f.Line, f.RunOn.Count > 0)).ToList();
        foreach (var line in ScriptReviewWords.DecodedHeader(files, result.NotRead))
        {
            what += $"\n{OneLine(line)}";
        }
        var file = request.File is { } read ? $"\nScript file: {OneLine(read.Path)}\nCommand: {OneLine(read.Command)}" : "";
        return $"{what}\n\nHanded over by: {request.HandedBy}\nShell: {request.Shell}\nFolder: {request.Cwd}{file}\n\nScript:\n{request.Script}";
    }

    /// <summary><paramref name="text"/> on one line: each run of line breaks is a space.</summary>
    internal static string OneLine(string? text) =>
        string.Join(' ', (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>The request a card's detail records (<see cref="DetailOf"/>): its shell, folder and script; null for a detail that does not.</summary>
    public static ScriptReviewRequest? RequestOf(string? detail)
    {
        const string Marker = "\n\nScript:\n";
        var at = detail?.IndexOf(Marker, StringComparison.Ordinal) ?? -1;
        if (detail is null || at < 0)
        {
            return null;
        }
        string? Field(string name) => detail[..at].Split('\n').FirstOrDefault(l => l.StartsWith(name + ": ", StringComparison.Ordinal)) is { } l ? l[(name.Length + 2)..] : null;
        return Field("Shell") is { } shell && Field("Folder") is { } folder && Field("Handed over by") is { } by
            ? new ScriptReviewRequest(detail[(at + Marker.Length)..], shell, folder, by,
                Field("Script file") is { } path && Field("Command") is { } command ? new ScriptFileRef(path, command, null) : null)
            : null;
    }

    /// <summary>Closes this session's open cards of <paramref name="kind"/> for the folder <paramref name="cwd"/>.</summary>
    private void CloseOwn(string kind, string subject, string cwd, string outcome, bool wentThrough = false)
    {
        foreach (var card in state.CardsOf(kind, subject).Where(c => c.State == CardState.Open && c.Detail is { } d && d.Contains($"\nFolder: {cwd}\n", StringComparison.Ordinal)))
        {
            if (state.CloseCard(card.Id, outcome, "node") && wentThrough && card.Held is { By: CardHeld.Retry })
            {
                state.SayWentThrough(card, outcome);
            }
        }
    }

    private static string FolderName(string cwd) => Path.GetFileName(cwd.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : cwd;

    /// <summary>
    /// The lines a <c>run</c> command hands over, read from its arguments as <see cref="JobRunner.Run"/> reads them: the line to run, the line of a
    /// <c>--restart-if</c>, and the folder. Null when the arguments are not a run's (too few words, no folder): <see cref="JobRunner.Run"/> refuses those itself.
    /// </summary>
    public static (string Line, string? RestartIf, string Cwd)? TargetsOf(string[] args)
    {
        var rest = args.AsSpan();
        static bool Is(ReadOnlySpan<string> a, string word) => a.Length > 0 && a[0] == word;
        if (Is(rest, Verbs.FailFastArg)) { rest = rest[1..]; }
        if (rest.Length > 1 && rest[0] == Verbs.WholeSuiteArg) { rest = rest[2..]; }
        if (Is(rest, Verbs.GuiArg)) { rest = rest[1..]; }
        if (Is(rest, Verbs.KeepArg)) { rest = rest[1..]; }
        string? restartIf = null;
        while (rest.Length > 1 && rest[0] is Verbs.RestartIfArg or Verbs.RestartsArg or Verbs.StopFileArg or Verbs.WakeWhenArg or Verbs.WakeFileArg)
        {
            if (rest[0] == Verbs.RestartIfArg)
            {
                restartIf = rest[1];
            }
            rest = rest[2..];
        }
        if (Is(rest, Verbs.AloneArg)) { rest = rest[1..]; }
        if (Is(rest, Verbs.LocalArg)) { rest = rest[1..]; }
        if (rest.Length < 3)
        {
            return null;
        }
        var line = ShellLine.JoinForJob([.. rest[2..].ToArray()]);
        return line.Length == 0 ? null : (line, restartIf is { Length: > 0 } ? restartIf : null, rest[0]);
    }
}
