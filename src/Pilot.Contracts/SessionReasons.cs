namespace Pilot.Contracts;

/// <summary>What started a session the node launched. Text on the wire, so a reason added later needs no new wire.</summary>
public static class SessionStartReasons
{
    public const string LegLaunch = "leg launch";
    public const string LegValidator = "leg validator";
    /// <summary>A short session the node starts in a plane whose worker committed and ended with nothing ticked, to tick what the commits cover.</summary>
    public const string LegTicker = "leg ticker";
    public const string Planner = "planner";
    /// <summary>The designer of a design (PIL1151), started on its first brief.</summary>
    public const string Designer = "designer";
    /// <summary>An investigator (PIL1285): autopilot's short Opus run on one subject, started with the evidence in its brief.</summary>
    public const string Investigator = "investigator";
    public const string FlightReview = "flight review";
    public const string PrReview = "PR review";
    public const string PrFix = "PR fix";
    public const string WatchtowerStart = "watchtower start";
    public const string WatchtowerRestart = "watchtower restart";
    public const string Compaction = "compaction";
    /// <summary>A live session the node knows by its role but has no ledger entry for: adopted by the sweep.</summary>
    public const string BeforeLedger = "before the ledger";
    public const string Other = "other";
}

/// <summary>Why a session the node launched ended.</summary>
public static class SessionEndReasons
{
    public const string Finished = "finished";
    public const string Landed = "stopped on land";
    public const string Merged = "stopped on merge";
    /// <summary>The node ended a PR's reviewer or fixer because its round was over (the PR read merged or closed, the review was answered): not a flight landing, so a fixer's end never reads as a land (pilot #1488). Read as <see cref="Landed"/> is: wound down, never compacted, a stop on purpose.</summary>
    public const string PrRoundEnded = "stopped when its PR round ended";
    /// <summary>A flight withdrawn as a mistake (PIL1111): its sessions end with it, its plane and branch go.</summary>
    public const string Withdrawn = "stopped on withdraw";
    public const string Watchtower = "stopped by the watchtower";
    public const string Person = "stopped by a person";
    public const string Crashed = "crashed";
    /// <summary>The node itself stopped, and ended the stream session (the watchtower) it owns.</summary>
    public const string NodeStopped = "stopped with the node";
    /// <summary>A design's designer (PIL1159) the node ended once it had sat idle for the designer-keep time; the next brief piece resumes it with its context.</summary>
    public const string DesignerIdle = "stopped when the designer sat idle";
    /// <summary>A flight's planner the node ended once its first leg's worker started: its plan is done, and it holds no Opus slot (#568).</summary>
    public const string Planned = "stopped once planned";
    /// <summary>A worker of a leg that was redone (PIL1206): the leg has another current worker, so the node ended this duplicate itself. Starts the why of an end-session.</summary>
    public const string DuplicateWorker = "duplicate worker of a redone leg";
    /// <summary>A flight's planner the node ended once it reported that its flight has nothing to plan (#1929): the card of the flight carries the evidence and the choices.</summary>
    public const string NothingToPlan = "stopped when it found nothing to plan";
    /// <summary>A second live planner of one flight (#1616): the node kept one and ended the extra, which would otherwise sit idle holding a planner place.</summary>
    public const string DuplicatePlanner = "duplicate planner of a flight";
    /// <summary>The worker of a leg recorded done, still live past the stray grace (#1392): the node ends it itself. Starts the why of an end-session.</summary>
    public const string LegDone = "worker of a done leg";
    /// <summary>An investigator (PIL1285) that reported its one outcome: the node records it and ends the run. Starts the why of an end-session.</summary>
    public const string Investigated = "stopped once investigated";
    /// <summary>An investigator (PIL1285) that gave no outcome within its time: the node ends it and rings what it held.</summary>
    public const string InvestigatorTimedOut = "stopped when the investigator ran out of time";
    /// <summary>
    /// A session of a grounded flight (#962), ended once the ground's grace to finish and commit was over. Starts the why of an end-session;
    /// wound down for good, as unground starts the role afresh rather than resuming it.
    /// </summary>
    public const string Grounded = "ended when its flight was grounded";
    /// <summary>A session saved and ended by a reboot made ready (#916): the node's own end, so the leg can resume after <c>done</c>. Starts the why of that end-session.</summary>
    public const string RebootPrep = "the machine is being made ready to reboot";
}
