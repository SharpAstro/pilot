using System.CommandLine;
using System.Globalization;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

public static partial class PilotCommand
{
    /// <summary>
    /// The flight whose plane holds <paramref name="cwd"/>, and who is asking: its reviewer while a review is on, as a
    /// worker is its leg's in <see cref="LegHere"/>.
    /// </summary>
    internal static (string Target, string Who) FlightHere(SnapshotEvent snapshot, string cwd, string fallback = "cli")
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)) + Path.DirectorySeparatorChar;
        var flight = snapshot.Flights.FirstOrDefault(f => f.State != FlightState.Landed
            && folder.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(f.Worktree)) + Path.DirectorySeparatorChar, comparison))
            ?? throw new UsageException("this folder is in no flight's plane; name the flight with --flight <code>");
        return (Verbs.FlightTarget(flight.Code), flight.Review is { State: ReviewState.Reviewing } review ? review.Reviewer : fallback);
    }
    private sealed partial class BuildContext
    {
        /// <summary>Makes the flight: create, plan, overlap, connect, open a PR, review, merge, land.</summary>
        internal Command FlightCommands()
        {
            // flight
            var issue = Arg("issue", "The issue the flight flies");
            var title = Words("title", "What it is for, in a line", required: false);
            var repo = new Option<string?>("--repo") { Description = RepoOptionDescription };
            var anyway = new Option<bool>(Verbs.AnywayFlag) { Description = "Create it although the issue carries another node's pilot node: label (says so on the issue), or although it already has a live flight (needs --why)" };
            var unblocks = new Option<string?>(Verbs.UnblocksFlag) { Description = "Make the flight to unblock a flying leg of any flight on this node, as PIL9/parser: that leg is held for it (its worker ends, its flight waits for this one) and starts again once this flight has landed" };
            var after = new Option<string?>(Verbs.AfterFlag) { Description = "Make the flight already held on that flight, as PIL6, of this node or a reachable one: nothing of it starts, not even its planner, until that flight has landed" };
            var on = new Option<string?>(Verbs.OnFlag) { Description = "Make the flight on that node (this one or a reachable one, by its machine prefix as pilot nodes lists it): judged alone, over its taints. It overrides the repo property pilot-needs and the issue's pilot needs: labels" };
            var needs = new Option<string[]>(Verbs.NeedsFlag) { Description = "What the node that flies it must have, key or key=value (repeatable), as gpu or data/star-removal: it is made on this node when it has it, else on the best willing peer that does, else refused naming the missing label. It overrides the repo property pilot-needs and the issue's pilot needs: labels", AllowMultipleArgumentsPerToken = false };
            // --why: --anyway overrides a gate, and the node refuses an override with no why naming the evidence (#926: the gate asked for
            // a --why the command did not take, and a --why typed anyway became title words).
            var create = Action(new Command("create", "A flight on an issue of this repo, and its plane") { Arguments = { issue, title }, Options = { repo, anyway, unblocks, after, on, needs, actingOn } },
                async (p, client, ct) =>
                {
                    // An older node would read --after=<code> as title words and make a flight that waits for nothing: refused in words first.
                    if (p.GetValue(after) is { Length: > 0 } && AfterFlagWire.WireProblem(await client.GetNodeAsync(ct)) is { } old)
                    {
                        await error.WriteLineAsync($"pilot: {old}");
                        return 2;
                    }
                    // The same for --on and --needs, which an older node would read as title words and place nowhere in particular.
                    var wanted = p.GetValue(needs) ?? [];
                    if ((p.GetValue(on) is { Length: > 0 } || wanted.Length > 0) && PlacementWire.WireProblem(await client.GetNodeAsync(ct)) is { } older)
                    {
                        await error.WriteLineAsync($"pilot: {older}");
                        return 2;
                    }
                    return await Send(client, Verbs.CreateFlight, Verbs.RepoTarget(RepoPath(client, p.GetValue(repo), cwd)),
                        [p.GetRequiredValue(issue), .. p.GetValue(title) ?? [], .. p.GetValue(anyway) ? new[] { Verbs.AnywayFlag } : [],
                            .. p.GetValue(unblocks) is { Length: > 0 } leg ? new[] { $"{Verbs.UnblocksFlag}={leg}" } : [],
                            .. p.GetValue(after) is { Length: > 0 } wait ? new[] { $"{Verbs.AfterFlag}={wait}" } : [],
                            .. p.GetValue(on) is { Length: > 0 } node ? new[] { $"{Verbs.OnFlag}={node}" } : [],
                            .. wanted.Select(n => $"{Verbs.NeedsFlag}={n}")], who, ct, p.GetValue(actingOn));
                });

            var other = Arg("other", "The flight it waits for");
            var connect = Action(new Command("connect", "The flight holds until the other, a flight of this node or of a reachable one, has landed") { Arguments = { code, other } },
                (p, client, ct) => Send(client, Verbs.Connect, Verbs.FlightTarget(p.GetRequiredValue(code)), [p.GetRequiredValue(other)], who, ct));

            var disconnectAnyway = new Option<bool>(Verbs.AnywayFlag) { Description = "Drop a connection the controller chose as the answer to an overlap (the person's to give)" };
            var disconnect = Action(new Command("disconnect", "Undo a connect: the flight stops waiting for the other (on this node or another) and flies when nothing else holds it") { Arguments = { code, other }, Options = { disconnectAnyway, actingOn } },
                (p, client, ct) => Send(client, Verbs.Disconnect, Verbs.FlightTarget(p.GetRequiredValue(code)), [p.GetRequiredValue(other), .. p.GetValue(disconnectAnyway) ? new[] { Verbs.AnywayFlag } : []], who, ct, p.GetValue(actingOn)));

            var fly = Action(new Command("fly", "Stop the flight's wait for a package nuget.org does not serve: it flies now") { Arguments = { code } },
                (p, client, ct) => Send(client, Verbs.FlyAnyway, Verbs.FlightTarget(p.GetRequiredValue(code)), [], who, ct));

            var level = Arg("level", "urgent, high, medium, low, or none to clear it");
            var priority = Action(new Command("priority", "Set the Priority field of the flight's issue (none clears it)") { Arguments = { code, level } },
                (p, client, ct) => Send(client, Verbs.FlightPriority, Verbs.FlightTarget(p.GetRequiredValue(code)), [p.GetRequiredValue(level)], who, ct));

            var orderBefore = new Option<string?>("--before") { Description = "Put the flight just before this flight of the node, which must be at the level named" };
            var orderAfter = new Option<string?>("--after") { Description = "Put the flight just after this flight of the node, which must be at the level named" };
            var order = Action(new Command("order", "Put the flight at a level (writing the issue's Priority field when it changes) and in your place among this node's flights of that level: first in it, or before or after the flight named. Only this flight gets the place; the others keep following the rules, and a flight goes no later than one that waits for it. The place drops when the level is changed another way") { Arguments = { code, level }, Options = { orderBefore, orderAfter } },
                async (p, client, ct) =>
                {
                    var beforeCode = p.GetValue(orderBefore);
                    var afterCode = p.GetValue(orderAfter);
                    if (beforeCode is { Length: > 0 } && afterCode is { Length: > 0 })
                    {
                        await error.WriteLineAsync("pilot: give --before or --after, not both");
                        return 2;
                    }
                    var place = beforeCode is { Length: > 0 } ? new[] { "before", beforeCode } : afterCode is { Length: > 0 } ? ["after", afterCode] : Array.Empty<string>();
                    return await Send(client, Verbs.FlightOrder, Verbs.FlightTarget(p.GetRequiredValue(code)), [p.GetRequiredValue(level), .. place], who, ct);
                });

            var moveTo = new Argument<string?>("node") { Description = "The node to hand it to (as pilot nodes lists it), judged alone over its taints; without it, the best willing node that has what the flight needs", Arity = ArgumentArity.ZeroOrOne };
            var move = Action(new Command("move", "Hand the flight to the best willing node of the fleet that meets its needs, or to the node named: its plane is pushed and checked, and this node stops flying it") { Arguments = { code, moveTo }, Options = { actingOn } },
                async (p, client, ct) =>
                {
                    // An older node would ignore --to and pick another node than the one named.
                    var named = p.GetValue(moveTo);
                    if (named is { Length: > 0 } && PlacementWire.MoveWireProblem(await client.GetNodeAsync(ct)) is { } older)
                    {
                        await error.WriteLineAsync($"pilot: {older}");
                        return 2;
                    }
                    return await Send(client, Verbs.MoveFlight, Verbs.FlightTarget(p.GetRequiredValue(code)), named is { Length: > 0 } ? [$"{Verbs.ToFlag}={named}"] : [], who, ct, p.GetValue(actingOn));
                });

            var adoptFrom = new Option<string>("--from") { Description = "The node whose flight this is: it has been silent longer than adopt-after, and this node holds its last copy of the flight", Required = true };
            var adopt = Action(new Command("adopt", "Take over a flight whose node is down: its plane is made from the branch it pushed, its legs and PR come from the last copy of that node, and the issue and PR say so") { Arguments = { code }, Options = { adoptFrom, actingOn } },
                (p, client, ct) => Send(client, Verbs.AdoptFlight, Verbs.FlightTarget(p.GetRequiredValue(code)), [p.GetRequiredValue(adoptFrom)], who, ct, p.GetValue(actingOn)));

            var prTitle = Words("title", "The PR's title after the code; else the flight's", required: false);
            var pr = Action(new Command("pr", "Push the plane and open its PR") { Arguments = { code, prTitle } },
                (p, client, ct) => Send(client, Verbs.OpenPr, Verbs.FlightTarget(p.GetRequiredValue(code)), p.GetValue(prTitle) ?? [], who, ct));

            var head = Arg("head", "The head commit you reviewed; the merge is refused if the PR moved past it");
            var method = new Option<string?>("--method") { Description = "squash (the default), rebase or merge" };
            method.AcceptOnlyFromAmong("squash", "rebase", "merge");
            var squash = new Option<bool>("--squash") { Description = "Same as --method squash" };
            var rebase = new Option<bool>("--rebase") { Description = "Same as --method rebase" };
            var mergeCommit = new Option<bool>("--merge") { Description = "Same as --method merge" };
            var merge = Action(new Command("merge", "Merge the flight's PR, guarded on the head you reviewed, then land it")
                {
                    Arguments = { code, head },
                    Options = { method, squash, rebase, mergeCommit, actingOn },
                },
                (p, client, ct) =>
                {
                    var how = p.GetValue(method) ?? (p.GetValue(rebase) ? "rebase" : p.GetValue(mergeCommit) ? "merge" : p.GetValue(squash) ? "squash" : null);
                    string[] args = how is null ? [p.GetRequiredValue(head)] : [p.GetRequiredValue(head), how];
                    return Send(client, Verbs.Merge, Verbs.FlightTarget(p.GetRequiredValue(code)), args, who, ct, p.GetValue(actingOn));
                });

            var land = Action(new Command("land", "The flight's work is in: its plane goes, its branch and code stay") { Arguments = { code }, Options = { actingOn } },
                (p, client, ct) => Send(client, Verbs.Land, Verbs.FlightTarget(p.GetRequiredValue(code)), [], who, ct, p.GetValue(actingOn)));

            var withdrawWhy = Words("reason", "Why the flight is a mistake (required: it goes on the Handled card)");
            var withdraw = Action(new Command("withdraw", "End a mistaken flight that never did any work: its sessions, plane and branch go and its code is free; refused with a PR or commits past its base") { Arguments = { code, withdrawWhy }, Options = { actingOn } },
                (p, client, ct) => Send(client, Verbs.WithdrawFlight, Verbs.FlightTarget(p.GetRequiredValue(code)), p.GetValue(withdrawWhy) ?? [], who, ct, p.GetValue(actingOn)));

            var reviewStart = Action(new Command("review", "Start a fresh reviewer on the flight's branch (flight pr starts one by itself)") { Arguments = { code } },
                (p, client, ct) => Send(client, Verbs.StartReview, Verbs.FlightTarget(p.GetRequiredValue(code)), [], who, ct));

            var allowWhy = Words("why", "Why one more round is worth it", required: false);
            var allowRound = Action(new Command("allow-round", "Allow one more review round on a flight whose review loop was held for making no progress") { Arguments = { code, allowWhy } },
                (p, client, ct) => Send(client, Verbs.AllowRound, Verbs.FlightTarget(p.GetRequiredValue(code)), p.GetValue(allowWhy) ?? [], who, ct));

            var retryMore = new Argument<string[]>("more") { Description = "More landed flights' codes", Arity = ArgumentArity.ZeroOrMore };
            var branchRetry = Action(new Command("branch-retry", "Let the node push the delete of a landed flight's branch again after origin refused it (the next sweep tries once more)") { Arguments = { code, retryMore } },
                (p, client, ct) => Send(client, Verbs.BranchRetry, Verbs.FlightTarget(p.GetRequiredValue(code)), p.GetValue(retryMore) ?? [], who, ct));

            var ciAnswer = new Argument<string>("answer") { Description = "continue (lift the stop; the red runs count afresh), land-green (land what is green) or split (split the flight)" };
            ciAnswer.AcceptOnlyFromAmong(Verbs.CiContinue, Verbs.CiLandGreen, Verbs.CiSplit);
            var ciBudget = Action(new Command("ci-budget", "Answer a flight whose CI was stopped (no progress over flight-ci-red-runs runs, red for 3 hours, or a self-made trigger): continue, land what is green, or split") { Arguments = { code, ciAnswer }, Options = { actingOn } },
                (p, client, ct) => Send(client, Verbs.CiBudget, Verbs.FlightTarget(p.GetRequiredValue(code)), [p.GetRequiredValue(ciAnswer)], who, ct, p.GetValue(actingOn)));

            var clearWhy = Words("why", "Why the flight is cleared to land", required: false);
            var clear = Action(new Command("clear", "Clear a flight held in a holding pattern (its review passed with notes) to land: its merge is no longer held") { Arguments = { code, clearWhy } },
                (p, client, ct) => Send(client, Verbs.Clear, Verbs.FlightTarget(p.GetRequiredValue(code)), p.GetValue(clearWhy) ?? [], who, ct));

            var noteId = new Argument<string>("id") { Description = "The note's id in the last passed review (R<round>.<n>)" };
            var noteAnswer = new Argument<string>("answer") { Description = "not work (needs no change) or addressed (done, named by file:line, a commit, a leg or a job)" };
            noteAnswer.AcceptOnlyFromAmong("not work", "addressed");
            var noteEvidence = Words("evidence", "The evidence: why nothing is to be done, or where it was done");
            var noteEnd = Action(new Command("note-end", "Record one not-blocking note of a flight's last passed review as ended, with evidence, and settle the hold: no owner's word needed") { Arguments = { code, noteId, noteAnswer, noteEvidence } },
                (p, client, ct) => Send(client, Verbs.NoteEnd, Verbs.FlightTarget(p.GetRequiredValue(code)), [p.GetRequiredValue(noteId), p.GetRequiredValue(noteAnswer), .. p.GetValue(noteEvidence) ?? []], who, ct));

            var holdWhy = Words("why", "Not read: the node refuses the command", required: false);
            var hold = Action(new Command("hold", "Refused by the node (pilot #1271): a review that passed with notes has its review-notes leg planned by the node, so there is no holding pattern to take. The leg makes the notes; the owner's word clears a hold with flight clear") { Arguments = { code, holdWhy } },
                (p, client, ct) => Send(client, Verbs.Hold, Verbs.FlightTarget(p.GetRequiredValue(code)), p.GetValue(holdWhy) ?? [], who, ct));

            var groundWhy = Words("why", "Why the flight is grounded");
            var ground = Action(new Command("ground", "Put a flight on the owner's hold: the node starts nothing for it and takes no outward step, an armed merge is disarmed, until flight unground") { Arguments = { code, groundWhy } },
                (p, client, ct) => Send(client, Verbs.Ground, Verbs.FlightTarget(p.GetRequiredValue(code)), p.GetValue(groundWhy) ?? [], who, ct));

            var ungroundWhy = Words("why", "Why the hold is released", required: false);
            var unground = Action(new Command("unground", "Release the owner's hold on a flight: it takes its next due step") { Arguments = { code, ungroundWhy } },
                (p, client, ct) => Send(client, Verbs.Unground, Verbs.FlightTarget(p.GetRequiredValue(code)), p.GetValue(ungroundWhy) ?? [], who, ct));

            // plan: a planner worker plans the legs from the issue; planned: what it says when it is done.
            var planCorrect = new Option<string?>("--correct") { Description = "Start the planner to correct this one planned leg (with its brief and the validator's no-go report), planning it again under its name or with --replaces, never remove then plan" };
            var planFlight = Action(new Command("plan", "Start a planner in the plane: it reads the issue and the code and plans the legs") { Arguments = { code }, Options = { planCorrect } },
                (p, client, ct) => Send(client, Verbs.PlanFlight, Verbs.FlightTarget(p.GetRequiredValue(code)), p.GetValue(planCorrect) is { Length: > 0 } leg ? [Verbs.CorrectArg + leg] : [], who, ct));
            var replanDesign = new Argument<string>("design") { Description = DesignIdHelp };
            var designReplan = Action(new Command("replan-design", "Move a flight to a design's newer published version and have it re-planned: its recorded version and prototype hash change, the issue is told, a fresh planner starts") { Arguments = { code, replanDesign } },
                (p, client, ct) => Send(client, Verbs.DesignReplan, Verbs.FlightTarget(p.GetRequiredValue(code)), [p.GetRequiredValue(replanDesign)], who, ct));
            var plannedSummary = Words("summary", "The plan in a line or two", required: false);
            var planned = Action(new Command("planned", "The planner is done: a card shows the legs and starts the first") { Arguments = { code, plannedSummary } },
                (p, client, ct) => Send(client, Verbs.Planned, Verbs.FlightTarget(p.GetRequiredValue(code)), p.GetValue(plannedSummary) ?? [], who, ct));
            var overlapWhy = Words("why", "Why it looks like part of the other");
            var overlapFiles = new Option<string[]>("--file") { Description = "A file both flights change (repo-relative, as flight touches names it); give it once per file", AllowMultipleArgumentsPerToken = false };
            var overlapPick = new Option<string?>("--pick") { Description = "What flight touches picked for this flight: fold (this node's flight only) or connect (the default); the card's title says it" };
            overlapPick.AcceptOnlyFromAmong(Verbs.OverlapPickFold, Verbs.OverlapPickConnect);
            var overlap = Action(new Command("overlap", "The planner found the flight to overlap another, on this node or another: asks the controller to fold it in (this node only), connect it or plan in parallel") { Arguments = { code, other, overlapWhy }, Options = { overlapFiles, overlapPick } },
                (p, client, ct) => Send(client, Verbs.Overlap, Verbs.FlightTarget(p.GetRequiredValue(code)),
                    [p.GetRequiredValue(other), .. (p.GetValue(overlapPick) is { } pick ? new[] { Verbs.OverlapPickArg + pick } : []), .. (p.GetValue(overlapFiles) ?? []).Select(f => Verbs.OverlapFileArg + f), .. p.GetValue(overlapWhy) ?? []], who, ct));
            var nothingEvidence = Words("evidence", "What already does it: the commit, PR or code on main that makes the issue done");
            var fixPr = new Option<int?>("--pr") { Description = "The open PR that holds the whole fix: the flight waits for its merge, with no card (#2167)" };
            var fixCommit = new Option<string?>("--commit") { Description = "With --pr: the commit of the PR that is the fix (7 or more hex digits)" };
            var nothingToPlan = Action(new Command("nothing-to-plan", "The planner found nothing to plan (the issue is already done on main): asks the person to withdraw the flight, withdraw it and close the issue, or plan again; with --pr the flight waits for that open PR's merge instead; the planner's session is ended") { Arguments = { code, nothingEvidence }, Options = { fixPr, fixCommit } },
                (p, client, ct) => Send(client, Verbs.NothingToPlan, Verbs.FlightTarget(p.GetRequiredValue(code)),
                    [.. (p.GetValue(fixPr) is { } number ? new[] { Verbs.FixPrArg + number.ToString(CultureInfo.InvariantCulture) } : []), .. (p.GetValue(fixCommit) is { } sha ? new[] { Verbs.FixPrCommitArg + sha } : []), .. p.GetValue(nothingEvidence) ?? []], who, ct));
            var touchedFiles = Words("file", "A file the flight's legs will change, repo-relative, as many as the legs have");
            var touches = Action(new Command("touches", "The planner's overlap check: compares the files its legs will change with every other flight in the air on every node and every open PR, and says fold, connect or parallel for each") { Arguments = { code, touchedFiles } },
                (p, client, ct) => Send(client, Verbs.Touches, Verbs.FlightTarget(p.GetRequiredValue(code)), p.GetValue(touchedFiles) ?? [], who, ct));
            var separate = Action(new Command("separate", "Plan the flight in parallel with the other despite the overlap: a fresh planner is started, told the answer") { Arguments = { code, other } },
                (p, client, ct) => Send(client, Verbs.Separate, Verbs.FlightTarget(p.GetRequiredValue(code)), [p.GetRequiredValue(other)], who, ct));
            var connectOverlap = Action(new Command("connect-overlap", "Answer an overlap by connecting the flight to the other (on this node or another): it holds until the other has landed, and a fresh planner is started, told the answer") { Arguments = { code, other } },
                (p, client, ct) => Send(client, Verbs.ConnectOverlap, Verbs.FlightTarget(p.GetRequiredValue(code)), [p.GetRequiredValue(other)], who, ct));
            // archive: a landed flight leaves the live state for the archive store (PIL1083); --landed does every landed one that can go.
            var archiveCode = new Argument<string?>("code") { Description = "The landed flight's code; leave it out with --landed", Arity = ArgumentArity.ZeroOrOne };
            var archiveLanded = new Option<bool>("--landed") { Description = "Every landed flight that can be archived; names the ones it leaves and why" };
            var archiveUndo = new Option<bool>("--undo") { Description = "Bring the archived flight back into the flights" };
            var archive = Action(new Command("archive", "Move a landed flight out of the live state into the archive, where pilot status <code> still reads it; --landed does every landed one, --undo brings one back")
                { Arguments = { archiveCode }, Options = { archiveLanded, archiveUndo } },
                async (p, client, ct) =>
                {
                    var named = p.GetValue(archiveCode);
                    var undo = p.GetValue(archiveUndo);
                    if (p.GetValue(archiveLanded))
                    {
                        if (named is not null || undo)
                        {
                            throw new UsageException("--landed takes no code and no --undo");
                        }
                        var sender = await SenderAsync(client, hereSocket, who, bySession, byAgent, cwd, sessionId, ct);
                        var landedCodes = (await SnapshotAsync(client, ct)).Flights.Where(f => f.State == FlightState.Landed).OrderBy(f => f.LandedAt).Select(f => f.Code).ToList();
                        var archived = 0;
                        foreach (var landedCode in landedCodes)
                        {
                            var answer = await client.SendAsync(new CommandRequest { Verb = Verbs.ArchiveFlight, Target = Verbs.FlightTarget(landedCode), Args = [], Who = sender, Agent = byAgent }, ct);
                            if (answer is { Success: true, Response: { Ok: true } })
                            {
                                archived++;
                                await output.WriteLineAsync($"archived {landedCode}");
                            }
                            else
                            {
                                await output.WriteLineAsync($"left {landedCode}: {answer.Response?.Error ?? answer.Error}");
                            }
                        }
                        await output.WriteLineAsync($"{archived} of {landedCodes.Count} landed {(landedCodes.Count == 1 ? "flight" : "flights")} archived");
                        return 0;
                    }
                    return named is { Length: > 0 }
                        ? await Send(client, Verbs.ArchiveFlight, Verbs.FlightTarget(named), undo ? ["undo"] : [], who, ct)
                        : throw new UsageException("archive takes a flight's code, or --landed");
                });
            var flight = new Command("flight", "Flights: create, plan, check what they touch, overlap, connect, disconnect, fly past a package wait, open a PR, review, merge, land")
                { Subcommands = { create, planFlight, designReplan, planned, touches, overlap, nothingToPlan, separate, connectOverlap, connect, disconnect, fly, priority, order, move, adopt, pr, reviewStart, allowRound, ciBudget, branchRetry, hold, clear, noteEnd, ground, unground, merge, land, withdraw, archive } };

            return flight;
        }
    }
}
