using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>
/// One card: an event that needs a person, or that the watchtower handled, with its choices in one place (after Sam's
/// campaigner: one event, one card). A card leaves when its thing is done: answered, dismissed, or closed by the node
/// when its flight lands or its leg finishes, so nothing sits unread forever. State alone is not a card: a session that
/// went quiet changes how its row looks, nothing more, unless it is a flying leg's worker, whose flight it stalls.
/// </summary>
public sealed record CardRow
{
    /// <summary>The card's id, <c>c&lt;n&gt;</c>, unique on the node for good.</summary>
    public required string Id { get; init; }

    public required CardBin Bin { get; init; }

    /// <summary>What happened, as a word a client can match: <c>pr-ready</c>, <c>leg-failed</c>, <c>landed</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>What it is about, as a target: <c>flight/TIA1611</c>, <c>flight/TIA1611/parser</c>, <c>session/a1b2c3d4</c>.</summary>
    public required string Subject { get; init; }

    /// <summary>The card in a line: <c>TIA1611's PR #63 is ready to merge</c>.</summary>
    public required string Title { get; init; }

    /// <summary>What else the person needs to decide, in a few lines; null when the title says it all. The raw text, a log if need be.</summary>
    public string? Detail { get; init; }

    /// <summary>One or two plain sentences: what happened and what the choices do, no log. Detail stays the raw text; null only on a card an older node wrote.</summary>
    public string? Summary { get; init; }

    /// <summary>What can be done about it, each a command the node runs when the card is answered with it.</summary>
    public CardChoice[] Choices { get; init => field = value ?? []; } = [];

    /// <summary>The page the card is about, one click away on every client: a flight's PR; null when there is none.</summary>
    public string? Link { get; init; }

    public required DateTimeOffset At { get; init; }

    /// <summary>
    /// When the node rang this same card again, unanswered (#799 rule 5): a card nobody answered is rung again in place, not by a second
    /// card about it. It sorts first again by this time while <see cref="At"/> stays when it was raised, so its age is true. Null when it
    /// was never rung again; an older client ignores it and sorts by <see cref="At"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RungAgainAt { get; init; }

    /// <summary>The time the card sorts by: when it was last rung, which is when it was raised unless it was rung again.</summary>
    [JsonIgnore]
    public DateTimeOffset RungAt => RungAgainAt ?? At;

    public required CardState State { get; init; }

    /// <summary>How it was closed: the choice taken, <c>dismissed</c>, or what closed it (<c>TIA1611 landed</c>).</summary>
    public string? Outcome { get; init; }

    /// <summary>Who closed it: a client, a session's name, or <c>node</c>.</summary>
    public string? ClosedBy { get; init; }

    public DateTimeOffset? ClosedAt { get; init; }

    /// <summary>The assistant's session that asked for what the card confirms (<see cref="CardKinds.AssistantAsk"/>), told what became of it; null for any other card.</summary>
    public string? AskedBy { get; init; }

    /// <summary>Other sessions that asked the same thing while the card was open: told what became of it as <see cref="AskedBy"/> is.</summary>
    public string[] AlsoAskedBy { get; init => field = value ?? []; } = [];

    /// <summary>The message that assistant said it acted on (<see cref="CommandRequest.Why"/>), when it gave one.</summary>
    public string? Why { get; init; }

    /// <summary>
    /// The commits the card's text names (title, detail, summary, choice notes), each 9-character sha mapped to its commit page on
    /// GitHub (#691). A client draws each such sha as a link to that URL; a card an older node wrote has none and reads as before.
    /// </summary>
    public Dictionary<string, string> Commits { get; init => field = value ?? []; } = [];

    /// <summary>
    /// The id of the one image the node keeps for the card (a screenshot of what it is about), served by <see cref="NodeWire.AttachmentRoute"/>
    /// as a leg artifact's copy is; null when the card has none. The copy lives in the node's folder no archive empties, so it stays while the card does.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Attachment { get; init; }

    /// <summary>The image's extension without the dot (<c>png</c>); null when there is no <see cref="Attachment"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AttachmentExt { get; init; }

    /// <summary>
    /// The answer to this card that is underway (#792): which choice was pressed, by whom, when, and what it waits on. Set while an open
    /// card's choice runs or waits its turn (a go-around queued behind other node work, a merge in its gh calls), so every client shows the
    /// card as answered in progress instead of offering its buttons again, and a second press of the same choice joins it. Cleared when
    /// the answer ends: the card closes with its outcome, or opens again when the answer is refused or cut off. Null when none is underway.
    /// Optional, so it does not raise <see cref="NodeWire.Version"/>: an older client ignores it and keeps the buttons, and a press of one is joined all the same.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CardAnswering? Answering { get; init; }

    /// <summary>
    /// What the card is about: the node remembers a person's dismissal by kind, subject and this key, so the next watch pass does not raise
    /// the same cause again (#853). The raiser's key where its title carries a part that changes for the same cause (an age, a count), else
    /// the title the card was raised with, fixed then, so a later rewording of the title (the brain's, PIL855) cannot move it. A card an
    /// older node wrote has none, and its title is the key; an older client ignores it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Cause { get; init; }

    /// <summary>
    /// The id of the other card this one asks the person to press (a ring that says "press c27881"), set by the node when a raised card
    /// names exactly one open card (PIL1290). This card closes when that one closes, answered or dismissed. Null when it is about no card;
    /// an older client ignores it, and a card an older node wrote has none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AboutCard { get; init; }

    /// <summary>
    /// What a busy-process card remembers of its process's chain (PIL1884): the image name and the ancestors that name the work (a script
    /// runner and its script). A later busy process of the same living chain is held by a settled or dismissed card of this one. Null on any
    /// other card and on one an older node wrote; optional, so <see cref="NodeWire.Version"/> stays.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CardProcess? Process { get; init; }

    /// <summary>
    /// The questions the card asks and their options (#953), each recommended first, so a client draws one list per question and sends one
    /// answer for all of them (<see cref="CardAnswers"/>) through the choice that asks for words. Null on a card that asks none; an older
    /// client ignores it and keeps the buttons it has.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CardQuestion[]? Questions { get; init; }

    /// <summary>The label of the one action that sends the answer to <see cref="Questions"/> (what the node does with it, in true words); null with no questions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QuestionsAction { get; init; }

    /// <summary>
    /// Whether the card is shown on the node's own machine only: one that asks what only the person there can see, as whether two screens show the same code
    /// (<see cref="CardKinds.PairAsked"/>). The node sends it to no other machine, whatever that one may command, takes no command on it from there, and says nothing of it
    /// where other machines read along (the digest, the summary, what the watchtower is told). A card about it is one too. Written only when it is so; optional, so
    /// <see cref="NodeWire.Version"/> stays.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ThisMachineOnly { get; init; }

    /// <summary>
    /// What the window of a pairing shows, on the card of one (<see cref="CardKinds.PairAsked"/>, <see cref="CardKinds.PairCode"/>, <see cref="CardKinds.PairReply"/>); null on any other. The card itself
    /// only says that there is a pairing and opens it. Optional, so <see cref="NodeWire.Version"/> stays.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PairingRow? Pairing { get; init; }

    /// <summary>
    /// The files a script card's encoded text unpacks to (#2127). Set by the node on a <c>card-show</c> answer only and never stored: the card's
    /// detail holds their names. Null on every other row, for a script with nothing encoded, and from an older node.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CardDecoded? Decoded { get; init; }

    /// <summary>
    /// The session that raised the card with <see cref="Verbs.Raise"/> (pilot #2220): it may take its own card back with a dismissal, and an investigator's flag is
    /// found again by it after a restart. Null on a card the node raised and on one an older node wrote; optional, so <see cref="NodeWire.Version"/> stays.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CardAuthor? RaisedBy { get; init; }

    /// <summary>
    /// Set while the card is held back (pilot #2220): it is open in Handled, which no client shows, counts or notifies, and goes to <see cref="CardHeld.Bin"/> once
    /// whoever holds it gives up. Null on every other card; optional, so <see cref="NodeWire.Version"/> stays.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CardHeld? Held { get; init; }

    /// <summary>
    /// The fact that settles the card, as its raiser said (pilot #2220): the node closes it once it sees that fact (<c>CardSettler</c>).
    /// Null on a card that says none and on one an older node wrote; optional, so <see cref="NodeWire.Version"/> stays.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CardFact? SettledBy { get; init; }

    /// <summary>How many characters of a sha the node and its clients show: the node's CommitRefs and the pages cut to this.</summary>
    public const int ShortShaLength = 9;
}

/// <summary>The session that raised a card (<see cref="CardRow.RaisedBy"/>).</summary>
public sealed record CardAuthor
{
    /// <summary>The session's name.</summary>
    public required string Name { get; init; }

    /// <summary>Its Claude session id, where the node knew it: a name is used again by a later session, the id is not.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SessionId { get; init; }
}

/// <summary>A fact that settles a card (<see cref="CardRow.SettledBy"/>): one of the four kinds, with the repo and number, or the flight's code.</summary>
public sealed record CardFact
{
    /// <summary>A flight on the issue <see cref="Number"/> of <see cref="Repo"/>: one not landed, or made after the card.</summary>
    public const string Flight = "flight";

    /// <summary>The PR <see cref="Number"/> of <see cref="Repo"/> merged.</summary>
    public const string Merged = "merged";

    /// <summary>The issue <see cref="Number"/> of <see cref="Repo"/> is closed.</summary>
    public const string Closed = "closed";

    /// <summary>The flight <see cref="Code"/> landed.</summary>
    public const string Landed = "landed";

    /// <summary><see cref="Flight"/>, <see cref="Merged"/>, <see cref="Closed"/> or <see cref="Landed"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>The repo on GitHub, <c>owner/name</c>, or its folder name where it has no GitHub remote; null for <see cref="Landed"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Repo { get; init; }

    /// <summary>The issue or PR number; null for <see cref="Landed"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Number { get; init; }

    /// <summary>The flight's code; set for <see cref="Landed"/> only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }
}

/// <summary>Why a card is held back and where it goes when it is shown (<see cref="CardRow.Held"/>).</summary>
public sealed record CardHeld
{
    /// <summary>Who holds it for an investigator run.</summary>
    public const string Investigator = "investigator";

    /// <summary>Who holds it while the same thing is tried again.</summary>
    public const string Retry = "retry";

    /// <summary>The bin the card goes to when it is shown.</summary>
    public required CardBin Bin { get; init; }

    /// <summary>Who holds it: <see cref="Investigator"/> or <see cref="Retry"/>.</summary>
    public required string By { get; init; }

    /// <summary>Why, in a few words.</summary>
    public required string Why { get; init; }
}

/// <summary>The process a busy-process card is about, for the hold of its chain (<see cref="CardRow.Process"/>).</summary>
public sealed record CardProcess
{
    /// <summary>The image name of the process (<c>python.exe</c>).</summary>
    public required string Name { get; init; }

    /// <summary>The ancestors that say something about the work, nearest first, each by pid and start.</summary>
    public CardAncestor[] Ancestors { get; init => field = value ?? []; } = [];
}

/// <summary>One ancestor of a card's process: a pid and the start it had, so a reused pid is another process.</summary>
public sealed record CardAncestor
{
    public required int Pid { get; init; }

    public required DateTimeOffset Start { get; init; }
}

/// <summary>An answer to a card that has been taken and is not done yet (<see cref="CardRow.Answering"/>).</summary>
public sealed record CardAnswering
{
    /// <summary>The label of the choice that was pressed: <c>Resolve the conflict</c>.</summary>
    public required string Choice { get; init; }

    /// <summary>Who pressed it: a client, a session's name, or <c>cli</c>.</summary>
    public required string By { get; init; }

    /// <summary>When the answer was taken.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>What the answer waits on, in a few words (<c>flight PIL777 being sent round</c>), where the node can tell; null when it simply runs.</summary>
    public string? Waiting { get; init; }

    /// <summary>How the node starts the ok answer to a press of the choice that is already underway (<c>already on its way, started by cli at 20:35</c>).</summary>
    public const string JoinedUnderway = "already on its way";

    /// <summary>How the node starts the ok answer to a repeat of a choice that closed its card first (<c>already answered by cli at 20:35</c>).</summary>
    public const string JoinedClosed = "already answered";

    /// <summary>
    /// Whether <paramref name="made"/>, the <c>Made</c> of an answer the node called ok, says the press joined an answer already
    /// taken (<see cref="JoinedUnderway"/> or <see cref="JoinedClosed"/>) rather than running one: a client shows it as taken, never as refused.
    /// </summary>
    public static bool IsJoined(string? made) =>
        made is not null && (made.StartsWith(JoinedUnderway, StringComparison.Ordinal) || made.StartsWith(JoinedClosed, StringComparison.Ordinal));

    /// <summary>
    /// The line a client puts where the card's buttons were: <c>Resolve the conflict: pressed by cli at 20:35, waiting on TIA1 being sent round</c>
    /// (local time, no waiting part when <see cref="Waiting"/> is null or empty). One wording for the GUI, the TUI and <c>pilot cards</c>.
    /// </summary>
    public string Line() =>
        $"{Choice}: pressed by {By} at {At.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)}{(Waiting is { Length: > 0 } waiting ? $", waiting on {waiting}" : "")}";
}

/// <summary>A card's button: what it says, and the command it runs.</summary>
public sealed record CardChoice
{
    public required string Label { get; init; }

    public required string Verb { get; init; }

    public required string Target { get; init; }

    public string[] Args { get; init => field = value ?? []; } = [];

    /// <summary>
    /// How ready the choice is, where the node can tell: a merge's PR checks, <c>passing</c>, <c>pending</c> or <c>failing</c>,
    /// which a client shows on the button (green, amber, red); null where there is nothing to tell.
    /// </summary>
    public string? Status { get; init; }

    /// <summary>
    /// What the status adds, as GitHub has it: <c>6 of 7</c> for checks, <c>position 2</c> in a merge queue, the failed check's
    /// name when blocked. A client shows it after the status's words; null where there is nothing to add.
    /// </summary>
    public string? Note { get; init; }

    /// <summary>
    /// The hint of a field the choice needs words in, such as <c>Your answer</c>: a client draws a text field beside the button and sends
    /// what was typed after the choice (<c>pilot answer &lt;card&gt; &lt;choice&gt; --words ...</c>). Null for an ordinary button.
    /// </summary>
    public string? AsksFor { get; init; }

    /// <summary>
    /// The whole of what the label may cut (a design option's text and consequence, which the button's two lines cannot hold): a client
    /// shows it as the button's hover, so a label ending in an ellipsis still carries its whole words. Null where the label is whole.
    /// </summary>
    public string? Hint { get; init; }

    /// <summary>
    /// The <c>--why</c> the choice's command carries (a refused <c>pilot flight merge ... --why</c> run again by its card's Run button): the node passes
    /// it when the press brings none of its own. Null for an ordinary button.
    /// </summary>
    public string? Why { get; init; }

    /// <summary>
    /// What happens next when the choice is pressed, in one or two short plain sentences: what runs, what stops and what the person sees
    /// next (#953, #955). The node puts it on from one table (<c>ChoiceConsequences</c>) wherever choices are written; a raiser's own wins.
    /// Null on a record an older release wrote, and left off the wire when unset.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Consequence { get; init; }

    /// <summary>
    /// What pressing the choice costs, in a sentence of its own (#955): the tokens and dollars of the last run of the leg, else the median of
    /// the role for a leg of that size, the model in a word, what the flight has used so far, and the state of the week once it is past 90 %.
    /// Set only on a choice that starts a paid session; it is a field of its own so it can change (a run ended, the week moved) while the
    /// <see cref="Consequence"/> stays. Null on a record an older release wrote and on a choice that costs nothing, and left off the wire when unset.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Cost { get; init; }

    /// <summary>
    /// Whether the node recommends this choice (a design option the reviewer marked, #953). Older records read it as false; unset, it is
    /// left off the wire.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Recommended { get; init; }
}

/// <summary>Kinds of card a client treats specially, matched by word (<see cref="CardRow.Kind"/>).</summary>
public static class CardKinds
{
    /// <summary>A session's job the script review refused (#224): a For-you card naming the session, the folder and the refused line; one per session and folder, closed by a later reviewed run from that session in that folder or by the session's end.</summary>
    public const string ScriptRefused = "script-refused";

    /// <summary>A script the review could not be made for (no claude, a timeout, a malformed answer), so nothing ran (#224): in the Ring bin for a leg's check, For-you for a session's job.</summary>
    public const string ScriptUnreviewed = "script-unreviewed";

    /// <summary>The ring of a flight whose CI stopped (no progress, red too long, a self-made trigger), which stops its pushes until the owner answers; a client names it beside the flight (#1529).</summary>
    public const string CiCap = "ci-cap";

    /// <summary>
    /// A session waiting on its person that no leg's worker is: raised by the node with the session as its subject
    /// (<c>session/&lt;id&gt;</c>) and its Remote Control URL, if it has one, as <see cref="CardRow.Link"/>. It closes itself
    /// when the session stops waiting or its process is gone.
    /// </summary>
    public const string SessionWaiting = "session-waiting";

    /// <summary>
    /// A flight found to overlap another (on this node or another): its title names both flights, the files they share and the choice,
    /// and its buttons are Fold into, Connect to and Plan in parallel. Its title and detail are what it is for, so a panel wraps them.
    /// </summary>
    public const string Overlap = "overlap";

    /// <summary>The node's watchtower keeps ending (<see cref="WatchtowerHealth.Churning"/>): one For-you card about it, its text kept up to date, closed when it calms down.</summary>
    public const string WatchtowerChurning = "watchtower-churning";

    /// <summary>
    /// A tool the watchtower's rules name that Claude Code did not give its session (PIL1862), or pilot's MCP server that did not connect: a For-you
    /// card, one per node, updated in place while the cause stands and closed when a later start lists every tool.
    /// </summary>
    public const string WatchtowerToolsMissing = "watchtower-tools-missing";

    /// <summary>
    /// An assistant's your-only command (a merge, a landing, a setting) waiting on the person (#208): a
    /// For-you card whose <c>Allow</c> runs the command as the person and whose <c>Deny</c> closes it, the asking session
    /// told either way (<see cref="CardRow.AskedBy"/>). Answering it is the person's alone.
    /// </summary>
    public const string AssistantAsk = "assistant-ask";

    /// <summary>
    /// Another machine asks to be paired with this one: a Ring card that says so, and opens the pairing (<see cref="CardRow.Pairing"/>), where a person types the code that the other machine shows.
    /// Typing it is the person's alone, at this machine: it lets that machine command here, over an encrypted connection.
    /// </summary>
    public const string PairAsked = "pair-asked";

    /// <summary>A machine asked to be paired while another one's ask waited, and was turned away: a Handled line, one in five minutes at most, so that whoever sits here learns what stands in its way.</summary>
    public const string PairTurnedAway = "pair-turned-away";

    /// <summary>The code of a machine that asked (<see cref="PairAsked"/>) was typed right here: a Ring card with the one to type over there, which goes when that was done.</summary>
    public const string PairReply = "pair-reply";

    /// <summary>
    /// A pairing this machine asked another for: a Ring card with the code to type over there. The other machine then shows one of its own, which a person types here, as with <see cref="PairAsked"/>.
    /// </summary>
    public const string PairCode = "pair-code";

    /// <summary>
    /// A device that is connected remotely asks for something that is the person's alone, such as a merge (#774): a Ring card on this machine only, with Allow, Deny and Block, which goes after some minutes.
    /// Its answer is the person's, at this machine: never the device's, another machine's or an assistant's.
    /// </summary>
    public const string RemoteAsk = "remote-ask";

    /// <summary>
    /// A machine that commanded this one, or was commanded from here, by a token of an older pilot, which no node takes any more: a Handled line for each, once, that says how the two are paired.
    /// </summary>
    public const string PairAgain = "pair-again";

    /// <summary>
    /// The fleet changed by another machine's word: a Handled line for each machine that may command this one now, or may no longer, saying where a person did that.
    /// </summary>
    public const string FleetChanged = "fleet-changed";

    /// <summary>Some machines do not know yet that another one was taken out of the fleet on this machine: that one may go on commanding each until it has heard. The one card names them, and closes itself with the last.</summary>
    public const string FleetUnheard = "fleet-unheard";

    /// <summary>The jobs and schedules that another machine had asked for ended here, as it may not command this node any more: a Handled line that names them.</summary>
    public const string MachineWorkEnded = "machine-work-ended";

    /// <summary>
    /// The card of a permission prompt or a question the stream watchtower waits on (PIL855). Its detail is the whole tool input, drawn
    /// whole: Allow from the card runs the whole call, so no line of it is cut.
    /// </summary>
    public const string WatchtowerAsk = "watchtower-ask";

    /// <summary>
    /// The card of a permission prompt or a question of a session the node started, whose <c>PermissionRequest</c> hook the node holds
    /// (pilot #2243): one card per ask, subject <c>session/&lt;row id&gt;/ask/&lt;ask id&gt;</c>, its detail the whole call, drawn whole.
    /// </summary>
    public const string SessionAsk = "session-ask";

    /// <summary>What Dismiss does to a <see cref="SessionAsk"/> card whose ask is open, as its button says it.</summary>
    public const string SessionAskDismissConsequence = "Denies what the session asks: nobody answers it, and the session goes on another way.";

    /// <summary>What the session is told when its <see cref="SessionAsk"/> card is dismissed.</summary>
    public const string SessionAskDismissedWords = "Nobody is going to answer this. Do not wait for an answer and do not ask again: go on another way.";

    /// <summary>
    /// An edit of an idea that contradicts what GitHub has got since (<see cref="Verbs.EditIdea"/>): a For-you card naming the idea
    /// (<c>I381: title</c>) with both versions in its detail, offering <c>Keep mine</c>, <c>Keep GitHub's</c> and <c>Keep the merge</c>
    /// (the default, first). Its subject is the idea's target; nothing is written until it is answered.
    /// </summary>
    public const string IdeaConflict = "idea-conflict";

    /// <summary>
    /// A new idea that fits more than one repo equally (<see cref="Verbs.NoteIdea"/> with <see cref="Verbs.AnyRepo"/>): a For-you card
    /// with one choice per likely repo, <c>File in tianwen</c>, each filing it there. Nothing is created until one is chosen.
    /// </summary>
    public const string IdeaRepo = "idea-repo";

    /// <summary>
    /// An idea is saved, but GitHub did not get every picture of it: its subject is the idea's target, and its choice saves the idea again, which uploads
    /// the ones that are missing. As a Handled line: that choice was pressed on what is no longer an open idea, so nothing was sent.
    /// </summary>
    public const string IdeaPictures = "idea-pictures";

    /// <summary>What the node did for an assistant, as a Handled line: the session, what it did, and the message it acted on.</summary>
    public const string NodeRan = "autopilot-ran";

    /// <summary>A card the watchtower answered or dismissed at the person's word in its chat, as a Handled line: what it did and the words it acted on.</summary>
    public const string PersonsWord = "persons-word";

    /// <summary>
    /// Starts that one cause blocks (a folder Claude Code does not trust, or claude that cannot be run), as one Ring card (PIL191): its subject
    /// is the folder (<c>repo/&lt;folder&gt;</c>) or the node, its detail a line per blocked start and its choices one Start again per start.
    /// </summary>
    public const string StartCause = "start-cause";

    /// <summary>A card kind or a failure cause that came a second time on the same subject, as a Handled task: find the cause, do not press again.</summary>
    public const string RepeatTask = "autopilot-repeat";
}

/// <summary>How long a thing has gone on, as a card or a banner says it: <c>under 1 m</c>, <c>37 m</c>, <c>9 h 37 m</c>, <c>2 d 3 h</c>.</summary>
public static class Waited
{
    public static string Say(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }
        return span.TotalMinutes < 1 ? "under 1 m"
            : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} m"
            : span.TotalDays < 1 ? $"{(int)span.TotalHours} h {span.Minutes} m"
            : $"{(int)span.TotalDays} d {span.Hours} h";
    }

    /// <summary>
    /// A span at the grain a stale line wants: whole minutes under an hour, whole hours under a day, else days and hours (<c>25 m</c>,
    /// <c>10 h</c>, <c>2 d 5 h</c>). The node's digest and the UI's mark both say it, so they never disagree on a number.
    /// </summary>
    public static string Coarse(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }
        return span.TotalHours < 1 ? $"{(int)span.TotalMinutes} m"
            : span.TotalDays < 1 ? $"{(int)span.TotalHours} h"
            : $"{(int)span.TotalDays} d {span.Hours} h";
    }
}

/// <summary>The <see cref="CardChoice.Status"/> values a merge's checks give.</summary>
public static class ChoiceStatus
{
    public const string Passing = "passing";
    public const string Pending = "pending";
    public const string Failing = "failing";

    /// <summary>The PR conflicts with its base: GitHub cannot merge it until the conflict is resolved, by a merge of the base in (the watchtower's, or a go-around's).</summary>
    public const string Conflicting = "conflicting";

    /// <summary>A merge answered while its checks run, or one that joined a merge queue: it goes through by itself once they pass or the queue takes it.</summary>
    public const string Armed = "armed";

    /// <summary>The PR is in its base's merge queue (<see cref="CardChoice.Note"/> says its position): the queue merges it, nothing to press.</summary>
    public const string Queued = "queued";

    /// <summary>The PR is behind its base and GitHub will not merge it as it is: the node brings it up to date (the base merged in and pushed plainly, never a rebase), so the card offers that, not Merge.</summary>
    public const string Behind = "behind";

    /// <summary>GitHub blocks the merge (a required check failed, a review is required, the PR is a draft): <see cref="CardChoice.Note"/> says which. Not a button.</summary>
    public const string Blocked = "blocked";

    /// <summary>A review on GitHub asks for changes. Not a button.</summary>
    public const string ChangesRequested = "changes-requested";

    /// <summary>
    /// The node's own wait: a leg of the flight (a review-notes leg making the review's fixes) is still to fly, and the merge is
    /// refused until it lands; <see cref="CardChoice.Note"/> names the legs. Not a button, and not a failure: it ends by itself (#918).
    /// Since PIL1294 the node no longer keeps a card open for this wait (a Handled line says it); the status stays on the wire
    /// because an older node, or a card written before, still carries it and the views read it.
    /// </summary>
    public const string WaitsForLegs = "waits-for-legs";

    /// <summary>
    /// The node has taken the merge and is working on it: waiting its turn behind another flight of the repo, bringing the PR up to
    /// date, or waiting for its checks. <see cref="CardChoice.Note"/> says which. Not a button: a second press is answered as in progress.
    /// </summary>
    public const string Merging = "merging";

    /// <summary>The PR merged: the card reads Merged for a few seconds, then goes.</summary>
    public const string Merged = "merged";

    /// <summary>
    /// The node would refuse this choice right now (#792): its flight is held (<c>PIL501 is held: waiting for PIL500</c>) or the session it
    /// names is gone (<c>session a1b2c3d4 no longer exists</c>). <see cref="CardChoice.Note"/> says which. Not a button: a client draws
    /// it dead with the note beside it, and the node refuses an answer of it with the same words (nothing pressed on a stale client runs).
    /// The node clears the mark once the choice would run again. Optional on the wire like every status: an older client draws the button
    /// as before and the press is refused with the reason.
    /// </summary>
    public const string Unavailable = "unavailable";

    /// <summary>
    /// What every status is, one row each (#937): whether it is a chip and the tone it is drawn in. A status added is one row here, and the
    /// node and every client read it from it; <c>ChoiceStatusTableTests</c> fails for a status constant with no row.
    /// </summary>
    public static IReadOnlyDictionary<string, ChoiceStatusRow> Rows { get; } = new Dictionary<string, ChoiceStatusRow>(StringComparer.Ordinal)
    {
        // A button: pressed, its checks' tone on it.
        [Passing] = new(Chip: false, ChoiceTone.Pass),
        [Pending] = new(Chip: false, ChoiceTone.Pending),
        [Failing] = new(Chip: false, ChoiceTone.Fail),
        [Conflicting] = new(Chip: false, ChoiceTone.Fail),
        [Behind] = new(Chip: false, ChoiceTone.Fail),
        // A chip: waited on, blocked by what a press cannot move, or done.
        [Armed] = new(Chip: true, ChoiceTone.OnItsWay),
        [Queued] = new(Chip: true, ChoiceTone.OnItsWay),
        [Merging] = new(Chip: true, ChoiceTone.OnItsWay),
        [Blocked] = new(Chip: true, ChoiceTone.Fail),
        [ChangesRequested] = new(Chip: true, ChoiceTone.Fail),
        // A leg wait is the node's own and ends by itself: the tone of checks that run, never the failure's.
        [WaitsForLegs] = new(Chip: true, ChoiceTone.Pending),
        [Merged] = new(Chip: true, ChoiceTone.Pass),
        // Drawn dead with its note, in no tone of its own.
        [Unavailable] = new(Chip: false, ChoiceTone.None),
    };

    /// <summary>
    /// The statuses a choice is not pressed for, which a truth of their own explains: it is waited on (armed, queued, merging, waiting for
    /// its legs), blocked by something a press cannot move (a failed check, requested changes), or done (merged). A client draws it as a chip
    /// in the button's size and place; the node keeps it over <see cref="Unavailable"/>, whose reason is not the more telling one. Read from
    /// <see cref="Rows"/>, so the node and every client agree on what is a chip.
    /// </summary>
    public static bool IsChip(string? status) => status is not null && Rows.TryGetValue(status, out var row) && row.Chip;

    /// <summary>The tone a status is drawn in (<see cref="ChoiceTone.None"/> for none, or a status this build does not know).</summary>
    public static ChoiceTone ToneOf(string? status) => status is not null && Rows.TryGetValue(status, out var row) ? row.Tone : ChoiceTone.None;
}

/// <summary>What a <see cref="ChoiceStatus"/> is to every reader: a chip (not pressed) or a button, and the tone it is drawn in.</summary>
public readonly record struct ChoiceStatusRow(bool Chip, ChoiceTone Tone);

/// <summary>The colour group a choice is drawn in: a client maps each to its palette's pair.</summary>
public enum ChoiceTone
{
    /// <summary>No tone of its own: the plain button.</summary>
    None,

    /// <summary>Its checks pass, or it merged: green.</summary>
    Pass,

    /// <summary>Checks that run, or a wait of the node's own: amber.</summary>
    Pending,

    /// <summary>A check failed, or GitHub refuses the merge as it is: red.</summary>
    Fail,

    /// <summary>The merge is on its way (armed, queued, merging): the violet no other status uses.</summary>
    OnItsWay,
}

/// <summary>
/// How far an armed merge's checks are, said in one form for the node to write into a card's detail and for a client to read
/// back for the Merge button (<c>Merging when checks pass · 6 of 7</c>): the format lives here, in one place.
/// </summary>
public static partial class ArmedProgress
{
    /// <summary><c>6 of 7</c>.</summary>
    public static string Say(int done, int total) => $"{done} of {total}";

    /// <summary>The <c>6 of 7</c> a card's detail says, or null when it says none (a re-run's detail, a card that is not armed).</summary>
    public static string? Read(string? detail) =>
        detail is { Length: > 0 } && Progress().Match(detail) is { Success: true } m ? Say(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(\d{1,4}) of (\d{1,4})\b")]
    private static partial System.Text.RegularExpressions.Regex Progress();
}

/// <summary>Which of the bins a card is in, and so how it reaches the controller.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CardBin>))]
public enum CardBin
{
    /// <summary>Pushed, and waits until someone acts: a stop the watchtower may not resolve, a gate before an irreversible step, a PR to merge.</summary>
    [JsonStringEnumMemberName("ring")]
    Ring,

    /// <summary>A card and a count, no push: a flight landed, a question a worker answered on its own assumption.</summary>
    [JsonStringEnumMemberName("forYou")]
    ForYou,

    /// <summary>What the watchtower or the node did itself: one line, born closed, never a count.</summary>
    [JsonStringEnumMemberName("handled")]
    Handled,
}

/// <summary>Links a card can carry that a client opens inside itself instead of handing to the system.</summary>
public static class InAppLinks
{
    /// <summary>The Fleet page.</summary>
    public const string Fleet = "pilot:fleet";

    /// <summary>Whether <paramref name="link"/> is one a client opens itself.</summary>
    public static bool Is(string link) => link.StartsWith("pilot:", StringComparison.Ordinal);
}

/// <summary>Whether a card still waits.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CardState>))]
public enum CardState
{
    [JsonStringEnumMemberName("open")]
    Open,

    [JsonStringEnumMemberName("closed")]
    Closed,
}

/// <summary>
/// A pairing as its window shows it (<see cref="CardRow.Pairing"/>): two machines each show a code, and a person types each on the other one, which compares it with its own. The code that is waited for here is never
/// in it, as every program on this machine can read a card.
/// </summary>
public sealed record PairingRow
{
    /// <summary>What the other machine is called, <c>SE1</c> (<see cref="MachinePrefixes"/>).</summary>
    public required string Name { get; init; }

    /// <summary>The code to type on the other machine, as it is shown (<c>123 456</c>); null while this one has none to show yet.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Show { get; init; }

    /// <summary>Whether the code that the other machine shows is to be typed here: the card's choice that asks for words (<see cref="CardChoice.AsksFor"/>) sends it.</summary>
    public bool Waits { get; init; }

    /// <summary>What a person has to know before they type, as that another machine of this name leaves the fleet for this one; null when there is nothing. The card's summary says it too then.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Warning { get; init; }

    /// <summary>
    /// Whether the node is looking at the code that was typed on <paramref name="card"/>, a pairing's. An answer closes its card before that, with the choice as its outcome, and a wrong code opens it again: until then
    /// it is not over, though it is closed.
    /// </summary>
    public static bool IsLookedAt(CardRow card) =>
        card.Answering is not null || card.State == CardState.Closed && card.Choices.FirstOrDefault(c => c.AsksFor is not null) is { } yes && card.Outcome == yes.Label;
}
