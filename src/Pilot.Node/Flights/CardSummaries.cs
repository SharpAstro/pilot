using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Pilot.Node.Updates;

namespace Pilot.Node.Flights;

/// <summary>
/// The plain sentence a card carries (<see cref="CardRow.Summary"/>): what happened and what the choices do, kept apart from
/// the raw detail. A raiser that wrote one passes it; any other card gets one here from its kind and subject. A line that only
/// describes the kind (and the generic line for a kind this table does not know, built from the title and the choices) is help:
/// such a card carries none and shows its own title and detail (<see cref="Resolve"/>). Text that looks like a log is never one.
/// </summary>
public static partial class CardSummaries
{
    // Well above the longest sentence a raiser writes (about 200 with a long code), so none is thrown away;
    // text taken from a detail is far longer than a sentence and still fails.
    private const int MaxLength = 600;

    /// <summary>Whether <paramref name="text"/> can stand as a summary: short, at most two lines, and nothing like a log.</summary>
    public static bool Usable([NotNullWhen(true)] string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxLength)
        {
            return false;
        }
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length is > 0 and <= 2 && !LooksLikeLog().IsMatch(text);
    }

    /// <summary>
    /// The summary to keep: the raiser's when it is usable and not just the detail, else the table's line when it is about this card
    /// (it names the card's flight or leg), else none. A line of the table that describes the kind and names nothing of this card
    /// (<see cref="Describes"/>) is help, not the card's first line (#797 rule 5): the card shows its own title and text. That help line
    /// given as the summary (a card an older node stored with it) is dropped the same way.
    /// </summary>
    public static string? Resolve(string? given, string? detail, string kind, string subject, string title, IReadOnlyList<CardChoice> choices)
    {
        var help = Describes(kind, choices);
        var line = For(kind, subject, title, choices);
        if (Usable(given) && !string.Equals(given.Trim(), detail?.Trim(), StringComparison.Ordinal) && !(help && string.Equals(given.Trim(), line, StringComparison.Ordinal)))
        {
            return given.Trim();
        }
        return help ? null : line;
    }

    private const string ProbeSubject = "flight/ZZ0/zz";

    /// <summary>
    /// Whether the table's line for <paramref name="kind"/> only describes the kind: it says nothing of the card's own subject, or it is
    /// the generic fallback built from the title and the choices. Such a line stays for help and tooltips (<see cref="For"/>), and is
    /// never put on a card as its first line.
    /// </summary>
    public static bool Describes(string kind, IReadOnlyList<CardChoice> choices)
    {
        var line = For(kind, ProbeSubject, "\u0001", choices);
        return !line.Contains("ZZ0/zz", StringComparison.Ordinal) || line.Contains('\u0001');
    }

    /// <summary>The sentence for a card of <paramref name="kind"/> about <paramref name="subject"/>.</summary>
    public static string For(string kind, string subject, string title, IReadOnlyList<CardChoice> choices)
    {
        var what = Name(subject);
        return kind switch
        {
            LegCommander.ReviewChanges => $"Have a worker fix what the review of {what} found, on top of the leg's work.",
            LegCommander.PrReady => $"{what} is reviewed and its PR is ready. Merge lands it; dismissing leaves the PR open.",
            LegCommander.MergeFailed => $"The merge of {what} did not go through. Choose: a fresh worker can fix its last leg, the checks can be run again if they failed, or the merge can be tried once more as the PR stands.",
            "leg-failed" => $"The worker of {what} stopped. A fresh worker, told the whole report, can fix it and finish the leg.",
            LegCommander.PushBlockedKind => $"{what} is done and its check passes, but its branch was rebased off the pushed one, so a plain push is refused. Overwriting replaces origin's only if it has not moved; merging keeps origin's commits and pushes plain.",
            "pr-checks-failed" => $"The PR of {what} fails its checks and the node could not send the last leg back to fix them. The first choice starts a fresh worker on that leg, told which checks failed and to push a fix; or fix them by hand, then dismiss this.",
            LegWatch.Stopped => $"The worker of {what} was stopped by the API and the node cannot resume it by itself. Tell it to carry on, or start a fresh worker on the leg.",
            LegWatch.LimitWait => $"The worker of {what} hit the usage limit. The node resumes it by itself after the window resets; nothing to do.",
            TurnOutage.CardKind => "No session is taking turns, so the node holds its restarts and rings for first turns. Nothing to do; the card closes by itself once any session takes a turn.",
            LegCommander.GitHubUnreachableKind => "GitHub has been unreachable for a while, so the flights' next steps wait for it. Nothing to do but check the network and githubstatus.com; they go on by themselves and this card closes once GitHub answers.",
            TurnOutage.LimitCardKind => "The account is on a usage or spend limit, so the node starts no session of its own and rings nothing for a session that took no turn. Nothing to do; what waited starts at the reset, when the account's figures show the window was reset, or when a person lifts the hold, and this card closes by itself.",
            TurnOutage.ModelCapCardKind => "One model family is on its own 5-hour or weekly cap while the account is not, so only starts on that family wait (and none do on a node where no role's range reaches it, unless a leg plan names it). Nothing to do; other models start as usual, and this card closes by itself at the reset, when a session of that family takes a turn, when the figures show the window was reset, or when a person lifts the cap.",
            LegWatch.Idle => $"The worker of {what} has been idle with its leg unfinished and the node's nudges did not help. One more push may get it going, or a fresh worker can take over the leg.",
            LegWatch.Waiting => $"The worker of {what} waits on you for an answer. An answer on this card, where it offers one, reaches this worker as its next turn; starting a fresh worker stops this one and starts another on the leg from the branch.",
            LegWatch.NeverTurned => $"The worker of {what} took no first turn after two starts. Tell it to carry on if it is there, or start a fresh worker on the leg.",
            LegWatch.Failed or LegWatch.Missing => $"The worker of {what} is gone. Tell it to carry on if it is still there, or start a fresh worker on the leg.",
            LegWatch.OverBudget => $"The worker of {what} is past its budget but keeps working. Let it spend more, or start a fresh worker on the leg.",
            LegWatch.LegStale => $"{what} has been redone more than twice or has flown six hours. The detail lists its check runs and whether each failure was the flight's. Nothing to do unless the cause is yours to fix.",
            LegWatch.ReviewStalled => $"The reviewer of {what} stalled twice. Start a fresh reviewer, or dismiss this once it moves.",
            LegWatch.ValidationStalled => $"The validator of {what} stalled, so the leg cannot start. Fly it unchecked, or take it off the flight.",
            LegCommander.NoGoKind => $"The validator of {what} reports the tree is not as its brief assumes. Correct it, drop it, or replan the flight.",
            LegCommander.WaitLateKind => $"{what} waited on a file past its time (an older wait; a wait now wakes its worker at its time). Look at what it waits for, or start a fresh worker on the leg.",
            LegCommander.NextStepKind => $"The node tried {what}'s next step and was refused. Do the step now to ask it again.",
            LegCommander.StartFailedKind => $"A session of {what} did not start and the node does not retry it by itself. Start it again from the card.",
            CardKinds.StartCause => "Every start this one cause blocks waits here, a line each. Fix the cause, then start each again; a start that comes up leaves the card.",
            LegCommander.OverlapKind => $"{what} overlaps another flight's files. Fold it in, connect it, or fly both side by side.",
            LegCommander.OverlapParallelKind => $"{what} shares files with an open PR no flight owns, with a flight that held a card on it too, or with another flight in a small one-way overlap, so the node planned in parallel by itself. Nothing to do; the second to land resolves the conflicts.",
            LegCommander.OverlapConnectedKind => $"{what} shares files with a flight in the air that its plan did not foresee, and that flight is moving, so the node connected it to the other itself: its next leg waits until the other lands. Nothing to do; to fly both side by side instead, disconnect it from the command line.",
            LegCommander.OverlapLandedKind => $"{what} overlapped a flight that has landed since, so there is nothing to wait for. The node closed the overlap card itself and {what} goes on. Nothing to do.",
            LegCommander.UnpushedHeadKind => $"The plane of {what} holds commits that origin's copy of its branch lacks, so the node reruns no checks and sends no round by itself: they would run on, or go round over, a head without them. Open the PR again to put them on origin and the node goes on; a round you send yourself still goes.",
            StopGate.UnpushedKind => $"A session of {what} was told once and stopped again with commits still not on origin. It can be told once more; the commits stay in the plane until they are on origin.",
            StopGate.Kind => $"A session of {what} was told once to commit, revert or delete its files and stopped again with them still there. It can be told once more; the files stay in the plane until committed, reverted or deleted.",
            LegCommander.PlannedKind => choices.Count == 0
                ? $"{what} has a plan of legs, but its flight is held and cannot start yet. The detail says what it waits for; Start is offered here once that lifts."
                : $"{what} has a plan of legs. Start it to fly them, or change the plan first.",
            FollowUpSweep.RingKind => "A follow-up issue has waited over a day with no flight, and nothing picks it up until one is created. Create its flight, or close the issue if it is no longer wanted.",
            "landed" => $"{what} landed: its PR is merged and its legs are done. Nothing to do; dismiss it when read.",
            RebootPrep.Kind => "The machine is being made ready to reboot, or was resumed after one. Maintenance mode says whether anything new starts; pilot node reboot status says how far it is.",
            RebootPrep.ReadyKind => "Every session's state is saved and none is running: the machine can reboot now. After it, mcp__pilot__node_reboot_done leaves maintenance mode, each flight resuming from its file.",
            LegCommander.OnHoldKind => $"{what} is on its owner's hold, or was just released from it. While held the node starts nothing for it and takes no outward step; a session already running has a grace to finish its edit and commit it, then the node ends it. Nothing to do; `mcp__pilot__flight_unground` releases it.",
            LegWatch.TickerSentRound => $"The worker of {what} ended with steps still open and the node's finishing pass stopped, so the node sent the leg round once with a fresh worker told which steps remain. Nothing to do.",
            "worker-told-job" => $"The worker of {what} was idle because a job of its own had ended untold, and the node told it. Nothing to do.",
            "not-landed" => $"The PR of {what} merged on GitHub, but landing the flight was refused. The branch is in the base; the detail says what stood in the way, and the flight lands once that is dealt with.",
            "worker-nudged" => $"The worker of {what} went idle with its leg unfinished and the node nudged it. Nothing to do unless it goes idle again.",
            LegWatch.WaitRungHeld => $"The worker of {what} reads idle past its nudges, but its own waiting ring on the named card is still open, so the node does not ring it as stuck as well. Answer or close that card.",
            LegWatch.SettledWaitHeld => $"The worker of {what} reads idle, but the wait an investigator settled on the named card has not ended, so the node neither nudges nor rings it until a person answers it, it works again or the hold passes. Nothing to do.",
            "worker-waiting-job" => $"The worker of {what} is idle or waiting because it waits on a job of its own, which wakes it. Nothing to do.",
            LegCommander.UntouchedFindingsKind => $"The review asked {what} for changes to files it names, and the worker changed none of them. The finish went through on the worker's report saying no change is needed. Nothing to do.",
            "worker-compacted" => $"The worker of {what} went idle with its context nearly full, so the node compacted it instead of nudging it. Nothing to do.",
            "worker-replaced" => $"The worker of {what} was still nearly full after its compaction, so the node sent the leg round with a fresh worker. Nothing to do.",
            "worker-resumed" => $"The worker of {what} was resumed after its usage limit reset. Nothing to do.",
            LegCommander.NothingToPlanKind => $"The planner of {what} found nothing left to plan and gave its evidence. Withdraw removes the flight, Withdraw and close also closes its issue, Plan again starts a new planner that checks the evidence.",
            LegWatch.PlannerAsksKind => $"The planner of {what} asked a question and its session ended, so nothing replaces it until you answer. Answer starts the next planner with your words; Plan again starts it with the question alone.",
            LegWatch.PlanStalled => $"The planner of {what} stalled before it handed in legs. The card's choice tells it to finish, or plans the flight again.",
            LegWatch.FollowUpResumedKind => $"{what} failed while its flight waited on a --package follow-up, and that follow-up's flight has landed. The node sent the leg round again with a fresh worker by itself; nothing to do.",
            LegCommander.UnblockerHoldKind => $"{what} was held for the flight made to unblock it in the same repo: its worker ended and its flight waits for that flight, so the repo is free for it. The leg starts again with a fresh worker, told to merge origin/main first, once that flight has landed. Nothing to do.",
            LegCommander.HoldKind =>$"{what} is held until a package a sibling repo is publishing reaches nuget.org. The node starts it again by itself; nothing to do.",
            LegCommander.MoveFailedKind => $"The move of {what} to another node failed and it stays flying here. The move can be run once more when the cause is dealt with.",
            LegCommander.MovedAwayKind => $"{what} was handed over to another node, which flies it from here. Nothing to do.",
            LegCommander.LegCapKind => $"{what} grew past the legs its planner laid by more than one. The extra leg is planned and flies in its turn; Remove it takes it out, or leave it if the issue needs it.",
            LegCommander.LegWaitKind => $"The PR of {what} is reviewed, and a leg that makes the review's fixes has yet to land. The node merges the PR once it does. Nothing to do.",
            LegCommander.NodeArmedKind => $"The node armed the merge of {what} and waits for its checks, then queues it. Nothing to do unless they fail; then a card comes back.",
            LegCommander.LegReplacedKind => $"A planned leg of {what} was replaced by a corrected one at its order. Nothing to do.",
            LegCommander.ReadyToLayKind => $"{what} has every leg done and no PR, because its last planned leg was removed by hand. Lay it now, or plan a leg and it flies on. Dismissing the card lays it.",
            LegCommander.LegRemovedKind => $"A leg of {what} was removed before it flew. Nothing to do; the legs after it keep their order.",
            LegCommander.FlownElsewhereKind => $"{what} is already flown on another node, so this node did not start it. Stop it there first, or leave it where it is.",
            LegCommander.ValidatingKind => $"A validator was started to check {what} against the tree before its worker starts. Nothing to do; the node starts the leg on its answer.",
            LegCommander.TickerStartedKind => $"The worker of {what} ended with its work committed and steps still open, so the node started a finishing pass to close what the commits cover. Nothing to do; it rings only if that pass stops without finishing.",
            LegCommander.SiblingBehindKind => $"{what} compiles against a sibling clone that is behind origin and the node could not pull it. Pull it by hand, or let the leg run on the clone it has.",
            FollowUpSweep.LandedKind => $"{what} landed with a follow-up in another repo that has no flight yet. Nothing picks it up until one is made on it.",
            FlightCommander.FollowUpPackageKind => $"{what} was made for a follow-up that needs a package its landed flight released, and this node could not set its wait. Hold it until the package is on nuget.org.",
            Designs.Designers.SayFailedKind => $"The node could not tell the designer of {what} what waits for it, and backs off between tries, at most 15 minutes apart.",
            Designs.DesignRecord.OversizeKind => $"A built design's files for {what} are over a size limit, so they are not committed to the PR. Make the renders smaller, publish a new version, then move the flight to it with mcp__pilot__flight_replan-design.",
            LegCommander.SiblingPulledKind => $"The node pulled a sibling clone that was behind origin before it started {what}. Nothing to do.",
            LegCommander.NodeFixRoundKind => "The node had a fresh worker go around the flight's last leg to fix what its review asked for. The detail lists the findings. Nothing to do.",
            LegCommander.ReplacedHeadKind => "A newer head of the flight's PR passed its checks, so the node dropped the fix round for the old head's failure and reviews the new head instead. Nothing to do.",
            LegCommander.NodeFixRoundWaitingKind => "The node sends the flight's last leg round to fix what its review asked for once the repo is free; the detail says what it waits for. Nothing to do.",
            LegCommander.SelfFinishedKind => $"The node finished {what} itself: its work was pushed and its check passed. Nothing to do.",
            LegCommander.RetiredKind => $"{what} was stopped on the word of the controller or the owner, so it ends retired, not failed. The flight goes on with its next leg; nothing to do.",
            Watchtower.PushUnsentKind => "The watchtower asked Claude Code to push to your phone and Claude Code did not send it; the detail has its words and the push. Nothing to do unless you want pushes: then switch Remote Control on.",
            Watchtower.RemoteRefusedKind => "Claude Code refused the watchtower Remote Control, so your phone hears nothing from it; the detail has its words and what to do about them.",
            LegCommander.PushDivergedKind => $"{what} was not pushed because the remote branch holds commits the plane lacks. Merge origin's branch into the plane by hand, then push again.",
            LegCommander.OutsideReviewUnavailable => $"The outside review of {what}'s PR never reached a model (a spend limit or a refused token), so it is not a failure of the PR: nothing was sent back or counted. The node runs it again once after the reset; nothing to do.",
            LegCommander.NetworkRerunKind => $"The checks of {what}'s PR failed on a network error in a setup step, not on its code, so the node ran the failed run again once. Nothing was sent back or filed; nothing to do.",
            LegCommander.MergeTakenBackKind => $"The merge of {what}'s PR was taken back because a new leg was planned. The merge is offered again once the new leg is done and a fresh review passes; nothing to do.",
            "planner-ended" => $"The planner of {what} was ended once its first leg flew, so it no longer holds an Opus slot. Nothing to do; a later plan starts a fresh one.",
            LegCommander.DuplicatePlannerEnded => $"{what} had a second live planner; the node kept one and ended the extra, which would only have sat idle holding a planner place. Nothing to do.",
            "planner-started" => $"A planner was started for {what}. Nothing to do; its plan comes as a card.",
            PrMarks.RefusedKind => "GitHub refused a status, label or ready mark on a PR; the review itself stands. The node sets what is missing at its next look, so nothing to do unless it keeps refusing.",
            DesignDecisionMirror.FailedKind => "A design decision was recorded but GitHub refused its comment on the PR or the flight's issue. The decision stays in the black box (pilot decisions --kind design); post it by hand if it should be there.",
            "repo-setup" => "What repo setup made and found in a repo: the Priority field and the labels the node reads. Nothing to do; a refusal has its own card.",
            "node-label-refused" => "GitHub refused the node's label on a flight's PR or issue. Add it by hand if the flight should show which node flies it.",
            "second-flight-made" => $"{what} was made as a second flight on a work item that already had a live one, over it, with a why given; the card keeps the why. Nothing to do.",
            FlightCommander.CutOffCreateKind => $"The node stopped while {what} was being made. What it left half made is removed (the detail says what was kept); press to send the same create again.",
            FlightCommander.DuplicateFlightsKind => $"{what} was made on a work item that already had a live flight. Withdraw it if it was a mistake that did no work (it is refused when it has a PR or commits), or keep both and steer the other.",
            FlightCommander.WithdrawnKind => $"{what} was withdrawn as a mistake that did no work: its sessions ended, its plane and branch went, and its code is free again. Nothing to do.",
            IdleMaintenance.Kind =>"The node's idle-time maintenance sweep ran: the line says the bytes each step (packages, git, lfs, jobs) freed and the free space on the repos' drive before and after. Nothing to do.",
            IdleMaintenance.FirstRunKind => "The node has never had maintenance-every set, so its idle sweep runs nothing until you answer. The card holds a dry run's totals and the five largest items per step; Run on schedule saves 1d, Keep off saves off.",
            Toasts.ToastHealth.BrokenKind => "A desktop toast failed to show or withdraw, so the node's toasts do not work on this machine. The card holds the error. Run the Desktop toasts setup check's Send a test toast; the card closes by itself once a toast shows.",
            DiskSweep.Kind => "The node's disk sweep deleted job scratch (of landed flights' ended sessions, or older than the scratch-days setting), the temp folder's claude scratch of ended sessions pilot started (same rule) and old probe outputs, and says how much by unique bytes. Nothing to do.",
            DiskSweep.WorktreeRemovedKind => "The node's disk sweep removed a clean worktree under .claude/worktrees whose PR had merged or closed; the branch is kept. Nothing to do.",
            DiskSweep.WorktreeDirtyKind => "A worktree under .claude/worktrees has a merged or closed PR but holds changes not committed, so the disk sweep left it. Commit or discard the changes and the next sweep removes it.",
            DiskSweep.DiskLowKind => "Free space on the repos' drive is below the disk-alert-gb setting. The card names the biggest reclaimable items by unique bytes, the temp folder's claude scratch of ended sessions included (your own too, with its path: the node never deletes that); free some space or lower the setting. The card closes by itself once free space is a tenth of the alert (at least 1 GB) above it, and a dip below the alert within a day of that reopens the same card instead of raising a second.",
            WatchdogWatch.Kind => "This machine starts the node at logon, and no watchdog runs beside it, so a node that dies stays down until the next logon. Start the watchdog from the card or from Settings, Setup. The card closes by itself once a watchdog runs or the logon entry is gone.",
            StraySweep.Kind => "A process of a job or session the node started is still running when it should not be. The card names its pid, command line, age, CPU, owner and the exact kill command; run it, or dismiss the card if the process is meant to run (it is not raised again for a day). The card closes by itself once the process is gone, or once it is no longer a stray (a live session or job of its folder now owns it).",
            PollerSweep.Kind => "A process that is none of a job's or a session's has called the node hundreds of times an hour for hours (an orphaned watch loop, usually). The card names its pid, command line, parent, start and rate, and offers to end that one process; dismiss it if the caller is meant to poll. The card closes by itself when the caller stops or its process is gone.",
            PollerSweep.EndedKind => "A person ended a polling caller from its card. Nothing to do.",
            StraySweep.BusyKind => "A process on this machine has used most of a core in every look for half an hour or more: a spin, since nothing that waits computes (the shared compiler server counts only looks with no build alive). The card names pid, command line, owner and kill command; End ends that one process. Dismiss it if it is meant to compute: it, and the next process of its chain (same image under the same living script runner), stay unraised for a day. The card closes by itself once the process stops computing or is gone.",
            StraySweep.KilledKind => "The node ended a process of a session or job it started: one that outlived its ended owner in a landed flight, a node session's own process that kept computing after its row ended or while the session was idle, or a toolchain helper (vctip, the C# compiler server, an idle MSBuild node) that an ended job or session left. Nothing to do.",
            "plane-left" => "A flight's plane folder could not be deleted because a process holds it. The node tries again at its next start; delete it by hand if it stays.",
            FlightCommander.BranchKeptKind => "A landed flight's branch was not deleted. A card in For you names the commits it holds past the merge (unlanded work, so nothing is lost); a Handled line names another reason (a worktree, a live session). A card in For you also names the branches origin refused to delete, with git's text: the push is tried once and left until you press Try deleting again or Leave them. Nothing to do for the commits unless they are wanted.",
            "issue-left-open" => "A landed flight's issue is still open on GitHub. Close it by hand; its work is in the merged PR.",
            FlightCommander.FoldedKind => $"{what} was folded into another flight, whose planner now plans its points. Nothing to do.",
            FlightCommander.RoutedKind => "A new flight was made on another node because this one is in maintenance. Nothing to do.",
            FlightCommander.NeedsUnreadKind => $"{what} was made without all its needs: GitHub did not answer for the repo property pilot-needs, or a need did not parse, so it may fly on a node that lacks one. Nothing to do if it needs none of them.",
            FlightCommander.ConnectionWithdrawnKind => "A flight waited for a flight that was then withdrawn, so it took over that flight's own waits and flies once none is left. Nothing to do.",
            FlightCommander.ConnectionReleasedKind => "A flight that waited for another flight no longer does, because that flight landed. Nothing to do.",
            FlightArchiveSweep.SummaryKind => "One archive sweep finished: how many landed flights it archived and how many it held back, with the held ones counted by reason. Nothing to do.",
            FlightArchiveSweep.HeldKind => "A landed flight is old enough to archive but something holds it, named on the line (its plane folder, an open card). It is archived once that clears. Nothing to do.",
            LandedBranchSweep.SummaryKind => "One sweep of the branches of flights that landed before the node deleted them at landing: how many it deleted and how many it kept, counted by reason. Nothing to do.",
            FlightCommander.WaitFollowedKind => "A flight waited for a flight of this node that then moved to another node, so it now waits for it there and flies once that node says it landed. Nothing to do.",
            FlightCommander.MergedHoldKind => "A flight has been held for over 2 hours on a flight whose PR merged or whose issue closed on GitHub, and the hold stayed for five minutes after GitHub said so. The card names both flights and the way out, mcp__pilot__flight_disconnect <held> <waited-for>; it closes by itself once the hold lifts.",
            FlightCommander.DisconnectedKind => "A flight was disconnected from another flight it had been connected to. Nothing to do.",
            FlightCommander.ReceivedKind => $"{what} was handed over to this node, which made its plane. Nothing to do.",
            FlightCommander.AdoptedKind => $"This node adopted {what} from a node that had gone silent, and made its plane from the pushed branch. Nothing to do.",
            FlightCommander.AdoptAtRiskKind => $"{what} was adopted from a node that was down, so anything that node had not pushed is not here. Look at that node's plane when it is back and push what it holds; holding the flight here keeps it from flying on until then.",
            FlightCommander.AdoptCommentRefusedKind => $"{what} was adopted, but GitHub refused the comment that says so on its issue or PR. Say it there by hand if it matters; the detail holds the words.",
            LegCommander.FollowUpPrKind => $"The commits of {what} missed the merge of its earlier PR, so a new PR carries them. Nothing to do; it is reviewed as any PR and the flight lands when it merges.",
            FlightCommander.MergedUnderLegKind => $"GitHub merged the PR of {what} before the new leg's work could join it. The new leg's work goes to a new PR once the legs are done; nothing to do.",
            FailureInvestigations.CardKind => "A test the PR does not touch failed, which is a bug with a cause to find. It is filed as an issue of priority high and a flight investigates it; later occurrences are added to that issue. Nothing to do unless you want to change its priority.",
            FailureAlerts.AlertKind => "A failure in a test its PRs do not touch came again, so the tower is on alert: its investigation looks for the cause, and every flight the failure hit is held, with no fresh worker, re-queue or rerun, until that investigation lands or is withdrawn (a failure that comes again after that gets a new one). Nothing to do unless the investigation needs help.",
            FailureAlerts.RetriedKind => "A failure in a test the PR does not touch was retried once (the PR queued again, or its failed jobs run again) so it is not blocked, while its investigation looks for the cause. Nothing to do; if it fails the same way again the tower goes on alert.",
            FailureAlerts.ReleasedKind => $"The investigation of a failure is over (it landed, was withdrawn or had its issue closed), so {what} is released from its hold and what it was held from is done again: queued, its checks run, or its leg check run. Nothing to do.",
            Investigator.AllowanceKind => "The person allowed more investigator runs for one local day. It lapses at that day's midnight and the setting is unchanged; nothing to do.",
            Investigator.StartKind => "An investigator (Opus) started on a subject. Its one outcome follows as a line of its own; nothing to do.",
            Investigator.JoinKind => "A further trigger on a subject joined the investigator already running on it. Nothing to do.",
            "checks-rerun" => $"Failed checks of {what}'s PR were run again once before its leg is sent round. Nothing to do unless they fail again.",
            PrChecks.ClosedLanded => $"{what}'s PR was closed without a merge and its plane held nothing of its own, so the flight landed. Nothing to do.",
            PrChecks.ClosedWithWork => $"{what}'s PR was closed without a merge but its plane holds work of its own. Reopen the PR, or open a new one for that work, then land the flight.",
            PrChecks.QueueRunsCancelled => "GitHub's merge queue dropped or rebuilt some groups and deleted their branches, but their merge-group runs kept their place, each holding or waiting for a runner the live groups need. The node cancelled those runs, whose result could never be used. Nothing to do.",
            PrChecks.QueueDropped => $"GitHub took the PR of {what} out of the merge queue. The card's choice queues it again once the cause is dealt with.",
            PrChecks.QueueTimeoutRequeuedKind => $"GitHub's merge queue dropped the PR of {what} for its check timeout, with no check failed, and the node queued it again once. Nothing to do; a second timeout at the same head rings you.",
            PrChecks.MergeDropped => $"The merge of {what} did not go through. Merge it again once the cause is dealt with.",
            PrChecks.NodeMergeRefused => $"The node tried to merge {what}'s PR and the refusal is yours to clear (or GitHub did not answer in three tries, a minute and four minutes apart). The card says why, what the node tried and the one thing to do; a merge again only helps once that is done.",
            CardKinds.NodeRan => "The node ran a command for an assistant session. Nothing to do; the card is the record.",
            CardKinds.RepeatTask => "The same card or failure came a second time. The node opened this task so the cause is found, not the answer pressed again; the watchtower was told. Nothing to do.",
            Investigator.HandledKind => "An investigator decided what its subject needed (an issue and a flight, an action, or a ring) and the node recorded it with the why. Nothing to do; the card is the record.",
            Investigator.RingKind => $"An investigator looked into {what} and could not settle it without you. The title is the one thing it needs you to do, and opens the PR it names; the detail says what it tried.",
            Investigator.BoundKind => "The node started as many investigators today as the bound allows, so this one was not started. Its button allows twice as many for the rest of that local day only; the card closes when the day turns. mcp__pilot__settings (autopilot-investigations <n>) raises the bound for good.",
            CardKinds.PersonsWord => "The watchtower answered or dismissed a card, or marked a failed leg done, at the person's word in its chat. Nothing to do; the card is the record.",
            Watchtower.RaisedKind => "A card raised for the person by the watchtower or a session. Read its detail and dismiss it once dealt with.",
            StaleCards.HandledKind => "The node read the fact itself and closed a card the summary proposed as resolved. Nothing to do.",
            PrRecheck.UnsaidKind => "A recheck of a PR did nothing, and GitHub refused the comment that would have said so. The card says at which head, why and what would move it on.",
            PrRecheck.HandledKind => "The node rechecked a PR whose label asked for it. Nothing to do; the title says what it found.",
            PrRecheck.FailedKind => "The recheck of a PR could not run, and its label stays. Take the label off and put it back to try again.",
            OpenPrReviews.StartedKind => "The node started the review of an open PR's head by itself, because its repo's pilot-review is open-prs. Nothing to do; its verdict comes as a card.",
            OpenPrReviews.FailedKind => "The review of an open PR's head could not start. The node tries each head once: a push to the PR, or the review started by hand, tries again.",
            OpenPrReviews.WaitsKind => "The start gate holds the review of an open PR. The node starts it by itself once the hold lifts; there is nothing to press.",
            PrRecheck.ConflictKind => "A PR conflicts with its base and it is not pilot's branch to update. Bring it up to date with its base and push; the node looks again.",
            PrReviews.ReadyKind => "pilot reviewed a PR and has its verdict. Read it in the detail; the choices on the card act on it.",
            PrReviews.StartedKind => "A reviewer was started on a PR. Nothing to do; its verdict comes as a card.",
            PrReviews.LeftKind => "A review's worktree could not be removed yet because a process holds it. The node removes it once it is let go.",
            PrReviews.RestartedKind => "A review whose reviewer was lost in a node restart was started afresh. Nothing to do.",
            PrReviews.LostKind => "A review was lost in a node restart and starting it again failed. Start the review afresh from the card.",
            PrReviews.PostedKind => "pilot posted its review on the PR. Nothing to do.",
            PrReviews.QueuedKind => "A PR reviewed clean with green checks was queued for merging. Nothing to do; the queue merges it.",
            PrReviews.MergeKind => "A PR is reviewed and green but the node does not merge it by itself. Merge it when you are ready.",
            PrReviews.QueueRefusedKind => "GitHub refused to queue a reviewed PR. Merge it once more after dealing with what the title says.",
            PrReviews.WaitKind => "A reviewed PR that passed has waited six hours or more at the same head for something GitHub has not given: a push that takes its base in, or a required check that does not report. Do what the detail says; the node queues it once GitHub takes it. When the node's conflict fixer ended without a push, the card says so at once, and Fix it starts another fixer on the conflict.",
            PrReviews.HeadCarriedKind => "The head of a passed PR moved with nothing but its base taken in, so the node carried the pass to the new head. Nothing to do.",
            PrReviews.DesignKind => "The review of a PR asks a question of design that the criteria do not settle: no option reaches them, or two do and differ (the detail says which criterion each option misses). It rings only after two reviews: the first, then a second read of the question by a fresh reviewer (when the second read cannot start, the detail says so and why). The detail gives what each review said the options miss. It is the author's to decide. No fixer started; an option (A, B, C) or an answer in your own words posts the answer on the PR and starts it.",
            PrReviews.DesignSettledKind => "A review's design question stopped ringing because its PR merged or closed, a follow-up flight landed, it was answered (an answer starts the fixer or sends the flight round, and the notice says which), the node decided it from the one option that reaches the criteria, or a later review no longer asks it. Nothing to do.",
            PrReviews.FixStartedKind => "A fixer was started on a PR's branch to make the changes its review asked for. Nothing to do.",
            PrReviews.FixOfferKind => "A review asked for changes on someone else's PR. Fix it starts a session on the PR's branch that makes them.",
            PrReviews.FixFailedKind => "The fixer for a PR could not start, or its push could not be reviewed. The card's choice starts it again.",
            PrReviews.FixCappedKind => $"The fix rounds of a PR stopped converging, so the node holds its fix loop and starts no more fixers. The title names the reason, one of four: a blocking settled point came back, a blocking point is still open after {ReviewConvergence.StuckFixRounds} fix rounds, a fix round touched none of the files its findings name, or the {ReviewConvergence.RunawayRounds}-round guard was reached. The detail lists every point in three groups: addressed (with where), left with a reason, not addressed. Allow one more fix round starts exactly one more fixer; what is left is yours to decide.",
            LegCommander.LaidKind => $"{what}'s branch merged cleanly with its base but would not rebase onto it, so the node laid it on the base as one commit. Its review carries over; nothing to do.",
            LegCommander.ShapedKind => $"{what}'s branch held a merge or did not replay as it was, and its base merges by rebase, so the node rebased it onto the base and pushed it. Its review carries over; nothing to do.",
            LegCommander.RebaseOnlyKind => $"{what}'s PR merges but cannot be rebased, and its base merges by rebase. A leg is flying, so the node pushed nothing; it lands squashed or laid as one commit, and is reshaped once the leg ends. Nothing to do.",
            LegCommander.LayFailedKind => $"The node could not lay {what} on its base as one commit, and the merge queue needs that. The detail says why; fix it by hand, then dismiss this.",
            LegCommander.DropUnexplainedKind => $"The merge queue dropped the PR of {what} or would not take its laid head, and the node found no cause. It is not queued again at this head; push a changed head or look at the PR page.",
            PrReviews.NoFixerKind => "A review asks for changes or puts a question, and the node starts no fixer on that PR. The detail says why; what is left is yours to decide.",
            PrReviews.WaitingKind => "A review or fixer of a PR waits for a free slot under the node's admission rules. The node starts it by itself; nothing to do unless the start did not go.",
            PrReviews.FixerWorkHeldKind => "A fixer left work in its worktree that the PR does not have and the node could not push it. The PR is not queued or merged; Keep as a patch writes the work to a patch file and clears the folder; Hand to a new fixer (offered when a fixer may start) does that and starts a fixer whose brief names the patch; or see to the folder by hand.",
            PrReviews.FixerWorkPatchedKind => "A person kept a fixer's left work as a patch file in the data folder and the fix worktree was cleared. The detail names the patch and its base commit; nothing to do.",
            PrReviews.PushedUnreviewedKind => "A fixer pushed to a PR but the review of that push could not start. The push stands; Start the review of the fixer's push runs it.",
            AdmissionGate.CycleKind => "Two flights each waited on the other under the admission rules, so the node admitted one to break the wait. Nothing to do.",
            LegCommander.SpendAlertKind => "A leg has spent a large share of the 7-day window before its next round. The round still starts; stop the flight by hand if it should not.",
            LegCommander.ConflictDecisionKind => $"The workers sent to merge {what}'s PR with its base, each stronger than the one before, all failed, and the last found that the two sides change the same behaviour in opposite ways. The detail names the files, both behaviours and what keeping each costs; each choice sends the leg round told which side to keep.",
            LegCommander.GoAroundCapKind => "A leg has gone around as many times as the cap allows, whatever the reasons, and the node and the watchtower send it round no more. One more round, or taking the leg as it stands, is for you to choose.",
            CiBudgets.CapKind => $"The CI of {what} makes no progress (the same runs red with the same failures), has been red too long, or runs from a workflow its own push made trigger, so the node pushes nothing more for it. You can allow it to continue (the count starts afresh), or have the controller take only the legs that pass, or split the flight; the last two are recorded for the controller. Dismissing the card does not lift the stop: pushes stay stopped until 'mcp__pilot__flight_ci-budget {(Verbs.FlightCodeOf(subject) ?? what)} {Verbs.CiContinue}' (or {Verbs.CiLandGreen}, {Verbs.CiSplit}).",
            CiBudgets.AnsweredKind => $"The owner answered the CI stop card of {what} with land what is green or split. It is recorded for the controller and pushes stay stopped; nothing to do.",
            LegCommander.ReviewNotesKind => $"The review of {what} passed with notes that do not block the merge. The node planned a review-notes leg to make them (its push ends the hold and a fresh review gates the merge); if it cannot, it rings you. Clearing the flight with the notes unmade is your word only.",
            LegCommander.ReviewNotesCapKind => $"The review of {what} passed with notes again after review-notes legs in a row (no clean pass between), each re-review raising new ones, so the node plans no more. Plan one by hand, or clear the hold with your word and land it with the notes not done.",
            LegCommander.NotesUnmadeKind => $"The review of {what} passed with notes that are not done, and no review-notes leg is on its way. The merge is refused until each note is done, needs no change, is pilot's to do, or is put off with a reason. Planning the review-notes leg, or your word with a reason, ends it.",
            DeferredRoutes.OwnerDecisionKind => $"The review of {what} deferred a point to you, because only you can decide it. The card asks the question; no issue is filed, which nobody would pick up. Answer it in the PR or the flight, then dismiss this.",
            LegCommander.HumanVerificationKind => $"The review of {what} noted checks only a person can make, and the node filed each as an issue in the repo's human-verification milestone. Check each by hand and close its issue; dismiss this once read.",
            LegCommander.HumanVerificationRefusedKind => $"GitHub refused some of {what}'s human checks, so they are not filed; the verdict stands. The detail names them; file them by hand.",
            LegCommander.HoldingClearedKind => "A flight on hold was cleared to land, by the watchtower or the person, or released by the node once every note had an end: its merge is no longer held, and the node merges it as for any passed review.",
            LegCommander.PrReadyRestoredKind => "A flight's review had passed but no merge card was open (the node restarted between the verdict and the card), so the node raised its PR-ready card again. Nothing to do.",
            LegCommander.HoldingTimeoutKind => $"{what} has been on hold for 30 minutes with nothing moving it (no leg flying or in line, no review running or queued): a review-notes leg was planned and never started, or nobody cleared the hold. Merging lands it at the reviewed head; waiting keeps it on hold and asks again later.",
            PrChecks.RestoreFailedKind => $"{what} passed its review with every leg done, but the node could not read its PR to raise the PR-ready card (gh failed) for the holding bound. It tries at every look and closes this card once it works. The PR can also be landed at the reviewed head without waiting.",
            LegCommander.ReviewLoopKind => $"The review of a flight stopped converging, so the node holds its loop. The title names the reason, one of four: a blocking settled point came back, a blocking point is still open after {ReviewConvergence.StuckFixRounds} fix rounds, a fix round touched none of the files its findings name, or the {ReviewConvergence.RunawayRounds}-round guard was reached. The detail lists every point in three groups: addressed (with where), left with a reason, not addressed. Pass with notes ends the loop; Allow one more round lets exactly one more start.",
            "review-start-retried" => "A flight changed while its reviewer was being started: either that start was dropped and the earlier review stays, to be started again by the next look, or a review-notes leg planned meanwhile was removed because the fresh review answers its notes. Nothing to do.",
            "review-kept" => "A flight's base was merged into its branch and its own diff is unchanged, so its passed review stands and no reviewer started. Nothing to do.",
            LegWatch.StraySession => "A live session that should not be running: one past its purpose (its leg is done or was redone, or its flight landed), or one the node did not start and no role claims. Stop it ends the session; the card closes by itself when the session ends. A role's current session never rings here.",
            LegWatch.PersonSession => "A live background session the node did not start and no role claims, whose transcript holds your own typed prompts (for example your session forked into the background). The node leaves it alone, because ending it would end your live work. Nothing to do; the card closes by itself when the session ends.",
            LegWatch.DuplicateWorkerEnded => "The node ended a second worker session of a leg that was redone; the leg's current worker was not touched. Nothing to do.",
            LegWatch.GroundedSessionsEnded => $"{what} is grounded, and its sessions had their grace to finish the edit they were on and commit it; the node ended them once it was over. Nothing to do; `mcp__pilot__flight_unground` starts afresh what was ended.",
            LegWatch.WorkerEnded => "The node or a person ended the worker of a leg that is still unfinished, so there is nobody to nudge. Starting a fresh worker takes the leg over from its branch.",
            LegWatch.WorkerEndedRestarted => "The node ended the worker of a flying leg by mistake and started a fresh one on the leg. Nothing to do.",
            LegWatch.DoneWorkerEnded => "The node ended the worker session of a leg that is done and was still live past its grace, so it no longer sits idle in the plane. Nothing to do.",
            PrReviews.PointsWaitingKind => "A PR passed its review with points left, and no fixer has been on them for more than a sweep. The title and detail say what holds them: a slot, a usage limit, the merge queue or a start that failed. Fix it starts a fixer. The card closes when a fixer starts, the head moves or the PR closes.",
            PrReviews.FixEndedKind => "A fixer ended without pushing. Fix it starts another fixer on the same findings (in the same worktree when it left work there); Push its commits, offered when that work has commits, pushes them as they are and reviews the new head. When git cannot read the kept worktree the card offers neither, only Review the PR again once the folder is sorted out.",
            PrReviews.FixFollowUpKind => "A PR merged while its fixer worked, so the fixer's commits went to a new branch and a follow-up PR, which is reviewed as any PR. Nothing to do.",
            PrReviews.FixFollowUpSettledKind => "A PR merged while its fixer worked, and the changes of the fixer's commits are already on the base or on the follow-up branch, so no follow-up PR was opened. Nothing to do.",
            PrReviews.FixQueuedKind => "A fixer ended on a PR that sits in the merge queue. GitHub takes no push to a queued PR, so nothing was pushed and the fixer was not resumed; its commits stay in its kept worktree and go to a follow-up PR once the PR lands. Nothing to do.",
            PrReviews.FixEndedOnPurposeKind => "A fixer of a PR said it ends its round on purpose, and why. The node ended it and starts no other fixer at this head by itself; a new head is reviewed as usual, and Fix it (or pilot review fix) still starts one. Nothing to do.",
            PrReviews.FixClaimedKind => "The head of a PR is, or was, claimed by the session fixing its findings itself. While claimed the node starts no fixer at that head; reviews, checks and the merge queue go on. Nothing to do.",
            PrReviews.FixerFinishedKind => "A fixer of a PR left nothing uncommitted or unpushed, and either its push was reviewed and approved or a review of that push is already running, so the node ended it. Nothing to do.",
            PrReviews.FixFollowUpFailedKind => "A PR merged while its fixer worked and the fixer's commits could not be pushed or opened as a follow-up PR. The detail names the commit and the local branch that holds it; push it by hand.",
            PrReviews.FixFollowUpConflictKind => "A PR merged while its fixer worked, and a test merge of the fixer's commits onto the base conflicts, so nothing was pushed and no follow-up PR was opened. The detail names the commits and the local branch that holds them; take what is still needed by hand.",
            PrReviews.FixHeadMovedKind => "Someone else pushed or rebuilt a PR's branch while its fixer worked, so the fixer was stopped and the node reviews the new head first. Its work past the old head is saved as a patch, the worktree removed, and the next fixer told of the patch. Only when no patch could be saved is the worktree kept, to bring up by hand (git fetch origin, then git merge origin/<branch> in it). A fixer whose own commits did not reach the new head gives its fix round back; one whose commits did keeps it.",
            PrReviews.QueueDroppedKind => "GitHub's merge queue took out unmerged a reviewed PR the node had queued for its verdict: a conflict, or a merge-group failure the node did not queue again (the same failure after one retry, or one it could not tell). The title says why. Queue it again once that is dealt with, or leave it unqueued.",
            ClosedIssueHold.Kind => "A flight's issue was closed on GitHub by another PR or by hand, not by the flight's own PR, so the node holds the flight at its next step and starts nothing for it. Withdraw it when it has done no work, or keep it flying if the issue was closed by mistake or the flight has work of its own; it is not held again for the same closing, and a reopened issue lifts the hold.",
            PrReviews.ClosedIssueKind => "An open PR the node holds a review of closes only issues that are closed already. Close the PR closes it with a comment naming them; Keep it open leaves it, and it is not flagged again for those issues. No fixer starts on it meanwhile.",
            PrReviews.FixAuthorHoldsKind => "No fixer started on a PR because its authoring session works in the worktree that holds its branch and answers the review itself. The detail names the session.",
            PrReviews.FixLeftKind =>"A fixer's worktree is still held by a process. The node tries again.",
            Compactor.Kind => "The node compacted a session's context, or could not and tries again. Nothing to do.",
            Compactor.StuckKind => "The watchtower still reads past its share of its window after a compaction and an attempt at a fresh one, so the node leaves it alone until it reads under it. Restart starts a fresh one by hand.",
            Compactor.RefusedKind => "Compactions of several sessions were refused for one reason, many times in a row, so none goes through and sessions fill up until it is fixed. Read the reason; the card closes by itself when a compaction goes through.",
            Digest.Kind => "What landed, what was handled and what is parked since the last digest. Read it and dismiss it.",
            StaleWatch.ActedKind => $"{what} has waited a long time, so the node acted on it (told its worker of an ended job, nudged it, or raised its priority). Nothing to do.",
            NodeUpdater.Kind when subject.StartsWith(UpdateRollback.SubjectPrefix, StringComparison.Ordinal) => "A new pilot did not start twice, so the node put the last release back and runs on it. The title says why; the new version is not installed again until a newer one is out or pilot update node install is run.",
            NodeUpdater.Kind => "A new pilot is out, or an update was installed or failed. The card's choice installs it; otherwise nothing to do.",
            CardKinds.PairAsked => "Another machine asks to be paired with this one. When you started that there, open this and type the code that its screen shows. If you did not, refuse it.",
            CardKinds.PairReply => "The code of the other machine was right. Type the one in the title there, and the two are paired.",
            CardKinds.PairCode => "This machine asked another to be paired. Type the code in the title over there, then open this and type the one that the other machine shows.",
            CardKinds.RemoteAsk => "One of your devices asks over a remote connection for something that is yours to say. When you asked for it there just now, allow it. If you did not, block the device.",
            CardKinds.PairAgain => "This machine and another one worked together by a token of an older pilot, and no node takes one any more. If you still want that, pair the two; the card says how.",
            CardKinds.PairTurnedAway => "A machine asked to be paired while another ask waited here. Refuse that one when it is not yours, or start the pairing on this machine.",
            NodeLifecycleLog.DownKind => "The node ended with nothing logged (it was killed from outside, or its console or job closed) and was down for the minutes in the title. The card names the last line it logged. Nothing to do unless it repeats.",
            NodeLifecycleLog.MachineRestartKind => $"The machine restarted and the previous node ended with it. The card gives the machine's time down and the node's wait after the boot. A wait past {(int)UncleanEnd.LogonWait.TotalMinutes} minutes means the node starts only at logon and nobody signed in; the card names the options. Nothing to do for a short wait.",
            NodeLifecycleLog.JobKind => "The node was started inside a job object that ends it when the job closes, so whatever owns that job ending takes the node down. Start it from the GUI's autostart or a task instead.",
            NodeLifecycleLog.RestartLoopKind => "The node died three times within five minutes, and the watchdog waited before it started it again. The card says how often and with which exit code; the node's log and the crash dumps say why. Nothing to do unless it repeats.",
            CardKinds.FleetChanged => "A machine came into the fleet or was taken out of it, as a person said on one of its machines. Nothing to do.",
            CardKinds.MachineWorkEnded => "A machine that may not command this one any more had jobs or schedules here, and they ended with that. Start again what you still want.",
            CardKinds.FleetUnheard => "You took a machine out of the fleet, and not all of the others could be told yet. Each is told as soon as it answers.",
            "restart" => "The node restarted at someone's word. Nothing to do.",
            NodeRestarter.FailedKind => "A restart waited for the commands that were running, and then the new node did not start, so this one runs on. The card's choice tries again.",
            "peer-away" => "A peer node has been silent for longer than stale-unreachable-hours, so every read, admission, the PR stream and a recheck skip it without asking. A probe asks it every 10 minutes. Nothing to do.",
            "peer-back" => "A peer node that was away answered the probe and is a peer again. Nothing to do.",
            NodeState.StoreCardKind when subject.StartsWith(StoreRecovery.SubjectPrefix, StringComparison.Ordinal) => "The node's store could not be read, so it was set aside and the node started from a backup, or from nothing. The title says what was lost; the unreadable files are kept whole in the folder the card names.",
            RepoWatch.FailingCardKind => "The node's repo watch has failed the same way three reads in a row, so what it shows of the repos is old. The card says what is not read and why, and closes itself on the next good read.",
            NodeState.StoreCardKind => "The node's store could not write its snapshot. Every change is still journaled, so a restart loses nothing; fix the folder or the disk.",
            Pilot.Node.Sessions.SessionMessenger.StopUnconfirmedKind => "A session was told to stop and its process may still run. The card's choice ends it again; the title says which session.",
            UsageReader.HighKind => "The 5-hour usage window is nearly spent. Workers stop when it runs out and the node resumes them after the reset; nothing to do.",
            StartGate.WeekKind => "The 7-day usage window is largely spent. Pause flights by hand if the week should last; nothing is stopped by itself.",
            RemovalQueueStart.Kind => "Folders of landed flights or closed reviews are still held open by Windows. The node removes them once they are let go; close whatever holds them.",
            JobRunner.IdleKind => "A job holds the machine's slot but uses almost no CPU. Cancel it if it is only waiting; its owner can wait with pilot leg wait.",
            JobRunner.PausedKind => "A job has been paused for over 12 hours. Resume it, or cancel it if it is no longer wanted.",
            JobRunner.LongJobKind => "A job has held the machine's slot for over 20 minutes while a job it holds back has waited over 20 minutes. The card's choice cancels it; leave it if the run is worth the wait.",
            CardKinds.ScriptRefused => "A script a session handed the node was refused by the script review and nothing ran. The card names the line and the reason; the session fixes the script or adds an evidence comment.",
            CardKinds.ScriptUnreviewed => "The script review could not be made (no claude, or no readable answer in the time a review has), so the script did not run. The card says why; it runs once a review can be made.",
            BenchRun.CardKind => "A benchmark ended and its tables are on the card, per ref. Read them, then dismiss it; nothing is waiting on you.",
            BenchRun.LeftBehindKind => "A benchmark ended but git could not remove some of its worktrees, each named on the card with why. Held ones are in the node's removal queue, which tries again at its next start. Nothing to do.",
            JobRunner.BenchBusyKind => "A queued benchmark has waited over half an hour behind a busy CPU or a running kept job. The card names what holds it, how long kept jobs may run and which jobs started ahead; it rings again after half an hour if more have. The benchmark starts once the hold ends. Cancel it only if it should not wait.",
            JobRunner.KeptEndedKind => "A kept job ended and nobody follows it. pilot job <id> follow takes it over and says how it ended; the card closes when someone does.",
            JobRunner.UntoldKind => "A job ended but its owner's session refused to be told. Tell the owner yourself.",
            JobRunner.UnansweredKind => "A job's owner was told twice how it ended and sat idle both times. Look at its session; it may have lost the message.",
            LockWait.QueuedKind => "A command that waited for a lock has run or was refused. Nothing to do; the title says which.",
            PackageWatch.LateKind => "A package a leg waits for is late on nuget.org. The card's choice says what to do about it.",
            PilotMd.TooLongKind => "A repo's PILOT.md is over the line limit and was not quoted into briefs. Shorten it to its rules.",
            Watchtower.Down => "The watchtower could not be started. The card says why and what to do; the node tries again by itself.",
            Watchtower.RefusedKind => "Claude Code refused a pilot command the watchtower ran, so what it was for has not happened. Press Run to run it as yourself, or run the command from a terminal and press Done another way: the node checks the effect is there, closes the card and tells the watchtower. A command whose effect the node cannot see has no Done button: dismiss the card once it is done.",
            CardKinds.WatchtowerToolsMissing when title == Watchtower.ServerFailedTitle => "The watchtower has none of pilot's tools because pilot's MCP server did not connect to its session, so it cannot press a card. Check that the node is up and that pilot's MCP server starts (pilot-node setup shows the mcp check), or press those cards yourself. The card closes once a start lists every tool.",
            CardKinds.WatchtowerToolsMissing => "The watchtower lacks a tool its rules tell it to use, so it cannot press what that tool presses. The card's detail names the cause (usually a deny rule in your Claude Code settings) and the way out: remove it so the watchtower can press, or keep it and press those cards yourself. The card closes once a start lists every tool.",
            Watchtower.Stopped => "The watchtower was stopped by the API or hit the usage limit. The node resumes it after the reset, or the card offers a fresh one.",
            "watchtower-resumed" => "The watchtower resumed after its usage limit reset. Nothing to do.",
            Watchtower.Started => "The node started a fresh watchtower. Nothing to do.",
            "watchtower-duplicate" => "A second live watchtower was stopped so that only one runs. Nothing to do.",
            "watchtower-parked" => "The watchtower was stopped because no flight was in the air and no UI was connected. A flight or a UI connecting resumes it or starts a fresh one; nothing to do.",
            Watchtower.Waits => "The watchtower waits to start until the usage window resets. The node starts it then.",
            CardKinds.WatchtowerChurning => "The watchtower keeps ending soon after it starts. The card says how often; it closes itself when it calms down.",
            CardKinds.IdeaConflict => "Your edit of an idea contradicts what GitHub holds now. Keep the merge, yours or GitHub's; nothing is written until you choose.",
            CardKinds.IdeaPictures => "An idea's words are on GitHub, but not every picture in it. Upload again sends the ones that are missing; this node shows them meanwhile.",
            CardKinds.IdeaRepo => "A new idea fits more than one repo equally. Choose the repo to file it in; nothing is filed until you do.",
            CardKinds.SessionWaiting =>"A session waits on you for an answer. Open it and reply; it closes by itself once the session moves on.",
            Watchtower.AskKind => "The watchtower waits on you for leave to run a tool, or for the answer to a question. The buttons answer it, as the chat's panel does; it closes once answered.",
            CardKinds.SessionAsk => "A session is held at a permission prompt or a question. The buttons answer it, and dismissing the card denies it; the card closes when the ask ends.",
            CardKinds.AssistantAsk => "An assistant asks to run a command only you may run. Allow runs it as you; Deny refuses it.",
            _ => Fallback(title, choices),
        };
    }

    /// <summary>
    /// The sentence of a landing refused after its PR merged: the refusal's own reason (<paramref name="why"/>, the plane's folder
    /// said as "its plane", cut to fit the panel's 240 characters), not "the title says why". The choice is Land it, not repeated here.
    /// </summary>
    public static string NotLanded(string code, int number, string why, string worktree)
    {
        // The summary already says the PR merged, so the refusal's own "TIA1 merged at 1a2b3c4d, but" opening is left out.
        var reason = LegCommander.OneLine(MergedOpening().Replace(why.Replace(worktree, "its plane", StringComparison.OrdinalIgnoreCase), ""));
        return $"The PR #{number} of {code} merged on GitHub, but the flight did not land: {reason}. Its branch is in the base; the flight lands once that is dealt with.";
    }

    /// <summary>
    /// The sentence of a merged flight whose own commits missed the merge: which one (the first by subject), and that a PR with them
    /// lands the flight. Never main's commits or merges of main, which are not the flight's work.
    /// </summary>
    public static string LeftOut(string code, int number, IReadOnlyList<string> commits)
    {
        var first = commits.Count > 0 ? commits[0] : "";
        var more = commits.Count > 1 ? $" and {commits.Count - 1} more" : "";
        var text = $"PR #{number} merged without {code}'s last work: {first}{more}. A PR with {(commits.Count == 1 ? "it" : "them")} brings it in, and the flight lands when that merges.";
        return text.Length <= 240 ? text : text[..237] + "...";
    }

    /// <summary>
    /// The sentence of a review that passed with notes that do not block: what they are (how many, and the first in its own words)
    /// and that nothing is asked of the person. No word of how the node sends a leg round.
    /// </summary>
    public static string ReviewNotes(string code, IReadOnlyList<string> notes, string? fixerLeg = null)
    {
        var first = notes.Select(n => n.Trim().TrimStart('-', '*', ' ')).FirstOrDefault(n => n.Length > 0) ?? "";
        first = first.ReplaceLineEndings(" ");
        first = first.Length > 40 ? first[..37].TrimEnd() + "..." : first;
        var example = first.Length > 0 ? $", for example: {first}" : "";
        var head = $"The review of {code} passed with {notes.Count} small {(notes.Count == 1 ? "note" : "notes")} that {(notes.Count == 1 ? "does" : "do")} not block the merge{example}.";
        return fixerLeg is not null
            ? $"{head} The fixer leg {fixerLeg} took them; nothing for you to do."
            : $"{head} A review-notes leg makes them; only the owner's word clears the flight with them unmade.";
    }

    /// <summary>The sentence of the card that names the issues filed for a flight's human checks: what they are and that the controller checks each by hand and closes it.</summary>
    public static string HumanVerification(string code, int count) =>
        $"The review of {code} noted {count} {(count == 1 ? "check" : "checks")} only a person can make, filed as {(count == 1 ? "an issue" : "issues")} in the repo's human-verification milestone. Check each by hand and close its issue; dismiss this once read.";

    /// <summary>The sentence of the card for human checks GitHub refused to take: the verdict stands and the rest is by hand.</summary>
    public static string HumanVerificationRefused(string code, int count) =>
        $"GitHub refused {count} of {code}'s human {(count == 1 ? "check" : "checks")}, so {(count == 1 ? "it is" : "they are")} not filed; the review's verdict stands. The detail names {(count == 1 ? "it" : "them")}; file {(count == 1 ? "it" : "them")} by hand.";

    private static string Fallback(string title, IReadOnlyList<CardChoice> choices)
    {
        var line = title.Trim().TrimEnd('.', ':', ';');
        var labels = choices.Select(c => c.Label).Where(l => l.Length > 0).ToArray();
        var choose = labels.Length == 0 ? "Dismiss it once read" : $"Choose {string.Join(" or ", labels)}, or dismiss it";
        return $"{line}. {choose}.";
    }

    /// <summary>The thing a subject names, as a person says it: <c>PIL355/card-summary</c> for <c>flight/PIL355/card-summary</c>.</summary>
    private static string Name(string subject)
    {
        var parts = subject.Split('/');
        return parts.Length >= 2 && parts[0] == "flight" ? string.Join('/', parts.Skip(1)) : subject;
    }

    [GeneratedRegex(@"^\S+ merged at [0-9a-f]+, but ", RegexOptions.IgnoreCase)]
    private static partial Regex MergedOpening();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}|\b\d{1,2}:\d{2}:\d{2}\b|^\s+at\s+\S+|\b[A-Za-z]:\\|(?:/[\w.-]+){3,}|\\[\w.-]+\\[\w.-]+", RegexOptions.Multiline)]
    private static partial Regex LooksLikeLog();
}
