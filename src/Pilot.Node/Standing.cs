using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Updates;

namespace Pilot.Node;

/// <summary>Who a command is from, as the node sorts them (#208).</summary>
public enum StandingKind
{
    /// <summary>The person: a GUI click, or the <c>pilot</c> CLI run by a human, which the node sees by the process where it matters (<see cref="CallerChain"/>). May do everything.</summary>
    Person,

    /// <summary>
    /// An assistant: a Claude session the person talks to (a terminal session, the GUI chat), known by its command being agent-run
    /// and from no session the node keeps for a flight. May do everything asked in words; your-only things run at once with a Handled line (see Autopilot).
    /// </summary>
    Assistant,

    /// <summary>The lookout: the watchtower on its own. Watches, rings, nudges and answers; nothing your-only.</summary>
    Lookout,

    /// <summary>A flight's session (planner, worker, validator, reviewer), or a PR review's: its own flight's legs, checks, artifacts and reviews, nothing outside it.</summary>
    FlightSession,

    /// <summary>
    /// An investigator (PIL1285): autopilot's short Opus run on one subject. It runs the lookout's goal verbs on evidence, raises
    /// Handled and For-you lines, and reports its one outcome (<see cref="Verbs.Investigated"/>); never a your-only verb, an override or an ask's answer.
    /// </summary>
    Investigator,

    /// <summary>
    /// The person at another machine, or that one's node, under a grant: as before the standings, and never the settings, setup or grants of this machine
    /// (<see cref="Standing.IsForThisMachineOnly"/>). It may send <see cref="Verbs.FlightChanges"/>, which only reads the files of this node's own flight's plane (the overlap check of
    /// its planners). An assistant there is an <see cref="Assistant"/> here.
    /// </summary>
    Grant,
}

/// <summary>
/// Who sends a command: the one place the node classifies a sender, from <see cref="CommandRequest.Who"/>, the
/// <see cref="CommandRequest.Agent"/> flag (as the command says it, or as <see cref="CallerChain"/> saw it), the session rows and the flights' own workers, validators and reviewers. A
/// command of the node's own (<see cref="IsNodesOwn"/>: <c>Who = "node"</c>, no agent mark, no grant) is the person's,
/// since the node acts for the person, and is recognised before any leg, review or session row is read, whatever a row
/// says. A command from no known session that an agent ran is an assistant's; any other is the person's.
/// </summary>
/// <param name="Flight">The flight a <see cref="StandingKind.FlightSession"/> flies; null for any other standing, and for a session of a PR's review or of a design.</param>
/// <param name="Pr">The PR (as a <c>pr/</c> target) a PR review's reviewer reviews or its fixer fixes; null otherwise.</param>
/// <param name="Design">The design (as a <c>design/</c> target) a designer makes; null otherwise.</param>
public sealed record Standing(StandingKind Kind, string? Flight = null, string? Pr = null, string? Design = null)
{
    /// <summary>Whether it is the fixer of <see cref="Pr"/>, which pushes its fix and ends it.</summary>
    public bool Fixes { get; init; }

    public static readonly Standing Person = new(StandingKind.Person);

    /// <summary>
    /// The verbs that are the person's alone: merge and land, the node's settings and setup (a repo's setup too: it changes this machine's Claude settings), a grant's answer and
    /// revocation, an owner's hold on a flight and its release, an update, a restart of the node, and a watchtower's start or restart. (<c>connect</c> is a flight's dependency, so not here; a card's
    /// dismissal is: see <see cref="YourOnly"/>.)
    /// </summary>
    public static readonly IReadOnlySet<string> YourOnlyVerbs = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.Merge, Verbs.RerunChecks, Verbs.Ground, Verbs.Unground, Verbs.MoveFlight, Verbs.AdoptFlight, Verbs.Land, Verbs.Set, Verbs.Setup, Verbs.SetupRepo, Verbs.AnswerGrant, Verbs.RevokeGrant, Verbs.RunAnyway, Verbs.Update, Verbs.RestartNode, Verbs.Reboot, Verbs.Maintenance, Verbs.LabelNode, Verbs.TaintNode, Verbs.LiftLimit, Verbs.AllowInvestigations, Verbs.RestartWatchtower, Verbs.StartWatchtower, Verbs.ChatNow, Verbs.WatchtowerModel, Verbs.SessionInterrupt, Verbs.EndStray, Verbs.EndPoller, Verbs.DoneChecked,
    };

    /// <summary>
    /// What only reads what the node holds, and is answered alike to everybody. With every other verb it makes a difference who sends it: it is kept from somebody, is taken otherwise from the person, or says who did it.
    /// </summary>
    private static readonly IReadOnlySet<string> AnybodysReads = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.CardShow, Verbs.Records, Verbs.Orders, Verbs.Schedules, Verbs.ReviewCost, Verbs.ArchivedFlights, Verbs.Designs, Verbs.DesignShow, Verbs.DesignFiles, Verbs.DesignRenders, Verbs.DesignChat,
    };

    /// <summary>
    /// Whether the node looks at who sends <paramref name="command"/> (<see cref="CallerChain"/>) before it takes them for the person. It does for every verb but <see cref="AnybodysReads"/> and <c>update --check</c>, and so for a new one
    /// until somebody puts it there; and for those too where they are about a flight or a PR, as a flight's session is kept to its own.
    /// </summary>
    public static bool AsksWhoSpeaks(CommandRequest command) =>
        !AnybodysReads.Contains(command.Verb) && !OnlyReads(command)
        || command.Target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal) || command.Target.StartsWith(Verbs.PrTargetPrefix, StringComparison.Ordinal);

    /// <summary>
    /// What this machine's person alone gives, whatever another machine was granted: who else may command it, its settings and its setup.
    /// </summary>
    private static readonly IReadOnlySet<string> ThisMachinesVerbs = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.AnswerGrant, Verbs.Pair, Verbs.RevokeGrant, Verbs.Set, Verbs.Setup, Verbs.SetupRepo,
    };

    /// <summary>
    /// Whether <paramref name="command"/> is taken from this machine only. Maintenance is not, which the Fleet row menu puts a node in or out of from anywhere; nor are label-node and taint-node (#255),
    /// so a person labels a peer from any machine under its grant.
    /// </summary>
    public static bool IsForThisMachineOnly(CommandRequest command) => ThisMachinesVerbs.Contains(command.Verb) && !NodeApp.MaintenanceSwitch(command);

    /// <summary>What another machine is told of such a command, sent by hand or pressed on a card in a window there: where its person gives it.</summary>
    public static string OnlyAt(string machine, string verb) => $"{verb} is for the person at {machine}: press it there, in pilot's window, or type it in a terminal there";

    /// <summary>
    /// What the lookout does as the person's assistant (see NodeCommands.RunAsync): a flight's merge,
    /// its landing, a rerun of its checks, a card's answer or dismissal, and a fixer on a PR whose review asked for changes, within
    /// the guards the node's own fixer keeps (PrReviews.FixAsync): no fourth round, no design question, and no first fixer on another
    /// author's PR, whose Fix it stays the person's. The node's settings, setup, grants and updates stay the person's.
    /// </summary>
    /// <remarks>
    /// <see cref="Verbs.FixPr"/> was the lookout's never: told overnight to get every PR with review findings fixed, the watchtower
    /// answered the Retry of #467's fixer that could not start (c2737) and was refused, and the PRs outside a flight waited on the
    /// person (DE1, 2026-10-29).
    /// </remarks>
    public static readonly IReadOnlySet<string> LookoutOnAutopilot = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.Merge, Verbs.Land, Verbs.RerunChecks, Verbs.Answer, Verbs.Dismiss, Verbs.FixPr,
    };

    /// <summary>
    /// What the lookout also does while autopilot is on (PIL1285, the standing goal): an issue and a flight made on its own account, more CI
    /// budget for a flight (bounded per day, see <see cref="NodeSettings.AutopilotCiGrantsKey"/>) and a go-around (its rerun of checks is in the list above, as ever). Each
    /// runs as the person's assistant would, needs a <c>--why</c> naming evidence, and leaves a Handled line. With autopilot off the lookout is
    /// refused them as ever; an override (PIL1229) and an ask card stay the person's either way.
    /// </summary>
    public static readonly IReadOnlySet<string> LookoutOnGoal = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.CreateIssue, Verbs.CreateFlight, Verbs.CiBudget, Verbs.GoAround,
    };

    /// <summary>
    /// What an investigator runs as the person's assistant would (PIL1285): an issue, a flight, a go-around and a rerun of checks (no CI budget: that answer is the person's or the watchtower's), each on a
    /// <c>--why</c> naming evidence and with a Handled line. Its raises (Handled and For-you lines) and its outcome need no such lift.
    /// </summary>
    public static readonly IReadOnlySet<string> InvestigatorActs = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.CreateIssue, Verbs.CreateFlight, Verbs.GoAround, Verbs.RerunChecks,
    };

    private static readonly System.Text.RegularExpressions.Regex EvidencePattern = new(
        @"(?<![\w])[jcr]\d{2,}\b|#\d+|\bruns?[ /]+\d{4,}|(?<![\w])(?=[0-9a-f]*\d)(?=[0-9a-f]*[a-f])[0-9a-f]{7,40}\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Whether <paramref name="why"/> names evidence: a job id (j962), a card id (c2737), a commit, a run or a PR or issue number (#1285).</summary>
    public static bool NamesEvidence(string? why) => why is { Length: > 0 } && EvidencePattern.IsMatch(why);

    /// <summary>
    /// What the lookout may not do beyond <see cref="YourOnlyVerbs"/>: a review's verdict or its posting to GitHub in the
    /// person's name, syncing the repos, an issue made in their name, and the answer to an overlap (fold retires a flight the
    /// way a landing does, separate restarts a planner on the person's answer).
    /// </summary>
    private static readonly IReadOnlySet<string> LookoutNever = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.Investigated, Verbs.Review, Verbs.PostReview, Verbs.FixPr, Verbs.PushFix, Verbs.EndFix, Verbs.ClaimPr, Verbs.UnclaimPr, Verbs.KeepFixPatch, Verbs.ClosePr, Verbs.KeepPr, Verbs.Ground, Verbs.Unground, Verbs.SyncRepos, Verbs.CreateIssue, Verbs.Fold, Verbs.Separate, Verbs.ConnectOverlap, Verbs.DesignReplan, Verbs.WithdrawFlight, Verbs.PlanIdea, Verbs.DropIdea, Verbs.EditIdea, Verbs.TidyIdea, Verbs.BreakUpIssue, Verbs.AcceptBreakUp, Verbs.ProposeMilestone, Verbs.SaveTidyIdea, Verbs.FoldIdea, Verbs.SetMilestone, Verbs.PinIssue, Verbs.MarkDesign, Verbs.DesignFromIdea, Verbs.DesignLink, Verbs.DesignUnlink, Verbs.DesignBuild, Verbs.DesignIssue, Verbs.SetPriority, Verbs.CheckReady, Verbs.SuggestMilestones, Verbs.AcceptMilestones, Verbs.DeclineMilestones,
    };

    /// <summary>
    /// What a flight's session may not do beyond <see cref="YourOnlyVerbs"/>: the person's answers to an overlap, a review
    /// posted in their name, and what reaches outside its flight whatever the target (an issue, a new flight, the repos' sync).
    /// </summary>
    private static readonly IReadOnlySet<string> FlightSessionNever = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.Investigated, Verbs.Order, Verbs.OrderDone, Verbs.Schedule, Verbs.ScheduleStop, Verbs.PostReview, Verbs.FixPr, Verbs.PushFix, Verbs.EndFix, Verbs.ClaimPr, Verbs.UnclaimPr, Verbs.KeepFixPatch, Verbs.ClosePr, Verbs.KeepPr, Verbs.Fold, Verbs.Separate, Verbs.ConnectOverlap, Verbs.DesignReplan, Verbs.CreateIssue, Verbs.CreateFlight, Verbs.WithdrawFlight, Verbs.SyncRepos, Verbs.PlanIdea, Verbs.DropIdea, Verbs.EditIdea, Verbs.TidyIdea, Verbs.BreakUpIssue, Verbs.AcceptBreakUp, Verbs.ProposeMilestone, Verbs.SaveTidyIdea, Verbs.FoldIdea, Verbs.SetMilestone, Verbs.PinIssue, Verbs.MarkDesign, Verbs.DesignFromIdea, Verbs.DesignLink, Verbs.DesignUnlink, Verbs.DesignBuild, Verbs.DesignIssue, Verbs.SetPriority, Verbs.CheckReady, Verbs.SuggestMilestones, Verbs.AcceptMilestones, Verbs.DeclineMilestones,
    };

    /// <summary>
    /// What a session gives by its name alone: the end of its leg and the steps it ticks, its flight's or PR's verdict, its answer to a leg's brief, its plan, the end of its fix, its investigation's outcome and
    /// its own state. From one that came in the name and was not seen to have it (<see cref="CommandRequest.NameNotSeen"/>) none of these is taken, and in the watchtower's name nothing at all.
    /// </summary>
    public static readonly IReadOnlySet<string> ByName = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.FinishLeg, Verbs.Check, Verbs.ValidateLeg, Verbs.Review, Verbs.PrVerdict, Verbs.Planned, Verbs.NothingToPlan, Verbs.EndFix, Verbs.Investigated, Verbs.ReportState,
    };

    /// <summary>Of <see cref="ByName"/>, what says how something was found: its first argument is that word, which a session writes as it is (<see cref="CallerChain"/> looks for it in what the session wrote).</summary>
    public static readonly IReadOnlySet<string> Verdicts = new HashSet<string>(StringComparer.Ordinal) { Verbs.FinishLeg, Verbs.ValidateLeg, Verbs.Review, Verbs.PrVerdict, Verbs.Investigated };

    /// <summary>What starts sessions, or tells them what to do from then on, in words of the sender's.</summary>
    private static readonly IReadOnlySet<string> Instructs = new HashSet<string>(StringComparer.Ordinal) { Verbs.CreateFlight, Verbs.Order, Verbs.Schedule };

    /// <summary>Of <see cref="YourOnlyVerbs"/>, what keeps a node running and lets nothing through that it would hold (the lift of a usage limit does): it runs for a caller that nobody was seen to start, too, as what is sent along with ssh is.</summary>
    private static readonly IReadOnlySet<string> Upkeep = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.Update, Verbs.RestartNode, Verbs.Reboot, Verbs.Maintenance, Verbs.LabelNode, Verbs.TaintNode, Verbs.RerunChecks, Verbs.Ground,
    };

    /// <summary>
    /// Whether <paramref name="command"/> decides something, beside the gates that it may overrule (<see cref="DecisionSources.IsOverride"/>): what is the person's alone, but for the <see cref="Upkeep"/>, and what tells sessions what
    /// to do. An assistant gives that itself: what it only runs does not (<see cref="CommandRequest.Through"/>), and where nobody was seen to send it the person is asked.
    /// </summary>
    public static bool Decides(CommandRequest command, NodeState state) =>
        Instructs.Contains(command.Verb) || YourOnly(command, state) && !Upkeep.Contains(command.Verb) && !NodeApp.MaintenanceSwitch(command);

    /// <summary>What a designer does beside the work on its own design: it has the node run the lines that its guard lets through (<see cref="Designs.DesignerGuard"/>), sees to those jobs, and says how it stands.</summary>
    private static readonly IReadOnlySet<string> DesignersOwn = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.Run, Verbs.FollowJob, Verbs.CancelJob, Verbs.PauseJob, Verbs.ResumeJob, Verbs.StopJob, Verbs.ReportState, Verbs.Raise, Verbs.Note,
    };

    /// <summary>
    /// Whether <paramref name="name"/> is a session's of this node: one it has a row for or has given its work to, running or not, or a name that says what its session is for. <paramref name="lookout"/> is the watchtower's.
    /// </summary>
    public static bool IsASessions(string name, NodeState state, string lookout) =>
        string.Equals(name, lookout, StringComparison.Ordinal) || SessionRoles.Resolve(name).Role != SessionRole.AdHoc || SessionRoles.IsInvestigatorName(name)
        || state.Sessions().Any(s => string.Equals(s.Name, name, StringComparison.Ordinal))
        || state.Legs().Any(l => string.Equals(l.Worker, name, StringComparison.Ordinal) || string.Equals(l.Validator, name, StringComparison.Ordinal))
        || state.Flights().Any(f => f.Review?.IsReviewer(name) == true)
        || state.PrReviews().Any(r => string.Equals(r.Reviewer, name, StringComparison.Ordinal) || string.Equals(r.Fixer, name, StringComparison.Ordinal));

    /// <summary>
    /// Whether the person gave <paramref name="command"/>: at their window or in a terminal, or by their own word to the watchtower that sends it. What a session
    /// sends by itself is not, nor is a step of the node's own, nor what came remotely (#774), as the device may be in other hands.
    /// </summary>
    public static bool IsThePersons(CommandRequest command) => command.PersonsWord is not null || command is { Agent: false, Autopilot: false, Remote: null } && command.Who != LegWatch.Who;

    /// <summary>The session that gives <paramref name="command"/> for this machine's person, as an audit log names it; null for the person's own.</summary>
    public static string? SessionOf(CommandRequest command) => IsThePersons(command) && !command.InClaude ? null : command.Who;

    /// <summary>Whether <paramref name="command"/> is one of the node's own steps: its name, from no agent and under no grant.</summary>
    public static bool IsNodesOwn(CommandRequest command) => command is { Who: LegWatch.Who, Agent: false, Grant: null };

    /// <summary>
    /// Sorts <paramref name="command"/>'s sender; <paramref name="lookout"/> is the watchtower's session name. The watchtower
    /// is the lookout on its own and an assistant while it acts on a message the person sent it (<paramref name="lookoutForPerson"/>,
    /// from <see cref="Flights.Watchtower.ActingForPerson"/>): their words in its chat are theirs to have done, as an assistant's are.
    /// </summary>
    public static Standing Of(CommandRequest command, NodeState state, string lookout, bool lookoutForPerson = false)
    {
        if (command.Grant is not null)
        {
            // An assistant on another machine is one here too, no session of this node's whatever its name says; its person at their window answers and decides as they do here.
            return new Standing(command.Agent ? StandingKind.Assistant : StandingKind.Grant);
        }
        if (IsNodesOwn(command))
        {
            return Person;
        }
        if (string.Equals(command.Who, lookout, StringComparison.Ordinal))
        {
            return new Standing(lookoutForPerson ? StandingKind.Assistant : StandingKind.Lookout);
        }
        var who = command.Who;
        // An investigator is known by its row's role, or before its first poll by its name (<machine>-investigate-<subject>).
        if (command.Agent && (state.Sessions().FirstOrDefault(s => string.Equals(s.Name, who, StringComparison.Ordinal)) is { } own
                ? own.Role == SessionRole.Investigator
                : SessionRoles.IsInvestigatorName(who)))
        {
            return new Standing(StandingKind.Investigator);
        }
        if (state.Legs().FirstOrDefault(l => string.Equals(l.Worker, who, StringComparison.Ordinal) || string.Equals(l.Validator, who, StringComparison.Ordinal)) is { } leg)
        {
            return new Standing(StandingKind.FlightSession, leg.Flight);
        }
        if (state.Flights().FirstOrDefault(f => f.Review is { } review && review.IsReviewer(who)) is { } reviewed)
        {
            return new Standing(StandingKind.FlightSession, reviewed.Code);
        }
        if (state.PrReviews().FirstOrDefault(r => string.Equals(r.Reviewer, who, StringComparison.Ordinal)) is { } prReview)
        {
            return new Standing(StandingKind.FlightSession, Pr: Verbs.PrTarget(prReview.Repo, prReview.Number));
        }
        // A closed PR's review leaves the state after a while; a reviewer resumed after that is still a PR's session, now of no PR.
        if (command.Agent && SessionRoles.IsPrReviewerName(who))
        {
            return new Standing(StandingKind.FlightSession);
        }
        // A PR's fixer is that PR's, and one whose review has gone on without it is no PR's.
        var fixes = state.PrReviews().FirstOrDefault(r => string.Equals(r.Fixer, who, StringComparison.Ordinal));
        if (fixes is not null || command.Agent && SessionRoles.IsFixerName(who))
        {
            return new Standing(StandingKind.FlightSession, Pr: fixes is null ? null : Verbs.PrTarget(fixes.Repo, fixes.Number)) { Fixes = true };
        }
        if (command.Agent && SessionRoles.DesignOf(who) is { } design)
        {
            return new Standing(StandingKind.FlightSession, Design: Verbs.DesignTarget(design));
        }
        // A planner has no row of its own on a flight, only its session: the rows carry the role and the flight.
        if (state.Sessions().FirstOrDefault(s => s.Role is SessionRole.Planner or SessionRole.Worker or SessionRole.Reviewer && s.Flight is not null && string.Equals(s.Name, who, StringComparison.Ordinal)) is { } session)
        {
            return new Standing(StandingKind.FlightSession, session.Flight);
        }
        // A session of a new flight is not polled yet, so no row: its name still says whose it is (<machine>-<flight>-plan, -review or -<leg>),
        // and one that names a flight is that flight's, not an assistant's.
        // A session the node has a row for is who its row says, not who its name reads as (pilot #517): a renamed watchtower is no flight's.
        var hasRow = state.Sessions().Any(s => string.Equals(s.Name, who, StringComparison.Ordinal));
        if (command.Agent && !hasRow && SessionRoles.Resolve(who, background: false) is { Role: SessionRole.Planner or SessionRole.Worker or SessionRole.Reviewer, Flight: { } named })
        {
            return new Standing(StandingKind.FlightSession, named);
        }
        return command.Agent ? new Standing(StandingKind.Assistant) : Person;
    }

    /// <summary>
    /// Whether <paramref name="command"/> is the person's alone: a <see cref="YourOnlyVerbs"/> verb, or the dismissal or the
    /// answer of an open card in the ring bin, which is the person's to close. (The answer to any other card is its chosen
    /// button's command, so is your-only exactly when that is.)
    /// </summary>
    public static bool YourOnly(CommandRequest command, NodeState state) =>
        YourOnlyVerbs.Contains(command.Verb) && !OnlyReads(command) || command.Verb is Verbs.Dismiss or Verbs.Answer && IsRing(command, state) || IsAsk(command, state);

    /// <summary>
    /// Whether <paramref name="command"/> only reads, though its verb is one of <see cref="YourOnlyVerbs"/>: <c>update --check</c> says
    /// whether a release is out and installs nothing (as the updater reads it, <c>check</c> anywhere in the arguments), so anyone may ask.
    /// </summary>
    private static bool OnlyReads(CommandRequest command) =>
        command.Verb == Verbs.Update && command.Args.Contains(UpdateArgs.Check);

    private static bool IsRing(CommandRequest command, NodeState state) =>
        CardOf(command, state) is { State: CardState.Open, Bin: CardBin.Ring };

    /// <summary>
    /// Whether <paramref name="command"/> answers (<c>answer</c>, either choice) or dismisses an assistant's open ask
    /// (<see cref="CardKinds.AssistantAsk"/>): the person's alone, as an assistant that could press
    /// its own Allow would have no ask at all.
    /// </summary>
    public static bool IsAsk(CommandRequest command, NodeState state) =>
        command.Verb is Verbs.Answer or Verbs.Dismiss && CardOf(command, state) is { State: CardState.Open, Kind: CardKinds.AssistantAsk };

    /// <summary>Whether <paramref name="command"/> answers or dismisses an open request of a remote device (<see cref="CardKinds.RemoteAsk"/>).</summary>
    public static bool IsRemoteAsk(CommandRequest command, NodeState state) =>
        command.Verb is Verbs.Answer or Verbs.Dismiss && CardOf(command, state) is { State: CardState.Open, Kind: CardKinds.RemoteAsk };

    /// <summary>
    /// Whether <paramref name="command"/> answers an open watchtower-refused card with its Run choice (PIL1353). Claude Code refused that very
    /// command for the watchtower, so running it is the person's: the watchtower, an assistant and a flight's session are refused it.
    /// </summary>
    public static bool IsRefusedRun(CommandRequest command, NodeState state)
    {
        if (command.Verb != Verbs.Answer || CardOf(command, state) is not { State: CardState.Open, Kind: Flights.Watchtower.RefusedKind } card)
        {
            return false;
        }
        var args = command.Args ?? [];
        var choice = NodeCommands.FindChoice(card, string.Join(' ', args).Trim()) ?? (args.Length > 1 ? NodeCommands.FindChoice(card, args[0].Trim()) : null);
        return choice is not null && choice.Label.StartsWith(Flights.Watchtower.RunLabelPrefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether <paramref name="command"/> is a Run anyway (#224): <see cref="Verbs.RunAnyway"/> itself, or the <c>answer</c> of an open script card with that choice. It overrules
    /// the script review, so it is the person's: the watchtower, an investigator and a flight's session are refused it and the card stays; an assistant's is a confirm card unless
    /// autopilot is on (NodeCommands.RunAsync).
    /// </summary>
    public static bool IsRunAnyway(CommandRequest command, NodeState state)
    {
        if (command.Verb == Verbs.RunAnyway)
        {
            return true;
        }
        if (command.Verb != Verbs.Answer || CardOf(command, state) is not { State: CardState.Open, Kind: CardKinds.ScriptRefused or CardKinds.ScriptUnreviewed } card)
        {
            return false;
        }
        var args = command.Args ?? [];
        var choice = NodeCommands.FindChoice(card, string.Join(' ', args).Trim()) ?? (args.Length > 1 ? NodeCommands.FindChoice(card, args[0].Trim()) : null);
        return choice?.Verb == Verbs.RunAnyway;
    }

    /// <summary>What a session is told when it sends <see cref="Verbs.AnswerAsk"/>, by the verb or by the ask's card.</summary>
    public const string AskIsThePersons = $"{Verbs.AnswerAsk} is the person's: the watchtower's permission prompts and questions are theirs to answer, from the chat or its card";

    /// <summary>What a session is told when it sends <see cref="Verbs.AnswerAsk"/> for a session.</summary>
    public const string SessionAskIsThePersons = $"{Verbs.AnswerAsk} is the person's: a session's permission prompts and questions are theirs to answer, and no session answers its own or another's";

    /// <summary>What a session is told when it answers, by its card, a question that a session asked in words.</summary>
    public const string WaitingAnswerIsThePersons = "a session's question is the person's to answer: the watchtower gives their words once they said them in its chat, quoted in --why, and no session answers its own or another's";

    /// <summary>What a session is told when it sends <see cref="Verbs.RevokeAllow"/>: the always-allow list is the person's, as the answers that grow it are.</summary>
    public const string AllowListIsThePersons = $"{Verbs.RevokeAllow} is the person's: the watchtower's always-allow rules are theirs to keep and to drop";

    /// <summary>
    /// Whether <paramref name="command"/> answers what the watchtower waits on: <see cref="Verbs.AnswerAsk"/> itself, or the
    /// <c>answer</c> of the ask's open card (<see cref="CardKinds.WatchtowerAsk"/>), whose button runs it.
    /// </summary>
    private static bool AnswersWatchtowerAsk(CommandRequest command, NodeState state) =>
        command.Verb == Verbs.AnswerAsk || command.Verb == Verbs.Answer && CardOf(command, state) is { State: CardState.Open, Kind: CardKinds.WatchtowerAsk };

    /// <summary>
    /// Whether <paramref name="command"/> answers or dismisses the card of a session's ask (#2243): a dismissal denies the
    /// ask, so it is as much an answer as a button. A closed card too, as one that ended by itself still takes a late answer.
    /// </summary>
    private static bool AnswersSessionAsk(CommandRequest command, NodeState state) =>
        command.Verb is Verbs.Answer or Verbs.Dismiss && CardOf(command, state) is { Kind: CardKinds.SessionAsk };

    /// <summary>Whether <paramref name="command"/> answers, on its open card, a question a session asked in words (#2243); the card's other choices (a fresh worker) and its dismissal answer nothing.</summary>
    private static bool AnswersInWords(CommandRequest command, NodeState state) =>
        command.Verb == Verbs.Answer && CardOf(command, state) is { State: CardState.Open } card
        && NodeCommands.ChoiceOf(card, command.Args ?? []) is { } choice && LegWatch.IsAnswerInWords(card, choice);

    /// <summary>
    /// Whether <paramref name="command"/> decides, by a card, what a session or the script review was not allowed by itself: what the watchtower or a session's ask or question waits on, a command that was refused to it, or a script to run
    /// anyway. It is the person's, and remotely it needs more than a press (<see cref="Remote.RemoteRules"/>).
    /// </summary>
    public static bool OverrulesOrAnswersForYou(CommandRequest command, NodeState state) =>
        AnswersWatchtowerAsk(command, state) || AnswersSessionAsk(command, state) || AnswersInWords(command, state) || IsRefusedRun(command, state) || IsRunAnyway(command, state);

    /// <summary>
    /// Whether <paramref name="command"/> dismisses an open card that its own sender raised with <see cref="Verbs.Raise"/> (pilot #2220): never an assistant's
    /// ask or a card the node raised, and never one that only came in the sender's name, or with the person's word. A name is used again by a later
    /// session, so the session id decides where both are known.
    /// </summary>
    public static bool TakesBack(CommandRequest command, NodeState state)
    {
        if (command is not { Verb: Verbs.Dismiss, IsItsOwn: true, Grant: null, PersonsWord: null }
            || CardOf(command, state) is not { State: CardState.Open, Kind: Flights.Watchtower.RaisedKind, RaisedBy: { } by }
            || !string.Equals(by.Name, command.Who, StringComparison.Ordinal))
        {
            return false;
        }
        var row = SessionPick.ByName(state.Sessions().Where(SessionPick.IsLive), command.Who);
        var sender = command.SessionId ?? row?.SessionId;
        return by.SessionId is null || sender is null || string.Equals(by.SessionId, sender, StringComparison.OrdinalIgnoreCase)
            // A session resumed or compacted goes on under a new id.
            || row?.EarlierSessionIds?.Contains(by.SessionId, StringComparer.OrdinalIgnoreCase) == true;
    }

    private static CardRow? CardOf(CommandRequest command, NodeState state) =>
        command.Target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal)
            ? state.FindCard(command.Target[Verbs.CardTargetPrefix.Length..])
            : null;

    /// <summary>Why this standing may not send <paramref name="command"/>; null when it may, as far as who it is goes.</summary>
    public string? Refusal(CommandRequest command, NodeState state)
    {
        var yourOnly = YourOnly(command, state);
        // The autopilot switch is the person's alone: whoever asks and however, only the person changes it.
        if (command.Verb == Verbs.Set && Kind != StandingKind.Person && command.Args is [{ } key, ..] && string.Equals(key.Trim(), NodeSettings.AutopilotKey, StringComparison.OrdinalIgnoreCase))
        {
            return "autopilot is the person's to change: set it from the GUI, or from a terminal you run yourself";
        }
        // Who may reach this machine from another network is the person's to say; whoever keeps somebody out does no harm.
        if (Kind != StandingKind.Person && Remote.RemoteSettings.LetsIn(command))
        {
            return "who may connect remotely is the person's to allow: on the Settings page, or in a terminal they run themselves";
        }
        // The key of the sign-in goes to the user's secrets and nowhere else. An assistant's command is kept with its words: in the session's transcript, and on the card or the line that says what was done.
        // Every value is looked at: an empty one is dropped before the setting is read, so the key can come after it.
        if (command.Verb == Verbs.Set && Kind != StandingKind.Person && command.Args is [{ } named, ..]
            && string.Equals(named.Trim(), NodeSettings.SignInKeyKey, StringComparison.OrdinalIgnoreCase) && command.Args.Skip(1).Any(v => v.Trim() is not ("" or "default")))
        {
            return "the key of the sign-in is the person's to enter: on the Settings page, or in a terminal they run themselves";
        }
        // The crash-dump setting asks Windows for administrator rights on this machine's screen: only the person's own press, from the page or a
        // terminal they run, may do that, whoever else asks and however (an assistant's setup would otherwise run with a Handled line).
        if (command.Verb == Verbs.Setup && Kind != StandingKind.Person && command.Args is [{ } setupKey, ..]
            && setupKey.Trim().ToLowerInvariant() is NodeSetup.CrashDumpsKey or NodeSetup.NoCrashDumpsKey)
        {
            return "installing or removing the crash dump setting asks Windows for administrator rights on this machine: it is the person's to press, on the Settings page or from a terminal you run yourself";
        }
        // A session takes back a card of its own (#2220), a ring too: it put it there, and nothing of anybody else's is closed.
        if (Kind is StandingKind.Investigator or StandingKind.FlightSession or StandingKind.Lookout && TakesBack(command, state))
        {
            return null;
        }
        switch (Kind)
        {
            // What the watchtower asks leave for is the person's to give: a session that could answer its own prompt would have none.
            // The person at another node's GUI is still the person: their click comes in under that node's grant, and was refused as
            // if a session had sent it (DE1's question answered from SE1's chat, 2026-11-12). A session there says that it is one.
            case not (StandingKind.Person or StandingKind.Grant) when AnswersSessionAsk(command, state):
                return SessionAskIsThePersons;
            case not (StandingKind.Person or StandingKind.Grant) when AnswersInWords(command, state):
                return WaitingAnswerIsThePersons;
            case not (StandingKind.Person or StandingKind.Grant) when AnswersWatchtowerAsk(command, state):
                return command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) ? SessionAskIsThePersons : AskIsThePersons;
            case not (StandingKind.Person or StandingKind.Grant) when command.Verb == Verbs.RevokeAllow:
                return AllowListIsThePersons;
            // The lookout may answer a ring card (a stall's Resume, Nudge or Go around): the chosen button's command is run again
            // under its own standing, so one that is the person's (Merge, Fold, Post) is refused there and the card stays open.
            // Dropping an overlap's connection (--anyway) undoes the person's answer, as ConnectOverlap gave it: not the lookout's,
            // not a flight session's. A hand connection (no --anyway) a flight session may drop on its own flight.
            case StandingKind.Lookout or StandingKind.FlightSession when DropsOverlapAnswer(command):
                return $"{command.Verb} {Verbs.AnywayFlag} undoes the controller's answer to an overlap: it is theirs, not {(Kind == StandingKind.Lookout ? "the watchtower's" : "a flight session's")}";
            // The Run of a refused command's card is the person's press: it runs what Claude Code just refused the watchtower.
            case not (StandingKind.Person or StandingKind.Grant) when IsRefusedRun(command, state):
                return "Claude Code refused that very command for the watchtower, so its Run is the person's: press it on the card, or ask them to";
            // The Run anyway of a refused or unreviewed script is the person's press (an assistant's is a confirm card, see NodeCommands.RunAsync); a refusal leaves the card open.
            case StandingKind.Lookout or StandingKind.Investigator or StandingKind.FlightSession when IsRunAnyway(command, state):
                return "Run anyway overrules the script review, so it is the person's: press it on the card, or ask them to";
            case StandingKind.Investigator when yourOnly:
                return $"{command.Verb} is the controller's, not an investigator's: end with {Verbs.Investigated} ring and say what they need to do";
            case StandingKind.Investigator when command.Verb == Verbs.Raise && (command.Args ?? []) is ["ring", ..]:
                return $"an investigator rings once, through its outcome: {Verbs.Investigated} <subject> ring <what was tried; what is needed>";
            // A goal verb still under this standing here was not lifted (the switch is off): refused with the rest.
            case StandingKind.Investigator when LookoutNever.Contains(command.Verb) && command.Verb != Verbs.Investigated || InvestigatorActs.Contains(command.Verb)
                || command.Verb is Verbs.CiBudget or Verbs.Answer or Verbs.Dismiss or Verbs.Stop or Verbs.EndSession or Verbs.Set or Verbs.Tell or Verbs.Schedule or Verbs.ScheduleStop:
                return $"{command.Verb} is not an investigator's: it files an issue and a flight, acts on evidence, or rings once through {Verbs.Investigated}";
            case StandingKind.Lookout when yourOnly && !AnswersRing(command, state) || LookoutNever.Contains(command.Verb):
                return $"{command.Verb} is the controller's, not the watchtower's: leave its card open for them";
            // A session says its own state only; the person and the watchtower may say any session's.
            case StandingKind.FlightSession or StandingKind.Assistant when command.Verb == Verbs.ReportState && !ReportsOwn(command, state):
                return "a session reports its own state only: run report-state from the session it is about";
            case StandingKind.FlightSession when Design is { } design && !string.Equals(command.Target, design, StringComparison.OrdinalIgnoreCase) && !DesignersOwn.Contains(command.Verb) && !AnybodysReads.Contains(command.Verb):
                return $"{command.Verb} {command.Target} is not a designer's: {command.Who} works on {design}, and says how that stands";
            case StandingKind.FlightSession when yourOnly || FlightSessionNever.Contains(command.Verb) && !(Fixes && command.Verb is Verbs.EndFix or Verbs.PushFix):
                return $"{command.Verb} is the controller's, not a flight session's: this command counts as {(Flight is { } own ? $"{own}'s flight session" : $"a flight session ({What()})")} because {(Flight is { } plane ? $"it runs in {plane}'s plane" : "it runs where that one does")} and its name ({command.Who}) says so; run it from the repo's main checkout or the GUI";
            case StandingKind.FlightSession when Fixes && OutsideItsFlight(command.Target):
                return $"{command.Target} is not the PR this fix is of ({Pr ?? "none any more"}): a fixer acts on its own PR only";
            case StandingKind.FlightSession when OutsideItsFlight(command.Target):
                return Flight is { } code
                    ? $"{command.Target} is not {code}'s: a flight's session acts on its own flight only"
                    : $"{command.Target} is not the PR this review is of ({Pr ?? "none any more"}): a review acts on its own PR only";
            // The reviewer gives its flight's verdict and nobody else of the flight: a worker's word on its own work is none, also once the review asked for changes.
            case StandingKind.FlightSession when command.Verb == Verbs.Review && state.Flights().FirstOrDefault(f => string.Equals(f.Code, Flight, StringComparison.OrdinalIgnoreCase))?.Review?.IsReviewer(command.Who) != true:
                return "a review's verdict is its reviewer's, and a pass over the changes it asks for is the person's: a flight's other sessions give neither";
            case StandingKind.FlightSession when command.Verb is Verbs.Stop or Verbs.EndSession or Verbs.Compact && !OwnsSession(command, state):
                return $"{command.Target} is not {OwnerName()} session: a flight's session stops and compacts its own flight's only";
            case StandingKind.FlightSession when command.Verb is Verbs.CancelJob or Verbs.PauseJob or Verbs.ResumeJob or Verbs.StopJob && !OwnsJob(command, state):
                return $"{command.Target} is not {OwnerName()} job: a flight's session cancels, pauses and resumes its own flight's only";
            case StandingKind.Assistant when IsAsk(command, state):
                return "answering an assistant's ask is the person's: Allow and Deny are theirs to press, on the card";
            default:
                // An assistant's other your-only commands are not refused here but run by
                // NodeCommands.RunAsync, recorded as a direct run with a Handled line (see Autopilot); a no-auto-merge repo's merge gets a confirm card.
                return null;
        }
    }

    /// <summary>Whether the session a <see cref="Verbs.ReportState"/> is about is the sender's own (its row's name is <see cref="CommandRequest.Who"/>).</summary>
    private static bool ReportsOwn(CommandRequest command, NodeState state)
    {
        var wanted = command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.SessionTargetPrefix.Length..] : command.SessionId;
        // No session named yet: the command's own refusal says so.
        return wanted is not { Length: > 0 }
            || state.Sessions().FirstOrDefault(s => string.Equals(s.Id, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.SessionId, wanted, StringComparison.OrdinalIgnoreCase)
                || s.EarlierSessionIds?.Contains(wanted, StringComparer.OrdinalIgnoreCase) == true) is not { } row
            || string.Equals(row.Name, command.Who, StringComparison.Ordinal);
    }

    private static bool DropsOverlapAnswer(CommandRequest command) =>
        command.Verb == Verbs.Disconnect && (command.Args ?? []).Contains(Verbs.AnywayFlag, StringComparer.Ordinal);

    /// <summary>Whether <paramref name="command"/> answers (any choice) an open card in the ring bin that is no assistant's ask.</summary>
    private static bool AnswersRing(CommandRequest command, NodeState state) => command.Verb == Verbs.Answer && IsRing(command, state) && !IsAsk(command, state);

    private string What() => Design is { } design ? $"the designer of {design}" : Fixes ? $"the fix of PR {Pr}" : $"the review of PR {Pr ?? "none any more"}";

    private string OwnerName() => Flight is { } code ? $"{code}'s" : Design is not null ? "this design's" : Fixes ? "this fix's" : "this review's";

    private bool Owns(string? flight, string? name, string who) =>
        string.Equals(name, who, StringComparison.OrdinalIgnoreCase) || Flight is not null && string.Equals(flight, Flight, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the session <paramref name="command"/> targets is one of this flight's (or this very session).</summary>
    private bool OwnsSession(CommandRequest command, NodeState state)
    {
        var id = command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.SessionTargetPrefix.Length..] : command.Target;
        return state.Sessions().FirstOrDefault(s => s.Id == id) is { } row && Owns(row.Flight, row.Name, command.Who);
    }

    /// <summary>Whether the job <paramref name="command"/> targets was started by this session or by one of this flight's.</summary>
    private bool OwnsJob(CommandRequest command, NodeState state)
    {
        var id = command.Target.StartsWith(Verbs.JobTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.JobTargetPrefix.Length..] : command.Target;
        return state.Jobs().FirstOrDefault(j => j.Id == id) is { } job && Owns(job.Flight, job.OwnerName ?? job.By, command.Who);
    }

    /// <summary>Whether <paramref name="target"/> is a flight or a PR other than the one this session is for.</summary>
    private bool OutsideItsFlight(string target)
    {
        if (target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal))
        {
            var code = target[Verbs.FlightTargetPrefix.Length..];
            code = code[..(code.IndexOf('/') is var slash and >= 0 ? slash : code.Length)];
            return !string.Equals(code, Flight, StringComparison.OrdinalIgnoreCase);
        }
        return target.StartsWith(Verbs.PrTargetPrefix, StringComparison.Ordinal) && !string.Equals(target, Pr, StringComparison.OrdinalIgnoreCase);
    }
}
