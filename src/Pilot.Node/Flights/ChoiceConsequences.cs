using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The one table of what pressing a card's choice does (#953, #955): what runs, what stops and what the person sees next, in plain words.
/// <see cref="Put"/> is called where every write of a card's choices passes (<c>NodeState.Available</c>), so no raiser is edited one by one;
/// a <see cref="CardChoice.Consequence"/> a raiser wrote wins. The line is keyed by verb, and by card kind or the choice's args where the verb
/// alone does not say (<c>say</c>, <c>set</c>, <c>dismiss</c>, <c>go-around</c>, <c>answer-ask</c>). A line is one or two short full sentences,
/// within <see cref="MaxLength"/> characters, free of the words the node keeps to itself (<c>CardLint</c> holds the table to that).
/// </summary>
public static class ChoiceConsequences
{
    /// <summary>The longest a line may be: about what a person reads under a button without effort.</summary>
    public const int MaxLength = 160;

    /// <summary>The line for a verb whose result does not depend on the card; the verbs a card offers are all here (a test fails by name on one missing).</summary>
    private static readonly Dictionary<string, string> ByVerb = new(StringComparer.Ordinal)
    {
        [Verbs.Merge] = "Queues the pull request to merge once its checks pass. You see it merged on the flight, which then lands.",
        [Verbs.Land] = "Lands the flight now: its plane is removed and the flight is closed. You see it under landed flights.",
        [Verbs.OpenPr] = "Opens a pull request from the flight's branch. You see its checks and review on the flight.",
        [Verbs.RerunChecks] = "Runs the failed checks again on the same commit. You see them pending, then passing or failing.",
        [Verbs.FixPr] = "Starts a fixer on the pull request's branch with the findings as its brief. You see its commits, then a new review.",
        [Verbs.ReviewPr] = "Starts a reviewer on the pull request at its current commit. You see its verdict on the card.",
        [Verbs.Review] = "Starts a fresh review of the flight's pull request. You see the verdict when it is in.",
        [Verbs.StartReview] = "Starts a reviewer on the flight's pull request at its current commit. You see its verdict on the flight.",
        [Verbs.PostReview] = "Posts the review on the pull request as a comment. You see it there, and the fix rounds follow from it.",
        [Verbs.AllowRound] = "Allows one more round of fixes and review. Nothing is lost; you see the next round start.",
        [Verbs.ClosePr] = "Closes the pull request unmerged. You see it closed on GitHub, and its work stays on the branch.",
        [Verbs.KeepPr] = "Keeps the pull request open without changes and stops asking about it. You see the card close.",
        [Verbs.PushFix] = "Pushes the fixer's commits to the pull request's branch. You see a new head and a new review.",
        [Verbs.KeepFixPatch] = "Saves the fixer's uncommitted work as a patch file and clears its folder. You see the pull request go on.",
        [Verbs.PlanFlight] = "Starts a planner for the flight, which breaks the issue into legs. You see the legs when it is done.",
        [Verbs.PlanLeg] = "Plans the leg again from the flight's brief. You see it listed as planned, ready to fly.",
        [Verbs.PlanIdea] = "Plans the idea as a flight. You see the new flight on the board.",
        [Verbs.StartLeg] = "Starts the leg's worker on the flight's branch. You see it flying and its steps done one by one.",
        [Verbs.FinishLeg] = "Marks the leg finished and runs its check. You see it done, or the check's failure on the card.",
        [Verbs.RemoveLeg] = "Removes the leg from the flight; nothing of it runs. You see the legs after it keep their order.",
        [Verbs.HoldForFollowUp] = "Holds the leg until the follow-up it needs has landed, and stops its worker. You see it waiting on that flight.",
        [Verbs.CreateFlight] = "Makes a flight for the issue, with its own folder and branch. You see it on the board.",
        [Verbs.WithdrawFlight] = "Withdraws the flight and frees its code and folder. You see it gone from the board.",
        [Verbs.Connect] = "Holds the flight until the other has landed. You see it waiting on that flight.",
        [Verbs.ConnectOverlap] = "Holds this flight until the one it overlaps has landed. You see it waiting, then flying once that lands.",
        [Verbs.Disconnect] = "Ends the wait on the other flight. The flight flies when nothing else holds it.",
        [Verbs.Fold] = "Folds this flight into the one it overlaps and retires it. Its branch is kept and you see it closed.",
        [Verbs.Separate] = "Lets both flights fly in parallel and answers the overlap. You see the card close and both go on.",
        [Verbs.FlyAnyway] = "Stops waiting for the package and flies the flight now. It may fail to build if the package is still missing.",
        [Verbs.MoveFlight] = "Hands the flight to another node, which flies it from here. You see it there once it has arrived.",
        [Verbs.Ground] = "Holds the flight: no new leg starts until you let it fly. A leg already flying finishes.",
        [Verbs.Unground] = "Lets the flight fly again. You see its next leg start.",
        [Verbs.Clear] = "Clears the hold on the flight. You see its next step start.",
        [Verbs.NoteEnd] = "Records that the notes have no end for now and lets the flight go on. You see the card close.",
        [Verbs.CiBudget] = "Answers the budget question and lets the node act on it. You see the flight push, land or split.",
        [Verbs.ExtendBudget] = "Raises the leg's budget so its worker can go on. You see it working again.",
        [Verbs.EndSession] = "Ends the session. Its work so far stays; you see it stopped on the list.",
        [Verbs.Stop] = "Ends the session now, and any work it has not saved is lost. You see it gone from the list.",
        [Verbs.EndStray] = "Ends the process with the command shown. It stops at once and you see the card close.",
        [Verbs.EndPoller] = "Ends the process that is calling too often. It stops at once and you see the card close.",
        [Verbs.CancelJob] = "Cancels the running job. It stops at once and the next job in the queue starts.",
        [Verbs.Compact] = "Compacts the session's conversation so it has room again. You see it work on, with a shorter history.",
        [Verbs.Tell] = "Sends your words to the watchtower, which answers in its chat. You see its reply there.",
        [Verbs.RestartWatchtower] = "Starts a fresh watchtower and stops the old one. You see it up on the status line.",
        [Verbs.Update] = "Installs the new version and restarts the node. Running jobs are kept; you see the new version number.",
        [Verbs.Setup] = "Runs the setup that fixes this. You see the card close when it holds.",
        [Verbs.Reboot] = "Makes the node ready for a reboot: it saves its sessions and holds new work. You see when it is ready.",
        [Verbs.LiftLimit] = "Lifts the limit for now so work can go on. It comes back at the next reset.",
        [Verbs.AllowInvestigations] = "Allows more investigations today. You see the next one start.",
        [Verbs.AnswerGrant] = "Answers the other node's request for access. It gets what you allowed and you see it on the nodes list.",
        [Verbs.NoteIdea] = "Keeps the words as an idea; nothing runs. You see it in the ideas list.",
        [Verbs.EditIdea] = "Keeps the changed words of the idea. You see the idea updated in the list.",
        [Verbs.SyncRepos] = "Fetches every tracked repository. You see their state on the repos list.",
        [Verbs.Records] = "Shows the records the node holds; nothing runs.",
        [Verbs.FlightChanges] = "Shows what the flight changes; nothing runs.",
        [Verbs.FlightPriority] = "Sets the flight's priority on its issue. You see the new level on the flight.",
        [Verbs.EnsureFollowUps] = "Makes a flight for each follow-up that has none. You see them on the board.",
        [Verbs.BranchRetry] = "Tries the branch delete again at the next sweep. You see the card close once it is gone.",
        [Verbs.DoneChecked] = "Records the refused command as seen. Nothing is run; you see the card close.",
        [Verbs.DesignSay] = "Sends your words to the design's session, which answers in its chat. You see its reply there.",
        [Verbs.Answer] = "Records your answer on the card. You see the card close and the work that waited on it go on.",
        [Verbs.Run] = "Runs the command as a job. You see its output when it ends.",
        [Verbs.ArchivedFlight] = "Shows the archived flight; nothing runs.",
        [Verbs.AdmissionClaim] = "Asks the node that holds the count for a slot. You see the answer on the card.",
        [Verbs.AdmissionSync] = "Tells the node that holds the count which sessions run here. You see the slots updated.",
        [Verbs.AdmissionSetting] = "Sets the shared setting on the node that holds it. You see the new value in settings.",
    };

    /// <summary>The line for a verb on one card kind, where the card changes what the verb does.</summary>
    private static readonly Dictionary<string, string> ByKindAndVerb = new(StringComparer.Ordinal)
    {
        ["worker-stopped|" + Verbs.Say] = "Tells the worker to carry on from where it stopped. You see it working again, or the card again if it does not.",
        ["worker-idle|" + Verbs.Say] = "Nudges the idle worker with a message. You see it working again, or the card again if it stays quiet.",
        ["worker-failed|" + Verbs.Say] = "Tells the failed worker to try again from its last commit. You see it working again, or the card again if it fails.",
        ["stopped-uncommitted|" + Verbs.Say] = "Tells the session to commit what it left. You see the card close once the plane is clean.",
        ["stopped-unpushed|" + Verbs.Say] = "Tells the session to push its commits. You see the card close once they are on the remote.",
        ["session-waiting|" + Verbs.Say] = "Sends your words to the waiting session, which carries on from them. You see the card close once it works again.",
        ["job-told-unanswered|" + Verbs.Say] = "Tells the job's owner again that the job ended. You see it work on the result, or the card again.",
        ["job-bench-busy|" + Verbs.Say] = "Tells the job's owner what holds the processor. You see the job start once it is free.",
        ["job-untold|" + Verbs.Say] = "Tries to tell the job's owner once more. You see the card close if the words get through.",
    };

    /// <summary>The line for a verb by the first arg of the choice (a setting's key, an ask's answer), where that says what happens.</summary>
    private static readonly Dictionary<string, string> ByVerbAndArg = new(StringComparer.Ordinal)
    {
        [Verbs.Set + "|" + NodeSettings.MaintenanceKey] = "Turns on maintenance mode: no new flight or leg starts, and those flying finish. You see it on the status line.",
        [Verbs.Set + "|" + NodeSettings.MaintenanceEveryKey] = "Sets how often idle maintenance runs. You see the new value in settings.",
        [Verbs.Set + "|" + NodeSettings.DiskAlertGbKey] = "Changes the free space at which the node warns you. You see the new value in settings.",
        [Verbs.AnswerAsk + "|allow"] = "Lets this one call run, and nothing else. You see the watchtower carry on with it.",
        [Verbs.AnswerAsk + "|always"] = "Lets this call run now and keeps a rule so the same kind of call is never asked again. You can revoke the rule in the chat.",
        [Verbs.AnswerAsk + "|deny"] = "Refuses the call or the question; nothing runs. The watchtower is told and works another way.",
        [Verbs.AnswerAsk + "|answer"] = "Sends this answer to the watchtower's question. You see it go on with the work.",
    };

    /// <summary>
    /// Whether the verb starts a paid session (#955): a worker, a planner, a reviewer, a fixer or a watchtower, which spends tokens. The other
    /// half of the table above: every verb it names is here with a yes or a no (a test holds the two to the same set), so a new verb cannot
    /// be added without saying whether pressing it costs money. <see cref="ChoiceCosts"/> puts a cost line on the yes ones only.
    /// </summary>
    private static readonly Dictionary<string, bool> StartsPaid = new(StringComparer.Ordinal)
    {
        // Yes: each starts a session of its own, or lets the node start one at once.
        [Verbs.FixPr] = true,
        [Verbs.ReviewPr] = true,
        [Verbs.Review] = true,
        [Verbs.StartReview] = true,
        [Verbs.AllowRound] = true,
        [Verbs.PlanFlight] = true,
        [Verbs.PlanLeg] = true,
        [Verbs.PlanIdea] = true,
        [Verbs.StartLeg] = true,
        [Verbs.GoAround] = true,
        [Verbs.FlyAnyway] = true,
        [Verbs.Unground] = true,
        [Verbs.Clear] = true,
        [Verbs.ExtendBudget] = true,
        [Verbs.RestartWatchtower] = true,
        // No: it runs in the node, on GitHub or on a session that is already running.
        [Verbs.Merge] = false,
        [Verbs.Land] = false,
        [Verbs.OpenPr] = false,
        [Verbs.RerunChecks] = false,
        [Verbs.PostReview] = false,
        [Verbs.ClosePr] = false,
        [Verbs.KeepPr] = false,
        [Verbs.PushFix] = false,
        [Verbs.KeepFixPatch] = false,
        [Verbs.FinishLeg] = false,
        [Verbs.RemoveLeg] = false,
        [Verbs.HoldForFollowUp] = false,
        [Verbs.CreateFlight] = false,
        [Verbs.WithdrawFlight] = false,
        [Verbs.Connect] = false,
        [Verbs.ConnectOverlap] = false,
        [Verbs.Disconnect] = false,
        [Verbs.Fold] = false,
        [Verbs.Separate] = false,
        [Verbs.MoveFlight] = false,
        [Verbs.Ground] = false,
        [Verbs.NoteEnd] = false,
        [Verbs.CiBudget] = false,
        [Verbs.EndSession] = false,
        [Verbs.Stop] = false,
        [Verbs.EndStray] = false,
        [Verbs.EndPoller] = false,
        [Verbs.CancelJob] = false,
        [Verbs.Compact] = false,
        [Verbs.Tell] = false,
        [Verbs.Update] = false,
        [Verbs.Setup] = false,
        [Verbs.Reboot] = false,
        [Verbs.LiftLimit] = false,
        [Verbs.AllowInvestigations] = false,
        [Verbs.AnswerGrant] = false,
        [Verbs.NoteIdea] = false,
        [Verbs.EditIdea] = false,
        [Verbs.SyncRepos] = false,
        [Verbs.Records] = false,
        [Verbs.FlightChanges] = false,
        [Verbs.FlightPriority] = false,
        [Verbs.EnsureFollowUps] = false,
        [Verbs.BranchRetry] = false,
        [Verbs.DoneChecked] = false,
        [Verbs.DesignSay] = false,
        [Verbs.Answer] = false,
        [Verbs.Run] = false,
        [Verbs.ArchivedFlight] = false,
        [Verbs.AdmissionClaim] = false,
        [Verbs.AdmissionSync] = false,
        [Verbs.AdmissionSetting] = false,
        [Verbs.Dismiss] = false,
        [Verbs.Say] = false,
        [Verbs.Set] = false,
        [Verbs.AnswerAsk] = false,
    };

    /// <summary>Whether pressing a choice of <paramref name="verb"/> starts a paid session, so its card says what that costs (<see cref="ChoiceCosts"/>).</summary>
    public static bool StartsPaidSession(string verb) => StartsPaid.TryGetValue(verb, out var paid) && paid;

    /// <summary>Every verb the paid-session table answers for, yes or no, which a test holds to the verbs of the consequence table.</summary>
    public static IEnumerable<string> PaidTableVerbs() => StartsPaid.Keys;

    /// <summary>Every verb the consequence table has a line for, by itself or by kind and arg.</summary>
    public static IEnumerable<string> LineVerbs() =>
        ByVerb.Keys.Concat([Verbs.GoAround, Verbs.Dismiss, Verbs.Say, Verbs.Set, Verbs.AnswerAsk]).Distinct(StringComparer.Ordinal);

    /// <summary>The line for a go-around: what stops, and what flies next.</summary>
    private const string GoAroundLine = "Stops the worker and flies the leg again with a fresh one, from the leg's brief and your committed work. You see it flying.";

    /// <summary>The line for a dismiss that carries its reason (the card is kept as a wait the node reads again).</summary>
    private const string DismissWithReason = "Closes this card and keeps the reason. The node raises it again if the cause is still there.";

    private const string DismissPlain = "Closes this card; nothing else runs and nothing is undone.";

    /// <summary>
    /// The consequence line for <paramref name="choice"/> on a card of <paramref name="cardKind"/>, or null for a verb the table does not know
    /// (the guard test fails by name on a verb a catalogued card offers with no line here).
    /// </summary>
    public static string? For(CardChoice choice, string? cardKind)
    {
        if (cardKind is not null && ByKindAndVerb.TryGetValue($"{cardKind}|{choice.Verb}", out var byKind))
        {
            return byKind;
        }
        if (choice.Args.Length > 0 && ByVerbAndArg.TryGetValue($"{choice.Verb}|{choice.Args[0]}", out var byArg))
        {
            return byArg;
        }
        switch (choice.Verb)
        {
            case Verbs.GoAround:
                return GoAroundLine;
            case Verbs.Dismiss:
                return choice.Args.Length > 0 && choice.Args[0] is { Length: > 0 } && choice.Args[0] != "denied"
                    ? DismissWithReason
                    : choice.Args.Length > 0 ? "Closes this card with the refusal recorded. Nothing runs; the node is told it was denied." : DismissPlain;
            case Verbs.Say:
                return "Sends your words to the session, which carries on from them. You see its reply, or the card close once it works.";
            case Verbs.Set:
                return "Changes the setting on this node. You see the new value in settings.";
            case Verbs.AnswerAsk:
                return "Answers the watchtower's request. You see it go on with the work.";
        }
        return ByVerb.TryGetValue(choice.Verb, out var line) ? line : null;
    }

    /// <summary>Whether the table has a line for <paramref name="verb"/> by itself (any card), which the guard test reads over every verb a card offers.</summary>
    public static bool KnowsVerb(string verb) =>
        ByVerb.ContainsKey(verb) || verb is Verbs.GoAround or Verbs.Dismiss or Verbs.Say or Verbs.Set or Verbs.AnswerAsk;

    /// <summary>Every line in the table, for the lint over the words.</summary>
    public static IEnumerable<string> AllLines() =>
        ByVerb.Values.Concat(ByKindAndVerb.Values).Concat(ByVerbAndArg.Values)
            .Concat([GoAroundLine, DismissWithReason, DismissPlain]);

    /// <summary>
    /// <paramref name="choices"/> with each one's <see cref="CardChoice.Consequence"/> filled from the table where the raiser wrote none. The
    /// same array comes back when nothing changed, so a comparison against the stored choices stays stable.
    /// </summary>
    public static CardChoice[] Put(CardChoice[] choices, string? cardKind)
    {
        CardChoice[]? result = null;
        for (var i = 0; i < choices.Length; i++)
        {
            var choice = choices[i];
            if (choice.Consequence is { Length: > 0 } || ChoiceStatus.IsChip(choice.Status) || For(choice, cardKind) is not { } line)
            {
                continue;
            }
            result ??= [.. choices];
            result[i] = choice with { Consequence = line };
        }
        return result ?? choices;
    }
}
