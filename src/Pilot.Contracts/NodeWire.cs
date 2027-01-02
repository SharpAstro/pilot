namespace Pilot.Contracts;

/// <summary>
/// The version of the wire a node and its clients speak, and its routes. A client and node ship together, but a node
/// started from an older build can still be running after an update, so a client compares this before anything else
/// (<c>GET /api/v1/node</c>), and never the build version.
/// </summary>
/// <remarks>
/// Raise it when a change would make an older client misread a newer node, or the reverse: a route removed or renamed,
/// a field whose meaning changed, an event a client must handle. Adding a route or an optional field does not raise it.
/// </remarks>
public static class NodeWire
{
    /// <summary>
    /// 1: the node skeleton (#41): node info, the event stream with the session rows, one command route. 2: the
    /// <c>legRemoved</c> event (<c>remove-leg</c>), which a client that does not know it cannot read. 3: the <c>milestonesChanged</c> and
    /// <c>issuesChanged</c> events and the snapshot's milestones and issues (<c>set-milestone</c>). 4: the session ledger's
    /// <see cref="SessionRow.StartReason"/>, <see cref="SessionRow.EndReason"/>, <see cref="SessionRow.EndedAt"/> and
    /// <see cref="SessionRow.WallSeconds"/> (#542). 5: the <c>decision</c> event (#583), which a client that does not know it cannot read. 6: <see cref="NodeInfo.Ranges"/> and <see cref="SettingRow.Deviations"/>, the role ranges a node runs with and where they differ from the fleet's (#599). 7: <see cref="CommandResult.BreakUp"/> and the <c>break-up-issue</c> and <c>accept-break-up</c> verbs (#656). 8: <see cref="JobKind.Bench"/>, the exclusive job of <c>pilot run --alone</c> (#675), a kind an older client cannot read. 9: <see cref="CardRow.Commits"/>, the commits a card's text names, each linked to its page (#691). 10: the <c>retired</c> outcome of <c>finish-leg</c> (#799), which an older node refuses. (<see cref="CardRow.RungAgainAt"/> of #799 is optional, so it does not raise it; nor do <see cref="JobRow.Local"/> and <see cref="JobRow.BenchVm"/> of #823, which an older reader skips and an older row reads as none.) 11: the <c>flight-changes</c> verb (<see cref="Verbs.FlightChanges"/>, #824), which a node answers for its own flight from its plane and an older peer refuses; the overlap check then falls back to that peer's pushed branch. 12: the <c>chatChanged</c> event (PIL855), sent as the watchtower's words stream, which a client that does not know it cannot read, and the <c>chat-now</c> verb (<see cref="Verbs.ChatNow"/>), which an older node refuses. (<see cref="ChatPage.Partial"/>, <see cref="ChatPage.Doing"/>, <see cref="ChatPage.QueuedBehind"/> and <see cref="ChatPage.Timings"/> are optional, so an older node's page stays readable.) 13: the <c>answer-ask</c> verb (<see cref="Verbs.AnswerAsk"/>) and <see cref="ChatPage.Asks"/>, the permission prompts and questions the watchtower waits on, which an older node does not carry or take. (<see cref="SummaryRow.NotFollowing"/> of PIL903 is optional, so it does not raise it.) 14: <see cref="SessionRole.Fixer"/> (PIL1008), a session role an older client cannot read. (<see cref="SessionRow.Pr"/> and <see cref="SessionRow.FixRound"/> are optional, so they do not raise it.) 15: the <c>flightArchived</c> event (PIL1083), sent when a landed flight leaves the live state for the archive, which a client that does not know it cannot read, and the <c>archive-flight</c>, <c>archived-flights</c> and <c>archived-flight</c> verbs, which an older node refuses. (<see cref="NodeRow.ArchivedFlights"/> is optional, so it does not raise it.) 16: the design verbs (PIL1096: <c>design-new</c>, <c>design-brief</c>, <c>design-draft</c>, <c>design-check</c>, <c>design-render</c>, <c>design-publish</c>, <c>design-show</c> and <c>designs</c>) and <see cref="CommandResult.Designs"/> and <see cref="CommandResult.Design"/>, which an older node refuses. 17: the <c>design-terminals</c> verb (PIL1098), which sets the terminal sizes a design is checked and rendered at in cells and which an older node refuses. (<see cref="DesignRow.Terminals"/> is defaulted, so it does not raise it.) 18: the <c>flightWithdrawn</c> event (PIL1111), sent when a mistaken flight is withdrawn, which a client that does not know it cannot read, and the <c>withdraw-flight</c> verb, which an older node refuses. 19: <see cref="SessionRole.Designer"/> (PIL1151), a session role an older client cannot read. 20: the <c>design-say</c> and <c>design-chat</c> verbs (PIL1151) and <see cref="CommandResult.DesignChat"/>, which an older node refuses. (<see cref="ChatPage.Status"/> and the designer members of <see cref="DesignRow"/> are optional.) 21: the <c>mark-design</c> verb (PIL1152) and <see cref="IdeaRow.NeedsDesign"/>, which an older node refuses or drops. 22: the <c>design-from-idea</c> verb (PIL1152), <see cref="DesignRow.FromIdea"/>, <see cref="IdeaRow.Design"/> and <see cref="IdeaRow.DesignVersion"/>, and the <c>--anyway</c> argument of <c>plan-idea</c>, which an older node refuses or drops. 23: the <c>design-build</c> verb (PIL1153), <see cref="FlightRow.FromDesign"/> and its two members, and <see cref="DesignRow.Builds"/>, which an older node refuses or drops. 24: the <c>design-edit</c> and <c>design-discard</c> verbs, the <c>owner</c> argument of <c>design-publish</c> (PIL1171) and <see cref="DesignRow.DesignerTyped"/>, which an older node refuses or drops. 25: the <c>design-issue</c> verb (PIL1171), which links a design to its GitHub issue and which an older node refuses, and the sync members of <see cref="DesignRow"/> (<see cref="DesignRow.IssueRepo"/>, <see cref="DesignRow.IssueNumber"/>, <see cref="DesignRow.SyncedVersion"/>, <see cref="DesignRow.SyncError"/>, <see cref="DesignRow.MadeOn"/>), which an older reader drops. 26: the <c>design-github</c> verb (PIL1171), which applies or dismisses an edit made on GitHub while a design was locked and which an older node refuses, and the lock members of <see cref="DesignRow"/> (<see cref="DesignRow.LockWanted"/>, <see cref="DesignRow.LockHeld"/>, <see cref="DesignRow.LockedBy"/>, <see cref="DesignRow.GitHubEdits"/>), which an older reader drops. 27: the <c>design-renders</c> verb (PIL1186) and <see cref="CommandResult.DesignRenders"/>, which an older node refuses. 28: the <c>branch-retry</c> verb (<see cref="Verbs.BranchRetry"/>, PIL1265), which clears a refused landed-branch delete and which an older node refuses. (<see cref="FlightRow.BranchDeleteFailed"/> and <see cref="FlightRow.BranchDeleteFailedAt"/> are optional, so they do not raise it.) 29: <see cref="PullRequestKind.RebaseOnly"/> (PIL1299), a Pull requests state an older client cannot read. (<see cref="FlightRow.RebaseOnly"/> is optional, so it does not raise it.) 30: <see cref="SessionRole.Investigator"/> (PIL1285), a session role an older client cannot read, and the <c>investigated</c> verb, which an older node refuses. 31: the <c>flight-follow-up</c> verb (<see cref="Verbs.FlightFollowUp"/>, PIL1340), which an older node refuses. (<see cref="FlightRow.RepoFollowUps"/> is defaulted, so it does not raise it.) 32: a tell's picture (<see cref="CommandRequest.Attachment"/> on <c>tell</c>, PIL1366), which an older node drops without a word, so a client asks the node's wire before it sends one. 33: the <c>othersShowCards</c> event (#1357), sent to each client when another client starts or stops showing the cards, which a client that does not know it cannot read. 34: the <c>note-end</c> verb (<see cref="Verbs.NoteEnd"/>, #1664), which records a review note's end with evidence and which an older node refuses. 35: the in-play event stream (PIL1723): <c>?scope=inplay</c> on the events route sends a first snapshot of only what is in play (<see cref="SnapshotScopes"/>), <c>?client=</c> names the client kind (<see cref="ClientKinds"/>), a client says <see cref="ClientPage.History"/> to ask for the rest, and the node answers with paged <c>snapshotHistory</c> events (<see cref="SnapshotHistoryEvent"/>, unnumbered), which an older client cannot read; a client asks history only from a node at 35 or newer. 36: the <c>--issue</c> argument of <c>flight-follow-up</c> (<see cref="Verbs.IssueFlag"/>, PIL1783), which an older node would ignore and so open a second issue, so a client sends it only to a node at 36 or newer. 37: the <c>session-interrupt</c> verb (<see cref="Verbs.SessionInterrupt"/>, #1848), which stops a stream session's running turn and which an older node refuses. (<see cref="ChatPage.Stopping"/> and <see cref="ChatPage.Stopped"/> are optional, so they do not raise it; nor is <see cref="ChatPage.Running"/> of PIL1856.) 38: the <c>keep</c> argument of <c>run</c> (<see cref="Verbs.KeepArg"/>, PIL653), which an older node would take for the folder and so refuse; a client sends it only to a node at 38 or newer; so are the <c>--restart-if</c>, <c>--restarts</c>, <c>--stop-file</c>, <c>--wake-when</c> and <c>--wake-file</c> arguments of <c>run</c>, and the <c>stop-job</c> and <c>follow-job</c> verbs (<see cref="Verbs.StopJob"/>, <see cref="Verbs.FollowJob"/>), which an older node refuses. (<see cref="JobRow.Kept"/> is optional, so it does not raise it.) 39: <c>answer-ask</c>'s <c>always</c> decision and the <c>revoke-allow</c> verb (<see cref="Verbs.RevokeAllow"/>, PIL1857), which an older node refuses. (<see cref="ChatPage.Allowed"/>, <see cref="ChatPage.AllowedKeptIn"/>, <see cref="ChatPage.Answered"/> and <see cref="ChatAsk.AlwaysSays"/> are optional, so they do not raise it.) 40: the <c>watchtower-model</c> verb (<see cref="Verbs.WatchtowerModel"/>, PIL1859), which switches the watchtower's model and effort and which an older node refuses. (<see cref="ChatPage.WatchtowerRow"/>, <see cref="ChatPage.WatchtowerSetting"/>, <see cref="ChatPage.WatchtowerChoices"/>, <see cref="ChatPage.SwitchWaits"/> and <see cref="ChatPage.CompactShare"/> are optional, so they do not raise it.) 41: the <c>--after</c> arg of <c>create-flight</c> (<see cref="Verbs.AfterFlag"/>, PIL1853), which makes the flight already held on another; an older node would read it as title words. 42: the repo GitHub read route (<see cref="RepoGitHubReadsRoute"/>, #1503), which an older node does not serve: the asker reads the repo itself. 43: the <c>nothing-to-plan</c> verb (<see cref="Verbs.NothingToPlan"/>, #1929) and the <c>close-issue</c> arg of <c>withdraw-flight</c> (<see cref="Verbs.CloseIssueArg"/>), which an older node refuses (the first) or reads as part of the why (the second).
    /// 44: the <c>jobsRemoved</c> event (#2038), sent when ended jobs leave the live state for the disk, which a client that does not know it cannot read, and the <c>GET /api/v1/jobs/{id}</c> route (<see cref="JobRoute"/>) that answers for a job the state no longer holds. (<see cref="SnapshotEvent.JobHighWater"/> is optional, so it does not raise it.) 45: the <c>cardsRemoved</c> event (#2038), sent when closed cards leave the live state for the disk, which a client that does not know it cannot read. (<see cref="SnapshotEvent.CardHighWater"/> and <see cref="SnapshotEvent.FlightCardHighWater"/> are optional, so they do not raise it.) 46: the <c>label-node</c> and <c>taint-node</c> verbs (<see cref="Verbs.LabelNode"/>, <see cref="Verbs.TaintNode"/>, #255), which an older node refuses, and <see cref="NodeInfo.Labels"/> and <see cref="NodeInfo.Taints"/> (optional, so they do not raise it alone), and the <c>--on</c>, <c>--needs</c>, <c>--placed-from</c> and <c>--placed-by</c> arguments of <c>create-flight</c> (<see cref="Verbs.OnFlag"/>, <see cref="Verbs.NeedsFlag"/>, <see cref="Verbs.PlacedFromFlag"/>, <see cref="Verbs.PlacedByFlag"/>), which an older node would read as title words, so a client and a routing node send them only to a node at 46 or newer, and the <c>--to</c> argument of <c>move-flight</c> (<see cref="Verbs.ToFlag"/>), which an older node would ignore and move the flight to another node than the one named, and <see cref="FlightMove.Named"/> (optional). (<see cref="FlightRow.Placement"/> is optional, so it does not raise it.)
    /// 47: the <c>decline-milestones</c> verb (<see cref="Verbs.DeclineMilestones"/>, PIL512), which an older node refuses; <see cref="IssueRow.Suggestion"/>, <see cref="IssueRow.Suggesting"/> and <see cref="MilestoneSuggestions.Node"/> are optional, so they do not raise it alone.
    /// 48: the <c>flight-order</c> verb (<see cref="Verbs.FlightOrder"/>, #260), which puts a flight at a level and in the person's place inside it and which an older node refuses. (<see cref="FlightRow.QueuePlace"/> is optional, so it does not raise it alone.) Unraised: <see cref="NodeRow.Tunnels"/> and <see cref="NodeInfo.Tunnels"/> (PIL672), the SSH tunnels a node keeps, are optional, so an older reader skips them and an older node says none.
    /// 49: a machine asks as what it is called (<see cref="GrantRequest.Name"/>, <see cref="GrantRequest.BothWays"/>) and not under a label of its own, and the machines of a fleet tell each other no label either
    /// (<see cref="FleetWord"/>). Neither a machine of 48 nor one of 49 takes the other's ask, and the older is updated first. One of 48 does not take the word of one of 49 either, which nobody is told: it hears who is in
    /// the fleet once it is updated. Pairings stay as they are.
    /// 50: the codes of a pairing are typed, each on the other machine, and the one that was asked lets the asker in only once both were (<see cref="PairBack"/>); the nodes do it themselves (<see cref="Verbs.Pair"/>), so
    /// the <c>/api/v1/codes</c> route and the <c>grant-paired</c> verb are gone. Two machines pair when both have it: the asker looks at the node's wire, and says its own (<see cref="GrantRequest.Wire"/>).
    /// 51: the machines of a fleet each say whom they were paired with themselves, and who is in it is worked out from that (<see cref="FleetWord"/>). Neither a machine of 50 nor one of 51 takes the other's word: each hears
    /// who came and who went once both are updated. Pairings stay as they are.
    /// 52: no node gives a token or takes one, nor one that is reached over SSH alone, which did until now: an ask is for a pairing, and what the ticket and the node said of tokens is gone. A machine of 50 pairs with one
    /// of 52 as before. Where it was let in by a token, or asks for one (<c>pilot nodes add</c>), it is refused and told to pair, or to update. A node of 50 that is asked to pair by one of 52 does so over SSH too.
    /// An encrypted connection that was meant for another key is answered now (<see cref="SealedConnection"/>), and one before 52 just ends it, which reads as a node that is not there.
    /// Unraised: <see cref="AdmissionRow.PeerWaiters"/> (#2188) is defaulted, so an older reader skips it and an older node says none.
    /// 53: the <c>prReviewsRemoved</c> event (#2280), sent when closed PR reviews leave the live state for the disk, which a client that does not know it cannot read.
    /// </summary>
    public const int Version = 53;

    /// <summary>The first wire whose nodes pair as this one does.</summary>
    public const int PairsByTyping = 50;

    /// <summary>The first wire whose nodes work out who is in the fleet from who was paired with whom (<see cref="FleetWord"/>).</summary>
    public const int FleetByPairings = 51;

    /// <summary>Which node this is. A machine on the LAN with no grant is told who it is and how the two are paired, and no more (<see cref="NodeInfo.Unpaired"/>).</summary>
    public const string NodeRoute = "/api/v1/node";

    /// <summary>The event stream, a WebSocket: <c>?since=&lt;seq&gt;&amp;stream=&lt;id&gt;</c> to resume. A grant's on the LAN, and it ends when the grant is taken back.</summary>
    public const string EventsRoute = "/api/v1/events";

    /// <summary>Every session row as of now, a <see cref="SessionRow"/> array in the response envelope (the snapshot's sessions, on their own). A grant's on the LAN.</summary>
    public const string SessionsRoute = "/api/v1/sessions";

    /// <summary>
    /// A session's transcript as entries, a <see cref="TranscriptPage"/>: <c>/api/v1/sessions/&lt;row id&gt;/transcript</c>,
    /// <c>?after=&lt;index&gt;</c> for what came after (else its last entries). A grant's on the LAN: it is the session's words.
    /// </summary>
    public static string TranscriptRoute(string rowId) => $"{SessionsRoute}/{Uri.EscapeDataString(rowId)}/transcript";

    /// <summary>The route pattern of <see cref="TranscriptRoute"/>, as the node maps it.</summary>
    public const string TranscriptPattern = SessionsRoute + "/{id}/transcript";

    /// <summary>
    /// The conversation with the watchtower as one feed, a <see cref="ChatPage"/>: <c>/api/v1/chat</c>, <c>?after=&lt;index&gt;</c>
    /// for what came after (else its last entries). The entries run across the current watchtower and every earlier one.
    /// A grant's on the LAN, as a transcript is: it is the session's words.
    /// </summary>
    public const string ChatRoute = "/api/v1/chat";

    /// <summary>
    /// The token ledger over a window, a <see cref="SpendReport"/>: <c>/api/v1/spend?window=5h|today|week</c>. A grant's on
    /// the LAN, as the other spend routes are (#2023).
    /// </summary>
    public const string SpendRoute = "/api/v1/spend";

    /// <summary>
    /// The end of the node's rolling logs, a <see cref="NodeLogs"/>: <c>/api/v1/logs?which=gui|node&amp;tail=&lt;n&gt;</c>, both logs when <c>which</c> is left out,
    /// <see cref="NodeLogs.DefaultTail"/> lines without <c>tail</c>. A grant's on the LAN, as a job's log is.
    /// </summary>
    public const string LogsRoute = "/api/v1/logs";

    /// <summary>
    /// The decisions in the black box, a <see cref="DecisionReport"/>, oldest first: <c>/api/v1/decisions?flight=&amp;kind=&amp;since=</c>
    /// (since as a time). A grant's on the LAN, as spend is.
    /// </summary>
    public const string DecisionsRoute = "/api/v1/decisions";

    /// <summary>The ledger's waste over a window, a <see cref="SpendWasteReport"/>: <c>/api/v1/spend/waste?window=5h|today|week</c>.</summary>
    public const string SpendWasteRoute = "/api/v1/spend/waste";

    /// <summary>One flight's spend so far, per leg and round, a <see cref="SpendFlightReport"/>: <c>/api/v1/spend/flight?code=PIL515</c>.</summary>
    public const string SpendFlightRoute = "/api/v1/spend/flight";

    /// <summary>Every flight's tokens so far in one read, a code to tokens map: <c>/api/v1/spend/tokens</c>. The Flights page repeats it, as a snapshot's <see cref="FlightRow.Tokens"/> is only as new as the connect.</summary>
    public const string SpendTokensRoute = "/api/v1/spend/tokens";

    /// <summary>The node's jobs: <c>/api/v1/jobs/&lt;id&gt;/log</c> is one's output, its end, as a <see cref="JobLog"/>.</summary>
    public const string JobsRoute = "/api/v1/jobs";

    /// <summary>
    /// The end of a job's output, a <see cref="JobLog"/>: <c>/api/v1/jobs/&lt;id&gt;/log</c>. A grant's on the LAN, as a
    /// transcript is: it is what ran on this machine.
    /// </summary>
    public static string JobLogRoute(string jobId) => $"{JobsRoute}/{Uri.EscapeDataString(jobId)}/log";

    /// <summary>One file a job left in its artifacts directory: <c>/api/v1/jobs/&lt;id&gt;/artifacts/&lt;name&gt;</c>, the file itself. A grant's on the LAN, like the log.</summary>
    public static string JobArtifactRoute(string jobId, string name) => $"{JobsRoute}/{Uri.EscapeDataString(jobId)}/artifacts/{Uri.EscapeDataString(name)}";

    /// <summary>The route pattern of <see cref="JobArtifactRoute"/>, as the node maps it.</summary>
    public const string JobArtifactPattern = JobsRoute + "/{id}/artifacts/{name}";

    /// <summary>The route pattern of <see cref="JobLogRoute"/>, as the node maps it.</summary>
    /// <summary>One job's row, live or taken out of the state to the disk (#2038).</summary>
    public static string JobRoute(string jobId) => $"{JobsRoute}/{Uri.EscapeDataString(jobId)}";

    /// <summary>The pattern of <see cref="JobRoute"/>. A grant's on the LAN, like the log.</summary>
    public const string JobPattern = JobsRoute + "/{id}";

    public const string JobLogPattern = JobsRoute + "/{id}/log";

    /// <summary>
    /// The copy the node keeps of an image artifact: <c>/api/v1/attachments/&lt;id&gt;</c>, the file itself. A grant's on the
    /// LAN, as a transcript is: a screenshot shows what the session showed.
    /// </summary>
    public static string AttachmentRoute(string id) => $"{AttachmentsRoute}/{Uri.EscapeDataString(id)}";

    /// <summary>The attachments' route, without an id.</summary>
    public const string AttachmentsRoute = "/api/v1/attachments";

    /// <summary>The route pattern of <see cref="AttachmentRoute"/>, as the node maps it.</summary>
    public const string AttachmentPattern = AttachmentsRoute + "/{id}";

    /// <summary>The repos a flight can be made in, a <see cref="RepoInfo"/> array: the flights' repos and their sibling clones.</summary>
    public const string ReposRoute = "/api/v1/repos";

    /// <summary>
    /// Where each repo stands, a <see cref="RepoStatus"/> array: the node's cache of git and gh, refreshed by itself;
    /// <c>?refresh=true</c> waits for a fresh read. A grant's on the LAN, as <see cref="ReposRoute"/> is.
    /// </summary>
    public const string RepoStatusRoute = "/api/v1/repos/status";

    /// <summary>
    /// A node's last whole GitHub read of the repos asked, a <see cref="RepoGitHubRead"/> array (#1503): <c>?repos=owner/name,owner/name</c>; a repo it has no whole read of is left out.
    /// A grant's on the LAN, read only. An older node answers 404.
    /// </summary>
    public const string RepoGitHubReadsRoute = "/api/v1/repos/github";

    /// <summary>A repo's open issues, an <see cref="IssueInfo"/> array: <c>?path=&lt;checkout&gt;</c>.</summary>
    public const string IssuesRoute = "/api/v1/repos/issues";

    /// <summary>Every command, as a <see cref="CommandRequest"/>.</summary>
    public const string CommandsRoute = "/api/v1/commands";

    /// <summary><c>POST</c>: one Claude Code hook's stdin, as <c>pilot-node hook</c> forwards it. This machine only.</summary>
    public const string HooksRoute = "/api/v1/hooks";

    /// <summary>The merge and test guard for a shell call's PreToolUse (Bash, PowerShell, Monitor): the deny <c>pilot-node merge-guard</c> prints, or 204 (#1811).</summary>
    public const string HooksGuardRoute = "/api/v1/hooks/guard";

    /// <summary>
    /// <c>POST</c> a <see cref="GrantRequest"/> to be paired with this node from another machine; <c>GET /&lt;id&gt;</c> for its
    /// <see cref="GrantTicket"/>; <c>GET</c> alone, from this machine only, the grants given.
    /// </summary>
    public const string GrantsRoute = "/api/v1/grants";

    /// <summary><c>POST</c> a <see cref="PairingKey"/> for the ask <paramref name="id"/>: its <see cref="GrantTicket"/> with the node's key.</summary>
    public static string GrantKeyRoute(string id) => $"{GrantsRoute}/{Uri.EscapeDataString(id)}/key";

    /// <summary>
    /// Whether a request is one that two machines make before they are paired: who the node is, the ask, and where it stands. No other is made in the clear.
    /// </summary>
    internal static bool IsOfPairing(HttpMethod method, string path)
    {
        var ask = path.StartsWith(GrantsRoute + "/", StringComparison.Ordinal) ? path[(GrantsRoute.Length + 1)..] : "";
        return method == HttpMethod.Get ? path == NodeRoute || ask.Length > 0 && !ask.Contains('/')
            : method == HttpMethod.Post && (path == GrantsRoute || ask.EndsWith("/key", StringComparison.Ordinal) && ask.IndexOf('/') == ask.Length - "/key".Length);
    }

    /// <summary>The route pattern of <see cref="GrantKeyRoute"/>, as the node maps it.</summary>
    public const string GrantKeyPattern = GrantsRoute + "/{id}/key";

    /// <summary>
    /// <c>POST</c> a <see cref="PairBack"/>: a machine that was just paired with this node, both ways, says where its own is; <see cref="PairedBack"/>. Over the encrypted connection only,
    /// and once.
    /// </summary>
    public const string PairBackRoute = "/api/v1/pair-back";

    /// <summary>Where the machines of a fleet tell each other who was paired and who was taken out (<see cref="FleetWord"/>).</summary>
    public const string FleetRoute = "/api/v1/fleet";

    /// <summary><c>GET</c>: whom the node takes the program that asks for (<see cref="CallerInfo"/>), as it does for a command. This machine only; an older node answers 404.</summary>
    public const string CallerRoute = "/api/v1/caller";

    /// <summary><c>GET</c>: the node's <see cref="SettingsPage"/>, its settings as <c>settings.json</c> says them; no setup check runs. A grant's on the LAN to read; a secret's row says only that it is set.</summary>
    public const string SettingsRoute = "/api/v1/settings";

    /// <summary>
    /// <c>GET</c>: the setup checklist, <see cref="SetupChecks"/>, the node's cache of it with the time it was measured;
    /// <c>?refresh=true</c> runs the checks again, and <c>?only=sign-in</c> answers with that one alone, at once. A grant's on the LAN, like the settings.
    /// </summary>
    public const string SettingsChecksRoute = "/api/v1/settings/checks";

    /// <summary>
    /// <c>GET</c>: who may connect remotely, who is connected and what is still to do for it (<see cref="RemotePage"/>), with the last <c>?audit=</c> entries of the audit log. This machine only, as is the log;
    /// an older node answers 404.
    /// </summary>
    public const string RemoteRoute = "/api/v1/remote";

    /// <summary><c>GET</c>: the audit log of the remote connections (<see cref="RemoteAuditPage"/>), the newest first: <c>?before=</c> a number, <c>?take=</c>, <c>?search=</c>, <c>?only=refused|change</c>.</summary>
    public const string RemoteAuditRoute = "/api/v1/remote/audit";

    /// <summary>
    /// <c>GET</c> with an upgrade to <see cref="RemoteToProtocol"/>: has this node connect to a paired machine that is not on its network, through the relay. From the answer 101 on, what is written goes to that machine's
    /// node and what it says comes back. 412 where this machine is not registered with the relay, and 502 with why when it did not come about. This machine only; an older node answers 404.
    /// </summary>
    public const string RemoteToRoute = "/api/v1/remote/to";

    /// <summary>What the connection of <see cref="RemoteToRoute"/> becomes: the plain HTTP of the other machine's node.</summary>
    public const string RemoteToProtocol = "pilot-node";

    /// <summary>The request that connects to the machine that holds <paramref name="peer"/>, which is called <paramref name="name"/> here.</summary>
    public static string RemoteToRequest(LAN.Lib.LanPeerKey peer, string name) => $"{RemoteToRoute}?node={Uri.EscapeDataString(peer.ToString())}&name={Uri.EscapeDataString(name)}";

    /// <summary>The service name a node announces on the LAN (LAN.Lib), so a client finds nodes and nothing else.</summary>
    public const string LanService = "pilot-node";

    /// <summary>What a node says of a route that no other machine may use, whatever it was granted.</summary>
    public const string HereOnly = "this route is for this machine only";

    /// <summary>The TCP port a node listens on for the LAN (<c>--lan</c>) unless told another.</summary>
    public const int DefaultLanPort = 47731;

    /// <summary>The loopback TCP port the node serves pilot's MCP server on, over HTTP (#1385), beside the LAN port.</summary>
    public const int DefaultMcpPort = 47732;

    /// <summary>The loopback TCP port the node serves Claude Code's HTTP hooks on (#1811), beside the MCP port.</summary>
    public const int DefaultHooksPort = 47733;

    /// <summary>The route of that MCP server: Streamable HTTP, one JSON-RPC message per POST.</summary>
    public const string McpRoute = "/mcp";

    /// <summary>
    /// The route of the desktop cat's tools (buddy_say and the rest), served by the node beside <see cref="McpRoute"/> and passed on to the running cat
    /// over its named pipe. Only the watchtower's token is served there.
    /// </summary>
    public const string McpBuddyRoute = "/mcp/buddy";
}

/// <summary>How a node process ends, for whoever started it: a keeper must not restart a node that found another running.</summary>
public static class NodeExitCodes
{
    /// <summary>A clean stop.</summary>
    public const int Stopped = 0;

    /// <summary>The command line was wrong, or named a socket this system cannot bind.</summary>
    public const int InvalidArguments = 2;

    /// <summary>Another node holds the lock on the socket, so this one never started.</summary>
    public const int AlreadyRunning = 3;

    /// <summary>The store was written by a newer node, so this one never started: a keeper must not restart it either, as it would refuse again.</summary>
    public const int StoreTooNew = 4;
}
