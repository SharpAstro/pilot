using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>
/// Every command a client sends: a verb on a target, posted to <c>POST /api/v1/commands</c>. Every button in every
/// client is one of these (<c>answer card</c>, <c>say session</c>, <c>tell watchtower</c>), so one route carries them
/// all and the black box records each with who sent it.
/// </summary>
public sealed record CommandRequest
{
    /// <summary>What to do: <c>note</c>, <c>answer</c>, <c>say</c>.</summary>
    public required string Verb { get; init; }

    /// <summary>What to do it to: <c>node</c>, <c>session/&lt;id&gt;</c>, <c>card/&lt;id&gt;</c>.</summary>
    public required string Target { get; init; }

    /// <summary>The verb's words, in order, as a CLI would pass them. Empty when it takes none.</summary>
    public string[] Args { get; init => field = value ?? []; } = [];

    /// <summary>Who sends it: a client (<c>gui</c>, <c>cli</c>) or a session's name. Required, for the black box.</summary>
    public required string Who { get; init; }

    /// <summary>
    /// Whether a Claude session sent it: the <c>pilot</c> CLI sets it when <c>CLAUDECODE</c> is in its environment, and
    /// <c>pilot mcp</c> always does (an MCP client is a Claude session). A GUI click never does. With <see cref="Who"/> it
    /// tells the node who is asking (the person, an assistant, the lookout, a flight's session): see <c>Standing</c> on the node.
    /// Without it nobody is the person yet: the node looks at the process where that matters (<see cref="Seen"/>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Agent { get; init; }

    /// <summary>
    /// The label of the LAN grant the command came in under, set by the node's route and never read from the wire (a
    /// client cannot name itself a grant, or pass for one): null for a command from this machine.
    /// </summary>
    [JsonIgnore]
    public string? Grant { get; init; }

    /// <summary>The key of the machine that <see cref="Grant"/> is of, set by the node's route as well: what it has the node go on with ends when the machine may not command this one any more. Null as that is.</summary>
    [JsonIgnore]
    public string? Machine { get; init; }

    /// <summary>
    /// Whether the machine whose <see cref="Grant"/> it is belongs to this one's fleet (<c>NodeLan.IsOfFleet</c>), set by the node's route as that is and never read from the wire. A grant lets a machine
    /// command this node. What the machines of a fleet do together, keeping one count and handing flights over, is for those of the fleet.
    /// </summary>
    [JsonIgnore]
    public bool OfFleet { get; init; }

    /// <summary>
    /// The device it came from over a remote connection (#774), by what it is called here; null for one that did not. Set by the node's route and never read from the wire. What such a command may do is a
    /// short list, and what it did is marked with this name.
    /// </summary>
    [JsonIgnore]
    public string? Remote { get; init; }

    /// <summary>Whether the person approved it for the device it came from (<see cref="Remote"/>), by itself or for that device's session (#774). Set by the node and never read from the wire.</summary>
    [JsonIgnore]
    public bool IsApproved { get; init; }

    /// <summary>Whether it is the person's answer in the Claude app, which the node had from Claude Code itself (#774). Set by the node and never read from the wire.</summary>
    [JsonIgnore]
    public bool InClaude { get; init; }

    /// <summary>
    /// The message the sender acted on, in its own words (<c>pilot merge … --why "…"</c>): what an assistant says it was
    /// asked to do. Kept in the black box and on the card an assistant's your-only command raises or leaves behind (#208);
    /// empty or null when none was given.
    /// </summary>
    public string? Why { get; init; }

    /// <summary>The Claude session id of the caller (<c>CLAUDE_CODE_SESSION_ID</c>), sent by a verb that acts on the caller's own session (<see cref="Verbs.ReportState"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SessionId { get; init; }

    /// <summary>
    /// The image a <see cref="Verbs.Raise"/> card carries, or a <see cref="Verbs.Tell"/> sends to the watchtower (its path is told after the words), as <c>&lt;id&gt;.&lt;ext&gt;</c> of a copy the node holds (uploaded through
    /// <see cref="NodeWire.AttachmentsRoute"/>, or a leg's artifact copy). Optional: a raise without it is the form it always was.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Attachment { get; init; }

    /// <summary>
    /// What settles the card a <see cref="Verbs.Raise"/> makes (pilot #2220), as typed: <c>flight:&lt;repo&gt;#&lt;n&gt;</c>, <c>merged:&lt;owner/repo&gt;#&lt;n&gt;</c>,
    /// <c>closed:&lt;repo&gt;#&lt;n&gt;</c> or <c>landed:&lt;CODE&gt;</c> (<see cref="CardRow.SettledBy"/>). Optional: a raise without it is the form it always was.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SettledBy { get; init; }

    /// <summary>
    /// Names this one attempt at the command: the CLI fills it with a fresh id per invocation, or with the one the caller
    /// gives it (<c>PILOT_REQUEST_ID</c>) to retry a command that timed out. The node runs a command with an id it has
    /// seen once, and answers a repeat with the first's result (waiting for it if it is still running). The GUI gives
    /// every chat send a fresh id, and a say carries it on to the session's delivery, so a retried send reaches the
    /// session once. Null for a client that does not retry (a card's button): every send runs.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RequestId { get; init; }

    /// <summary>
    /// Set by the node when it let an assistant's your-only command through directly, so the command's
    /// result and its black-box line say so. Never read from the wire: a client cannot claim it.
    /// </summary>
    [JsonIgnore]
    public bool Autopilot { get; init; }

    /// <summary>
    /// Set by the node when it took the watchtower's answer or dismissal of a card as the person's word in its chat: the words
    /// of their message it matched. The checks keyed on the watchtower's name let such a command through. Never read from the
    /// wire: a client cannot claim it.
    /// </summary>
    [JsonIgnore]
    public string? PersonsWord { get; init; }

    /// <summary>
    /// Set by the node when it saw an assistant behind a command that did not say so (<c>CallerChain</c>): what it went by, which the refusal or the Handled line says too, as it may be the person who reads it.
    /// Never read from the wire.
    /// </summary>
    [JsonIgnore]
    public string? Seen { get; init; }

    /// <summary>
    /// Whether the node saw no session of this machine above who sent it, though it is an assistant's: by its own word, or because nobody else was seen either. Never on the wire: the node sets it as it
    /// looks (CallerChain).
    /// </summary>
    [JsonIgnore]
    public bool Unseen { get; init; }

    /// <summary>
    /// Whether <see cref="Who"/> is the name of a session of this node's, running or not, that the node did not see above who sent it. It is held to what that session may do, and what the name alone gives
    /// (<c>Standing.ByName</c>, the watchtower's word) is not given for it. Never on the wire, as <see cref="Unseen"/>.
    /// </summary>
    [JsonIgnore]
    public bool NameNotSeen { get; init; }

    /// <summary>
    /// What of the session's sent the command in its place, as a refusal says it: a job, a program that it ran, or a script; null where the session gave it itself. The code that runs there may be anybody's, so what the session's name
    /// alone gives is not given for it either. Never on the wire, as <see cref="Unseen"/>.
    /// </summary>
    [JsonIgnore]
    public string? Through { get; init; }

    /// <summary>Whether what goes by the name in <see cref="Who"/> goes for this command: nothing speaks against its being that session's own word.</summary>
    [JsonIgnore]
    public bool IsItsOwn => !NameNotSeen && Through is null;
}

/// <summary>What became of a command: the response to its post, and a <see cref="CommandResultEvent"/> on the stream.</summary>
public sealed record CommandResult
{
    public required string Verb { get; init; }

    public required string Target { get; init; }

    public required string Who { get; init; }

    /// <summary>Whether the node did it.</summary>
    public required bool Ok { get; init; }

    /// <summary>Why not, when <see cref="Ok"/> is false.</summary>
    public string? Error { get; init; }

    /// <summary>
    /// Which way a verb that can go more than one way went, when it did: <c>say session</c> answers
    /// <see cref="SayWays.Resumed"/> or <see cref="SayWays.Relayed"/>. Null for a verb that goes one way only. A refusal carries one
    /// only when it was no verdict on the command, or to say how a push was refused, or that a <c>card-show</c>'s card is not on the node (<see cref="RefusalWays"/>).
    /// </summary>
    public string? Way { get; init; }

    /// <summary>
    /// The session id the target has now, when the command gave it one: a <c>say</c> that resumed a background session
    /// continues it under its own id, or under a copy's where Claude Code made one, and the session's row follows it.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>What the command made, when it made something with an id of its own: a <c>run</c>'s job (<c>j3</c>).</summary>
    public string? Made { get; init; }

    /// <summary>A <c>tidy-idea</c>'s proposal; null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IdeaTidyProposal? Tidy { get; init; }

    /// <summary>A <c>propose-milestone</c>'s answer; null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MilestoneProposal? Milestones { get; init; }

    /// <summary>A <c>check-ready</c>'s answer; null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReadinessResult? Readiness { get; init; }

    /// <summary>A <c>maintenance</c> run's items and kept counts; null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MaintenanceReport? Maintenance { get; init; }

    /// <summary>A <c>break-up-issue</c>'s proposal; null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BreakUpProposal? BreakUp { get; init; }

    /// <summary>A <c>suggest-milestones</c>'s answer; null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MilestoneSuggestions? Suggestions { get; init; }

    /// <summary>A <c>note-idea</c>'s filed idea, as its row; null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IdeaRow? Idea { get; init; }

    /// <summary>An <c>archived-flights</c>'s page of the archive's index; null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArchivedFlightsPage? ArchivedFlights { get; init; }

    /// <summary>A <c>designs</c>'s list, newest first; null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DesignList? Designs { get; init; }

    /// <summary>A <c>design-show</c>'s design, whole; null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DesignDetail? Design { get; init; }

    /// <summary>A <c>card-show</c>'s card, open or closed (PIL1716); null for any other command, and when the node does not know the id (then <see cref="Error"/> says what to do).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CardRow? Card { get; init; }

    /// <summary>A <c>design-renders</c>'s pictures, as bytes (PIL1186); null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DesignRenders? DesignRenders { get; init; }

    /// <summary>A <c>design-files</c>'s files, as bytes (PIL1164); null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DesignFileSet? DesignFiles { get; init; }

    /// <summary>A <c>design-chat</c>'s feed (PIL1151); null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChatPage? DesignChat { get; init; }

    /// <summary>An <c>archived-flight</c>'s flight, whole; null for any other command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArchivedFlight? ArchivedFlight { get; init; }

    /// <summary>
    /// What a <c>plane-git</c> printed (status, a diff, a log, what a commit or merge did), capped, or what a <c>create-flight</c> could not read of the flight's
    /// needs (#255: the repo property <c>pilot-needs</c> GitHub did not answer for, a need that did not parse); only in the reply, never on the stream or in the
    /// journal. Null for any other command, and for a create that read everything.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Output { get; init; }

    /// <summary>The setting's row as it stands after a <c>set node</c> that saved it, so a page shows it from the answer; null for any other command or a refusal.</summary>
    public SettingRow? Setting { get; init; }

    /// <summary>Whether the node ran it as an assistant's your-only command directly (<see cref="CommandRequest.Autopilot"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Autopilot { get; init; }

    /// <summary>
    /// The class of a refused <c>merge</c> or <c>rerun-checks</c> (<see cref="MergeRefusal"/>), given where the refusal was made; null for
    /// any other result. Node-internal: never on the wire.
    /// </summary>
    [JsonIgnore]
    public MergeRefusal? Refusal { get; init; }

    /// <summary>
    /// When GitHub's rate limit that refused the command resets (<see cref="RefusalWays.RateLimited"/>), as gh gave it; null when it gave none
    /// or the refusal was no rate limit. Carried by the result itself, so a caller waits for its own refusal's reset, never another command's
    /// (PIL1390). Node-internal: never on the wire.
    /// </summary>
    [JsonIgnore]
    public DateTimeOffset? RateLimitResetAt { get; init; }

    /// <summary>The message the sender acted on (<see cref="CommandRequest.Why"/>), when it gave one.</summary>
    public string? Why { get; init; }

    /// <summary>
    /// Set when the command is queued, not done: it has waited for a commander's lock past the patience, and this says what holds
    /// it (<c>waiting for merge flight/TIA1 (since 14:03:07)</c>). The command runs once the lock frees, and its outcome comes on the stream and on a Handled card.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Waiting { get; init; }

    /// <summary>The result a queued command ends with, for the node's own use (a retry by its request id is handed it); never on the wire.</summary>
    [JsonIgnore]
    public Task<CommandResult>? Later { get; init; }

    /// <summary>
    /// The number of the <see cref="CommandResultEvent"/> that carries this result on the stream, so the client that
    /// posted the command can tell its own result from another client's.
    /// </summary>
    public required long Seq { get; init; }
}

/// <summary>The standard messages a person's button tells the watchtower, one constant each, so no UI builds the words.</summary>
public static class WatchtowerAsks
{
    /// <summary>The panel's <b>Clean up</b>: the tidy-up the person asks of the watchtower (issue #706).</summary>
    public const string CleanUp =
        "Clean up, at the person's request: close or dismiss cards that need nothing now (their session, leg, flight or PR is already gone or done), " +
        "stop sessions past their purpose with `session end` and a reason, and reply with one line per thing you did. Answer no person-only card.";

    /// <summary>The flight's <b>Ask the watchtower</b> (#736): why a stale flight is not moving and what moves it, answered on the flight with a For-you card.</summary>
    public static string WhyNotMoving(string code, string summary) =>
        $"Flight {code} has gone stale: {summary} Why is this not moving, and what moves it? Answer on the flight with a For-you card about it.";
}

/// <summary>The verbs and targets the node knows.</summary>
public static class Verbs
{
    /// <summary><c>note node &lt;text&gt;</c>: keeps a note on the node, which every client sees.</summary>
    public const string Note = "note";

    /// <summary>
    /// <c>say session/&lt;id&gt; &lt;text&gt;</c>: delivers the text to a Claude session on this machine, by its row's
    /// <see cref="SessionRow.Id"/>. The result's <see cref="CommandResult.Way"/> says how it went.
    /// </summary>
    public const string Say = "say";

    /// <summary>
    /// <c>chat-now watchtower &lt;send id&gt;</c>: cancels the turn the watchtower is on and has the queued message with that send id
    /// (<see cref="TranscriptEntry.SendId"/>, <see cref="ChatPage.QueuedIds"/>) answered next. Refused, with the reason, when nothing is
    /// running or the send id is not queued.
    /// </summary>
    public const string ChatNow = "chat-now";

    /// <summary>
    /// <c>watchtower-model watchtower &lt;pair&gt;</c> (PIL1859): switches the watchtower's model and effort, as <c>opus-high</c>, <c>sonnet-medium</c> or a
    /// bare model. The node saves this node's own watchtower-range as the pair up to the higher of the pair and the current max, so every start and
    /// resume reads it; the idle stream watchtower is relaunched on <c>--resume</c> of the same session at its next idle, never mid-turn.
    /// The answer says what it runs on now and when it switches. Refused, with the reason, for a bad pair, effort max, or a call from a session.
    /// </summary>
    public const string WatchtowerModel = "watchtower-model";

    /// <summary>
    /// <c>session-interrupt watchtower</c> or <c>session-interrupt session/&lt;id&gt;</c> (#1848): stops the turn a stream session is on, as the
    /// CLI's Esc does; messages queued behind it stay queued and are read next. Refused, with the reason, when nothing runs, a stop was
    /// written for this turn already, the session has ended or is unknown, or it is not a stream session (a <c>claude --bg</c> session takes no
    /// interrupt from the node). The chat page says <see cref="ChatPage.Stopping"/> and then <see cref="ChatPage.Stopped"/> from the node's own state.
    /// </summary>
    public const string SessionInterrupt = "session-interrupt";

    /// <summary>
    /// <c>answer-ask watchtower &lt;request id&gt; allow|deny|answer [words]</c>: answers a permission prompt or a question the watchtower waits on
    /// (<see cref="ChatPage.Asks"/>, PIL855): <c>allow</c> lets the tool run, <c>deny</c> refuses it with the words as the reason, and
    /// <c>answer</c> takes the JSON object of a question's answers (question text to the chosen label; several labels of a multi-select
    /// question joined by a comma). Answered once: a second answer to the same request is refused. The person's alone, from the chat's panel or the ask's card.
    /// <c>answer-ask session/&lt;row id&gt; &lt;ask id&gt; allow|deny|answer [words]</c> answers the same way what a session of the node's asks,
    /// whose hook the node holds (pilot #2243); it takes no <c>always</c>, whose rules are the watchtower's.
    /// </summary>
    public const string AnswerAsk = "answer-ask";

    /// <summary>
    /// <c>revoke-allow watchtower &lt;rule id&gt;</c>: drops one of the watchtower's always-allow rules (<see cref="ChatPage.Allowed"/>, PIL1857), so the
    /// same call asks again. Refuses an unknown id, naming the kept ones. The person's alone, as <see cref="AnswerAsk"/> is.
    /// </summary>
    public const string RevokeAllow = "revoke-allow";

    /// <summary>
    /// <c>compact session/&lt;id&gt; [focus…]</c>: compacts an idle background session's conversation (Claude Code's
    /// <c>/compact</c>, the focus what its summary keeps), resuming it with that as its next turn. A session mid-turn or
    /// interactive is refused.
    /// </summary>
    public const string Compact = "compact";

    /// <summary>
    /// <c>create-flight repo/&lt;path&gt; &lt;issue&gt; [title…]</c>: a flight on that issue of the repo checked out at the
    /// path, coded by the node, with its plane (worktree and branch) made from the repo's default branch. With <see cref="AfterFlag"/> it is made already held on
    /// another flight, so nothing of it starts until that one has landed.
    /// </summary>
    public const string CreateFlight = "create-flight";

    /// <summary><c>connect flight/&lt;code&gt; &lt;other&gt;</c>: the flight holds until the other has landed.</summary>
    public const string Connect = "connect";

    /// <summary>
    /// <c>disconnect flight/&lt;code&gt; &lt;other&gt; [--anyway]</c>: undoes a <see cref="Connect"/>, on this node or a peer. The wait and the
    /// package waits it produced go, and the flight flies when nothing else holds it. A connection that was the controller's answer to an
    /// overlap is refused with why, and goes with <see cref="AnywayFlag"/>, which is the person's alone.
    /// </summary>
    public const string Disconnect = "disconnect";

    /// <summary>
    /// <c>fly-anyway flight/&lt;code&gt;</c>: the flight stops waiting for the packages it is held for (a connection's release
    /// that nuget.org does not serve, or never will), and flies when nothing else holds it.
    /// </summary>
    public const string FlyAnyway = "fly-anyway";

    /// <summary>
    /// <c>branch-retry flight/&lt;code&gt; [more codes]</c> (PIL1265): clears the refused-delete record of each named landed flight, live or archived,
    /// so the next landed-branch sweep pushes its delete once more. It pushes nothing itself.
    /// </summary>
    public const string BranchRetry = "branch-retry";

    /// <summary>
    /// <c>flight-follow-up flight/&lt;code&gt; &lt;repo&gt; &lt;title&gt; &lt;body&gt; [--package]</c> (PIL1340): opens an issue in another repo (<c>owner/name</c>, cloned beside the flight's own or under a repo root) for a follow-up the
    /// flight cannot do itself, and keeps it on the flight's row so status and the PR body list it. The flight's own repo and a landed flight are refused; the same repo
    /// and title again answers with the issue already recorded and opens nothing.
    /// </summary>
    public const string FlightFollowUp = "flight-follow-up";

    /// <summary>
    /// <c>ensure-follow-ups flight/&lt;code&gt;</c> (PIL1340): makes the flight of each follow-up a landed flight recorded in another repo that still has none, here or on a fleet
    /// node. It is what the For-you card of a landed flight with follow-ups left without a flight offers.
    /// </summary>
    public const string EnsureFollowUps = "ensure-follow-ups";

    /// <summary>The fourth argument of <see cref="FlightFollowUp"/> when the filing flight waits for the other repo's release of the change as a published package: that repo's flight is made when it is recorded, not at land.</summary>
    public const string PackageFlag = "--package";

    /// <summary>
    /// An argument of <see cref="FlightFollowUp"/> after the body, followed by the key of the review point the follow-up is for (<c>R1.6</c>): a second follow-up
    /// for that point is answered with the first, and the merge links the point to it instead of filing it again (pilot #1507).
    /// </summary>
    public const string PointFlag = "--point";

    /// <summary>
    /// An argument of <see cref="FlightFollowUp"/> after the body, followed by the number of an issue that already exists in the named repo (PIL1783): the flight
    /// records it, with its <see cref="PointFlag"/> point, and opens no issue. Title and body may then be empty strings, standing for absent.
    /// </summary>
    public const string IssueFlag = "--issue";

    /// <summary>
    /// <c>flight-priority flight/&lt;code&gt; &lt;urgent|high|medium|low|none&gt;</c>: writes the Priority field of the flight's issue
    /// (<c>none</c> clears it) and puts the level on the flight's row. Refused, naming the <c>pilot: priority</c> label, where the repo has no field.
    /// </summary>
    public const string FlightPriority = "flight-priority";

    /// <summary>
    /// <c>flight-order flight/&lt;code&gt; &lt;urgent|high|medium|low|none&gt; [before|after &lt;code&gt;]</c> (pilot #260): puts the flight at that level (writing the
    /// issue's Priority field as <see cref="FlightPriority"/> does when the level changes) and before or after another flight of this node at that level, or
    /// first in the level with no neighbour named. The place is stored on <see cref="FlightRow.QueuePlace"/> and admission takes it inside the level
    /// (<see cref="QueueOrder.Of"/>): only the flight named is given one (<see cref="QueuePlace.Given"/>). A place behind a flight that waits for this one,
    /// or ahead of one it waits for, is refused.
    /// </summary>
    public const string FlightOrder = "flight-order";

    /// <summary>
    /// <c>receive-flight flight/&lt;code&gt; &lt;FlightMove as JSON&gt;</c> (#376): another node of the fleet hands this one a flight, with its whole
    /// record (<see cref="FlightMove"/>). Only from a machine of the fleet (<see cref="CommandRequest.OfFleet"/>; a node over SSH, which is in none, takes it under a grant), and only by a node that is not in maintenance and has
    /// <c>accept-fleet-flights</c> on. The node makes the plane from the pushed branch, puts the flight, its legs and its open
    /// cards, records where it came from (<see cref="FlightRow.MovedFrom"/>), and the flight goes on with its next leg.
    /// </summary>
    public const string ReceiveFlight = "receive-flight";

    /// <summary>
    /// <c>admission-claim node &lt;node&gt; &lt;key&gt; &lt;label&gt; &lt;model&gt; &lt;role&gt; [flight]</c>: a node of the fleet asks the node that holds the Opus count for a slot
    /// (a lease, kept while the sender renews it with <see cref="AdmissionSync"/>). Answered ok when the lease is taken, else refused with the wait's reason. Taken from a machine of the fleet alone
    /// (<see cref="CommandRequest.OfFleet"/>), as the other verbs of the shared counts are.
    /// </summary>
    public const string AdmissionClaim = "admission-claim";

    /// <summary>
    /// <c>admission-sync node &lt;node&gt; [key|label|model]…</c>: a node tells the holder of the count which Opus sessions it has now; its leases become
    /// exactly those, renewed, so a session that ended frees its slot at once.
    /// </summary>
    public const string AdmissionSync = "admission-sync";

    /// <summary>
    /// <c>admission-setting node &lt;key&gt; [value…]</c>: a node of the fleet sets <c>opus-cap</c> or <c>one-flight-per-repo</c> on the node that holds
    /// them for the fleet (<c>set</c> itself is this machine's alone).
    /// </summary>
    public const string AdmissionSetting = "admission-setting";

    /// <summary>
    /// <c>ci-reserve node &lt;repo&gt; &lt;branch&gt; &lt;head&gt; &lt;jobs&gt;</c> (PIL987): a node asks the keeper of the fleet's CI reservations for room for the
    /// jobs of a run about to start. Answered ok when reserved, else refused with the words that say why. From a machine of the fleet alone.
    /// </summary>
    public const string CiReserve = "ci-reserve";

    /// <summary>Whether <paramref name="verb"/> is one of the fleet admission verbs.</summary>
    public static bool IsAdmission(string verb) => verb is AdmissionClaim or AdmissionSync or AdmissionSetting;

    /// <summary>
    /// <c>move-flight flight/&lt;code&gt;</c> (#376): hand the flight to the best willing node of the fleet now, as a node in maintenance does
    /// at a leg boundary: the plane is made safe (clean, pushed fast-forward only, the remote's head read back equal to the plane's),
    /// the flight is sent with <see cref="ReceiveFlight"/>, and this node stops flying it. Refused when a leg is flying; any failure
    /// leaves the flight here with <see cref="FlightRow.MoveFailure"/> saying why and a card offering to move it again.
    /// </summary>
    public const string MoveFlight = "move-flight";

    /// <summary>
    /// <c>adopt-flight flight/&lt;code&gt; &lt;node&gt;</c> (#894): take over a flight whose node has been silent longer than <c>adopt-after</c>, from
    /// this node's last copy of that node's flights and legs. The plane is made from the branch the old node pushed, the flight says it was
    /// adopted from that node (<see cref="FlightMoved.Adopted"/>), a leg that was flying there is planned again so it restarts here, and
    /// the issue and the PR say who adopted it from whom. Refused while the node answers or was heard within <c>adopt-after</c>, and for a node of a machine outside the fleet.
    /// </summary>
    public const string AdoptFlight = "adopt-flight";

    /// <summary>
    /// The arg a <c>create-flight</c> may carry after its item: create it although the item carries another node's
    /// <c>pilot node:</c> label. It is no part of the title.
    /// </summary>
    public const string AnywayFlag = "--anyway";

    /// <summary>
    /// <c>--unblocks=&lt;code&gt;/&lt;leg&gt;</c> on <c>create-flight</c> (#1721): the new flight unblocks that flying leg of the same repo, which is held for it.
    /// Carried as one word, so it is never read as a title word.
    /// </summary>
    public const string UnblocksFlag = "--unblocks";

    /// <summary>
    /// <c>--after=&lt;code&gt;</c> on <c>create-flight</c> (PIL1853): the new flight is made already held on that flight (of this node or a reachable peer), so nothing
    /// of it starts, not even its planner, until that flight has landed. A landed flight is nothing to wait for. Carried as one word, so it is never read as a title word.
    /// </summary>
    public const string AfterFlag = "--after";

    /// <summary>
    /// <c>--on=&lt;node&gt;</c> on <c>create-flight</c> (#255): make the flight on that node (this one or a peer, judged alone: granted, reachable, out of maintenance, willing, with a
    /// checkout), over its taints. Carried as one word, so it is never read as a title word.
    /// </summary>
    public const string OnFlag = "--on";

    /// <summary>
    /// <c>--needs=&lt;key[=value]&gt;</c> on <c>create-flight</c> (#255), repeatable: what the node that flies it must have (a label of that key, and value when given). It replaces the repo
    /// property <c>pilot-needs</c> and the issue's <c>pilot needs:</c> labels. Carried as one word per need.
    /// </summary>
    public const string NeedsFlag = "--needs";

    /// <summary>
    /// <c>--to=&lt;node&gt;</c> on <c>move-flight</c> (#255): hand the flight to that node alone, judged by the flight's needs over its taints (the person named it). Carried as one word.
    /// A node below the wire that takes it would ignore it and pick another, so the client sends it only to a node at <c>PlacementWire.MinWire</c> or newer.
    /// </summary>
    public const string ToFlag = "--to";

    /// <summary>
    /// <c>--placed-from=&lt;node&gt;</c> on <c>create-flight</c> (#255): sent by the node that routed the create, which the receiver records as where it was asked
    /// first and never routes again. Not for a person to type.
    /// </summary>
    public const string PlacedFromFlag = "--placed-from";

    /// <summary>
    /// <c>--placed-by=&lt;source&gt;</c> on <c>create-flight</c> (#255): what gave the routed flight its needs (<see cref="FlightPlacement"/>'s source), so the receiver records
    /// the same words. Not for a person to type.
    /// </summary>
    public const string PlacedByFlag = "--placed-by";

    /// <summary>
    /// <c>land flight/&lt;code&gt;</c>: its work is in. Its worktree is removed when it is clean (never when it holds
    /// changes); its branch and code are kept, and flights connected to it are cleared.
    /// </summary>
    public const string Land = "land";

    /// <summary>
    /// <c>withdraw-flight flight/&lt;code&gt; &lt;why…&gt;</c> (PIL1111): ends a mistaken flight that never did any work. Its sessions end, its plane and
    /// branch (local, and on origin when pushed and holding nothing) go, and its row is closed as withdrawn, not landed, which frees its code.
    /// A landed flight, one with a PR or a merged PR, one with commits past its base (here or on origin) and one whose plane holds uncommitted
    /// changes are refused, each naming what was found. The why is required and goes on the Handled card.
    /// </summary>
    public const string WithdrawFlight = "withdraw-flight";

    /// <summary>
    /// The arg of <see cref="WithdrawFlight"/> that also closes the flight's issue (#1929): after a successful withdrawal the node closes the issue with a
    /// comment saying who withdrew the flight and why. A tracker the node cannot close leaves the issue open and the Handled card says so.
    /// </summary>
    public const string CloseIssueArg = "close-issue";

    /// <summary>
    /// <c>nothing-to-plan flight/&lt;code&gt; &lt;evidence…&gt;</c> (#1929): the planner found that its flight has nothing to plan (the issue is already done on main), and names
    /// the evidence. One Ring card of the flight offers Withdraw, Withdraw and close the issue, and Plan again; the planner's session is ended by the node, and the
    /// planner ladder starts no fresh planner while the card stands. Refused with no evidence, on a landed or held flight, one with a PR and one with legs.
    /// With <see cref="FixPrArg"/> (#2167) the evidence names an open PR that holds the whole fix: the flight waits for its merge, with no card.
    /// </summary>
    public const string NothingToPlan = "nothing-to-plan";

    /// <summary>The prefix of a leading argument of <see cref="NothingToPlan"/> that names the PR holding the whole fix: <c>pr=12</c>.</summary>
    public const string FixPrArg = "pr=";

    /// <summary>The prefix of a leading argument of <see cref="NothingToPlan"/> that names the PR's commit that is the fix, with <see cref="FixPrArg"/>: <c>commit=1a2b3c4</c>.</summary>
    public const string FixPrCommitArg = "commit=";

    /// <summary>
    /// <c>plan-leg flight/&lt;code&gt; name=… goal=… done-when=… [check=…] [ci-differs=…] [new-tests=…] [budget=…] [model=…] [effort=…] [item=…]…</c>:
    /// a leg at the end of the flight's order, or a planned leg of that name replaced.
    /// </summary>
    public const string PlanLeg = "plan-leg";

    /// <summary>
    /// <c>remove-leg flight/&lt;code&gt;/&lt;leg&gt; [why…]</c>: a planned leg taken out of the flight; the legs after it keep their
    /// order. Refused for one flying, done or failed. A Handled card says it went and why.
    /// </summary>
    public const string RemoveLeg = "remove-leg";

    /// <summary>
    /// <c>start-leg flight/&lt;code&gt;/&lt;leg&gt;</c>: a fresh background worker on the leg, in the flight's plane, briefed
    /// from it. The legs before it must be done.
    /// </summary>
    public const string StartLeg = "start-leg";

    /// <summary>
    /// <c>validate-leg flight/&lt;code&gt;/&lt;leg&gt; go|no-go [report…]</c>: what a leg's validator answers after reading the leg against
    /// the tree the earlier legs left. Go starts the leg's worker; no-go keeps the leg planned and rings with the report.
    /// Accepted only from the leg's validator or a person, and only while the validation is pending.
    /// </summary>
    public const string ValidateLeg = "validate-leg";

    /// <summary><c>check flight/&lt;code&gt;/&lt;leg&gt; &lt;item number or its text&gt; [undo]</c>: ticks a step of its checklist.</summary>
    public const string Check = "check";

    /// <summary>
    /// <c>finish-leg flight/&lt;code&gt;/&lt;leg&gt; done|failed|retired|accepted|verified [report…]</c>. Retired ends a flying leg stopped on the controller's or the owner's word: done in the row with its report starting <c>retired:</c>, a Handled line and no card, and the flight goes on. Done only with every step ticked and its
    /// check, rerun by the node in the plane, passing. Accepted takes a failed leg's read as it is (the controller's, never
    /// its worker's or the watchtower's): the leg is done, its failure kept in the report, and the flight goes on. Verified
    /// (anyone's) finishes a failed leg only when its steps are ticked, its plane is clean and matches its pushed branch, and
    /// its check passes there; the node refuses it otherwise, naming what did not hold.
    /// Pushed-with-lease and merged-with-origin are the controller's too, for a failed leg whose push-blocked card says its rebased
    /// branch cannot go up plain: the first (given the sha origin held, <c>pushed-with-lease &lt;sha&gt;</c>) reruns the check and pushes with
    /// <c>--force-with-lease=&lt;branch&gt;:&lt;sha&gt;</c>; the second merges origin's branch into the plane, reruns the check and pushes plain
    /// (a conflict sends the leg round again). Each marks the leg done and the flight goes on; both are refused to workers and the watchtower.
    /// </summary>
    public const string FinishLeg = "finish-leg";

    /// <summary>
    /// <c>wait-leg flight/&lt;code&gt;/&lt;leg&gt; [path=&lt;file&gt;] [until=&lt;ISO time&gt;] [why…]</c>: the flying leg's worker waits on a file or a time
    /// with no job; it ends its turn and the node wakes it once when it comes. Needs a file or a time, and a time not past.
    /// </summary>
    public const string WaitLeg = "wait-leg";

    /// <summary>
    /// <c>go-around flight/&lt;code&gt;/&lt;leg&gt; &lt;why…&gt;</c>: its worker stopped and a fresh one started, briefed from the
    /// leg, the plane's diff so far and why; never the last worker's conversation.
    /// </summary>
    public const string GoAround = "go-around";

    /// <summary>
    /// <c>hold-for-follow-up flight/&lt;code&gt;/&lt;leg&gt;</c> (PIL1552): the failed leg's flight waits for the flight of its <c>--package</c> follow-up (made when it has none and
    /// connected to it), and the leg goes back to planned, so it starts again with a fresh worker once the package is on nuget.org.
    /// </summary>
    public const string HoldForFollowUp = "hold-for-follow-up";

    /// <summary>
    /// <c>run-anyway card/&lt;id&gt;</c> (#224): the person overrules the script review of a script-refused or script-unreviewed card. The same text, shell and folder runs
    /// from then on without a review; a session's job is queued as that session's, a leg's check runs again. The person's alone: an assistant's is a confirm card unless
    /// autopilot is on, and the watchtower, an investigator and a flight's session are refused it (<c>Standing.Refusal</c>).
    /// </summary>
    public const string RunAnyway = "run-anyway";

    /// <summary>
    /// <c>merge flight/&lt;code&gt; &lt;head&gt; [squash|rebase|merge]</c>: the flight's PR merged on GitHub, guarded on the head
    /// the controller reviewed, then the flight landed.
    /// </summary>
    public const string Merge = "merge";

    /// <summary>
    /// <c>rerun-checks flight/&lt;code&gt; &lt;head&gt; [squash|rebase|merge]</c>: the failed runs of the flight's PR run again
    /// (<c>gh run rerun --failed</c>), and the merge waits for them as a merge pressed while checks run does.
    /// </summary>
    public const string RerunChecks = "rerun-checks";

    /// <summary>
    /// <c>open-pr flight/&lt;code&gt; [title…]</c>: the plane's branch pushed and its PR opened against its base, titled with
    /// the code, its body the legs and <c>Closes #&lt;issue&gt;</c>. A PR already open for the branch is taken as it is.
    /// </summary>
    public const string OpenPr = "open-pr";

    /// <summary><c>add-artifact flight/&lt;code&gt;/&lt;leg&gt; &lt;path or URL&gt; [title…]</c>: something to look at, on the leg.</summary>
    public const string AddArtifact = "add-artifact";

    /// <summary>
    /// <c>answer card/&lt;id&gt; &lt;choice number or label&gt;</c>: runs the choice's command as the one who answers, and
    /// closes the card when it was done.
    /// </summary>
    public const string Answer = "answer";

    /// <summary><c>dismiss card/&lt;id&gt; [why…]</c>: closes the card with nothing done.</summary>
    public const string Dismiss = "dismiss";

    /// <summary>
    /// <c>run session/&lt;id&gt;|node &lt;cwd&gt; &lt;timeout seconds, 0 for the default&gt; &lt;command…&gt;</c>: hands a long run
    /// to the node as a job; the session named is woken with its result when it ends. The result's
    /// <see cref="CommandResult.Made"/> is the job's id.
    /// </summary>
    public const string Run = "run";

    /// <summary>
    /// <c>test session/&lt;id&gt;|node &lt;cwd&gt; [--fail-fast] [--whole-suite &lt;why&gt;] [&lt;name|expression&gt;…]</c>: from a folder in a flight's
    /// plane, runs the repo's own CI test command (CI's test projects, folder and configuration, read from its workflow) as a
    /// <see cref="Run"/> job of the same owner, one per CI test project that holds a match for the names. The result's
    /// <see cref="CommandResult.Made"/> is the first job's id and its <see cref="CommandResult.Way"/> lists every id after
    /// <see cref="PlaneJobsWay"/>.
    /// </summary>
    public const string PlaneTest = "plane-test";

    /// <summary>
    /// <c>build session/&lt;id&gt;|node &lt;cwd&gt; [&lt;project&gt;]</c>: from a folder in a flight's plane, builds CI's build target at CI's
    /// configuration in CI's folder, or the one project named, as a <see cref="Run"/> job of the same owner.
    /// </summary>
    public const string PlaneBuild = "plane-build";

    /// <summary>
    /// <c>plane-git session/&lt;id&gt;|node &lt;cwd&gt; &lt;status|diff|log|commit|fetch|merge|sync&gt; [&lt;words&gt;…]</c> (pilot #265): from a folder in a flight's
    /// plane, runs that git step in the flight's worktree and on the flight's branch only; the text it prints is the result's
    /// <see cref="CommandResult.Output"/>. <c>push</c> and <c>rebase</c> are refused with the way the repo's rules give, and any other word with the list.
    /// </summary>
    public const string PlaneGit = "plane-git";

    /// <summary>What the <see cref="CommandResult.Way"/> of <see cref="PlaneTest"/> and <see cref="PlaneBuild"/> starts with, followed by the job ids separated by spaces.</summary>
    public const string PlaneJobsWay = "jobs: ";

    /// <summary>
    /// <c>bench session/&lt;id&gt;|node &lt;repo&gt; --ref &lt;ref&gt; | --baseline &lt;ref&gt; --candidate &lt;ref&gt; [--fetch &lt;cmd&gt;] [--pr &lt;n&gt;]
    /// [--timeout &lt;seconds&gt;] -- &lt;command…&gt;</c>: one exclusive (<see cref="JobKind.Bench"/>) job that runs the command on a ref, or on a
    /// baseline and then a candidate, each in its own detached worktree, and posts BenchmarkDotNet's tables on a card and, with
    /// <c>--pr</c>, on the PR. The result's <see cref="CommandResult.Made"/> is the job's id.
    /// </summary>
    public const string Bench = "bench";

    /// <summary>The leading argument of <c>run</c> that asks for the node to itself (a benchmark, <see cref="JobKind.Bench"/>).</summary>
    public const string AloneArg = "--alone";

    /// <summary>
    /// The argument of <c>run</c> (right after <see cref="AloneArg"/>) and of <c>bench</c> that keeps a benchmark on the node's own machine:
    /// one that needs its hardware (a camera, a GPU kernel test) never goes to a cloud VM. The job's row keeps it as <see cref="JobRow.Local"/>.
    /// </summary>
    public const string LocalArg = "--local";

    /// <summary>
    /// The leading argument of <c>run</c> (before <see cref="FailFastArg"/>), followed by a peer node's name or endpoint: the node does not run the line but hands it to
    /// that peer as a node-owned job and keeps a mirror row (<see cref="JobRow.Node"/>) for its session owner (pilot #229). The folder is then a full path on the peer.
    /// </summary>
    public const string PeerArg = "--on-node";

    /// <summary>The leading argument of <c>run</c> (before <see cref="AloneArg"/>) that ends the job at its first failed test.</summary>
    public const string FailFastArg = "--fail-fast";

    /// <summary>The leading argument of <c>run</c> (after <see cref="FailFastArg"/>, before <see cref="AloneArg"/>), followed by its why, that lets a <c>dotnet test</c> with no <c>--filter</c> run.</summary>
    public const string WholeSuiteArg = "--whole-suite";

    /// <summary>The leading argument of <c>run</c> (beside <see cref="FailFastArg"/> and <see cref="WholeSuiteArg"/>) that marks a job as opening a window: it waits for the node's GUI slot. Refused with <see cref="AloneArg"/>.</summary>
    public const string GuiArg = "--gui";

    /// <summary>
    /// The leading argument of <c>run</c> (after <see cref="GuiArg"/>, before <see cref="AloneArg"/>) that makes a kept job (<see cref="JobRow.Kept"/>, PIL653): it holds all night, takes no job slot,
    /// outlives its owner and runs up to 72 h. Refused with <see cref="AloneArg"/> and <see cref="GuiArg"/>, and from a flight's or PR's session.
    /// </summary>
    public const string KeepArg = "--keep";

    /// <summary>The argument of <c>run</c> (after <see cref="KeepArg"/>), followed by a command: a kept job's wrapper runs the line again after an exit while this command exits 0 (PIL653). Only with <see cref="KeepArg"/>.</summary>
    public const string RestartIfArg = "--restart-if";

    /// <summary>The argument of <c>run</c> (after <see cref="RestartIfArg"/>), followed by a number: the most restarts (3 by default, 20 at most). Only with <see cref="RestartIfArg"/>.</summary>
    public const string RestartsArg = "--restarts";

    /// <summary>The argument of <c>run</c> (after <see cref="RestartsArg"/>), followed by a path relative to the job's folder: the file <c>stop-job</c> writes for the line to read at its safe points. Only with <see cref="KeepArg"/>.</summary>
    public const string StopFileArg = "--stop-file";

    /// <summary>The argument of <c>run</c>, followed by a regular expression: the node wakes the owner when the last non-empty line of the wake file matches it (PIL653). Only with <see cref="KeepArg"/>.</summary>
    public const string WakeWhenArg = "--wake-when";

    /// <summary>The argument of <c>run</c>, followed by a path relative to the job's folder: the file <see cref="WakeWhenArg"/> reads; the job's own log when left out. Only with <see cref="WakeWhenArg"/>.</summary>
    public const string WakeFileArg = "--wake-file";

    /// <summary>
    /// <c>follow-job job/&lt;id&gt; &lt;session id&gt;</c>: makes that session a kept job's owner, so its end, restarts and wakes go to it (PIL653). On a kept job that
    /// ended untold to a live session it says how it ended and marks it told.
    /// </summary>
    public const string FollowJob = "follow-job";

    /// <summary>
    /// <c>stop-job job/&lt;id&gt;</c>: asks a running kept job to stop at its next safe point (PIL653). The node writes its stop marker and the job's stop file and the
    /// job is not restarted; <see cref="CancelJob"/> is the hard stop.
    /// </summary>
    public const string StopJob = "stop-job";

    /// <summary>
    /// <c>cancel-job job/&lt;id&gt;</c>: stops a running job; its owner is told, as of any job's end. With <see cref="ForceArg"/> it
    /// kills the job's wrapper and every process the node has seen under it at once, with no grace.
    /// </summary>
    public const string CancelJob = "cancel-job";

    /// <summary>The arg of <see cref="CancelJob"/> that kills the whole process tree, descendants that outlived the wrapper too.</summary>
    public const string ForceArg = "force";

    /// <summary>
    /// <c>pause-job job/&lt;id&gt;</c>: freezes a running job's whole process tree. The job stays <see cref="JobState.Running"/>
    /// (it keeps its slot), its row says <see cref="JobRow.PausedAt"/>, and its timeout stops counting.
    /// </summary>
    public const string PauseJob = "pause-job";

    /// <summary><c>resume-job job/&lt;id&gt;</c>: thaws a paused job's process tree; the time it was paused is added to <see cref="JobRow.PausedFor"/>.</summary>
    public const string ResumeJob = "resume-job";

    /// <summary>What a job target starts with: <c>job/&lt;id&gt;</c>.</summary>
    public const string JobTargetPrefix = "job/";

    public static string JobTarget(string id) => JobTargetPrefix + id;

    /// <summary>
    /// <c>answer-grant node &lt;ask id&gt; code &lt;six digits&gt;</c>: types the code that the other machine shows into a pairing, on either of the two; <c>deny</c> in its place refuses or stops the pairing.
    /// This machine only, and the code is the person's alone to type.
    /// </summary>
    public const string AnswerGrant = "answer-grant";

    /// <summary>In the place of an ask's id: the pairing that another machine asked for and that waits here, of which there is one at a time.</summary>
    public const string WaitingAsk = "waiting";

    /// <summary>
    /// <c>pair node &lt;host:port&gt;</c>: this node asks the one there to be paired with it. Its way is the id of the card that shows the code to type over there and takes the one of that machine
    /// (<see cref="CardKinds.PairCode"/>). This machine only; an assistant may start it, and only the person ends it well.
    /// </summary>
    public const string Pair = "pair";

    /// <summary><c>revoke-grant node &lt;grant id&gt;</c>: takes a LAN client's control away. This machine only.</summary>
    public const string RevokeGrant = "revoke-grant";

    /// <summary><c>start-review flight/&lt;code&gt;</c>: a fresh reviewer on the flight's branch (open-pr starts one by itself).</summary>
    public const string StartReview = "start-review";

    /// <summary>
    /// <c>allow-round flight/&lt;code&gt; &lt;why…&gt;</c>: the watchtower's word (or the person's) that a flight's review loop, held for making no progress (a point back,
    /// a blocking point stuck, a fix that touched nothing, or the 8-round guard), may have exactly one more round: a go-around or a reviewer start.
    /// </summary>
    public const string AllowRound = "allow-round";

    /// <summary>
    /// <c>close-pr pr/&lt;owner&gt;/&lt;repo&gt;#&lt;n&gt;</c>: closes a PR the node holds a review of whose linked issues are all closed (PIL1341), with a comment saying which.
    /// The choice of the closed-issue card; the person's.
    /// </summary>
    public const string ClosePr = "close-pr";

    /// <summary>
    /// <c>keep-pr pr/&lt;owner&gt;/&lt;repo&gt;#&lt;n&gt;</c>: keeps a PR open though every issue it closes is closed (PIL1341); the node remembers the issues and does not flag the PR again for them.
    /// </summary>
    public const string KeepPr = "keep-pr";

    /// <summary>
    /// <c>ci-budget flight/&lt;code&gt; continue|land-green|split</c>: the owner's answer to a flight whose CI was stopped, (PIL795,
    /// PIL987: no progress over <c>flight-ci-red-runs</c> runs, red for 3 hours, or a self-made trigger). <c>continue</c> lifts the stop and lets pushes through again; the others are kept
    /// on the flight for the controller, and the stop stays.
    /// </summary>
    public const string CiBudget = "ci-budget";

    /// <summary>The answers to <see cref="CiBudget"/>.</summary>
    public const string CiContinue = "continue";
    public const string CiLandGreen = "land-green";
    public const string CiSplit = "split";

    /// <summary>
    /// <c>clear flight/&lt;code&gt; [why…]</c>: the watchtower's word (or the person's) that a flight held in a holding pattern (a
    /// review passed with notes) is cleared to land: the node's merge and the PR-ready card's Merge are no longer held.
    /// </summary>
    public const string Clear = "clear";

    /// <summary>
    /// <c>note-end flight/&lt;code&gt; &lt;id&gt; &lt;not work|addressed&gt; &lt;evidence…&gt;</c> (#1664): records one not-blocking note of the last passed review as ended, with
    /// evidence (needs no change, or done by a commit, leg or job), and settles the hold: released once no note is unmade. No owner's word is needed.
    /// </summary>
    public const string NoteEnd = "note-end";

    /// <summary>
    /// <c>hold flight/&lt;code&gt; [why…]</c>: refused by the node, with the reason. It once let the watchtower take a flight held in a
    /// holding pattern and make its notes in the plane; since pilot #1271 the node plans a review-notes leg for every review that passed
    /// with notes, so there is no hold to take. The verb stays so an older client's command is answered with that reason rather than as
    /// unknown, and <c>FlightHolding.TakenAt</c> stays readable on rows an older node stored.
    /// </summary>
    public const string Hold = "hold";

    /// <summary>
    /// <c>ground flight/&lt;code&gt; &lt;why…&gt;</c>: the owner's hold on a flight (#771); not <see cref="Hold"/>, the holding pattern's. While it stands the node starts nothing for the flight
    /// and takes no outward step (no leg, worker, planner, reviewer, go-around, base merge, push, PR open or merge); an armed merge
    /// is disarmed and a queued PR taken out of the merge queue. The person's alone: not the watchtower's, not a flight session's.
    /// </summary>
    public const string Ground = "ground";

    /// <summary><c>unground flight/&lt;code&gt; [why…]</c>: releases the owner's hold (<see cref="Ground"/>); the flight takes its next due step.</summary>
    public const string Unground = "unground";

    /// <summary>
    /// <c>review flight/&lt;code&gt; pass|changes &lt;report…&gt;</c>: the reviewer's verdict. A pass offers the merge; changes
    /// ring with a go-around. The controller may pass a review that asked for changes ("ready anyway").
    /// </summary>
    public const string Review = "review";

    /// <summary>
    /// <c>review-pr pr/&lt;owner&gt;/&lt;repo&gt;#&lt;n&gt;</c>: a fresh reviewer on any PR on GitHub, in a worktree of its own pinned at
    /// the PR's head, made in a clone under the repo roots or in the node's clone cache. Any earlier review of it is ended.
    /// </summary>
    public const string ReviewPr = "review-pr";

    /// <summary>
    /// <c>pr-verdict pr/&lt;owner&gt;/&lt;repo&gt;#&lt;n&gt; approve|changes|comment &lt;report&gt; [&lt;path:line finding&gt;…]</c>: a PR
    /// reviewer's verdict, its report and then each finding on a line; a card carries it to the controller, and the
    /// review's worktree goes when it closes.
    /// On the controller's own PR every verdict is taken and kept for the status and label, but it posts as a comment, as GitHub takes nothing else there.
    /// </summary>
    public const string PrVerdict = "pr-verdict";

    /// <summary>
    /// <c>post-review pr/&lt;owner&gt;/&lt;repo&gt;#&lt;n&gt;</c>: a PR review's verdict posted to GitHub as one review under gh's
    /// login, an inline comment on each finding whose line is in the diff; the controller's, as a merge is, and only once.
    /// </summary>
    public const string PostReview = "post-review";

    /// <summary>
    /// <c>fix-pr pr/&lt;owner&gt;/&lt;repo&gt;#&lt;n&gt;</c>: a fixer session on the PR's branch, for what its reviewer's changes verdict found (#290).
    /// The node starts one itself on the controller's own PR; this is the choice on the card of anyone else's.
    /// </summary>
    public const string FixPr = "fix-pr";

    /// <summary>
    /// <c>push-fix pr/&lt;owner&gt;/&lt;repo&gt;#&lt;n&gt;</c>: a plain push of the commits an ended fixer left in its kept fix worktree to the PR's branch, then a
    /// review of the moved head. The choice on the <c>pr-fix-ended</c> card of a fixer that left commits; the person's, never the node's.
    /// </summary>
    public const string PushFix = "push-fix";

    /// <summary>
    /// <c>end-fix pr/&lt;owner&gt;/&lt;repo&gt;#&lt;n&gt; [--superseded] [--no-change-needed] &lt;reason&gt;</c>: a PR's current fixer says it ends its round on purpose, with nothing to push
    /// (the author is fixing it, the work is superseded, every point asks for no change). The node ends it once its turn is over, raises no
    /// <c>pr-fix-ended</c> card and starts no fixer by itself at that head. Only that fixer may send it (pilot #2100).
    /// </summary>
    public const string EndFix = "end-fix";

    /// <summary>The argument of <see cref="EndFix"/> that says the work is superseded, so nothing of it is to be pushed.</summary>
    public const string SupersededFlag = "--superseded";

    /// <summary>The argument of <see cref="EndFix"/> that says a passed review's points need no change: without it they keep holding the merge.</summary>
    public const string NoChangeFlag = "--no-change-needed";

    /// <summary>
    /// <c>claim-pr pr/&lt;owner&gt;/&lt;repo&gt;#&lt;n&gt; [--for &lt;time&gt;] [why]</c>: the session fixing a PR's findings itself says so, and the node starts no fixer
    /// at that head until the head moves, the claim is given up (<see cref="UnclaimPr"/>) or its time is past (2 hours by default, 12 at most).
    /// It holds fixers only: reviews, checks and the merge queue go on (pilot #2100).
    /// </summary>
    public const string ClaimPr = "claim-pr";

    /// <summary><c>unclaim-pr pr/&lt;owner&gt;/&lt;repo&gt;#&lt;n&gt;</c>: gives up a claim made by <see cref="ClaimPr"/> or a verdict's <see cref="AuthorFixingFlag"/> (pilot #2100).</summary>
    public const string UnclaimPr = "unclaim-pr";

    /// <summary>The argument of <see cref="ClaimPr"/> before how long the claim holds, such as <c>90m</c> or <c>4h</c>.</summary>
    public const string ForFlag = "--for";

    /// <summary>The argument of a PR's <see cref="PrVerdict"/> before why its author is making the changes: the verdict claims the head for them (pilot #2100).</summary>
    public const string AuthorFixingFlag = "--author-fixing";

    /// <summary>
    /// <c>keep-fix-patch pr/&lt;owner&gt;/&lt;repo&gt;#&lt;n&gt;</c>: writes everything a fix worktree holds past the PR's head (changed and untracked files, and any
    /// commits) to a patch file in the node's data folder and removes the node's own folder (a borrowed one is left as it is), so the PR is no longer held.
    /// The choice on the <c>pr-fixer-work-held</c> card of a folder git can read; the person's, never the node's.
    /// </summary>
    public const string KeepFixPatch = "keep-fix-patch";

    /// <summary><c>extend-budget flight/&lt;code&gt;/&lt;leg&gt; &lt;tokens&gt;</c>: raises the leg's budget, in weighted tokens, to the new figure.</summary>
    public const string ExtendBudget = "extend-budget";

    /// <summary>
    /// <c>order node &lt;text&gt;</c>: keeps a standing order (a hold on a flight or repo, a scope rule) that every fresh watchtower
    /// reads first in its brief; the result's <see cref="CommandResult.Made"/> is its id. Kept as a <see cref="NodeNote"/> with an id.
    /// </summary>
    public const string Order = "order";

    /// <summary><c>order-done node &lt;id&gt;</c>: retires a standing order, so the next brief no longer lists it.</summary>
    public const string OrderDone = "order-done";

    /// <summary><c>orders node</c>: the live standing orders, one line each as <c>o1  text</c>, in the result's <see cref="CommandResult.Made"/>.</summary>
    public const string Orders = "orders";

    /// <summary>
    /// <c>schedule node &lt;every&gt; &lt;text&gt;</c>: keeps a standing job (#1858), a text the node says to the watchtower every so often (10 minutes to 7 days)
    /// when something changed since the last said run; the result's <see cref="CommandResult.Made"/> is its id (<c>sj1</c>).
    /// </summary>
    public const string Schedule = "schedule";

    /// <summary><c>schedule-stop node &lt;id&gt;</c>: stops a standing job for good; the result's <see cref="CommandResult.Made"/> is the stopped id.</summary>
    public const string ScheduleStop = "schedule-stop";

    /// <summary><c>schedules node</c>: the standing jobs that stand, one line each (id, every, next run, text), in the result's <see cref="CommandResult.Made"/>.</summary>
    public const string Schedules = "schedules";

    /// <summary><c>digest node</c>: the digest now, as a For-you card, beside the ones at 08:00 and 18:00.</summary>
    public const string Digest = "digest";

    /// <summary>
    /// <c>summarise node</c> or <c>summarise flight/&lt;code&gt;</c>: the summary of what the node holds of the flights in play
    /// (or of that one flight), made at once by the watchtower, with the one-off call of the summary model (sonnet unless
    /// <c>summary-model</c> says otherwise) only as the fallback when the watchtower is down, and kept as the scope's
    /// <see cref="SummaryRow"/> with its time, tokens and cost, on the feed for every client. The fleet's summary also follows changes
    /// by itself through the watchtower while a client is attached; this verb is the ask that does not wait.
    /// The result's <see cref="CommandResult.Made"/> is the summary's markdown.
    /// </summary>
    public const string Summarise = "summarise";

    /// <summary>
    /// <c>records node</c> or <c>records flight/&lt;code&gt;</c>: what the node holds of its flights in play (or of that one flight) as
    /// the plain records a summary is made from, in the result's <see cref="CommandResult.Made"/>; nothing when it holds none. A read,
    /// with no call and nothing kept: it is what a node answers when another gathers the fleet's records for <see cref="Summarise"/>.
    /// </summary>
    public const string Records = "records";

    /// <summary>
    /// <c>review-cost node [--since &lt;date&gt;] [--until &lt;date&gt;] [--repo &lt;repo&gt;]</c> (#433): a read of what reviews cost, in the result's
    /// <see cref="CommandResult.Made"/>: per landed flight, its reviewer sessions (round, model, head) and their tokens as the transcripts
    /// hold them (input, cache creation, cache read, output, the weighted spend of <see cref="SessionRow.SpendWeighted"/>), with totals and
    /// a per-flight average. Nothing is changed or called.
    /// </summary>
    public const string ReviewCost = "review-cost";

    /// <summary>
    /// <c>update node [check|install] [--adopt]</c>: whether a newer release of pilot is out (<c>check</c>), or installs it
    /// now and restarts the node; <c>--adopt</c> installs it over a build of one's own.
    /// </summary>
    public const string Update = "update";

    /// <summary>
    /// <c>restart-node node [why…]</c> (<c>pilot node restart</c>): the node starts its successor and stops, as for a setting
    /// or an update; jobs run detached, are not waited for, and the next node follows them again. The answer says how many carry on.
    /// </summary>
    public const string RestartNode = "restart-node";

    /// <summary>
    /// <c>reboot node &lt;request [why]|status|cancel|done&gt;</c> (#916): a reboot made ready. request puts the node in maintenance mode and
    /// tells every live session it started to save its state to a file; status says how many are in; cancel drops the request; done
    /// (after the reboot) leaves maintenance mode. The person's alone; the node never reboots the machine itself.
    /// </summary>
    public const string Reboot = "reboot";

    /// <summary>
    /// <c>lift-limit node [why…]</c> (#1123): ends a usage limit the node holds its starts for, when the limit is not this login's (read from a
    /// session that began under another login). It ends as at an account change, and sessions that began before now no longer count toward
    /// a limit. Refused when no limit is open. The person's alone.
    /// </summary>
    public const string LiftLimit = "lift-limit";

    /// <summary>
    /// <c>allow-investigations node &lt;more&gt; [&lt;yyyy-MM-dd&gt;]</c> (PIL1480): lets the node start <c>more</c> investigator runs past
    /// <c>autopilot-investigations</c> on that local day (today when no day is given). It lapses at local midnight, leaves the setting as
    /// it is and restarts nothing. A day already over records nothing and is not a refusal. The person's alone.
    /// </summary>
    public const string AllowInvestigations = "allow-investigations";

    /// <summary>
    /// <c>maintenance node [--dry-run]</c> (PIL1102): runs the idle-time disk sweep now and answers with its report line. Refused while a leg
    /// flies or a job runs. <c>--dry-run</c> measures each step and removes nothing.
    /// </summary>
    public const string Maintenance = "maintenance";

    /// <summary>
    /// <c>label-node node key=value|key-…</c> (#255): sets and removes the node's labels (<c>gpu=rtx4090</c>, <c>data/star-removal=C:/temp/e2</c>), in force
    /// at once and kept in its settings file. The person's alone; a LAN grant takes it, so a peer is labelled from any machine.
    /// </summary>
    public const string LabelNode = "label-node";

    /// <summary>
    /// <c>taint-node node key[=value]:NoSchedule|key-…</c> (#255): sets and removes the node's taints (<c>gpu-training=true:NoSchedule</c>), in force at
    /// once; a taint keeps away every flight that does not need its key. The person's alone; a LAN grant takes it.
    /// </summary>
    public const string TaintNode = "taint-node";

    /// <summary>
    /// <c>set node &lt;key&gt; [value…]</c>: saves a setting in the node's settings file (no value, or <c>default</c>, takes
    /// it out); the node restarts to run with it at once; jobs carry on under the next node. This machine only.
    /// </summary>
    public const string Set = "set";

    /// <summary>
    /// <c>setup node &lt;check&gt;</c>: makes the fix a setup check offers (<c>autostart</c>, <c>hooks</c>, <c>lan</c>,
    /// <c>firewall</c>, <c>defender</c>, <c>trust</c>, <c>mcp</c> (registers pilot's MCP server with Claude Code at user scope); <c>setup node defender --processes</c> excludes the build processes (dotnet, MSBuild,
    /// VBCSCompiler, testhost, pilot-node), git, git-lfs, git-remote-https and the test runners built under the repo roots as well
    /// as the folders from Windows Defender; <c>setup node no-autostart</c> takes the logon entry out. <c>setup node trust [folder]</c> trusts
    /// that folder for Claude Code (none is the watchtower's folder), and refuses a folder the node starts no session in: only a tracked
    /// repo's checkout, the watchtower folder and the PR-review clone cache. This machine only.
    /// </summary>
    public const string Setup = "setup";

    /// <summary><c>sync-repos node [repo]</c>: with a repo (a tracked repo's name or path) as the one argument only that repo, otherwise every tracked one; <c>git fetch -p --all</c> and a fast-forward-only pull of each tracked repo's default branch; the result's <see cref="CommandResult.Made"/> is one <see cref="RepoSyncOutcome"/> line per repo.</summary>
    public const string SyncRepos = "sync-repos";

    /// <summary>
    /// <c>setup-repo repo/&lt;path, name or owner/name&gt;</c>: gets a repo and this machine ready for pilot and says what it changed. A path
    /// (any folder of a checkout, a plane's included) means the repo's main checkout; a name is looked up among the repos the node knows,
    /// tracked or not. The repo's labels, Priority field and Ideas milestone are made where missing, a starter <c>PILOT.md</c> is written
    /// (never over a file, never committed), and the hooks, merge-guard, claude-permissions and mcp setup checks are fixed. The result's
    /// <see cref="CommandResult.Made"/> is one <see cref="RepoSetupOutcome"/> line per item. It changes this machine's Claude settings, so
    /// it is this machine's alone, like <see cref="Setup"/>.
    /// </summary>
    public const string SetupRepo = "setup-repo";

    /// <summary><c>refresh-prs node</c>: reads the open PRs of the repos pilot works in again now, rather than at the next minute; the result's <see cref="CommandResult.Made"/> is how many it found.</summary>
    public const string RefreshPullRequests = "refresh-prs";

    /// <summary><c>create-issue repo/&lt;path&gt; &lt;title&gt; [body]</c>: a new issue through gh; the result's <see cref="CommandResult.Made"/> is its number.</summary>
    public const string CreateIssue = "create-issue";

    /// <summary>
    /// <c>note-idea repo/&lt;path or repo name&gt; &lt;text…&gt;</c>: an issue in the repo's Ideas milestone (made on the first idea),
    /// its first line the title and the rest its body; the result's <see cref="CommandResult.Made"/> is its id, <c>I381</c>.
    /// </summary>
    /// <remarks>
    /// With <see cref="AnyRepo"/> as the repo (<c>repo/*</c>) Claude chooses it from the repos the node tracks: <see cref="CommandRequest.Args"/>
    /// are then the text and, optionally, the context (the page or flight the person was on). One repo fits: the issue is filed there. Several
    /// fit equally: a <see cref="CardKinds.IdeaRepo"/> card asks, and nothing is created (<see cref="CommandResult.Way"/> is <see cref="IdeaEditWays.Asked"/>,
    /// <see cref="CommandResult.Made"/> the card's id). Filed, <see cref="CommandResult.Made"/> is <c>&lt;repo&gt; I&lt;n&gt;</c>.
    /// </remarks>
    public const string NoteIdea = "note-idea";

    /// <summary>The repo of a <see cref="NoteIdea"/> target (<c>repo/*</c>) that Claude chooses.</summary>
    public const string AnyRepo = "*";

    /// <summary>
    /// <c>move-idea idea/&lt;repo&gt;/I&lt;n&gt; &lt;repo&gt;</c>: the idea's issue transferred to another repo and put in its Ideas milestone, through the same
    /// up-to-date save as an edit. Its number changes; the old id keeps resolving to the new one. The result's <see cref="CommandResult.Made"/> is <c>&lt;repo&gt; I&lt;n&gt;</c>.
    /// </summary>
    public const string MoveIdea = "move-idea";

    /// <summary>
    /// <c>fold-idea idea/&lt;repo&gt;/I&lt;n&gt; &lt;flight code&gt;</c>: the idea's text added to the flight's issue as a comment, then the idea dropped as
    /// folded into that flight. The result's <see cref="CommandResult.Made"/> is the idea's id.
    /// </summary>
    public const string FoldIdea = "fold-idea";

    /// <summary>
    /// <c>plan-idea idea/&lt;repo&gt;/I&lt;n&gt; [milestone…]</c>: the idea's issue moved out of Ideas to the named open milestone, or to a new one
    /// (args <c>--new</c>, its title, then its description, which is made on GitHub once every other refusal is checked), and a flight created on it,
    /// which remembers it came from the idea; the result's <see cref="CommandResult.Made"/> is the flight's code. With no milestone it is refused,
    /// naming the open ones: see <see cref="ProposeMilestone"/>.
    /// </summary>
    public const string PlanIdea = "plan-idea";

    /// <summary>The first arg of <see cref="PlanIdea"/> that asks for a new milestone: then the title and the description follow.</summary>
    public const string NewMilestoneArg = "--new";

    /// <summary>
    /// <c>propose-milestone idea/&lt;repo&gt;/I&lt;n&gt;</c>: the repo's open milestones and Claude's proposal for the idea (one of them, or a new one),
    /// in <see cref="CommandResult.Milestones"/>. Nothing is written; Claude failing gives the list with no proposal.
    /// </summary>
    public const string ProposeMilestone = "propose-milestone";

    /// <summary>
    /// <c>drop-idea idea/&lt;repo&gt;/I&lt;n&gt; &lt;why…&gt;</c>: the idea's issue closed as not planned, with why as its comment.
    /// </summary>
    public const string DropIdea = "drop-idea";

    /// <summary>
    /// <c>edit-idea idea/&lt;repo&gt;/I&lt;n&gt; &lt;updated_at&gt; &lt;text…&gt;</c>: the idea's title (the text's first line) and body (the rest) saved, from the
    /// version whose GitHub <c>updated_at</c> (ISO 8601, round-trip) the edit started from. The node reads the issue now first: unchanged
    /// since, it saves as is; changed elsewhere, it saves Claude's merge of both; contradicting, it raises a card to choose. The result's
    /// <see cref="CommandResult.Way"/> is <see cref="IdeaEditWays.Saved"/>, <see cref="IdeaEditWays.Merged"/> or <see cref="IdeaEditWays.Asked"/>
    /// (then <see cref="CommandResult.Made"/> is the card's id).
    /// </summary>
    public const string EditIdea = "edit-idea";

    /// <summary>The one argument of <see cref="EditIdea"/> that writes no text: it uploads the pictures the idea's text on GitHub still names by marker.</summary>
    public const string UploadPicturesArg = "--upload-pictures";

    /// <summary>
    /// <c>tidy-idea idea/&lt;repo&gt;/I&lt;n&gt;</c>: Claude formats the idea as short Markdown and fills obvious gaps. Nothing is written: the result's
    /// <see cref="CommandResult.Tidy"/> carries the proposal and the <c>updated_at</c> it was made from.
    /// </summary>
    public const string TidyIdea = "tidy-idea";

    /// <summary>
    /// <c>save-tidy-idea idea/&lt;repo&gt;/I&lt;n&gt; &lt;updated_at&gt; &lt;text…&gt;</c>: a tidy proposal saved, with the <c>updated_at</c> it was made from.
    /// It goes the way <see cref="EditIdea"/> does, so a change on GitHub since the proposal is merged, or asked about. Discarding is sending nothing.
    /// </summary>
    public const string SaveTidyIdea = "save-tidy-idea";

    /// <summary>What an idea target starts with: <c>idea/&lt;repo&gt;/I381</c> (see <see cref="IdeaIds.Target"/>).</summary>
    public const string IdeaTargetPrefix = "idea/";

    /// <summary>
    /// <c>set-milestone issue/&lt;repo&gt;/#&lt;n&gt; &lt;milestone&gt; [&lt;updated_at&gt;]</c>: the open issue moved into the open milestone of that name, or out of
    /// every milestone with <see cref="NoMilestone"/>. The optional <c>updated_at</c> (ISO 8601) is the issue's as the caller saw it: when GitHub has
    /// moved it on since, nothing is written. The write is guarded on the <c>updated_at</c> read just before it, as <see cref="PlanIdea"/>'s is.
    /// A milestone that is not open is refused, naming the open ones. The result's <see cref="CommandResult.Made"/> is <c>&lt;repo&gt; #&lt;n&gt;</c>.
    /// </summary>
    public const string SetMilestone = "set-milestone";

    /// <summary>The milestone of <see cref="SetMilestone"/> that takes the issue out of every milestone.</summary>
    public const string NoMilestone = "none";

    /// <summary>
    /// <c>pin-issue issue/&lt;repo&gt;/#&lt;n&gt; [off]</c> (an idea target works too): puts the pin label on the issue (made in the repo when it has none), or with the
    /// argument <see cref="PinOff"/> takes it off. The pin lives on GitHub, so every node sees it; the rows are read again and say it (<see cref="IssueRow.Pinned"/>).
    /// </summary>
    public const string PinIssue = "pin-issue";

    /// <summary>
    /// <c>mark-design idea/&lt;repo&gt;/I&lt;n&gt; [off]</c> (an issue target works too): puts the needs-design label on the open issue (made in the repo when it has
    /// none), or with <see cref="PinOff"/> takes it off. The mark lives on GitHub, so every node sees it (<see cref="IdeaRow.NeedsDesign"/>).
    /// </summary>
    public const string MarkDesign = "mark-design";

    /// <summary>
    /// <c>design-from-idea idea/&lt;repo&gt;/I&lt;n&gt;</c> (PIL1152): makes a design for the idea's repo whose first brief is the idea's title and text, its pictures kept in the
    /// design's pictures folder, remembers the idea on the design (<see cref="DesignRow.ForIdeas"/>), wakes the designer and says the design's id. A second call for the same idea says the existing one.
    /// </summary>
    public const string DesignFromIdea = "design-from-idea";

    /// <summary>The argument of <see cref="PinIssue"/> that unpins.</summary>
    public const string PinOff = "off";

    /// <summary>
    /// <c>set-priority issue/&lt;repo&gt;/#&lt;n&gt; &lt;urgent|high|medium|low|none&gt;</c> (an idea target works too): writes the Priority issue field of the
    /// open issue (<c>none</c> clears it) and reads the rows again (<see cref="IssueRow.Priority"/>). The field is never made; refused where the repo has none.
    /// </summary>
    public const string SetPriority = "set-priority";

    /// <summary>What an issue target starts with: <c>issue/&lt;repo&gt;/#12</c> (see <see cref="IssueIds.Target"/>).</summary>
    public const string IssueTargetPrefix = "issue/";

    /// <summary>
    /// <c>check-ready issue/&lt;repo&gt;/#&lt;n&gt;</c> (an idea target, <c>idea/&lt;repo&gt;/I&lt;n&gt;</c>, works too): Claude judges whether the issue is ready to
    /// become a flight (one leg-sized goal, tests that can be named, no open questions), and the answer is kept on the issue's row
    /// (<see cref="IssueRow.Readiness"/>) with the reasons and the time. Writes nothing to GitHub. Claude failing leaves the row as it was and says why in the
    /// note of <see cref="CommandResult.Readiness"/>.
    /// </summary>
    public const string CheckReady = "check-ready";

    /// <summary>
    /// <c>break-up-issue issue/&lt;repo&gt;/#&lt;n&gt; [N]</c> (an idea target works too): Claude proposes splitting the open issue into N distinct parts (two or more; N is
    /// a wish, not a promise). The proposal is in <see cref="CommandResult.BreakUp"/> and is kept for <see cref="AcceptBreakUp"/>. Nothing is written to GitHub.
    /// </summary>
    public const string BreakUpIssue = "break-up-issue";

    /// <summary>
    /// <c>accept-break-up issue/&lt;repo&gt;/#&lt;n&gt; &lt;updated_at&gt;</c>: the kept proposal is written. The first part replaces the issue's title and body; the others are made as new
    /// issues in the same milestone with the same priority; each body names the others. Refused when the issue changed since the proposal
    /// (<c>updated_at</c>). <see cref="CommandResult.Made"/> lists the numbers made.
    /// </summary>
    public const string AcceptBreakUp = "accept-break-up";

    /// <summary>
    /// <c>suggest-milestones issue/&lt;repo&gt;/#&lt;n&gt;</c> or <c>section/&lt;repo&gt;/unsorted|none</c>: Claude proposes a milestone for the one open issue or
    /// for each open issue of the section (<see cref="SectionUnsorted"/>: the Ideas milestone; <see cref="NoMilestone"/>: no milestone), an open one each or a
    /// new one (title and one-line goal) grouping the issues that would go in it. The answer is in <see cref="CommandResult.Suggestions"/> and is kept for
    /// <see cref="AcceptMilestones"/>. Nothing is moved and no milestone is made. Claude failing gives no suggestion and a note.
    /// </summary>
    public const string SuggestMilestones = "suggest-milestones";

    /// <summary>
    /// <c>accept-milestones issue/&lt;repo&gt;/#&lt;n&gt;</c> accepts the suggestion kept for that issue; <c>accept-milestones repo/&lt;repo&gt; all</c> (or the numbers
    /// <c>12 14</c>) accepts the suggestions kept for the repo. A new milestone is made on GitHub first, once however many issues go in it; each issue is then moved
    /// as <see cref="SetMilestone"/> moves it, guarded on the <c>updated_at</c> the suggestion was made from. One that cannot be moved is reported and stays suggested.
    /// The result's <see cref="CommandResult.Made"/> is the issues moved, <c>&lt;repo&gt; #&lt;n&gt; #&lt;n&gt;</c>.
    /// </summary>
    public const string AcceptMilestones = "accept-milestones";

    /// <summary>
    /// <c>decline-milestones issue/&lt;repo&gt;/#&lt;n&gt;</c>, or <c>decline-milestones repo/&lt;repo&gt; &lt;n&gt;…</c>: the suggestion (or note) kept for each issue is
    /// dropped from its row, so every window sees the refusal. Nothing is written to GitHub. An issue with none kept is refused by name.
    /// </summary>
    public const string DeclineMilestones = "decline-milestones";

    /// <summary>What a section target starts with: <c>section/&lt;repo&gt;/unsorted</c> (see <see cref="IssueIds.SectionTarget"/>).</summary>
    public const string SectionTargetPrefix = "section/";

    /// <summary>The section of the open issues that sit in the Ideas milestone, not yet sorted into a milestone of work.</summary>
    public const string SectionUnsorted = "unsorted";

    /// <summary>The arg of <see cref="AcceptMilestones"/> that accepts every suggestion kept for the repo.</summary>
    public const string AllArg = "all";

    /// <summary>
    /// <c>plan-flight flight/&lt;code&gt;</c>: a planner worker, <c>&lt;machine&gt;-&lt;flight&gt;-plan</c>, in the flight's plane:
    /// it reads the issue and the code and plans the legs (<c>plan-leg</c>), then says <c>planned</c>.
    /// </summary>
    public const string PlanFlight = "plan-flight";

    /// <summary>The argument of plan-flight that names the one planned leg the planner is to correct (#1839): <c>correct=&lt;leg&gt;</c>.</summary>
    public const string CorrectArg = "correct=";

    /// <summary>
    /// <c>design-replan flight/&lt;code&gt; &lt;design&gt;</c> (PIL1185): the controller's answer to "DSN-3 is now v4; this flight builds v3". Moves the flight's entry for the design to the
    /// design's current published version and prototype hash, says so on the flight's issue, and has a fresh planner re-plan the flight. Refused for a landed flight, a design the
    /// flight does not build and a design with no newer version than the flight's. Publishing a design never changes a flight's recorded version.
    /// </summary>
    public const string DesignReplan = "design-replan";

    /// <summary>
    /// <c>planned flight/&lt;code&gt; &lt;summary…&gt;</c>: the planner is done; a card offers the first leg's start.
    /// </summary>
    public const string Planned = "planned";

    /// <summary>
    /// <c>touches flight/&lt;code&gt; &lt;file…&gt;</c>: the planner's overlap check across nodes. Compares the files the flight's legs will
    /// change with every other not-landed flight of the repo on this node and on each reachable peer (the files its plane changes against
    /// its base, asked of its node with <see cref="FlightChanges"/>; its pushed branch's when that node is older) and with every open PR,
    /// and answers a line per flight or PR: the shared files and fold, connect or parallel (<c>unknown</c> for one whose node did not
    /// answer, or whose PR gh would not list). Reads only; changes nothing.
    /// </summary>
    public const string Touches = "touches";

    /// <summary>
    /// <c>flight-changes flight/&lt;code&gt;</c>: what a node's own flight changes against its base, read from the flight's plane itself
    /// (committed, uncommitted and untracked files), so a peer's <see cref="Touches"/> sees a flight whose branch is not pushed. The answer's
    /// <see cref="CommandResult.Made"/> is a line per file, <c>&lt;added plus removed lines&gt;&lt;TAB&gt;&lt;path&gt;</c>; a flight that has landed or
    /// whose plane is gone is refused, saying why. Reads only and changes nothing, so a grant may send it.
    /// </summary>
    public const string FlightChanges = "flight-changes";

    /// <summary>
    /// <c>overlap flight/&lt;code&gt; &lt;other&gt; [file=&lt;path&gt;…] &lt;why…&gt;</c>: the planner found the flight to look like part of another
    /// (which may fly on another node), and names the files both change (<c>file=</c>, as <c>touches</c> said them).
    /// A pair not asked before is recorded pending and rings one card naming both flights, the shared files and the choice
    /// (<c>Fold into</c>, <c>Connect to</c> or <c>Plan in parallel</c>; no fold into a flight of another node); the flight's
    /// <c>plan-leg</c> and <c>planned</c> are refused while it waits, and the planner is told to end its turn, as it is
    /// started again with the answer. A pair answered already returns the answer with no new card.
    /// </summary>
    public const string Overlap = "overlap";

    /// <summary>The prefix of an argument of <see cref="Overlap"/> that names a file both flights change: <c>file=src/Parser.cs</c>.</summary>
    public const string OverlapFileArg = "file=";

    /// <summary>
    /// The prefix of an argument of <see cref="Overlap"/> that carries the pick <c>touches</c> made, <c>pick=fold</c> or <c>pick=connect</c>
    /// (none is connect): the card's title says the choice the planner leans to. A flight of another node is never titled fold.
    /// </summary>
    public const string OverlapPickArg = "pick=";

    /// <summary>The pick <c>pick=</c> carries for a flight that is part of the same goal as the other.</summary>
    public const string OverlapPickFold = "fold";

    /// <summary>The pick <c>pick=</c> carries for a flight that depends on the other, and the default.</summary>
    public const string OverlapPickConnect = "connect";

    /// <summary>
    /// <c>fold flight/&lt;code&gt; &lt;other&gt;</c>: the answer that the flight is part of the other. Records it, closes the
    /// card, adds the flight's issue to the other flight (its PR closes it too), retires the asking flight (landed, marked folded
    /// into the other, its planner stopped and its plane removed) and starts the other flight's planner to plan the issue's points
    /// as legs after its own. Refused into a landed flight, or one whose PR is open (it would not close the issue).
    /// </summary>
    public const string Fold = "fold";

    /// <summary>
    /// <c>separate flight/&lt;code&gt; &lt;other&gt;</c>: the answer that the flight is planned on its own. Records it, closes the
    /// card, stops the waiting planner and starts a fresh one told the answer.
    /// </summary>
    public const string Separate = "separate";

    /// <summary>
    /// <c>connect-overlap flight/&lt;code&gt; &lt;other&gt;</c>: the answer that the flight waits for the other (which may fly on another
    /// node). Records it, closes the card, connects the flight (<c>connect</c>: held until the other has landed), stops the waiting
    /// planner and starts a fresh one told the answer.
    /// </summary>
    public const string ConnectOverlap = "connect-overlap";

    /// <summary>
    /// <c>stop session/&lt;id&gt;</c>: stops a running background session (<c>claude stop</c>); its row ends. An interactive
    /// one is refused: someone is at it.
    /// </summary>
    public const string Stop = "stop";

    /// <summary>
    /// <c>end-stray process:&lt;pid&gt;@&lt;start&gt;</c>: ends a process the stray sweep named on a card, on the person's word (the
    /// sweep ends only its own strays on its own: those it may end, and a landed flight's). Works on the sweep's word, not the card's: a stray whose card was dismissed can still be ended. Refused
    /// unless the sweep currently names the stray, its start was read and the pid still starts then, so a reused pid is never another
    /// process ended; never a process of the shell, the browser or Windows. <c>pilot strays end &lt;pid&gt;</c> sends the same verb.
    /// </summary>
    public const string EndStray = "end-stray";

    /// <summary>
    /// <c>end-poller process:&lt;pid&gt;@&lt;start&gt;</c>: ends a caller the poller sweep named on a card (one that is none of a job's or a
    /// session's and has hammered the node for hours), on the person's word only. Refused unless the card is open and the pid still
    /// starts when the sweep saw it, so a reused pid is never another process ended.
    /// </summary>
    public const string EndPoller = "end-poller";

    /// <summary>
    /// <c>done-checked watchtower &lt;verb&gt; &lt;target&gt; [args...]</c> (PIL1353): the button of a watchtower-refused card, "Done another way: check it".
    /// Its args are the refused command's verb, target and args. The node reads that command's effect from its own state (and GitHub's for a PR):
    /// with the effect there the press is ok, the card closes and the current watchtower is told what was seen; with it not there the press is
    /// refused saying what is missing, the card stays open and nothing is told. The person's only: it closes a card for a command nobody here ran.
    /// </summary>
    public const string DoneChecked = "done-checked";

    /// <summary>
    /// <c>end-session session/&lt;id&gt; &lt;why&gt;</c> (<c>pilot session end &lt;id&gt; &lt;why&gt;</c>): the node ends a running background
    /// session, cancels its queued and running jobs, and records <c>why</c> (required) and who asked in the session ledger. For the
    /// watchtower, whose own <c>claude stop</c> is refused under auto mode. An interactive or ended session is refused.
    /// </summary>
    public const string EndSession = "end-session";

    /// <summary>
    /// <c>report-state session/&lt;id&gt; &lt;idle|working|blocked&gt; [seq] [message]</c> (<c>pilot session report</c>): a session says its
    /// own state, and the node prefers that over the listing and transcripts while it is the newest word. The target is
    /// <c>node</c> with <see cref="CommandRequest.SessionId"/> set when the caller is the session itself. An empty seq is the
    /// node's receive time in ms; a seq not above the last accepted one is ignored.
    /// </summary>
    public const string ReportState = "report-state";

    /// <summary>
    /// <c>archive session/&lt;id&gt; [undo]</c>: puts an ended session away, out of the lists; <c>archive sessions</c> does
    /// it to every ended one. <c>undo</c> brings it (or them) back.
    /// </summary>
    public const string Archive = "archive";

    /// <summary>Every session, as a target: <c>archive sessions</c>.</summary>
    public const string SessionsTarget = "sessions";

    /// <summary>
    /// <c>archive-flight flight/&lt;code&gt; [undo]</c> (PIL1083): moves a landed flight (its row, legs and Handled cards) out of the node's
    /// live state into its archive store, where it stays readable; <c>undo</c> puts it all back. A flight that cannot be archived yet is
    /// refused with why (its PR not merged, a card open about it, a session of it live, its plane folder or branch still there).
    /// </summary>
    public const string ArchiveFlight = "archive-flight";

    /// <summary>
    /// <c>archived-flights node [offset] [count]</c>: reads the archive's index, newest landed first, as <see cref="CommandResult.ArchivedFlights"/>
    /// with the total. Changes nothing.
    /// </summary>
    public const string ArchivedFlights = "archived-flights";

    /// <summary>
    /// <c>archived-flight flight/&lt;code&gt;</c>: reads one archived flight whole, as <see cref="CommandResult.ArchivedFlight"/>. Changes nothing;
    /// a peer asks it of the node that archived a flight its own snapshot no longer lists.
    /// </summary>
    public const string ArchivedFlight = "archived-flight";

    /// <summary>
    /// <c>design-new node [repo] [title] brief</c> (PIL1096): makes a design from the owner's brief and says its id: <c>TIA-DSN3</c> once the repo's design issues have given it one (with its local key, <c>TIA-DSN3 (DSN-3)</c>), else <c>DSN-&lt;n&gt;</c>. The args are
    /// the repo and the title (either may be empty) and the brief.
    /// </summary>
    public const string DesignNew = "design-new";

    /// <summary><c>design-brief design/&lt;id&gt; text</c>: appends the owner's words to the design's brief, verbatim, under their time.</summary>
    public const string DesignBrief = "design-brief";

    /// <summary>
    /// <c>design-say design/&lt;id&gt; text [picture name] [picture base64]</c> (PIL1151): the owner's words in the design's chat. Appended to the brief verbatim
    /// under their time, kept in the chat, and sent to the designer (resumed, or held while the usage limit lasts); a picture is kept in the design's folder
    /// and named to the designer.
    /// </summary>
    public const string DesignSay = "design-say";

    /// <summary>
    /// <c>design-renders design/&lt;id&gt; [version] [draft] [screen] [size]</c> (PIL1186): the render PNGs of a version (the current one when none is named), or of the draft when
    /// the second argument is <c>draft</c>, as <see cref="CommandResult.DesignRenders"/>, bytes and not paths, so a session on another machine sees them. Changes nothing.
    /// </summary>
    public const string DesignRenders = "design-renders";

    /// <summary>
    /// <c>design-files design/&lt;id&gt; [version|draft] [held hash]</c> (PIL1164): the files of a version (the current one when none is named) or of the draft as relative paths and
    /// bytes, with one hash over the set, as <see cref="CommandResult.DesignFiles"/>, so a window on another machine can play a design it has no folder for. Asked with the hash the caller
    /// already holds it answers unchanged with no bytes. Changes nothing.
    /// </summary>
    public const string DesignFiles = "design-files";

    /// <summary><c>design-chat design/&lt;id&gt; [after]</c>: reads the design's chat as <see cref="CommandResult.DesignChat"/>, the entries after the index asked for (all by default). Changes nothing.</summary>
    public const string DesignChat = "design-chat";

    /// <summary>
    /// <c>design-draft design/&lt;id&gt; [replace]</c>: makes the design's <c>draft/</c> from its current version, or a starter prototype when there is
    /// none; refused over an existing draft unless <c>replace</c>. Nothing writes under <c>versions/</c>.
    /// </summary>
    public const string DesignDraft = "design-draft";

    /// <summary>
    /// <c>design-check design/&lt;id&gt;</c> (PIL1096): loads the draft's <c>prototype.json</c> with DIR.Lib's Prototype and checks it at <see cref="DesignSizes"/>.
    /// Says <c>clean</c>, or refuses with each problem on a line of its own.
    /// </summary>
    public const string DesignCheck = "design-check";

    /// <summary><c>design-render design/&lt;id&gt;</c>: writes <c>draft/renders/&lt;screen&gt;.png</c> for every screen at the design size and stamps them with the hash of the prototype drawn.</summary>
    public const string DesignRender = "design-render";

    /// <summary>
    /// <c>design-publish design/&lt;id&gt; why</c>: makes the next read-only version from the draft, when the check is clean and the renders are of the draft as it
    /// stands (a draft whose prototype and screens are the current version's takes its renders). The first arg is the why: a short one-line reason (<see cref="DesignWhys"/>);
    /// a second arg <c>owner</c> (PIL1171) makes it the owner's typed version, whose why is stored as <c>owner: &lt;why&gt;</c>.
    /// </summary>
    public const string DesignPublish = "design-publish";

    /// <summary>
    /// <c>design-edit design/&lt;id&gt; part cell text</c> (PIL1171): the owner typed a prose part of DESIGN.md: <c>part</c> is <c>objective</c>, <c>heading</c> or <c>notes</c>,
    /// <c>cell</c> names the cell (heading, a screen id it shows, or its number; empty for the design itself). Written into the draft, made from the current version when there
    /// is none; the designer is told at its next turn without being woken.
    /// </summary>
    public const string DesignEdit = "design-edit";

    /// <summary>
    /// <c>design-github design/&lt;id&gt; apply|dismiss part:cell</c> (PIL1171): an edit made to the design's issue text on GitHub while the design was locked here is kept beside it;
    /// <c>apply</c> types it into the draft, <c>dismiss</c> drops it.
    /// </summary>
    public const string DesignGitHub = "design-github";

    /// <summary><c>design-title design/&lt;id&gt; title</c> (#1183): sets the design's title (at most <see cref="Pilot.Contracts.DesignTitle.MaxLength"/> characters) on its row and in the draft's DESIGN.md heading.</summary>
    public const string DesignSetTitle = "design-title";

    /// <summary>
    /// <c>design-link design/&lt;id&gt; &lt;idea&gt;</c> (#1185): the design is for the idea (<c>I381</c> in the design's repo, or <c>tianwen I1829</c>); designs and ideas are linked many to many. A link there already is no change.
    /// The design's issue lists the idea and the idea's issue is told once.
    /// </summary>
    public const string DesignLink = "design-link";

    /// <summary><c>design-unlink design/&lt;id&gt; &lt;idea&gt;</c> (#1185): takes the link of the design to the idea away, on the design and on its issue.</summary>
    public const string DesignUnlink = "design-unlink";

    /// <summary><c>design-discard design/&lt;id&gt;</c> (PIL1171): removes the draft.</summary>
    public const string DesignDiscard = "design-discard";

    /// <summary>
    /// <c>design-issue design/&lt;id&gt; &lt;repo&gt; &lt;issue&gt;</c> (PIL1171): links the design to an existing issue of <c>repo</c> (a repo name the node lists, or <c>owner/name</c>), which gets the
    /// <c>pilot: design</c> label; its published versions are then written there. A design with no link gets an issue of its own in its repo at its first publish.
    /// </summary>
    public const string DesignIssue = "design-issue";

    /// <summary>
    /// <c>design-build design/&lt;id&gt; [version] [repo] [milestone]</c> (PIL1153): files one issue holding the design version's brief, notes, renders and prototype hash
    /// and makes one flight on it that remembers the design; a design that came from an idea plans that idea instead (milestone needed). Args are each empty for
    /// "not given"; the version is the current one then. Refused while a flight built from that version is in the air.
    /// </summary>
    public const string DesignBuild = "design-build";

    /// <summary>
    /// <c>design-terminals design/&lt;id&gt; &lt;cols&gt;x&lt;rows&gt;...</c> (PIL1098): sets the terminal sizes the design is checked and rendered at in cells; no args clears them.
    /// <c>design-new</c> takes them as its fourth and later args.
    /// </summary>
    public const string DesignTerminals = "design-terminals";

    /// <summary><c>design-show design/&lt;id&gt;</c>: reads one design whole, as <see cref="CommandResult.Design"/>. Changes nothing.</summary>
    public const string DesignShow = "design-show";

    /// <summary><c>designs node</c>: reads every design, newest first, as <see cref="CommandResult.Designs"/>. Changes nothing.</summary>
    public const string Designs = "designs";

    /// <summary>The prefix of a design target: <c>design/TIA-DSN3</c> or <c>design/DSN-1</c>: the id in any shape (a repo-relative <c>TIA-DSN3</c>, the node-wide <c>DSN-1</c> that keeps answering on its node); a verb finds the design by either (#1502).</summary>
    public const string DesignTargetPrefix = "design/";

    /// <summary>The target of design <paramref name="id"/>.</summary>
    public static string DesignTarget(string id) => DesignTargetPrefix + id;

    /// <summary>The design id a target names, or null when it is not a design target.</summary>
    public static string? DesignIdOf(string subject) =>
        subject.StartsWith(DesignTargetPrefix, StringComparison.Ordinal) ? subject[DesignTargetPrefix.Length..] : null;

    /// <summary><c>tell watchtower &lt;text&gt;</c>: says the text to the node's watchtower, whichever session it is now.</summary>
    public const string Tell = "tell";

    /// <summary><c>restart-watchtower watchtower [why…]</c>: stops the watchtower and starts a fresh one, briefed from the node's state.</summary>
    public const string RestartWatchtower = "restart-watchtower";

    /// <summary><c>start-watchtower watchtower</c>: starts the watchtower where it does not run, going on with its conversation; one that runs is left as it is (#2301).</summary>
    public const string StartWatchtower = "start-watchtower";

    /// <summary>
    /// <c>raise &lt;subject&gt; ring|for-you|handled &lt;title&gt; [detail…]</c>: a card about the subject (the node, a flight,
    /// a leg, a session), from whoever raises it: how the watchtower flags what needs the controller, and logs what it did.
    /// </summary>
    public const string Raise = "raise";

    /// <summary>
    /// <c>investigated &lt;subject&gt; issue|action|ring &lt;why…&gt;</c>: an investigator's one outcome (PIL1285). The node records it as a
    /// Handled line and a decision with the why, rings the person once for <c>ring</c> (with what was tried and what is needed), and ends the run.
    /// </summary>
    public const string Investigated = "investigated";

    /// <summary>The node itself, as a target.</summary>
    public const string NodeTarget = "node";

    /// <summary>The node's watchtower, as a target: whichever session it is now.</summary>
    public const string WatchtowerTarget = "watchtower";

    /// <summary>
    /// <c>card-show card/&lt;id&gt;</c> (PIL1716): the one card the id names, open or closed, as <see cref="CommandResult.Card"/>, read from the node's card state with no
    /// snapshot built or sent. An id the node does not know is refused with <see cref="RefusalWays.NotHere"/>, saying to try another node or <c>pilot cards --all</c>. Changes nothing.
    /// The member is optional, so <see cref="NodeWire.Version"/> stays; an older node refuses the verb with no way, which a caller reads as no answer about the card.
    /// </summary>
    public const string CardShow = "card-show";

    /// <summary>What a card target starts with: <c>card/&lt;id&gt;</c>.</summary>
    public const string CardTargetPrefix = "card/";

    public static string CardTarget(string id) => CardTargetPrefix + id;

    /// <summary>What a repo target starts with: <c>repo/&lt;path to its checkout&gt;</c>.</summary>
    public const string RepoTargetPrefix = "repo/";

    /// <summary>What a flight target starts with: <c>flight/&lt;code&gt;</c>.</summary>
    public const string FlightTargetPrefix = "flight/";

    public static string RepoTarget(string path) => RepoTargetPrefix + path;

    public static string FlightTarget(string code) => FlightTargetPrefix + code;

    /// <summary>The flight's code of a subject or target (<c>flight/&lt;code&gt;</c>); null for one that names no flight. The one reading of it.</summary>
    public static string? FlightCodeOf(string subject) =>
        subject.StartsWith(FlightTargetPrefix, StringComparison.Ordinal) ? subject[FlightTargetPrefix.Length..] : null;

    /// <summary>The target naming leg <paramref name="leg"/> of flight <paramref name="code"/>.</summary>
    public static string LegTarget(string code, string leg) => $"{FlightTargetPrefix}{code}/{leg}";

    /// <summary>The words every button that sends leg <paramref name="leg"/> around again carries; the verb stays <see cref="GoAround"/>.</summary>
    public static string RedoLeg(string leg) => $"Redo leg {leg}";

    /// <summary>
    /// The button that sends a leg round with a fresh worker, whatever the last one did: why it is let go, the round and the model the next
    /// one runs on belong in the card's detail (<c>RoleModels.NextWorkerNote</c>), never in a button (#797).
    /// </summary>
    public const string FreshWorker = "Start a fresh worker";

    /// <summary>The button on a card about a stalled worker that lets it go and starts another from the branch.</summary>
    public const string RestartWorker = "Restart the worker";

    /// <summary>The redo choice naming what the next worker runs on, once it is a second redo or later (<paramref name="redo"/> is go-arounds + 1): <c>Redo leg x (redo 3, on Opus)</c>.</summary>
    public static string RedoLeg(string leg, int redo, string? model, string? effort = null) =>
        redo >= 2 && model is not null ? $"Redo leg {leg} (redo {redo}, {OnModel(model, effort)})" : RedoLeg(leg);

    /// <summary>
    /// The words of the button that sends a done leg round on its review's findings: a worker fixes them on the leg's work as it
    /// stands, nothing is thrown away, so it is not "redo" (the owner, 2026-10-29). The verb stays <see cref="GoAround"/>; from the
    /// second go-around on it names what that worker runs on, as <see cref="RedoLeg(string, int, string?, string?)"/> does.
    /// </summary>
    /// <summary>
    /// A button that sends a done leg round on what it says (<paramref name="words"/>: the review's findings, the failing checks, the
    /// conflict), from the second go-around on with the round and the model the next worker runs on: <c>(round 3, on Opus)</c>.
    /// Never "redo": the work is kept and built on (the owner, 2026-10-29).
    /// </summary>
    public static string SendBack(string words, int round, string? model, string? effort = null) =>
        round >= 2 && model is not null ? $"{words} (round {round}, {OnModel(model, effort)})" : words;

    /// <summary>The redo (go-arounds) and the model (and effort) it runs on: <c>redo 3, on Opus</c>, or <c>on Sonnet</c> before the second redo.</summary>
    public static string AttemptText(int redo, string? model, string? effort = null)
    {
        var on = model is null ? null : OnModel(model, effort);
        return redo >= 2 ? (on is null ? $"redo {redo}" : $"redo {redo}, {on}") : on ?? "";
    }

    /// <summary>The redo (go-arounds) and the model and effort of <paramref name="leg"/>'s current worker, as recorded on the row; null when none is.</summary>
    public static string? AttemptOf(LegRow leg) =>
        leg.AttemptModel is null || leg.GoArounds < 1 ? null : AttemptText(leg.GoArounds, leg.AttemptModel, leg.AttemptEffort);

    private static string OnModel(string model, string? effort) => $"on {ModelName(model)}{(effort is null ? "" : $" at {effort}")}";

    private static string ModelName(string model) => ModelFamily(model) ?? model;

    /// <summary>The family of a model id or name: Opus, Sonnet, Haiku or Fable; null for an unknown model. The one place the families are named.</summary>
    public static string? ModelFamily(string? model) =>
        model is null ? null
        : model.Contains("opus", StringComparison.OrdinalIgnoreCase) ? "Opus"
        : model.Contains("sonnet", StringComparison.OrdinalIgnoreCase) ? "Sonnet"
        : model.Contains("haiku", StringComparison.OrdinalIgnoreCase) ? "Haiku"
        : model.Contains("fable", StringComparison.OrdinalIgnoreCase) ? "Fable"
        : null;

    /// <summary>What a PR target starts with: <c>pr/&lt;owner&gt;/&lt;repo&gt;#&lt;n&gt;</c>.</summary>
    public const string PrTargetPrefix = "pr/";

    /// <summary>The target naming PR <paramref name="number"/> of <paramref name="repo"/> (<c>owner/name</c>).</summary>
    public static string PrTarget(string repo, int number) => $"{PrTargetPrefix}{repo}#{number}";

    /// <summary>What a session target starts with: <c>session/&lt;id&gt;</c>.</summary>
    public const string SessionTargetPrefix = "session/";

    /// <summary>The target naming the session row <paramref name="id"/>.</summary>
    public static string SessionTarget(string id) => SessionTargetPrefix + id;
}

/// <summary>
/// The ways a <c>merge</c> that is neither refused nor merged went (<see cref="CommandResult.Way"/>; a merge that merged has
/// none). The result's <see cref="CommandResult.Made"/> says where it stands, as the card shows it.
/// </summary>
public static class MergeWays
{
    /// <summary>The PR's checks still run: the merge waits for them and the node takes it once they pass.</summary>
    public const string Armed = "armed";

    /// <summary>The PR joined its base's merge queue: the flight lands once the queue merges it.</summary>
    public const string Queued = "queued";

    /// <summary>
    /// The node's own merge found the PR behind its base: it brought it up to date, pushed it and began a fresh review, which offers the
    /// merge again. Handled, not refused: the PR was not merged and nothing is left to answer.
    /// </summary>
    public const string Updated = "updated";

    /// <summary>
    /// A merge of this flight is already running and this ask was a repeat of it: answered ok and left alone. Not merged, and no
    /// news about where the first one stands, so a caller leaves its card open and looks again later.
    /// </summary>
    public const string InProgress = "in-progress";
}

/// <summary>What the node says of the archive, which a caller reads back.</summary>
public static class ArchiveWords
{
    /// <summary>
    /// <c>archived-flight</c> of a code the archive does not hold: the node's one refusal that says so. <c>pilot status &lt;code&gt;</c> tells it from a lookup
    /// that failed, and older nodes say it in the same words (PIL2126).
    /// </summary>
    public static string NotArchived(string code) => $"{code} is not archived";
}

/// <summary>
/// The ways a refused command was refused (<see cref="CommandResult.Way"/>), where the refusal is no verdict on the command itself or
/// says how a push was refused, so a caller acts on the way and never on the refusal's words.
/// </summary>
public static class RefusalWays
{
    /// <summary>Another command had calls out for the flight (merging its base, rerunning a check, pushing): asked again once it is free, it runs.</summary>
    public const string Busy = "busy";

    /// <summary>What the command was about has ended with it (a pairing whose last try was wrong): asked again it is refused again, and the card it came from stays closed.</summary>
    public const string Over = "over";

    /// <summary>
    /// A push GitHub refused as a protected branch (GH006) that the node could not clear: the PR was not queued, or it was taken out and
    /// the branch stayed locked, or a ruleset protects it. Asked again unchanged, it is refused again (PIL836).
    /// </summary>
    public const string ProtectedBranch = "protected-branch";

    /// <summary>A push that met the flight's PR merged meanwhile: the flight is marked merged under its work, and the commits go to a follow-up PR (PIL836).</summary>
    public const string HandedOn = "handed-on";

    /// <summary>GitHub's rate limit stopped the command: it passes by itself, so a caller waits for the reset and asks again, ringing no one (PIL1390).</summary>
    public const string RateLimited = "rate-limited";

    /// <summary>GitHub could not be reached (a network drop, no answer at all): it passes by itself, so a caller asks again later and rings no one (PIL1934).</summary>
    public const string Unreachable = "unreachable";

    /// <summary>A push that waits for room in the fleet's CI share (PIL987): it passes by itself, so a caller asks again at the next sweep and rings no one.</summary>
    public const string WaitsForCi = "waits-for-ci";

    /// <summary>
    /// A <c>card-show</c> whose card this node does not hold, open or closed (PIL1716), or shows on its own machine only (<see cref="CardRow.ThisMachineOnly"/>): the node's own final no about that card, which a window says in its
    /// panel at once. Any other refusal of the verb (an older node that knows no <c>card-show</c>, a handler that threw) carries no way and is no answer
    /// about the card, so a window keeps waiting for the snapshot.
    /// </summary>
    public const string NotHere = "not-here";

    /// <summary>
    /// The flight changed while the command's GitHub and git calls were out; nothing was recorded. Asked again it runs on the flight as it is now,
    /// so a caller waits for its next turn and rings no one (PIL1982).
    /// </summary>
    public const string Moved = "moved";

    /// <summary>The node stopped (a restart, an update) while the command ran, so it did not finish: run it again (PIL2126).</summary>
    public const string CutOff = "cut-off";

    /// <summary>Whether <paramref name="way"/> is one of these.</summary>
    public static bool Is(string? way) => way is Busy or Over or ProtectedBranch or HandedOn or RateLimited or Unreachable or WaitsForCi or NotHere or Moved or CutOff;
}

/// <summary>The ways an <c>edit-idea</c> went (<see cref="CommandResult.Way"/>).</summary>
public static class IdeaEditWays
{
    /// <summary>Saved as given: GitHub had not changed the idea since the edit started.</summary>
    public const string Saved = "saved";

    /// <summary>GitHub had changed it elsewhere: Claude's merge of both versions is saved.</summary>
    public const string Merged = "merged";

    /// <summary>The two versions contradict: nothing is written, a card asks which to keep (<see cref="CommandResult.Made"/> is its id).</summary>
    public const string Asked = "asked";
}

/// <summary>One part of a break-up: a title, a body and the questions left open for it.</summary>
public sealed record BreakUpPart(string Title, string Body, string[] OpenQuestions);

/// <summary>What Claude proposes for splitting an issue (<see cref="Verbs.BreakUpIssue"/>), beside the text it read and the <c>updated_at</c> it read, which accepting goes from.</summary>
public sealed record BreakUpProposal(BreakUpPart[] Parts, string CurrentTitle, string CurrentBody, DateTimeOffset UpdatedAt, string? Milestone, string? Priority);

/// <summary>What Claude proposes for an idea's text (<see cref="Verbs.TidyIdea"/>), beside the text it read, and the <c>updated_at</c> of the issue it read, which saving it goes from.</summary>
public sealed record IdeaTidyProposal(string Title, string Body, string CurrentTitle, string CurrentBody, DateTimeOffset UpdatedAt)
{
    /// <summary>Where Claude proposes the idea be planned (<see cref="Verbs.ProposeMilestone"/>), beside its text; null when the proposal was not asked for.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MilestoneProposal? Milestone { get; init; }
}

/// <summary>An open milestone of a repo, as a choice for planning an idea into.</summary>
public sealed record MilestoneChoice(string Title, string Description, DateTimeOffset? DueOn, int OpenIssues);

/// <summary>
/// The answer to <see cref="Verbs.ProposeMilestone"/>: the repo's open milestones but Ideas, and Claude's proposal, which is one of them
/// (<see cref="Title"/>), or a new one (<see cref="NewTitle"/> with <see cref="NewDescription"/>), or nothing, with <see cref="Note"/> saying why.
/// </summary>
public sealed record MilestoneProposal(MilestoneChoice[] Open, string? Title = null, string? NewTitle = null, string? NewDescription = null, string? Reason = null, string? Note = null);

/// <summary>The ways a <c>say</c> reaches a session (<see cref="CommandResult.Way"/>).</summary>
public static class SayWays
{
    /// <summary>
    /// A background session not mid-turn was stopped and continued with the text as a user turn. Claude Code continues
    /// it under its own session id with its own options (<see cref="CommandResult.SessionId"/> says which), holding the
    /// whole conversation.
    /// </summary>
    public const string Resumed = "resumed";

    /// <summary>
    /// The text went over Claude Code's intercom (SendMessage) as a cross-session message: how a session mid-turn, and
    /// any interactive session, is reached without stopping it.
    /// </summary>
    public const string Relayed = "relayed";

    /// <summary>
    /// The text was written to the standard input of the node's own long-lived stream session (the watchtower), at once, and queued
    /// behind its turn when it was working: no resume and no intercom.
    /// </summary>
    public const string Streamed = "streamed";
}

/// <summary>
/// One line of the node's black box (<c>blackbox.jsonl</c> in its data folder): a command and what became of it, kept
/// whole and never compacted, so who did what survives every restart.
/// </summary>
public sealed record BlackBoxLine
{
    /// <summary>When the node finished the command.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>The sequence number of its result on the stream.</summary>
    public required long Seq { get; init; }

    /// <summary>Who sent it (<see cref="CommandRequest.Who"/>).</summary>
    public required string Who { get; init; }

    public required string Verb { get; init; }

    public required string Target { get; init; }

    /// <summary>Whether the node did it.</summary>
    public required bool Ok { get; init; }

    /// <summary>How, for a verb with more than one way (<see cref="SayWays"/>).</summary>
    public string? Way { get; init; }

    /// <summary>Why not, when it was refused.</summary>
    public string? Error { get; init; }

    /// <summary>Whether the node ran it directly: an assistant's your-only command, done without the person's answer (<see cref="Who"/> is that session).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Autopilot { get; init; }

    /// <summary>The message the sender acted on (<see cref="CommandRequest.Why"/>), when it gave one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Why { get; init; }

    /// <summary>
    /// What a command answered as queued waits for (<see cref="CommandResult.Waiting"/>): its Ok with no way is no result yet, and the
    /// line says so (#1460). Null, and left out of the line, for a command that ran.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Waiting { get; init; }
}
