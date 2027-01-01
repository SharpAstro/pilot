namespace Pilot.Contracts;

/// <summary>
/// The conversation with the watchtower as one chat feed (<see cref="NodeWire.ChatRoute"/>): the entries of the current
/// watchtower's transcript and of every earlier one's, oldest first, so the chat survives a fresh watchtower. An entry
/// is a <see cref="TranscriptEntry"/>; its <see cref="TranscriptEntry.Index"/> counts across all of them, so a client
/// asks for what came after the last one it has (<c>?after=</c>) whichever watchtower said it. Where a fresh watchtower
/// began, a <see cref="TranscriptKind.Divider"/> entry says so.
/// </summary>
public sealed record ChatPage
{
    /// <summary>The entries after the one asked for (or the feed's last ones), oldest first.</summary>
    public required TranscriptEntry[] Entries { get; init; }

    /// <summary>How many entries the feed has in all, dividers included.</summary>
    public required int Total { get; init; }

    /// <summary>Whether the watchtower is working on a turn now: a client shows it as typing.</summary>
    public bool Working { get; init; }

    /// <summary>
    /// The question of an <c>AskUserQuestion</c> the watchtower has asked and nobody has answered, else null: the person's
    /// answer is a say to the watchtower, one of <see cref="Choices"/> or their own words.
    /// </summary>
    public string? PendingQuestion { get; init; }

    /// <summary>The labels of the pending question's choices, in the order it gave them; null with none.</summary>
    public string[]? Choices { get; init; }

    /// <summary>Messages said to the watchtower that it has not taken yet, oldest first; null with none.</summary>
    public string[]? Queued { get; init; }

    /// <summary>
    /// The send id of each line of <see cref="Queued"/> (same length and order; null where a line has none), like
    /// <see cref="TranscriptEntry.SendId"/>. Null with none, and from an older node.
    /// </summary>
    public string?[]? QueuedIds { get; init; }

    /// <summary>
    /// The words of the turn the watchtower is on, so far, as it streams them (PIL855); null when it is idle, from an older node, and
    /// before the turn has said a word. Once the turn ends its words are an entry of <see cref="Entries"/>, and this is null again.
    /// </summary>
    public string? Partial { get; init; }

    /// <summary>What the watchtower is doing now, in plain words ("running pilot status"); null when it is idle or saying, and from an older node.</summary>
    public string? Doing { get; init; }

    /// <summary>
    /// For each line of <see cref="Queued"/> (same length and order), what it waits for, in plain words: <see cref="ReadAtNextStep"/> for a
    /// message sent while the watchtower works (already with it, read at its next step: PIL855), "queued behind its start" for one held
    /// while its process starts, and, from an older node, "queued behind running pilot status" or "queued behind its answer". Null with
    /// none, and from an older node.
    /// </summary>
    public string[]? QueuedBehind { get; init; }

    /// <summary>What <see cref="QueuedBehind"/> says of a message written to the watchtower mid-turn: it has it, and reads it at its next step.</summary>
    public const string ReadAtNextStep = "read at its next step";

    /// <summary>What <see cref="QueuedBehind"/> says of a message held while the watchtower's process starts or restarts.</summary>
    public const string QueuedBehindStart = "queued behind its start";

    /// <summary>
    /// How long the last <see cref="ChatTimings.Kept"/> chat messages took the watchtower, oldest first (newest last): the first word and the
    /// whole turn. Null before any, and from an older node.
    /// </summary>
    public ChatTiming[]? Timings { get; init; }

    /// <summary>
    /// What the watchtower waits on the person for (PIL855), oldest first: each permission prompt (a tool and its input) and each
    /// <c>AskUserQuestion</c> arrives from its process as a request the person answers with <see cref="Verbs.AnswerAsk"/>. Null with none,
    /// and from an older node.
    /// </summary>
    public ChatAsk[]? Asks { get; init; }

    /// <summary>
    /// What the session behind the chat is doing, in plain words, for a design's chat (PIL1151): <c>drafting</c>, <c>checking: 2 findings</c>,
    /// <c>rendering</c>, <c>published v2</c>, <c>held until 22:00</c> or <c>idle</c>. Null for the watchtower's chat and from an older node.
    /// </summary>
    public string? Status { get; init; }

    /// <summary>
    /// True while a stop of the running turn is written and the turn still runs (#1848, <see cref="Verbs.SessionInterrupt"/>): a client says
    /// "stopping". Null otherwise, and from an older node.
    /// </summary>
    public bool? Stopping { get; init; }

    /// <summary>
    /// Who stopped the last turn that a stop ended and when, set once that turn's result arrived (never before) and kept until the turn after it
    /// ends, so a queued message taken at once does not hide it (#1848). Null otherwise, and from an older node.
    /// </summary>
    public ChatStopped? Stopped { get; init; }

    /// <summary>
    /// The ids of the tool calls the watchtower runs now (PIL1856): each is a <see cref="TranscriptEntry"/> of kind tool, so a client marks
    /// its line as running. Empty while a stream watchtower works and no call runs (a call without a result is then cut off, never running); null only when it is idle, when the watchtower is not a stream one, and from an older node (a client then judges by the transcript's tail).
    /// </summary>
    public string[]? Running { get; init; }

    /// <summary>
    /// The standing jobs that stand (#1858), oldest first, each with its next run and last outcome, for a client to show beside the chat.
    /// Null with none, and from an older node.
    /// </summary>
    public ChatSchedule[]? Schedules { get; init; }

    /// <summary>
    /// The always-allow rules the node keeps for its watchtower (PIL1857), oldest first; each is answered by the node at once and never shown as an
    /// ask, until <see cref="Verbs.RevokeAllow"/> drops it. Null with none, and from an older node.
    /// </summary>
    public ChatAllowRule[]? Allowed { get; init; }

    /// <summary>
    /// Where the rules are kept, in words with the file's path: by this node, for its watchtower only, and kept across a fresh watchtower.
    /// Set whether or not there are rules, so an empty list still says where one would be; null from an older node.
    /// </summary>
    public string? AllowedKeptIn { get; init; }

    /// <summary>
    /// How the last few asks of the current watchtower ended, oldest first (newest last), as the node gave them: allowed once, always allowed
    /// with its rule, allowed by a kept rule, denied, answered or called off. Null with none, and from an older node.
    /// </summary>
    public ChatAnswer[]? Answered { get; init; }

    /// <summary>
    /// The current watchtower's session row, what the meter reads: its model, effort, context tokens and window, weighted spend and start. Null
    /// when there is none, for a design's chat, for a watchtower that is not a stream one, and from an older node. An optional member, so
    /// it needs no <see cref="NodeWire.Version"/> bump, as the members before it did not.
    /// </summary>
    public SessionRow? WatchtowerRow { get; init; }

    /// <summary>
    /// How the watchtower stands while it does not run (#2301): since when, why, and when the node starts it. Null while it runs, for a
    /// design's chat, and from an older node.
    /// </summary>
    public WatchtowerDown? WatchtowerDown { get; init; }

    /// <summary>
    /// The pair the node starts and resumes the watchtower on (<c>opus-high</c>, or a bare model), the effort as the node resolves it. Null
    /// with no model set, for a design's chat, for a watchtower that is not a stream one, and from an older node.
    /// </summary>
    public string? WatchtowerSetting { get; init; }

    /// <summary>The pairs a switch offers, weakest first (<c>sonnet-low</c> to <c>opus-xhigh</c>), so a client copies no list. Null where <see cref="WatchtowerSetting"/> is, and from an older node.</summary>
    public string[]? WatchtowerChoices { get; init; }

    /// <summary>
    /// Why the running watchtower is not on <see cref="WatchtowerSetting"/> yet: its turn ends first, or the start gate's hold in its words.
    /// Null when it is on it, and where <see cref="WatchtowerSetting"/> is null.
    /// </summary>
    public string? SwitchWaits { get; init; }

    /// <summary>The share of its window, in percent, past which the idle watchtower is compacted. Null where <see cref="WatchtowerSetting"/> is null, and from an older node.</summary>
    public double? CompactShare { get; init; }

    /// <summary>
    /// How many minutes the watchtower sits idle before it is compacted under <see cref="CompactShare"/> too, when its context is over
    /// <see cref="CompactAbove"/>. Null where <see cref="CompactShare"/> is, and from an older node.
    /// </summary>
    public int? CompactIdleMinutes { get; init; }

    /// <summary>The context, in tokens, past which an idle watchtower is compacted after <see cref="CompactIdleMinutes"/>. Null where that is.</summary>
    public long? CompactAbove { get; init; }
}

/// <summary>One standing job as the chat shows it: what the watchtower is asked to do every so often, and when it next runs.</summary>
public sealed record ChatSchedule
{
    /// <summary><c>sj1</c>: what <see cref="TranscriptEntry.Job"/> names.</summary>
    public required string Id { get; init; }

    /// <summary>How often, in plain words (<c>1h</c>, <c>30m</c>).</summary>
    public required string Every { get; init; }

    public required string Text { get; init; }

    /// <summary>When it runs next.</summary>
    public DateTimeOffset NextAt { get; init; }

    /// <summary>When a run was last said to the watchtower; null before any.</summary>
    public DateTimeOffset? LastAt { get; init; }

    /// <summary>What the last run came to: <c>reported</c>, <c>nothing new</c>, <c>no reply</c>, <c>failed</c>, <c>stopped</c>, <c>said</c> (not ended yet) or <c>skipped: nothing changed</c>; null before any.</summary>
    public string? LastOutcome { get; init; }

}

/// <summary>One always-allow rule of the watchtower (<see cref="ChatPage.Allowed"/>).</summary>
public sealed record ChatAllowRule
{
    /// <summary>The rule's id: what <see cref="Verbs.RevokeAllow"/> names.</summary>
    public required string Id { get; init; }

    /// <summary>The tool it covers (<c>Bash</c>, <c>WebFetch</c>).</summary>
    public required string Tool { get; init; }

    /// <summary>What it matches: the command start, line, path, host or whole input; empty for a tool given nothing.</summary>
    public string Rule { get; init; } = "";

    /// <summary>The rule in plain words ("run commands starting git push (Bash)").</summary>
    public required string Says { get; init; }

    /// <summary>When it was added; null when the file did not say.</summary>
    public DateTimeOffset? At { get; init; }
}

/// <summary>How one ask of the watchtower ended (<see cref="ChatPage.Answered"/>).</summary>
public sealed record ChatAnswer
{
    /// <summary>The start of an always-allow's outcome whose call was allowed but whose rule could not be kept; why follows.</summary>
    public const string RuleNotKept = "allowed once, the rule was not kept: ";

    /// <summary>The ask's id.</summary>
    public required string Id { get; init; }

    /// <summary>What it asked, in plain words, as <see cref="ChatAsk.Summary"/> said.</summary>
    public required string Summary { get; init; }

    /// <summary>The node's outcome: <c>allowed</c>, <c>always allowed: &lt;rule&gt;</c>, <c>allowed by a kept rule: &lt;rule&gt;</c>, <see cref="RuleNotKept"/> and why, <c>denied</c>, <c>answered: …</c> or <c>cancelled</c> (called off).</summary>
    public required string Outcome { get; init; }

    /// <summary>When it ended.</summary>
    public DateTimeOffset At { get; init; }

    /// <summary>The index of the feed's last entry when it ended, so a client places the line after it; null when the node could not say.</summary>
    public int? AfterEntry { get; init; }
}

/// <summary>A turn the watchtower's chat shows as stopped.</summary>
public sealed record ChatStopped
{
    /// <summary>Who asked for the stop (the command's <c>Who</c>).</summary>
    public required string By { get; init; }

    /// <summary>When the stop was written.</summary>
    public DateTimeOffset At { get; init; }
}

/// <summary>A permission prompt or a question the watchtower waits on the person for.</summary>
public sealed record ChatAsk
{
    /// <summary>The request's id: what <see cref="Verbs.AnswerAsk"/> names.</summary>
    public required string Id { get; init; }

    /// <summary>The tool's name (<c>Bash</c>, <c>Edit</c>, <c>AskUserQuestion</c>).</summary>
    public required string Tool { get; init; }

    /// <summary>What it would do in plain words ("run: git push origin main (Bash)"), or, for a question, the first question's words.</summary>
    public required string Summary { get; init; }

    /// <summary>The tool's input as JSON, shown for a prompt so the person sees exactly what they allow; null for a question.</summary>
    public string? Input { get; init; }

    /// <summary>The questions of an <c>AskUserQuestion</c>, in the order it put them; null for a permission prompt.</summary>
    public ChatAskQuestion[]? Questions { get; init; }

    /// <summary>When the request arrived.</summary>
    public DateTimeOffset At { get; init; }

    /// <summary>What Always allow would keep, in plain words, so the person sees how wide it is before pressing; null for a question and for a call no rule could be kept for.</summary>
    public string? AlwaysSays { get; init; }
}

/// <summary>One question of a <see cref="ChatAsk"/>.</summary>
public sealed record ChatAskQuestion
{
    public required string Question { get; init; }

    /// <summary>A short header the asker gave the question; null with none.</summary>
    public string? Header { get; init; }

    /// <summary>Whether several options may be chosen (the person ticks boxes) rather than one.</summary>
    public bool MultiSelect { get; init; }

    /// <summary>The options in the order they were given; the person may always give their own words instead (Other).</summary>
    public required ChatAskOption[] Options { get; init; }
}

/// <summary>One option of a <see cref="ChatAskQuestion"/>.</summary>
public sealed record ChatAskOption
{
    public required string Label { get; init; }

    public string? Description { get; init; }
}

/// <summary>How many chat timings a <see cref="ChatPage"/> carries.</summary>
public static class ChatTimings
{
    public const int Kept = 20;
}

/// <summary>How long one chat message took the watchtower to answer.</summary>
public sealed record ChatTiming
{
    /// <summary>When the turn began: the message's send, or, for a message that was queued, the end of the turn before it.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>From the start of the turn to its first word, in milliseconds; null when the turn said no words (a tool-only turn).</summary>
    public long? FirstWordMs { get; init; }

    /// <summary>From the start of the turn to its end, in milliseconds.</summary>
    public required long TurnMs { get; init; }

    /// <summary>How long the message waited in the queue before the turn began, in milliseconds; null when it began at once.</summary>
    public long? WaitedMs { get; init; }
}
