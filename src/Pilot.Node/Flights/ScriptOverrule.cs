using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// <c>run-anyway card/&lt;id&gt;</c> (#224): the overrule of a script the review refused or could not review. Who may send it is decided before it gets here
/// (<see cref="Standing.Refusal"/>: the watchtower, an investigator and a flight's session are refused; an assistant's is a confirm card unless autopilot is on,
/// <see cref="NodeCommands"/>). It records the overrule in <see cref="ScriptReviewCache"/> for that shell, folder and text, so the same script runs from then on
/// without a review call (<see cref="ScriptGate"/> looks there first), then does what the script was held from doing: queues a session's job as that session's and
/// tells it the job id, or runs a leg's finish again, so its check runs.
/// </summary>
public sealed class ScriptOverrule(NodeState state, ScriptReviewCache cache, TimeProvider time, IServiceProvider services)
{
    /// <summary>The refusal of an overrule whose file is no longer the text on the card (#2128); the card stays open.</summary>
    public const string FileChanged = "the file changed since this card: the session hands it over again";

    public async Task<CommandResult> RunAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        if (!command.Target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal) || state.FindCard(command.Target[Verbs.CardTargetPrefix.Length..]) is not { } card)
        {
            return state.Complete(command, $"{Verbs.RunAnyway} takes a script card: {Verbs.RunAnyway} {Verbs.CardTargetPrefix}<id>");
        }
        if (card.Kind is not (CardKinds.ScriptRefused or CardKinds.ScriptUnreviewed))
        {
            return state.Complete(command, $"card {card.Id} is no script card ({card.Kind}): there is no review to overrule");
        }
        if (card.State != CardState.Open)
        {
            return state.Complete(command, $"card {card.Id} is closed already ({card.Outcome})");
        }
        // Who overruled, as the review row says it: the person unless an assistant pressed it (autopilot on, or the person's Allow, which is the person's).
        var by = command.Autopilot ? $"{command.Who} (autopilot)" : command.Agent ? command.Who : "the person";
        return card.Subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal)
            ? await LegCheckAsync(command, card, by, cancellationToken)
            : await SessionJobAsync(command, card, by, cancellationToken);
    }

    private async Task<CommandResult> SessionJobAsync(CommandRequest command, CardRow card, string by, CancellationToken cancellationToken)
    {
        // The subject is session/<key>/<folder hash>: the key is the session's id, or its name when it had no row.
        var key = card.Subject.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) ? card.Subject[Verbs.SessionTargetPrefix.Length..].Split('/', 2)[0] : "";
        var session = state.Sessions().FirstOrDefault(s => s.State != SessionState.Ended && (s.Id == key || string.Equals(s.Name, key, StringComparison.Ordinal)));
        if (session is null)
        {
            return state.Complete(command, $"the session that handed over this script ({(key.Length > 0 ? key : "unknown")}) has ended, so nothing was run: its work is gone with it; dismiss the card");
        }
        var args = card.Choices.FirstOrDefault(c => c.Verb == Verbs.RunAnyway)?.Args ?? [];
        if (ScriptGate.TargetsOf(args) is not var (line, restartIf, cwd))
        {
            return state.Complete(command, $"card {card.Id} carries no run to repeat: the session runs it again once it is overruled");
        }
        var at = time.GetUtcNow();
        var shown = ScriptGate.RequestOf(card.Detail);
        var lines = (restartIf is null ? new[] { line } : [line, restartIf]).Select(l => (Line: l, Now: ScriptGate.Handed(l, cwd, session.Name))).ToList();
        // Nobody approves a text they were not shown: the file is read again, and must be what the card holds.
        if (shown is { File: not null } && !lines.Exists(l => l.Now.Request?.CacheKey() == shown.CacheKey()))
        {
            return state.Complete(command, FileChanged);
        }
        ScriptReviewRow? first = null;
        var files = new List<ScriptReviewFile>();
        foreach (var (handed, (request, unshown)) in lines)
        {
            ScriptReviewRow? row;
            if (request is null && unshown is null)
            {
                // No Git Bash here: JobRunner refuses the run below, saying so.
                continue;
            }
            if (request is { File: null } || request is not null && request.CacheKey() == shown?.CacheKey())
            {
                row = ScriptGate.RowOf(cache.Overrule(request.CacheKey(), by, at), request);
            }
            else
            {
                // A script file the card did not show is reviewed, not overruled.
                var outcome = await services.GetRequiredService<ScriptGate>().ForJobAsync(handed, cwd, session.Name, session.Id, cancellationToken, args);
                if (!outcome.Runs)
                {
                    return state.Complete(command, $"the review was overruled, but the job was not queued: {outcome.Stopped}");
                }
                row = outcome.Review;
            }
            // The job's row says who overruled: that review wins over the one of a line that was reviewed instead.
            first = first?.OverruledBy is null && row?.OverruledBy is not null ? row : first ?? row;
            files.AddRange(row?.Files ?? []);
        }
        // Queued as that session's job: its owner, flight and leg are the session's, as when it ran the command itself.
        var queued = services.GetRequiredService<JobRunner>().Run(
            new CommandRequest { Verb = Verbs.Run, Target = Verbs.SessionTarget(session.Id), Args = args, Who = session.Name, Agent = true }, first is null || files.Count == 0 ? first : first with { Files = [.. files.Distinct()] });
        if (!queued.Ok)
        {
            return state.Complete(command, $"the review was overruled, but the job was not queued: {queued.Error}");
        }
        var jobId = queued.Made ?? "";
        state.CloseCard(card.Id, $"{ScriptGate.RunAnywayLabel}: queued as {jobId}", by);
        var told = await services.GetRequiredService<SessionMessenger>().SayAsync(
            new CommandRequest
            {
                Verb = Verbs.Say, Target = Verbs.SessionTarget(session.Id), Who = LegWatch.Who,
                Args = [$"{by} overruled the script review of your script in {cwd}: it is queued as job {jobId}, and you are told when it ends. Do not run it again."],
            }, cancellationToken);
        if (!told.Ok)
        {
            state.NoteOutcome(card.Id, $"{ScriptGate.RunAnywayLabel}: queued as {jobId}; {session.Name} could not be told: {told.Error}");
        }
        return state.Complete(command, null, made: jobId);
    }

    private async Task<CommandResult> LegCheckAsync(CommandRequest command, CardRow card, string by, CancellationToken cancellationToken)
    {
        var parts = card.Subject[Verbs.FlightTargetPrefix.Length..].Split('/', 2);
        if (parts.Length != 2 || state.Legs(parts[0]).FirstOrDefault(l => l.Name == parts[1]) is not { } leg)
        {
            return state.Complete(command, $"the leg of card {card.Id} ({card.Subject}) is gone, so nothing was run");
        }
        if (leg.State != LegState.Flying)
        {
            return state.Complete(command, $"{card.Subject} is {leg.State.ToString().ToLowerInvariant()}, not flying: there is no finish to run again");
        }
        if (ScriptGate.RequestOf(card.Detail) is not { } request)
        {
            return state.Complete(command, $"card {card.Id} does not say which script was held, so nothing was run");
        }
        if (request.File is { } file && ScriptGate.Handed(file.Command, request.Cwd, request.HandedBy).Request?.CacheKey() != request.CacheKey())
        {
            return state.Complete(command, FileChanged);
        }
        cache.Overrule(request.CacheKey(), by, time.GetUtcNow());
        // The leg's finish again, as its worker asked it: the check now runs (the gate lets the overruled text through) and the leg goes on.
        var finished = await services.GetRequiredService<LegCommander>().RunAsync(
            new CommandRequest
            {
                Verb = Verbs.FinishLeg, Target = card.Subject, Who = leg.Worker is { Length: > 0 } worker ? worker : command.Who,
                Args = ["done", $"{by} overruled the script review of the leg's check; its finish was run again"],
            }, cancellationToken);
        if (!finished.Ok)
        {
            return state.Complete(command, $"the review was overruled, and the finish ran again, but it was refused: {finished.Error}");
        }
        state.CloseCard(card.Id, $"{ScriptGate.RunAnywayLabel}: the check ran again", by);
        return state.Complete(command, null);
    }
}
