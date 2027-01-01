using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class FlightCommander
{
    /// <summary>
    /// Takes over a flight another node hands this one (<see cref="Verbs.ReceiveFlight"/>, #376): refused unless it comes from a machine of the
    /// fleet (<see cref="CommandRequest.OfFleet"/>; <see cref="OverSshAlone"/> has the one exception), this node is out of maintenance and willing to take fleet flights, it does not have the code already (but a flight that
    /// moved away from here and comes back replaces its moved-away row, and the same hand-over again, a retry of one this node took, is
    /// answered taken without doing it twice), no leg of the flight is flying, and it has a checkout of the repo's GitHub remote. Then the plane is made from the branch the sender pushed
    /// (in this machine's checkout, at this machine's path), and the flight, its legs and its open cards are put as they were, the
    /// flight saying where it came from. Returns the code, and where it came from as the result's way.
    /// </summary>
    private async Task<(string Code, string? Way)> ReceiveAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        if (command.Grant is null)
        {
            throw new FlightException($"{Verbs.ReceiveFlight} is taken from another node of the fleet, under its grant, not from a client of {Machine}");
        }
        if (!command.OfFleet && !OverSshAlone)
        {
            throw new FlightException($"{Machine} takes a flight over, with its legs and their checks, from a machine of its fleet only: {PairOrPlanAnew}");
        }
        if (Models.Maintenance)
        {
            throw new FlightException($"{Machine} is in maintenance: it takes no new flights");
        }
        if (!Models.AcceptsFleetFlights)
        {
            throw new FlightException($"{Machine} does not take a flight another node hands it (accept-fleet-flights is off)");
        }
        if (FlightMove.Read((command.Args ?? []).FirstOrDefault()) is not { } move || move.Flight.Code.Length == 0)
        {
            throw new FlightException($"{Verbs.ReceiveFlight} takes the flight's whole record as JSON, as in {Verbs.ReceiveFlight} flight/<code> <record>");
        }
        var sent = move.Flight;
        var code = sent.Code;
        if (!string.Equals(command.Target, Verbs.FlightTarget(code), StringComparison.OrdinalIgnoreCase))
        {
            throw new FlightException($"{command.Target} is not the flight in the record, {code}");
        }
        if (state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)) is { } here)
        {
            // The same hand-over again (the sender did not hear the answer and asks once more): it was taken, so it is answered taken.
            if (await TookFromAsync(here, move, cancellationToken))
            {
                return (code, $"{code} {here.MovedFrom?.Text}");
            }
            // A flight that left this node earlier and comes back: its row here is the line it left, so it is replaced; any other row is a flight of this node's.
            if (here is not { State: FlightState.Landed, MovedTo: not null })
            {
                throw new FlightException($"{code} is already here ({FlightPlaces.Lower(FlightPlaces.Of(here, state.Legs()))} on {Machine}): a code is one flight on a node for good, unless the flight moved away from here and comes back");
            }
        }
        if (sent.State == FlightState.Landed)
        {
            throw new FlightException($"{code} is landed: only a flight in the air is handed over");
        }
        if (move.Legs.FirstOrDefault(l => l.State == LegState.Flying) is { } flying)
        {
            throw new FlightException($"{code}'s leg {flying.Name} is still flying on {move.From}: it is handed over once the leg has finished");
        }
        if (move.GitHub is not { Length: > 0 } gitHub)
        {
            throw new FlightException($"{code}'s repo has no GitHub remote on {move.From}, so {Machine} cannot tell which of its checkouts is it");
        }
        var checkout = Repos?.Repos().FirstOrDefault(r => string.Equals(r.GitHub, gitHub, StringComparison.OrdinalIgnoreCase))?.Path;
        var repoPath = checkout is null ? null : await planes.MainCheckoutAsync(checkout, cancellationToken);
        if (repoPath is null)
        {
            throw new FlightException($"{Machine} has no checkout of {gitHub}");
        }

        // A repo without a PILOT.md does not fly: asked before anything is made, so a refused flight stays where it was.
        await PilotMd.RequireAsync(planes, repoPath, cancellationToken);

        // The flight's needs follow it (#255): this node is the authority on its own labels and taints, judged before anything is made.
        if (FleetChoice.NodeFit(new FleetAsk(FlightNeeds.Of(sent), false, OverTaints: move.Named == true), Models.Labels, Models.Taints) is { } unfit)
        {
            throw new FlightException($"{code} needs {string.Join(", ", FlightNeeds.Of(sent))}: {LocalSaid(unfit)}");
        }

        // The flight's reboot files go into this node's reboot folder before the flight can start, so its next session is briefed from them as it was there.
        var filesIn = TakeRebootFiles(move);
        var plane = await planes.MakeFromBranchAsync(repoPath, code, sent.Branch, sent.Base, cancellationToken);
        var moved = new FlightMoved { From = move.From, AfterLeg = move.AfterLeg, At = time.GetUtcNow() };
        var taken = sent with
        {
            Repo = Path.GetFileName(repoPath),
            RepoPath = repoPath,
            Branch = plane.Branch,
            Worktree = plane.Worktree,
            Base = plane.Base,
            MovedFrom = moved,
            // Placed here now; what it needs and what said so stay, and MovedFrom says where it came from.
            Placement = sent.Placement is { } placement ? placement with { Node = Machine } : null,
        };
        // A held flight's waits were sent as waits on nodes (the sender's flights among them): one naming this node is a flight of its own,
        // so the flight is settled here, and flies at once when what it waited for has already landed here.
        state.PutFlight(sent.State == FlightState.Held ? Settle(WaitsHere(taken)) : taken);
        RaiseDuplicateIfTwin(taken, $"moved here from {moved.From}");
        foreach (var leg in move.Legs.Where(l => string.Equals(l.Flight, code, StringComparison.Ordinal)))
        {
            // What was made here before the flight left is here again.
            state.PutLeg(Made(leg, on => string.Equals(on, Machine, StringComparison.OrdinalIgnoreCase) ? null : on ?? move.From));
        }
        foreach (var card in move.Cards.Where(c => c is { State: CardState.Open, Bin: not CardBin.Handled } && FlightMove.IsAbout(c, code)))
        {
            state.RaiseCard(card.Bin, card.Kind, card.Subject, card.Title, card.Detail, ChoicesHere(card, sent, gitHub), card.Link, card.AskedBy, card.Why, cause: card.Cause);
        }
        // The item says it flies here too (the sender takes its own label off once it has let go): a refusal is a card, not a lost flight.
        await LabelAsync(repoPath, sent.Item, code, null, cancellationToken, sent.PullRequest);
        var way = $"{code} {moved.Text}{(filesIn > 0 ? $"; {RebootFilesWay}: {filesIn}" : "")}";
        state.RaiseCard(CardBin.Handled, ReceivedKind, Verbs.FlightTarget(code), way, $"{move.From} handed {code} over to {Machine}, which made its plane at {plane.Worktree} from {plane.Branch} on origin");
        return (code, way);
    }

    /// <summary>What a button of a card that comes with a flight may do here: an ordinary step of that flight, of a leg of it or of its PR.</summary>
    private static readonly IReadOnlySet<string> FlightSteps = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.PlanFlight, Verbs.PlanLeg, Verbs.StartLeg, Verbs.FinishLeg, Verbs.RemoveLeg, Verbs.GoAround, Verbs.HoldForFollowUp, Verbs.ExtendBudget, Verbs.Ground, Verbs.Unground, Verbs.MoveFlight,
        Verbs.Fold, Verbs.Separate, Verbs.ConnectOverlap, Verbs.Disconnect, Verbs.EnsureFollowUps, Verbs.FlightPriority, Verbs.OpenPr, Verbs.StartReview, Verbs.Review, Verbs.AllowRound, Verbs.NoteEnd, Verbs.CiBudget,
        Verbs.RerunChecks, Verbs.Merge, Verbs.Land, Verbs.BranchRetry, Verbs.ReviewPr, Verbs.PostReview, Verbs.FixPr, Verbs.PushFix, Verbs.KeepFixPatch, Verbs.KeepPr, Verbs.ClosePr,
    };

    /// <summary>
    /// The buttons of a card that came with <paramref name="flight"/>, as this node takes them over. One runs as the person who presses it, and its words are the other machine's: so it is a step of this very flight, what it does is said from this
    /// node's own table (<see cref="ChoiceConsequences"/>), and one that goes past a gate stays behind (<see cref="GoesPastAGate"/> says which), as its words need not say so. The card's own dismissal is for its number here.
    /// </summary>
    private static CardChoice[] ChoicesHere(CardRow card, FlightRow flight, string gitHub)
    {
        var own = Verbs.FlightTarget(flight.Code);
        var pr = flight.PullRequest is { } number ? Verbs.PrTarget(gitHub, number) : null;
        CardChoice Plain(CardChoice choice, string target) => new() { Label = choice.Label, Verb = choice.Verb, Target = target, Args = choice.Args, AsksFor = choice.AsksFor, Hint = choice.Hint, Status = choice.Status, Note = choice.Note };
        return [.. card.Choices.Where(c => c.Verb == Verbs.Dismiss && (c.Target.Length == 0 || c.Target == Verbs.CardTarget(card.Id))
                || FlightSteps.Contains(c.Verb) && (c.Target == own || c.Target.StartsWith(own + "/", StringComparison.Ordinal) || c.Target == pr) && !GoesPastAGate(c))
            .Select(c => Plain(c, c.Verb == Verbs.Dismiss ? "" : c.Target))];
    }

    // What DecisionSources.IsOverride knows, a leg's validation or the package it waits for, and the stop of the flight's CI. (Verbs.FlyAnyway and Verbs.Clear, the package a flight waits for and the notes of its
    // review, are no FlightSteps.) The person gives these by command. Verbs.Unground and Verbs.Disconnect come along: the line under each says what it ends (the ground stop, or the wait on the other flight).
    private static bool GoesPastAGate(CardChoice choice) =>
        choice.Verb == Verbs.StartLeg && choice.Args.Contains("anyway", StringComparer.OrdinalIgnoreCase)
        || choice.Verb == Verbs.CiBudget && choice.Args.Contains(Verbs.CiContinue, StringComparer.OrdinalIgnoreCase)
        // Whoever presses it is not the reviewer.
        || DecisionSources.IsOverride(new CommandRequest { Verb = choice.Verb, Target = choice.Target, Args = choice.Args, Who = "cli" }, reviewer: "");

    /// <summary>What to do with a flight of a machine outside the fleet, for a refusal to take it over.</summary>
    private const string PairOrPlanAnew = "pair the two both ways (pilot connect), or plan the flight anew here (mcp__pilot__flight_create)";

    /// <summary>
    /// Whether this node is reached over SSH alone (<c>lan-loopback</c>). It is in no fleet then, and whoever commands it was let in by its own person, to run any command here: a flight that one
    /// hands over is taken.
    /// </summary>
    public bool OverSshAlone { get; set; }

    /// <summary>
    /// The leg with the node its artifacts were made on, given what each says of that itself: a path among them is one on that machine, and is not looked for on this one. A copy it names is one only
    /// under a copy's name.
    /// </summary>
    private static LegRow Made(LegRow leg, Func<string?, string?> on) => leg with
    {
        Artifacts = [.. leg.Artifacts.Select(a => KeptImages.IsId(a.Attachment) && KeptImages.Extension(a.AttachmentExt) is { } ext
            ? a with { MadeOn = on(a.MadeOn), AttachmentExt = ext }
            : a with { MadeOn = on(a.MadeOn), Attachment = null, AttachmentExt = null })],
    };

    /// <summary>
    /// Whether <paramref name="here"/> is this very hand-over already taken: the flight flies here, it came from the same sender on the same
    /// branch, and its plane has the head the sender pushed in its history (the plane may have flown on since).
    /// </summary>
    private async Task<bool> TookFromAsync(FlightRow here, FlightMove move, CancellationToken cancellationToken) =>
        here is { State: FlightState.Flying, MovedTo: null, MovedFrom: { } from }
        && string.Equals(from.From, move.From, StringComparison.OrdinalIgnoreCase)
        && string.Equals(here.Branch, move.Flight.Branch, StringComparison.Ordinal)
        && (move.Head is not { Length: > 0 } head || await planes.HasCommitAsync(here.Worktree, head, cancellationToken));

    /// <summary>What a receiver adds to its answer when the flight's reboot files are in its reboot folder (<c>; its reboot files are in: 2</c>): the sender keeps its own copies without it.</summary>
    public const string RebootFilesWay = "its reboot files are in";

    /// <summary>Where this node keeps reboot files (<c>&lt;data&gt;/reboot</c>); null writes none, as a node made without one.</summary>
    public string? RebootFolder { get; set; }

    // Writes the files a move carries, under their own names (never a path): only one of this flight's, which the node's briefs read. Returns how many are in.
    private int TakeRebootFiles(FlightMove move)
    {
        if (RebootFolder is not { Length: > 0 } folder || move.RebootFiles is not { Length: > 0 } files)
        {
            return 0;
        }
        var count = 0;
        foreach (var file in files)
        {
            var name = Path.GetFileName(file.Name);
            if (name != file.Name || !RebootPrep.IsFileOf(name, move.Flight.Code) || file.Text.Trim().Length == 0)
            {
                continue;
            }
            try
            {
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, name);
                File.WriteAllText(path, file.Text.Length > RebootPrep.MaxBriefText ? file.Text[..RebootPrep.MaxBriefText] : file.Text);
                RebootFiles.Take(path);
                count++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not in: the sender is told by the answer, which then does not carry the marker, and keeps its copy.
            }
        }
        return count;
    }
}
