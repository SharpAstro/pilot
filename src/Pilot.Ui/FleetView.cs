using System.Collections.Concurrent;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>One node in a few counts, from its own feed (<see cref="NodeFeed.Summary"/>).</summary>
internal sealed record NodeSummary
{
    public required bool Connected { get; init; }

    /// <summary>Where its feed's connection goes: for a paired node where that one proved its key last. Null where not known.</summary>
    public string? At { get; init; }

    /// <summary>When its stream went down (its first failed open, or its drop after being live); null while it is up, and before the first try failed.</summary>
    public DateTimeOffset? DownSince { get; init; }

    /// <summary>How often its feed tries again; null where not known.</summary>
    public TimeSpan? RetryEvery { get; init; }

    /// <summary>What its feed says of the connection: live, waiting, retrying.</summary>
    public required string Status { get; init; }

    /// <summary>Why the encrypted connection to a paired node did not come about (<see cref="SealedRefusedException"/>), as its last try said; null while it is up, and for a node that is merely away.</summary>
    public string? Refused { get; init; }

    /// <summary>What the node said it is; null until it has.</summary>
    public NodeInfo? Node { get; init; }

    /// <summary>Its event stream's id: one node heard twice (on its socket and on the LAN) is one node.</summary>
    public string? Stream { get; init; }

    /// <summary>Whose account, in a line; null when it knows none.</summary>
    public string? Account { get; init; }

    /// <summary>Its usage in a line; null without figures.</summary>
    public string? Usage { get; init; }

    public int LiveSessions { get; init; }

    public int WaitingOnYou { get; init; }

    /// <summary>The node's flights counted by place (<see cref="FlightPlaceCounts"/>), the one count the Fleet line, the Flights header and Home read.</summary>
    public FlightPlaceCounts Places { get; init; }

    public int JobsRunning { get; init; }

    public int JobsQueued { get; init; }

    /// <summary>Who holds the job queue while a job waits (<see cref="JobQueue.HolderLine"/>); null with no queue.</summary>
    public string? JobHolder { get; init; }

    /// <summary>The first running job that has failures so far, <c>j14 running · 1 failed so far (X)</c>; null with none.</summary>
    public string? JobFailing { get; init; }

    /// <summary>What a flying leg's worker waits on (<see cref="FlightWaiting.WaitText"/>), the first when several; null with none.</summary>
    public string? LegWait { get; init; }

    public int Rings { get; init; }
}

/// <summary>One node as the Fleet page shows it, every field in words.</summary>
internal sealed record FleetLine
{
    /// <summary>Where it is known: this window's socket, or <c>host:port</c>. A paired node goes along to where it was proved last with the next look, and has its name here while it is nowhere on record.</summary>
    public required string Where { get; init; }

    /// <summary>
    /// The address the row says, when that is not <see cref="Where"/>. That is where the live connection of a paired node was proved, which has moved since the last look or is reached another way than over its SSH forward, or where one
    /// is that is not paired and has the address of a paired one's row (<c>LE9@host:port</c> then in <see cref="Where"/>).
    /// </summary>
    public string? At { get; init; }

    /// <summary>Whether it is the node this window flies.</summary>
    public required bool Here { get; init; }

    /// <summary>Whether this user may command it: this machine's node, or one a grant was saved for.</summary>
    public required bool CanCommand { get; init; }

    /// <summary>Its machine: <c>SE2 · DESKTOP-7</c>, or the name it announced until it has said.</summary>
    public required string Machine { get; init; }

    /// <summary>live, or what its connection is doing.</summary>
    public required string State { get; init; }

    public required bool Connected { get; init; }

    /// <summary>Whether it never said hello: not connected and no <see cref="NodeInfo"/> ever received.</summary>
    public bool NeverReached { get; init; }

    /// <summary>Whether the node was heard and cannot be reached now: its counts, account, usage, autopilot and maintenance are its last words, drawn dimmed and dated by <see cref="LastHeard"/>.</summary>
    public bool LastKnown { get; init; }

    /// <summary>When a <see cref="LastKnown"/> node went quiet (its last word, in this machine's time); null for any other row.</summary>
    public DateTimeOffset? LastHeard { get; init; }

    /// <summary><c>as of 14:05</c>, in local time, for the marks of a <see cref="LastKnown"/> row; null for any other.</summary>
    public string? AsOf => LastKnown && LastHeard is { } heard ? $"as of {heard.ToLocalTime():HH:mm}" : null;

    /// <summary>Whether a grant for it is held (client-grants.json): a node other than this window's that this user may command.</summary>
    public bool Held { get; init; }

    /// <summary>The node's machine name (<c>SE1</c>) as far as it is known: what a held token is found by; null before it has said.</summary>
    public string? HeldName { get; init; }

    /// <summary>
    /// Whether this machine is not paired with the node, which then shows it nothing: the row says where it is and what it is called, as it announced them, and offers Pair.
    /// </summary>
    public bool Unpaired { get; init; }

    /// <summary>For a node with no grant under its name while an old address-keyed one is held that no longer answers: <c>Pair again (held for 10.0.0.5:47731)</c>.</summary>
    public string? ConnectAgain { get; init; }

    /// <summary>
    /// Whether this machine and the node were paired, so that all they send each other is encrypted. False for this machine's own node, and for one reached over SSH, which encrypts by
    /// itself.
    /// </summary>
    public bool Encrypted { get; init; }

    /// <summary>Why the node does not let this machine in, or its encrypted connection did not come about (<see cref="NodeSummary.Refused"/>); null for any other node.</summary>
    public string? Refused { get; init; }

    /// <summary>
    /// What the button is called that pairs this machine with the row's node: <c>Pair</c> for one this user may not command, <c>Pair again</c> for one that refuses what is held for it.
    /// Null where there is nothing to offer.
    /// </summary>
    public string? ConnectWord => !CanCommand ? "Pair"
        : !Here && Refused is not null ? "Pair again"
        : null;

    /// <summary><see cref="Encrypted"/> as the row says it after where the node is; null where it says nothing.</summary>
    public string? EncryptedWord => Encrypted ? "encrypted" : null;

    /// <summary>Whether a token out of use is still kept for this node (<see cref="HeldGrantFile"/>), so that the row is there to pair from.</summary>
    public bool KeptOutOfUse { get; init; }

    /// <summary>Whether the row offers Forget: a node held in the grants and never reached, which may be let go.</summary>
    public bool CanForget => NeverReached && (Held || KeptOutOfUse);

    /// <summary>Whether the node says it is in maintenance (its <see cref="NodeInfo.Maintenance"/>): it takes no new flights. For a <see cref="LastKnown"/> node it is the last word, marked <see cref="AsOf"/>; false for one never reached.</summary>
    public bool Maintenance { get; init; }

    /// <summary>Whether the row offers Maintenance on / off: a node this user may command (this window's, or a granted one) and that answers now.</summary>
    public bool CanSetMaintenance => CanCommand && Connected;

    /// <summary>The reboot being made ready on this node (its <see cref="NodeInfo.RebootRequest"/>); null with none, and for a node never reached.</summary>
    public RebootRow? Reboot { get; init; }

    /// <summary>The sessions the node has live: what Prepare to reboot says it saves and ends.</summary>
    public int LiveSessions { get; init; }

    /// <summary>Whether the row offers Prepare to reboot (or the phase's Cancel / Resume): a node this user may command and that answers now.</summary>
    public bool CanReboot => CanCommand && Connected;

    /// <summary>What the row says of a reboot being made ready, in a line (the phase and how far), or null with none.</summary>
    public string? RebootWord => Reboot is { } r ? $"{RebootBand.PhaseWord(r)}: {r.Saved ?? 0} of {r.Told ?? 0} saved" : null;

    /// <summary>What the machine is called (<c>SE1</c> of <c>SE1 · DESKTOP-1</c>), else the whole of what is known of it.</summary>
    public string Name => NameIn(Machine);

    /// <summary><see cref="Name"/> of a <see cref="Machine"/>.</summary>
    public static string NameIn(string machine) => machine.IndexOf(" · ", StringComparison.Ordinal) is > 0 and var cut ? machine[..cut] : machine;

    /// <summary>Whether the node says its autopilot is on (its <see cref="NodeInfo.Autopilot"/>). For a <see cref="LastKnown"/> node it is the last word; false for one never reached.</summary>
    public bool Autopilot { get; init; }

    /// <summary>What the row says of the autopilot, <c>autopilot on</c> or <c>autopilot off</c>; for a <see cref="LastKnown"/> node its last word; null for one never reached.</summary>
    public string? AutopilotWord => Connected || LastKnown ? (Autopilot ? "autopilot on" : "autopilot off") : null;

    /// <summary>The mark a node in maintenance wears on its row.</summary>
    public const string MaintenanceMark = MaintenanceIcon + " " + MaintenanceWord;

    /// <summary>The wrench the mark opens with; drawn in a leaf of its own, see <see cref="FleetView{TSurface}.MarkIconWidth"/>.</summary>
    public const string MaintenanceIcon = "🔧";

    /// <summary>The mark's words, which stay text beside the wrench.</summary>
    public const string MaintenanceWord = "maintenance";

    /// <summary>The node's own network use in its last full hour (<see cref="TrafficWords"/>); null for a node that does not say, or one never reached.</summary>
    public string? Traffic { get; init; }

    /// <summary><see cref="Traffic"/> as the two lines the machine cell draws (the node's HTTP, then its git and gh children), each short enough for the column; empty without traffic.</summary>
    public string[] TrafficLines => Commands is { } commands ? [.. Traffic?.Split(" · ") ?? [], commands] : Traffic?.Split(" · ") ?? [];

    /// <summary>The node's gh calls of its last 15 minutes, in full (kinds, callers, points); null for a node that does not say. The cell draws <see cref="GhShort"/> and shows this on hover.</summary>
    public string? GhCalls { get; init; }

    /// <summary><see cref="GhCalls"/> cut to what a narrow column holds: the window's totals and its busiest kind, without the callers.</summary>
    public string? GhShort => GhCalls is { Length: > 0 } full ? ShortGh(full) : null;

    internal static string ShortGh(string full)
    {
        var parts = full.Split("; ", 2);
        var top = parts.Length > 1 ? parts[1].Split(" (", 2)[0] : null;
        return top is { Length: > 0 } ? $"{parts[0]} · {top}" : parts[0];
    }

    /// <summary>How slow the node's commands were over the last hour, the slowest verb's p95 (<c>commands p95 1.2 s</c>); null when none ran or the node does not say.</summary>
    public string? Commands { get; init; }

    /// <summary>The node's labels (#255) as <c>key=value</c> texts; empty for a node that has none, an older one, or one never reached.</summary>
    public string[] Labels { get; init => field = value ?? []; } = [];

    /// <summary>The node's taints (#255) as <c>key[=value]:NoSchedule</c> texts; empty as <see cref="Labels"/>.</summary>
    public string[] Taints { get; init => field = value ?? []; } = [];

    /// <summary>The labels and taints in one line, <c>labels: gpu=rtx4090, os=windows · taints: gpu-training=true:NoSchedule</c>; null with neither.</summary>
    public string? PlacementWords => (Labels.Length, Taints.Length) switch
    {
        (0, 0) => null,
        (_, 0) => $"labels: {string.Join(", ", Labels)}",
        (0, _) => $"taints: {string.Join(", ", Taints)}",
        _ => $"labels: {string.Join(", ", Labels)} · taints: {string.Join(", ", Taints)}",
    };

    /// <summary>The node's watchtower in words (<see cref="Pilot.Commands.WatchtowerWords.Line"/>);<c>—</c> for a node not reached, null for one that keeps none.</summary>
    public string? Watchtower { get; init; }

    /// <summary>Whether the node's watchtower keeps ending (<see cref="WatchtowerHealth.Churning"/>); false for a node not reached.</summary>
    public bool WatchtowerChurning { get; init; }

    /// <summary>The mark a node with a churning watchtower wears on its row: the mark and its count of starts in 24 h.</summary>
    public string? WatchtowerMark => WatchtowerChurning ? $"{Pilot.Commands.WatchtowerWords.ChurningMark} ({WatchtowerStarts} in 24 h)" : null;

    /// <summary>Watchtowers started in the last 24 h, as the node says; 0 for a node not reached.</summary>
    public int WatchtowerStarts { get; init; }

    /// <summary>The sentence the node says of a churning watchtower (<see cref="WatchtowerHealth.Summary"/>), with the starts in the last hour it rests on; null while calm or not reached.</summary>
    public string? WatchtowerSummary { get; init; }

    /// <summary>Whose it is; <c>account unknown</c> when it knows none.</summary>
    public required string Account { get; init; }

    /// <summary>Its usage; empty without figures.</summary>
    public required string Usage { get; init; }

    /// <summary><c>3 live · 1 waiting on you</c>.</summary>
    public required string Sessions { get; init; }

    /// <summary>How many of its sessions wait on you, as <see cref="Sessions"/> says in words; 0 for a node not reached, a last word being nothing to act on.</summary>
    public int WaitingOnYou { get; init; }

    /// <summary><c>2 flying · 1 held</c>, or <c>none in the air</c>.</summary>
    public required string Flights { get; init; }

    /// <summary><c>1 running · 2 queued</c>, or <c>none</c>.</summary>
    public required string Jobs { get; init; }

    /// <summary>Who holds the job queue and for how long, <c>j12 holds the queue (…), held for 4m 2s</c>; null while no job waits.</summary>
    public string? JobHolder { get; init; }

    /// <summary>A running job that has failures so far, <c>j14 running · 1 failed so far (X)</c>; null with none.</summary>
    public string? JobFailing { get; init; }

    public required int Rings { get; init; }

    /// <summary>The role ranges the node runs with (#599), each with its source; empty for a node not heard or an older one.</summary>
    public RoleRangeInfo[] Ranges { get; init => field = value ?? []; } = [];

    /// <summary>The <c>ssh</c> target a node is reached through (<c>me@vm</c>); null for a node reached any other way.</summary>
    public string? Via { get; init; }

    /// <summary>The loopback address of the SSH forward this node is watched at (<c>127.0.0.1:50123</c>); null when not reached over SSH.</summary>
    public string? Forward { get; init; }

    /// <summary>
    /// Where the row says the node is reached: <c>ssh me@vm</c> for a node over SSH, else where it was proved, and for one that is nowhere on record that there is no address of it.
    /// <see cref="Where"/> stays the key that commands and presses are found by.
    /// </summary>
    public string WhereWords => Via is { } target ? $"ssh {target}" : At ?? (Held && !NodeClient.IsAddress(Where) ? "no address known" : Where);

    /// <summary>The words of a tunnel that is not up, <c>tunnel down since 10:12: Connection refused</c> or <c>no node at the far end since 10:12</c>; null for an up or a starting tunnel and for a node not over SSH.</summary>
    public static string? TunnelWords(TunnelRow? tunnel) => tunnel switch
    {
        { State: TunnelStates.Down } t => $"tunnel down since {t.Since.ToLocalTime():HH:mm}{(t.Error is { Length: > 0 } e ? ": " + e : "")}",
        { State: TunnelStates.NoNode } t => $"no node at the far end since {t.Since.ToLocalTime():HH:mm}{(t.Error is { Length: > 0 } e ? ": " + e : "")}",
        _ => null,
    };

    /// <summary>The status as the lines it is drawn on: a last-known one is two (when last heard, then why), so each reads in full; any other is one.</summary>
    public string[] StateLines => LastKnown && State.IndexOf(" (", StringComparison.Ordinal) is > 0 and var cut ? [State[..cut], State[(cut + 1)..]] : [State];

    public string ToDumpLine() => Unpaired ? $"{Machine} | {Where} | {UnpairedWord}: {State}" : string.Join(" | ", Machine, (At ?? Where) + (Here ? " (this window)" : ""), State, Account, Usage.Length == 0 ? "-" : Usage, Sessions, Flights, Jobs,
        Rings == 0 ? "no rings" : $"{Rings} ringing", CanCommand ? "can command" + (EncryptedWord is { } sent ? $" ({sent})" : "") : ConnectAgain ?? "not paired") + (AutopilotWord is { } autopilot ? " | " + autopilot : "") + (Maintenance ? " | " + MaintenanceMark + (AsOf is { } asOf ? " " + asOf : "") : "")
        + (JobHolder is { } holder ? " | " + holder : "")
        + (JobFailing is { } failing ? " | " + failing : "")
        + (Watchtower is { } watchtower ? " | " + watchtower : "") + (WatchtowerMark is { } mark ? " | " + mark : "")
        + (WatchtowerSummary is { } summary ? " | " + summary : "")
        + (Traffic is { } traffic ? " | " + traffic : "")
        + (PlacementWords is { } placement ? " | " + placement : "");

    /// <summary>The traffic row in words: the node's HTTP is exact, what its git and gh children moved is an upper estimate (unknown off Windows).</summary>
    public static string TrafficWords(NodeTrafficRow row)
    {
        static string Mb(long bytes) => (bytes / 1_000_000d).ToString(bytes < 10_000_000 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture);
        var children = row.ChildBytes is { } moved ? $"up to {Mb(moved)} MB/h (est.)" : "unknown";
        return $"node http {Mb(row.HttpIn)}/{Mb(row.HttpOut)} MB/h (in/out) · git+gh {children}";
    }

    /// <summary>What the row of a node says that this machine is not paired with, where a node of the fleet has its account.</summary>
    public const string UnpairedWord = "not paired";

    /// <summary>What the row says of a node that announces itself as one this machine is paired with, and is not that one, or was set up anew and has another key.</summary>
    public static string TakenName(string machine) => $"not the {machine} that is paired here; pair again if that one was set up anew";

    /// <summary>
    /// The row of a node this machine is not paired with: where it is and what it announced itself as (<paramref name="announcedAs"/>, its machine name in front), and that the two have to be
    /// paired for more. A tunnel that is not up says so first, as nothing can be asked through it.
    /// </summary>
    public static FleetLine NotPaired(string where, string? announcedAs, string? machine, SshNode? ssh = null, TunnelRow? tunnel = null) => new()
    {
        Where = where,
        Here = false,
        CanCommand = false,
        Unpaired = true,
        Machine = announcedAs is null ? machine ?? ssh?.Name ?? where
            : machine is { Length: > 0 } && announcedAs.StartsWith(machine + " ", StringComparison.OrdinalIgnoreCase) ? $"{machine} · {announcedAs[(machine.Length + 1)..]}"
            : announcedAs,
        HeldName = machine,
        State = TunnelWords(tunnel) ?? (ssh is null ? "pair to see and command each other" : "pair with it to see and command it"),
        Via = ssh?.Target,
        Forward = ssh?.Local,
        Connected = false,
        NeverReached = true,
        Account = UnpairedWord,
        Usage = "",
        Sessions = "—",
        Flights = "—",
        Jobs = "—",
        Rings = 0,
    };

    public static FleetLine From(string where, bool here, bool canCommand, string? announcedAs, NodeSummary summary, DateTimeOffset? now = null, SshNode? ssh = null, TunnelRow? tunnel = null)
    {
        var lastKnown = !summary.Connected && summary.Node is not null;
        // While this window's node says the tunnel is not up, its words stand in for the plain retrying ones.
        var tunnelWords = ssh is null || summary.Connected ? null : TunnelWords(tunnel);
        var health = summary.Connected ? summary.Node?.Watchtower : null;
        string Counted(string none, params (int N, string Word)[] counts) =>
            counts.Where(c => c.N > 0).Select(c => $"{c.N} {c.Word}").ToArray() is { Length: > 0 } parts ? string.Join(" · ", parts) : none;
        return new FleetLine
        {
            Where = where,
            At = summary is { Connected: true, At: { } at } && !string.Equals(at, where, StringComparison.OrdinalIgnoreCase) ? at : null,
            Here = here,
            CanCommand = canCommand,
            Machine = summary.Node is { } node ? (node.MachinePrefix.Length > 0 ? $"{node.MachinePrefix} · {node.MachineName}" : node.MachineName) : announcedAs ?? ssh?.Name ?? where,
            State = summary.Connected ? "live"
                : lastKnown ? $"last heard {(summary.DownSince is { } since ? since.ToLocalTime().ToString("HH:mm") : "earlier")} ({tunnelWords ?? summary.Refused ?? $"restarting or unreachable; retrying{(summary.RetryEvery is { } every ? $" every {every.TotalSeconds:0} s" : "")}"})"
                : tunnelWords is not null ? tunnelWords
                : summary.Status.StartsWith("waiting", StringComparison.Ordinal) ? "no answer yet: " + summary.Status : summary.Status.Replace($"no node on {summary.At ?? where}: ", ""),
            Via = ssh?.Target,
            Forward = ssh?.Local,
            LastKnown = lastKnown,
            LastHeard = lastKnown ? summary.DownSince : null,
            Connected = summary.Connected,
            NeverReached = !summary.Connected && summary.Node is null,
            Held = canCommand && !here,
            Refused = summary.Refused,
            Maintenance = (summary.Connected || lastKnown) && summary.Node is { Maintenance: true },
            Autopilot = (summary.Connected || lastKnown) && summary.Node is { Autopilot: true },
            Reboot = summary.Connected ? summary.Node?.RebootRequest : null,
            LiveSessions = summary.LiveSessions,
            Watchtower = !summary.Connected ? Pilot.Commands.WatchtowerWords.NotReached : Pilot.Commands.WatchtowerWords.Line(health, now ?? DateTimeOffset.UtcNow),
            WatchtowerChurning = health is { Churning: true },
            WatchtowerStarts = health?.StartsLast24h ?? 0,
            WatchtowerSummary = health is { Churning: true, Summary.Length: > 0 } ? health.Summary : null,
            Traffic = (summary.Connected || lastKnown) && summary.Node?.Traffic is { } traffic ? TrafficWords(traffic) : null,
            GhCalls = summary.Connected || lastKnown ? summary.Node?.GhCalls : null,
            Commands = (summary.Connected || lastKnown) ? Pilot.Contracts.CommandTimingRow.Slowest(summary.Node?.CommandTimings) : null,
            Labels = (summary.Connected || lastKnown) && summary.Node?.Labels is { } labels ? labels : [],
            Taints = (summary.Connected || lastKnown) && summary.Node?.Taints is { } taints ? taints : [],
            Account = summary.Account ?? (summary.Connected || lastKnown ? "account unknown" : "—"),
            Usage = summary.Usage ?? "",
            // A node heard and quiet keeps its last words (dimmed, dated); one never heard has none, and its dashes say so.
            Sessions = !summary.Connected && !lastKnown ? "—" : summary.WaitingOnYou > 0 ? $"{summary.LiveSessions} live · {summary.WaitingOnYou} waiting on you" : $"{summary.LiveSessions} live",
            WaitingOnYou = summary.Connected ? summary.WaitingOnYou : 0,
            Flights = !summary.Connected && !lastKnown ? "—" : (summary.Places.Text() is { Length: > 0 } placed ? placed : "none in the air") + (summary.LegWait is { } wait ? $" · {wait}" : ""),
            Jobs = !summary.Connected && !lastKnown ? "—" : Counted("none", (summary.JobsRunning, "running"), (summary.JobsQueued, "queued")),
            JobHolder = summary.Connected || lastKnown ? summary.JobHolder : null,
            JobFailing = summary.Connected || lastKnown ? summary.JobFailing : null,
            Rings = summary.Connected || lastKnown ? summary.Rings : 0,
            Ranges = (summary.Connected || lastKnown) && summary.Node?.Ranges is { } ranges ? ranges : [],
        };
    }
}

/// <summary>What the Fleet page shows: every node, this window's first.</summary>
internal sealed record FleetScreen(IReadOnlyList<FleetLine> Lines, DateTimeOffset AsOf)
{
    /// <summary>One node's range for a role, and whether it is not the fleet's.</summary>
    /// <remarks>
    /// <paramref name="Where"/> and <paramref name="Here"/> name the line's node; <paramref name="Differs"/> is whether its range is not
    /// the range of the node this window flies (false for that node's own line, and for every line when no such line has the role),
    /// which is what a Take button needs. <paramref name="Odd"/> stays against the fleet's range.
    /// </remarks>
    internal sealed record RoleNode(string Machine, string Range, string Source, bool Odd, string Where = "", bool Here = false, bool Differs = false)
    {
        /// <summary>The machine's short prefix (<c>SE1</c> of <c>SE1 · DESKTOP-1</c>), else the machine name whole.</summary>
        public string Prefix => FleetLine.NameIn(Machine);
    }

    /// <summary>A role's row: the fleet's range and each node's, the odd ones out marked.</summary>
    internal sealed record RoleRow(string Role, string Fleet, IReadOnlyList<RoleNode> Nodes)
    {
        public int Odd => Nodes.Count(n => n.Odd);
    }

    /// <summary>
    /// A row per role (in the order the nodes publish them). The fleet's range is the one set for the fleet when a node says it
    /// has one, else the one most nodes run (the first node's on a tie); a node whose range is another is odd.
    /// </summary>
    public IReadOnlyList<RoleRow> Roles
    {
        get
        {
            var roles = Lines.SelectMany(l => l.Ranges.Select(r => r.Role)).Distinct().ToList();
            var rows = new List<RoleRow>();
            foreach (var role in roles)
            {
                var nodes = Lines.SelectMany(l => l.Ranges.Where(r => r.Role == role).Take(1).Select(r => (Line: l, Range: r))).ToList();
                var fleet = nodes.Where(n => n.Range.Source == SettingSources.Fleet).Select(n => n.Range.Range).FirstOrDefault()
                    ?? nodes.GroupBy(n => n.Range.Range).OrderByDescending(g => g.Count()).ThenBy(g => nodes.FindIndex(n => n.Range.Range == g.Key)).First().Key;
                var here = nodes.FirstOrDefault(n => n.Line.Here).Range?.Range;
                rows.Add(new RoleRow(role, fleet, [.. nodes.Select(n => new RoleNode(n.Line.Machine, n.Range.Range, n.Range.Source, n.Range.Range != fleet,
                    n.Line.Where, n.Line.Here, here is not null && !n.Line.Here && n.Range.Range != here))]));
            }
            return rows;
        }
    }

    public string Summary
    {
        get
        {
            var live = Lines.Count(l => l.Connected);
            var rings = Lines.Where(l => l.Connected).Sum(l => l.Rings);
            var unpaired = Lines.Count(l => l.Unpaired);
            var nodes = Lines.Count - unpaired;
            var summary = $"{nodes} {(nodes == 1 ? "node" : "nodes")} · {live} live";
            if (rings > 0)
            {
                summary += $" · {rings} ringing";
            }
            var churning = Lines.Count(l => l.WatchtowerChurning);
            if (churning > 0)
            {
                summary += $" · {churning} with a churning watchtower";
            }
            return unpaired > 0 ? $"{summary} · {unpaired} more not paired" : summary;
        }
    }
}

/// <summary>
/// The fleet beyond this window's node: a feed of its own for every node this user may command, each its node's event stream. Started as each is first known,
/// and kept: a node gone quiet says so on its row rather than vanishing. A node this machine was paired with is watched encrypted, and in no other way.
/// One that nothing is held for shows this machine nothing, so it has no feed and is on no page but the Fleet page, as a row to pair from (<see cref="FleetLine.Unpaired"/>).
/// </summary>
internal sealed class FleetWatch : IAsyncDisposable
{
    // A node's feed, the name and the machine it announced (for a paired one what it is held under, as its row says it), and the pairing the feed's connections are made with (null: they are plain).
    // Held is what the feed came with, the pairing or the token, and HeldAs the name it is held under: another one, or none, is another feed.
    private sealed record Watched(NodeFeed Feed, string? Name, string? Machine, string? Held, string? HeldAs);

    // Taken: under the name of a paired machine, which it did not prove to be.
    private sealed record Announced(string? Name, string? Machine, bool Taken = false);

    private readonly ConcurrentDictionary<string, Watched> _feeds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, HeldGrant?, NodeFeed?> _feedFor;

    // The nodes of the last look that have no feed, by where they are; swapped whole, as a node heard no more is no row to pair from.
    private System.Collections.Immutable.ImmutableDictionary<string, Announced> _unpaired = NoneUnpaired;
    private static readonly System.Collections.Immutable.ImmutableDictionary<string, Announced> NoneUnpaired =
        System.Collections.Immutable.ImmutableDictionary.Create<string, Announced>(StringComparer.OrdinalIgnoreCase);

    // What is announced as a paired machine, or where one is, and is not that one: in how many looks in a row that machine was not reached meanwhile.
    private System.Collections.Immutable.ImmutableDictionary<string, int> _others = NoOthers;
    private static readonly System.Collections.Immutable.ImmutableDictionary<string, int> NoOthers = System.Collections.Immutable.ImmutableDictionary.Create<string, int>(StringComparer.OrdinalIgnoreCase);

    /// <summary>After how many looks a node that is announced as a paired machine gets a row of its own, to pair again from. That machine's connection tries the address meanwhile, so one that only moved is reached first.</summary>
    internal const int LooksForItself = 4;

    /// <summary>A feed of its own for each node that something is held for, which finds a paired one by its <paramref name="whereabouts"/> (this user's when null), and none for the others.</summary>
    public FleetWatch(Pilot.Commands.Whereabouts? whereabouts = null)
        : this((endpoint, held) => held is null ? null : OfItsOwn(endpoint, held, whereabouts ?? Pilot.Commands.Whereabouts.Of(Pilot.Commands.NodeTargets.Held())))
    {
    }

    /// <param name="feedFor">The feed for a node at <c>host:port</c>, whatever is held for it.</param>
    public FleetWatch(Func<string, NodeFeed> feedFor)
        : this((endpoint, _) => feedFor(endpoint))
    {
    }

    /// <param name="feedFor">The feed for a node at <c>host:port</c>, given what is held for it; null for one that is to have none.</param>
    internal FleetWatch(Func<string, HeldGrant?, NodeFeed?> feedFor) => _feedFor = feedFor;

    /// <summary>
    /// The feed of the node known at <paramref name="endpoint"/> over a client of its own, with what is <paramref name="held"/> for it: a paired one's finds it wherever it is, encrypted. That is by what is on record as it connects: the
    /// address it had when the window first knew it may be another machine's since.
    /// </summary>
    internal static NodeFeed OfItsOwn(string endpoint, HeldGrant held, Pilot.Commands.Whereabouts whereabouts) => NodeFeed.For(whereabouts.Connect(held, held.Paired ? null : endpoint), ownsClient: true);

    /// <summary>
    /// Every node's feed, each node once: <paramref name="here"/> (this window's) first, then the others by where they are,
    /// a node heard again under another address, or this window's own heard on the LAN, left out by its stream.
    /// </summary>
    public IReadOnlyList<(NodeMark Mark, NodeFeed Feed)> Feeds(string hereWhere, NodeFeed here, DateTimeOffset now)
    {
        RenderThread.NoteBuild("FleetWatch.Feeds");
        var feeds = new List<(NodeMark, NodeFeed)> { (NodeMark.For(hereWhere, here: true, here.Summary(now)), here) };
        var streams = new HashSet<string>(StringComparer.Ordinal);
        if (here.Summary(now).Stream is { } own)
        {
            streams.Add(own);
        }
        foreach (var (endpoint, (feed, name, machine, _, _)) in _feeds.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
        {
            var summary = feed.Summary(now);
            if (summary.Stream is { } stream && !streams.Add(stream))
            {
                continue;
            }
            feeds.Add((NodeMark.For(endpoint, here: false, summary, name is null ? null : FleetLine.NameIn(name)) with { HeldName = HeldView.NameOf(summary, machine) }, feed));
        }
        return feeds;
    }

    /// <summary>Every page's screen for the fleet: each node's rows merged and marked, filtered by <paramref name="filter"/>.</summary>
    public FleetPages Pages(string hereWhere, NodeFeed here, NodeFilter filter, DateTimeOffset now)
    {
        RenderThread.NoteBuild("FleetWatch.Pages");
        return FleetPages.Merge(Feeds(hereWhere, here, now), filter, now);
    }

    private string? _page;

    /// <summary>Tells every node watched which page this window shows (<see cref="ClientPages"/>), and each one known later at once.</summary>
    public void SayPage(string? page)
    {
        Volatile.Write(ref _page, page);
        foreach (var watched in _feeds.Values)
        {
            watched.Feed.SayPage(page);
        }
    }

    private bool _showsCards;

    /// <summary>Tells every node watched whether this window shows the cards (#1356), and each one known later at once.</summary>
    public void SayShowsCards(bool shows)
    {
        Volatile.Write(ref _showsCards, shows);
        foreach (var watched in _feeds.Values)
        {
            watched.Feed.SayShowsCards(shows);
        }
    }

    private System.Collections.Immutable.ImmutableList<Action> _changed = System.Collections.Immutable.ImmutableList<Action>.Empty;

    /// <summary>Raised when any node's feed changes (<see cref="NodeFeed.Changed"/>, forwarded) and when a node is known or forgotten: the page builder wakes on it.</summary>
    public event Action? Changed
    {
        add
        {
            if (value is { } handler)
            {
                System.Collections.Immutable.ImmutableInterlocked.Update(ref _changed, list => list.Add(handler));
            }
        }
        remove
        {
            if (value is { } handler)
            {
                System.Collections.Immutable.ImmutableInterlocked.Update(ref _changed, list => list.Remove(handler));
            }
        }
    }

    private void Raise()
    {
        foreach (var handler in Volatile.Read(ref _changed))
        {
            handler();
        }
    }

    private long _looks;

    /// <summary>Moves whenever any node's feed does, and when a node is known, paired or gone, so the loop knows to draw again.</summary>
    public long Version => _feeds.Values.Sum(f => f.Feed.Version) + Interlocked.Read(ref _looks);

    /// <summary>
    /// Stops watching the node at <paramref name="endpoint"/>: its feed is removed and disposed, so the next screen has no
    /// row for it. A node still heard on the LAN is known again by the next Know, as one to pair with.
    /// </summary>
    public void Forget(string endpoint)
    {
        var watched = _feeds.TryRemove(endpoint, out var removed);
        if (removed is not null)
        {
            End(removed.Feed);
        }
        if (System.Collections.Immutable.ImmutableInterlocked.TryRemove(ref _unpaired, endpoint, out _) || watched)
        {
            Interlocked.Increment(ref _looks);
            Raise();
        }
    }

    // Disposing a feed stops its stream; nothing here waits on it.
    private void End(NodeFeed feed)
    {
        feed.Changed -= Raise;
        _ = feed.DisposeAsync().AsTask();
    }

    private int _wantsHistory;
    private int _needsHistory;

    /// <summary>Says whether the pages list history now (the chrome's WantsHistory), to every node's feed, those started later too: each asks its node once.</summary>
    public void WantHistory(bool wanted)
    {
        Volatile.Write(ref _wantsHistory, wanted ? 1 : 0);
        foreach (var held in _feeds.Values)
        {
            held.Feed.WantHistory(wanted);
        }
    }

    /// <summary>
    /// Whether every other node the window reaches has sent its history (or has none to send): a jump to a peer's ended row waits on this
    /// as well as on this window's own feed (PIL1723 R1.1). A node it cannot reach is not waited on.
    /// </summary>
    public bool HistoryHere => _feeds.Values.All(held => held.Feed.HistoryHere || !held.Feed.Reach.Connected);

    /// <summary>A jump to a row the feeds may not hold: every node's feed asks its history now (<see cref="NodeFeed.NeedHistory"/>).</summary>
    public void NeedHistory()
    {
        Volatile.Write(ref _needsHistory, 1);
        foreach (var held in _feeds.Values)
        {
            held.Feed.NeedHistory();
        }
    }

    private IReadOnlyList<SshNode> _ssh = [];

    /// <summary>
    /// Says which watched endpoints are SSH forwards (<c>ssh-nodes.json</c>, PIL672), so their rows read <c>ssh me@vm</c> and take the tunnel's words;
    /// the nodes themselves are known through <c>Know</c> with <see cref="HeldView.Known"/>.
    /// </summary>
    public void KnowSsh(IReadOnlyList<SshNode> ssh) => Volatile.Write(ref _ssh, ssh);

    private HeldView _held = HeldView.None;

    /// <summary>
    /// Says what is held for the nodes, before <c>Know</c>, which gives a node paired since then a feed, and ends the one of a node that was forgotten.
    /// </summary>
    public void KnowHeld(HeldView held) => Volatile.Write(ref _held, held);

    /// <summary>Knows these nodes from now on: <c>host:port</c>, with the name a node announced when it did.</summary>
    public void Know(IEnumerable<(string Endpoint, string? Name)> nodes) => Know(nodes.Select(n => (n.Endpoint, n.Name, (string?)null)));

    /// <summary>
    /// Knows these nodes from now on, each with the name it announced and its machine name (its beacon's <c>machine</c>), which is how what is held for it is found.
    /// <para>A paired one has one feed, which finds it wherever it is, and its row says where it was proved. What is announced as that machine somewhere else, or as another one where it is, changes nothing about that row, as anybody can
    /// announce anything. It gets one of its own to pair from (<see cref="FleetLine.TakenName"/>) when it says that it is another computer, or once the paired one was not reached for some looks.</para>
    /// </summary>
    public void Know(IEnumerable<(string Endpoint, string? Name, string? Machine)> nodes)
    {
        var changed = false;
        var held = Volatile.Read(ref _held);
        var unpaired = NoneUnpaired.ToBuilder();
        var others = NoOthers.ToBuilder();
        void Other(string endpoint, string name, string machine, bool taken, bool anotherComputer, NodeFeed paired)
        {
            // A row is found by where it is, so one at the address of a paired node's goes by its name as well (SE1@host:port).
            var where = machine.Length > 0 && _feeds.ContainsKey(endpoint) ? NodeClient.Named(machine, endpoint) : endpoint;
            var looks = others[where] = paired.Reach.Connected ? 0 : _others.GetValueOrDefault(where) + 1;
            if (anotherComputer || looks >= LooksForItself)
            {
                unpaired[where] = new(name, machine, taken);
            }
        }
        foreach (var (endpoint, name, machine) in nodes)
        {
            if (held.Find(endpoint, machine) is { Paired: true } pairing && _feeds.FirstOrDefault(f => f.Value.Held == pairing.Token) is { Key: { } row, Value: { } own }
                && !string.Equals(row, endpoint, StringComparison.OrdinalIgnoreCase))
            {
                if (name is not null)
                {
                    Other(endpoint, name, machine ?? "", taken: true, anotherComputer: pairing.Host is { Length: > 0 } host && !string.Equals(name, $"{pairing.Name} {host}", StringComparison.OrdinalIgnoreCase), own.Feed);
                    continue;
                }
                if (_feeds.TryGetValue(endpoint, out var before))
                {
                    End(before.Feed);
                }
                _feeds[endpoint] = own;
                _feeds.TryRemove(row, out _);
                changed = true;
            }
            else if (name is not null && _feeds.TryGetValue(endpoint, out var there) && held.Entries.FirstOrDefault(e => e.Paired && e.Token == there.Held) is { } entryThere)
            {
                if (machine is not null && !string.Equals(entryThere.Name, machine, StringComparison.OrdinalIgnoreCase))
                {
                    Other(endpoint, name, machine, taken: false, anotherComputer: false, there.Feed);
                }
                continue;
            }
            var (announced, called) = (name, machine);
            if (_feeds.TryGetValue(endpoint, out var known))
            {
                // A node that answers says itself what it is called, as its row does; of one that is quiet, what was announced last goes before what it said once.
                var says = known.Feed.Node is { MachinePrefix.Length: > 0 } node ? node.MachinePrefix : null;
                var connected = known.Feed.Reach.Connected;
                (announced, called) = (name ?? (PairedNode.Is(known.Held) ? null : known.Name), connected ? says ?? machine ?? known.Machine : machine ?? known.Machine ?? says);
                // One whose entry goes by another name since is called that from now on, by a feed of its own.
                var entry = known.Held is null ? null : held.Entries.FirstOrDefault(e => e.Token == known.Held);
                if (entry is { Name: { } now } && !string.Equals(now, known.HeldAs, StringComparison.OrdinalIgnoreCase))
                {
                    called = now;
                }
                // One that lets this machine in with what it was given is that entry's node, though it announces another name: it keeps its feed while the entry is held.
                else if (held.Find(endpoint, called)?.Token == known.Held || (connected && entry is not null))
                {
                    if ((name is not null && known.Name != name) || (machine is not null && known.Machine != machine))
                    {
                        _feeds[endpoint] = known with { Name = name ?? known.Name, Machine = machine ?? known.Machine };
                        changed = true;
                    }
                    continue;
                }
            }
            if (Watch(endpoint, announced, called, held.Find(endpoint, called)) is { } watched)
            {
                _feeds[endpoint] = watched;
                changed = true;
            }
            else
            {
                changed |= _feeds.TryRemove(endpoint, out _);
                unpaired[endpoint] = unpaired.TryGetValue(endpoint, out var twice) ? new(announced ?? twice.Name, called ?? twice.Machine) : new(announced, called);
            }
            if (known is not null)
            {
                End(known.Feed);
            }
        }
        // The feed of a pairing that is held no more, of a node forgotten or paired again, goes with it, wherever its row was.
        foreach (var (where, over) in _feeds.Where(f => PairedNode.Is(f.Value.Held) && !held.Entries.Any(e => e.Token == f.Value.Held)))
        {
            _feeds.TryRemove(where, out _);
            End(over.Feed);
            changed = true;
        }
        _others = others.ToImmutable();
        var listed = Interlocked.Exchange(ref _unpaired, unpaired.ToImmutable());
        if (changed || listed.Count != unpaired.Count || unpaired.Any(now => !listed.TryGetValue(now.Key, out var was) || was != now.Value))
        {
            Interlocked.Increment(ref _looks);
            Raise();
        }
    }

    private Watched? Watch(string endpoint, string? name, string? machine, HeldGrant? held)
    {
        if (_feedFor(endpoint, held) is not { } feed)
        {
            return null;
        }
        feed.SayPage(Volatile.Read(ref _page));
        feed.SayShowsCards(Volatile.Read(ref _showsCards));
        // A node's feed is in play like this window's own: the history its pages list comes when they do, from every node.
        feed.WantHistory(Volatile.Read(ref _wantsHistory) == 1);
        if (Volatile.Read(ref _needsHistory) == 1)
        {
            feed.NeedHistory();
        }
        feed.Changed += Raise;
        feed.Start();
        return new Watched(feed, held is { Paired: true } ? HeldView.TitleOf(held) : name, machine, held?.Token, held?.Name);
    }

    /// <summary>
    /// The rows of the nodes this machine is not paired with (<see cref="FleetLine.NotPaired"/>), by where they are. Left out is the node this window flies, and this machine's own, which
    /// the network announces here too: no machine is paired with itself. A node heard at two addresses is one row. Which node is which goes by what it announces, its machine name and its
    /// computer's (<c>SE1 DESKTOP-7</c>).
    /// </summary>
    private IEnumerable<FleetLine> UnpairedLines(string hereWhere, NodeSummary here)
    {
        var flown = here.Node is { } own ? $"{own.MachinePrefix} {own.MachineName}" : null;
        // While this window's node has not said who it is, and in a window on another machine's, this machine's own is known by the computer's name alone.
        var computer = string.Equals(here.Node?.MachineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase) ? null : " " + Environment.MachineName;
        bool IsOwn(string name) => string.Equals(name, flown, StringComparison.OrdinalIgnoreCase) || (computer is not null && name.EndsWith(computer, StringComparison.OrdinalIgnoreCase));
        var held = Volatile.Read(ref _held);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (where, node) in Volatile.Read(ref _unpaired).OrderBy(n => n.Key, StringComparer.OrdinalIgnoreCase))
        {
            var endpoint = NodeClient.IsEndpoint(where, out var address, out var called) && called is not null ? address : where;
            if (string.Equals(endpoint, hereWhere, StringComparison.OrdinalIgnoreCase) || (node.Name is { } name && (IsOwn(name) || !names.Add(name))))
            {
                continue;
            }
            var (ssh, tunnel) = SshOf(endpoint, here);
            var line = FleetLine.NotPaired(where, node.Name, node.Machine, ssh, tunnel) with { At = endpoint == where ? null : endpoint, KeptOutOfUse = held.KeptOutOfUse(endpoint, node.Machine) };
            yield return node is { Taken: true, Machine: { } taken } ? line with { State = FleetLine.TakenName(taken) } : line;
        }
    }

    // The entry a node reached over SSH has in ssh-nodes.json, and its tunnel as this window's node says it.
    private (SshNode? Ssh, TunnelRow? Tunnel) SshOf(string endpoint, NodeSummary here)
    {
        var ssh = Volatile.Read(ref _ssh).FirstOrDefault(s => string.Equals(s.Local, endpoint, StringComparison.OrdinalIgnoreCase));
        return (ssh, ssh is null ? null : here.Node?.Tunnels?.FirstOrDefault(t => string.Equals(t.Name, ssh.Name, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// The Fleet page: <paramref name="here"/> (this window's node) first, then every other node by where it is, a node
    /// heard again under another address left out by its stream, and last the nodes this machine is not paired with.
    /// </summary>
    public FleetScreen Screen(string hereWhere, NodeSummary here, Func<string, bool> canCommand, DateTimeOffset now) =>
        Screen(hereWhere, here, (endpoint, _) => canCommand(endpoint), [], now);

    /// <summary>
    /// The Fleet page with each node's grant found by its machine name (<paramref name="canCommand"/> is given the address and the name), and a node
    /// announced under a name with no grant, while an old address-keyed entry of <paramref name="held"/> no longer answers, told to pair again.
    /// </summary>
    public FleetScreen Screen(string hereWhere, NodeSummary here, Func<string, string?, bool> canCommand, IReadOnlyList<Pilot.Contracts.HeldGrant> held, DateTimeOffset now)
    {
        RenderThread.NoteBuild("FleetWatch.Screen");
        var view = new HeldView(held);
        // A window on another machine's node sends over the network too, so its row says how.
        var own = NodeClient.IsEndpoint(hereWhere, out _) ? view.Find(hereWhere, HeldView.NameOf(here, null)) : null;
        var lines = new List<FleetLine> { FleetLine.From(hereWhere, here: true, canCommand: true, null, here, now) with { Encrypted = own is { Paired: true } } };
        var streams = new HashSet<string>(StringComparer.Ordinal);
        if (here.Stream is { } hereStream)
        {
            streams.Add(hereStream);
        }
        foreach (var (endpoint, (feed, name, machine, _, _)) in _feeds.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
        {
            var summary = feed.Summary(now);
            if (summary.Stream is { } stream && !streams.Add(stream))
            {
                continue;
            }
            var isHere = string.Equals(endpoint, hereWhere, StringComparison.OrdinalIgnoreCase);
            var machineName = HeldView.NameOf(summary, machine);
            var (ssh, tunnel) = SshOf(summary is { Connected: true, At: { } proved } ? proved : endpoint, here);
            var commands = canCommand(endpoint, machineName);
            lines.Add(FleetLine.From(endpoint, here: isHere, commands, name, summary, now, ssh, tunnel) with
            {
                HeldName = machineName,
                Encrypted = ssh is null && view.Find(endpoint, machineName) is { Paired: true },
                KeptOutOfUse = !commands && Volatile.Read(ref _held).KeptOutOfUse(endpoint, machineName),
            });
        }
        lines.AddRange(UnpairedLines(hereWhere, here));
        // An old entry (no name) whose address no row is reached at may be a node that moved: a row of a name with no grant is told of it.
        var reached = lines.Where(l => l.Connected).Select(l => l.Where).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var spoken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].Here && !lines[i].CanCommand && lines[i].HeldName is { } named && HeldView.OldAddress(held, lines[i].Where, named, reached, spoken) is { } old)
            {
                spoken.Add(old);
                lines[i] = lines[i] with { ConnectAgain = $"Pair again (held for {old})" };
            }
        }
        return new FleetScreen(lines, now);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var watched in _feeds.Values)
        {
            await watched.Feed.DisposeAsync();
        }
        _feeds.Clear();
    }
}

/// <summary>
/// The Fleet page: every node at once, each on its own person's account, so the whole fleet is seen from any window:
/// whose it is, its usage, its live sessions and who waits on you, its flights, jobs and rings. A node this machine is not
/// paired with is a short row of its own that offers to pair the two (<see cref="OnConnect"/>); the merged pages steer every
/// node, so no host sets <see cref="OnOpen"/> (a window of its own on a node) by default.
/// Generic over the surface, as the other pages are.
/// </summary>
internal sealed class FleetView<TSurface>(Renderer<TSurface> renderer) : PilotWidgetBase<TSurface>(renderer)
{
    public const string ListId = "fleet";

    private const float RowHeight = 70f;

    // A churning row, with the watchtower's Summary on a line of its own.
    private const float SummaryRowHeight = 86f;
    private const float Gutter = 16f;

    /// <summary>The one gap between the marks under a row's account, and between the last mark and the usage.</summary>
    internal const float MarkGap = 8f;

    /// <summary>
    /// The wrench's box. An emoji is drawn with the emoji face but the measure had it at the primary face's fallback
    /// width, narrower, so the mark ran into the next one; a fixed box does not depend on which face answers.
    /// </summary>
    internal const float MarkIconWidth = 18f;

    // Column widths, as they are before a reader drags a divider.
    private const float MachineWidth = 190f;
    private const float AccountWidth = 280f;
    private const float SessionsWidth = 170f;
    private const float WorkWidth = 170f;
    private const float RingsWidth = 80f;
    private const float ButtonsWidth = 180f;
    // What a page too narrow for the table leaves the columns that cannot be dropped: their words end in an ellipsis.
    private const float MachineMin = 70f;
    private const float RingsMin = 44f;
    private const float ButtonsMin = 70f;

    private static RGBAColor32 Ground => Palette.Current.Ground;
    private static RGBAColor32 HeaderBg => Palette.Current.HeaderBg;
    private static RGBAColor32 RowAltBg => Palette.Current.RowAltBg;
    private static RGBAColor32 RowHoverBg => Palette.Current.RowHoverBg;
    private static RGBAColor32 RowFocusBg => Palette.Current.RowFocusBg;
    private static RGBAColor32 RowFocusHoverBg => Palette.Current.RowFocusHoverBg;
    private static RGBAColor32 Bright => Palette.Current.Bright;
    private static RGBAColor32 Body => Palette.Current.Body;
    private static RGBAColor32 Dim => Palette.Current.Dim;
    private static RGBAColor32 Live => Palette.Current.Flying;
    private static RGBAColor32 Away => Palette.Current.Away;
    private static RGBAColor32 Failed => Palette.Current.Failed;
    private static RGBAColor32 Ringing => Palette.Current.Held;

    private readonly ListScrollController _scroll = new() { Mode = ScrollBarMode.Interactive };


    /// <summary>The lists this page scrolls, whose scroll bars <see cref="PilotWidgetBase{TSurface}.WithoutScrollBars"/> takes away.</summary>

    protected override IEnumerable<ListScrollController> PageScrolls => Pairing is { } pairing ? [_scroll, pairing.Scroll] : [_scroll];
    private int _count;

    /// <summary>
    /// The pairing of two machines, which stands in place of the fleet while it is open; one that waits has a line at the top of the page. Set by the chrome, whose cards its answers go through; null for a page drawn alone.
    /// </summary>
    public PairingView<TSurface>? Pairing { get; set; }

    /// <summary>The page's table: its columns' widths, which a drag on a title's divider changes and the GUI keeps.</summary>
    public ListTable Table { get; } = new("fleet");

    /// <summary>Opens a window of its own flying the node at that address; null (the default) shows no such button.</summary>
    public Action<FleetLine>? OnOpen { get; set; }

    /// <summary>Pairs this machine with the node at that address, to command it and to talk to it encrypted, as <c>pilot connect</c> does.</summary>
    public Func<FleetLine, Task<string?>>? OnConnect { get; set; }

    /// <summary>
    /// What a press of a row's button is doing, by the row's address: working with the node (the row's buttons read their working
    /// word, dimmed, no second press), taken, or refused in the node's words beside the buttons.
    /// </summary>
    internal Presses Presses { get; } = new();

    /// <summary>Called when a press changed what the page shows, from whichever thread: the host redraws.</summary>
    public Action? Changed { get => Presses.Changed; set => Presses.Changed = value; }

    // A row's press through the helper: the button reads its working word at once and the node's refusal is said beside the row's
    // buttons; the host says the outcome in <see cref="Said"/>, as it always did.
    // A press whose outcome is a new state of the row passes the state read now (see StateOf): its button keeps the working words until the row differs.
    private void Press(FleetLine line, string kind, Func<FleetLine, Task<string?>> send, string? stateAtPress = null)
    {
        _ = PressedAsync();

        async Task PressedAsync()
        {
            await Presses.PressAsync(line.Where, $"fleet:{line.Where}:{kind}", _ => send(line), stateAtPress: stateAtPress);
        }
    }

    private static string RebootState(FleetLine line) => line.Reboot is { } r ? "reboot:" + (r.Phase ?? "preparing") : "reboot:none";

    // A button of a row that asks the node and whose outcome is a new state of the row: working words until the row shows it.
    private Layout.Node StateButton(FleetLine line, string label, string kind, string working, string state, Action onClick)
    {
        var hit = $"fleet:{line.Where}:{kind}";
        return Presses.WaitingButton(line.Where, hit, () => Pill(label, hit, onClick), pressed => CardsView<TSurface>.Dead(pressed ? working : label), state);
    }

    // A Take press through the helper, keyed by the role so its working word and refusal read in the role's row.
    private void PressTake(string role, string hit, Func<Task<string?>> send) => _ = Presses.PressAsync($"range:{role}", hit, _ => send());

    // A button of a row that asks the node: its working word while any press of the row is with the node (the others dimmed, no hit).
    private Layout.Node NodeButton(FleetLine line, string label, string kind, string working, Action onClick)
    {
        var hit = $"fleet:{line.Where}:{kind}";
        return Presses.Button(line.Where, hit, () => Pill(label, hit, onClick), pressed => CardsView<TSurface>.Dead(pressed ? working : label));
    }

    /// <summary>Opens the Chat page on a reached node's own watchtower (this node's row: the fleet chat). Null leaves the row without the button.</summary>
    public Action<FleetLine>? OnChat { get; set; }

    /// <summary>
    /// Takes a row's "N waiting on you" to those sessions (the Sessions page, filtered to that node); null (the default)
    /// leaves the count as plain text.
    /// </summary>
    public Action<FleetLine>? OnWaiting { get; set; }

    /// <summary>
    /// Lets go of a node held in the grants and never reached: the host drops its token and stops watching it, as the
    /// Settings page's Forget does; null (the default) shows no such button.
    /// </summary>
    public Func<FleetLine, Task<string?>>? OnForget { get; set; }

    /// <summary>
    /// Turns maintenance on (true) or off (false) on that row's node, as <c>set node maintenance on|off</c> does: offered on
    /// this window's node and on a node this user holds a grant for, and only while it answers. Null (the default) shows no such button.
    /// </summary>
    public Func<FleetLine, bool, Task<string?>>? OnMaintenance { get; set; }

    /// <summary>
    /// Asks a row's node <c>reboot node request|cancel|done</c> (the verb is <c>request</c>, <c>cancel</c> or <c>done</c>): offered on a node this user may
    /// command and that answers now, with a confirm step before <c>request</c>. Null (the default) shows no such button.
    /// </summary>
    public Func<FleetLine, string, Task<string?>>? OnReboot { get; set; }

    // The row whose Prepare to reboot waits for its confirm (by the row's Where); null with none. Set by a click, never by the node.
    private string? _confirmingReboot;

    /// <summary>What Prepare to reboot says it does, before it is sent: the sessions saved and ended, nothing new, the machine not rebooted.</summary>
    public static string RebootConfirm(int sessions) =>
        $"Prepare to reboot: {sessions} {(sessions == 1 ? "session is" : "sessions are")} saved and ended, nothing new starts, and the node does not reboot the machine.";

    private const float RebootConfirmHeight = 112f;

    /// <summary>
    /// Sets this window's node's <c>&lt;role&gt;-range</c> to another node's: called with that node's line, the role, its range and
    /// whether the range is the fleet layer's (then the set is for the fleet). Only a window that flies its own node sets it; null (the
    /// default) shows no Take button. There is no Push to the other node: a node takes no settings change from the LAN but maintenance.
    /// </summary>
    public Func<FleetScreen.RoleNode, string, string, bool, Task<string?>>? OnTakeRange { get; set; }

    /// <summary>What the last Open, Connect, Forget or Maintenance said, under the header.</summary>
    public string? Said { get; set; }

    /// <summary>The header's ? card: which pilot this is and where its things are.</summary>
    public AboutCard? About { get; set; }

    /// <summary>The header's Autopilot switch, the same on every page.</summary>
    public AutopilotSwitch? Autopilot { get; set; }
    
    /// <summary>The header's Night switch, the same on every page.</summary>
    public NightSwitch? Night { get; set; }

    /// <summary>The window's node selection: its pills in the header, and the nodes picked are the rows shown.</summary>
    public NodeFilter? Nodes { get; set; }

    /// <summary>The selected node's index, or -1.</summary>
    public int Selected => ListCursor.ListId == ListId && ListCursor.IsOpen ? ListCursor.Index : -1;

    /// <summary>Puts text on the clipboard: Ctrl+C on selected text. Null where the host has no clipboard, and the page then selects nothing.</summary>
    public Action<string>? CopyText { get; set; }

    internal override Action<string>? SelectionCopy => CopyText;

    protected override RectF32 SelectionViewport => Pairing is { IsOpen: true } pairing ? pairing.Scroll.Viewport : _scroll.Viewport;

    internal override bool SelectionBlocked => base.SelectionBlocked || About is { IsOpen: true };

    public void Render(FleetScreen screen, RectF32 bounds)
    {
        UsePalette(Night);
        BeginFrame();
        Table.PageWidth = Scale.ToDesignX(bounds.Width);
        RenderLayout(Tree(screen), bounds);
    }

    /// <summary>The page as a tree: what <see cref="Render"/> paints, and what pilot-tui arranges in cells.</summary>
    internal Layout.Node Tree(FleetScreen screen)
    {
        UsePalette(Night);
        var here = screen.Lines.FirstOrDefault(l => l.Here);
        // The node selection holds here as on every page; the pills above bring the others back.
        if (Nodes is { All: false } nodes)
        {
            screen = screen with { Lines = [.. screen.Lines.Where(l => nodes.Picked.Contains(l.Where))] };
        }
        // A clicked title's order; the node selected before it is found again by where it is reached, wherever the sort puts it.
        var kept = Table.Sort is not null && _shown.Count > 0 && Selected >= 0 && Selected < _shown.Count ? _shown[Selected] : null;
        screen = screen with { Lines = Table.Order(screen.Lines, _ => "", SortKeys) };
        _shown = [.. screen.Lines.Select(l => l.Where)];
        if (kept is not null && screen.Lines.ToList().FindIndex(l => l.Where == kept) is >= 0 and var moved)
        {
            ListCursor.Open(ListId, moved, screen.Lines.Count);
        }
        if (screen.Lines.Count == 0)
        {
            ListCursor.Close();
        }
        else if (!ListCursor.IsOpen || _count != screen.Lines.Count)
        {
            ListCursor.Open(ListId, Math.Clamp(ListCursor.Index, 0, screen.Lines.Count - 1), screen.Lines.Count);
        }
        _count = screen.Lines.Count;
        if (_wanted is { } wanted)
        {
            _wanted = null;
            var index = screen.Lines.ToList().FindIndex(l => string.Equals(l.Where, wanted, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                ListCursor.Open(ListId, index, screen.Lines.Count);
            }
        }
        // An open pairing takes the fleet's place, as the new-flight wizard takes the flights'; the header stays.
        var body = Pairing is { IsOpen: true } pairing ? pairing.Tree(MachinePrefixes.Normalise(here?.Name)) : Main(screen);
        var page = Layout.Builder.VStack([Header(screen), .. WaitingPairings(), body.Stretch()]).Bg(Ground).Stretch();
        page = WithPageSelection(page);
        return About?.Over(page) ?? page;
    }

    /// <summary>Where each node the last frame showed is reached, in the order it showed them (the clicked sort's).</summary>
    internal IReadOnlyList<string> Shown => _shown;

    // Where each row of the last frame is reached, in the order it showed them: what the selection follows through a sort.
    private IReadOnlyList<string> _shown = [];

    // The node whose row is to be selected the next time the page is built (the panel's held line asked for it), by where it is reached.
    private string? _wanted;

    /// <summary>Selects the row of the node at <paramref name="where"/> when the page is next built, wherever the list was.</summary>
    public void SelectNode(string where) => _wanted = where;

    public override bool HandleInput(InputEvent evt) =>
        Pairing is { IsOpen: true } pairing ? pairing.HandleInput(evt) : evt is InputEvent.KeyDown key && HandleListKey(key.Key, key.Modifiers);

    private IEnumerable<Layout.Node> WaitingPairings() =>
        Pairing is { } pairing ? pairing.Waiting.Select(card => Layout.Builder.VStack(pairing.Line(card)).Pad(Gutter, 4f).WStar().HAuto()) : [];

    private Layout.Node Header(FleetScreen screen) =>
        TopBar.Build(new PageHeader("Fleet")
        {
            Counts = screen.Summary,
            Source = Said ?? "the computers paired with this one, each on its own account, then those the network announces that are not · a computer shows and does nothing for one it is not paired with",
        }, new TopBarParts(Nodes, null, Autopilot, About, Night));

    // Each node's row, kept across frames while what its build reads stands (DIR.Lib KeptRows, as SessionsView): a repeat frame builds and measures only the rows
    // whose key changed.
    private readonly KeptRows<string, RowKey> _kept = new();
    private readonly ColumnsShape _shape = new();

    /// <summary>How many fleet rows were built since the view was made: the observable for "an unchanged row builds nothing".</summary>
    internal int RowBuilds => _kept.Builds;

    private sealed record RowKey(FleetLine Line, int Index, bool Selected, string Columns, Same Palette, Same Theme, int Handlers, string? Pending, (string Hit, bool Refused)? Mark, string? Refusal, bool Confirming, string? Waiting);

    private Layout.Node Main(FleetScreen screen)
    {
        var rows = new Layout.Node[screen.Lines.Count];
        var columns = FitColumns;
        var shape = _shape.Of(columns, Table.Saved);
        var palette = new Same(Palette.Current);
        var theme = new Same(UiThemes.Current);
        var handlers = (OnOpen is not null ? 1 : 0) | (OnChat is not null ? 2 : 0) | (OnConnect is not null ? 4 : 0) | (OnForget is not null ? 8 : 0)
            | (OnMaintenance is not null ? 16 : 0) | (OnWaiting is not null ? 32 : 0) | (OnReboot is not null ? 64 : 0);
        for (var i = 0; i < rows.Length; i++)
        {
            var line = screen.Lines[i];
            // Everything Row reads: the line, its place, the columns, the palette and theme, which buttons the host gave, and the press state of the node's buttons.
            var mark = Presses.MarkOf(line.Where);
            var key = new RowKey(line, i, i == Selected, shape, palette, theme, handlers, Presses.PendingOf(line.Where), mark is { } m ? (m.Hit, m.Refused) : null, Presses.RefusedOf(line.Where), _confirmingReboot == line.Where, Presses.WaitingOf(line.Where));
            var at = i;
            rows[i] = _kept.Row(line.Where, key, _ => Row(line, at));
        }
        _kept.EndFrame();
        return Layout.Builder.VStack(
                Table.Header(columns, Scale),
                Layout.Builder.VStack([.. rows, .. RangeSection(screen)]).WithScroll(_scroll).Stretch().ListOf(ListCursor, ListId))
            .Pad(Gutter, 8f)
            .Stretch();
    }

    /// <summary>The model ranges: a heading, then a row per role with the fleet's range and each node's, a node that differs marked.</summary>
    private IEnumerable<Layout.Node> RangeSection(FleetScreen screen)
    {
        var roles = screen.Roles;
        if (roles.Count == 0)
        {
            yield break;
        }
        yield return Layout.Builder.Text("Model ranges by role: the fleet's, and each node's (a node that differs says so)", 13f, Bright).RowH(30f).Pad(0f, 6f);
        for (var i = 0; i < roles.Count; i++)
        {
            var role = roles[i];
            var nodes = role.Nodes.Select(n =>
            {
                var text = Layout.Builder.Text(
                    n.Odd ? $"differs: {n.Machine}: {n.Range} ({n.Source})" : $"{n.Machine}: {n.Range}", 11f, n.Odd ? Ringing : Dim).Selectable().WAuto();
                if (!n.Differs || OnTakeRange is not { } take)
                {
                    return (Layout.Node)text;
                }
                var roleName = role.Role;
                var hit = $"fleet:{n.Where}:take:{roleName}";
                var label = $"Take {n.Prefix}'s";
                var button = Presses.Button($"range:{roleName}", hit,
                    () => Pill(label, hit, () => PressTake(roleName, hit, () => take(n, roleName, n.Range, n.Source == SettingSources.Fleet))),
                    pressed => CardsView<TSurface>.Dead(pressed ? "taking…" : label));
                return Layout.Builder.HStack(text, button).WithGap(8f).WAuto();
            });
            var row = Layout.Builder.HStack(
                    // RowH sets the width to Star as well as the height, so the fixed width must come after it: set before, the role
                    // took half the row and the fleet and node lines began far right of it, or under it when the Star split lost (#633).
                    Layout.Builder.Text(role.Role, 14f, Bright).Selectable().RowH(22f).WFixed(110f),
                    Layout.Builder.VStack(
                            Layout.Builder.Text($"fleet: {role.Fleet}{(role.Odd > 0 ? $" · {role.Odd} differ" : "")}", 12f, Body).Selectable().RowH(20f),
                            Layout.Builder.WrapH([.. nodes]).WithGap(14f).WithLineGap(4f).WStar(),
                            Presses.RefusalLine($"range:{role.Role}", 11f, Ringing, 3) ?? Presses.DoneLine($"range:{role.Role}", 11f) ?? Layout.Builder.Spacer().RowH(0f))
                        .WStar().HAuto())
                .WithGap(14f).Pad(8f, 6f).HAuto().WStar();
            yield return (i & 1) == 1 ? row.Bg(RowAltBg) : row;
        }
    }

    /// <summary>
    /// The page's columns, header and rows both over them. The last, untitled, holds the row's buttons: it keeps its width,
    /// as no divider stands after it to drag.
    /// </summary>
    private static readonly IReadOnlyList<ListColumn> Columns =
    [
        Sorted(ListColumn.Fixed("Node", MachineWidth, MachineMin)),
        Sorted(ListColumn.Fixed("Account and usage", AccountWidth), descendingFirst: true),
        Sorted(ListColumn.Fixed("Sessions", SessionsWidth), descendingFirst: true),
        Sorted(ListColumn.Optional("Flights and jobs", WorkWidth), descendingFirst: true),
        Sorted(ListColumn.Fixed("Rings", RingsWidth, RingsMin), descendingFirst: true),
        // The buttons take what the other columns leave, never less than ButtonsWidth: since DIR.Lib 11.134 a button's label ends in an ellipsis at its
        // room instead of running over the button's edge, and in pilot-tui (8 units a column) a one-row button keeps a cell of padding and a cell of
        // ring each side, so "Take out of maintenance" needs 27 columns and its working words ("Taking out of maintenance…", 26 characters) 30, where ButtonsWidth is 22. A fixed column left that
        // room empty past the table's end; a page too narrow for the table still narrows the column to ButtonsMin, the whole label on hover.
        ListColumn.Star("", ButtonsWidth, ButtonsMin),
    ];

    // A column that sorts by a click on its title, as its squeezed form does.
    private static ListColumn Sorted(ListColumn column, bool descendingFirst = false) =>
        column with
        {
            Sortable = true,
            DescendingFirst = descendingFirst,
            Squeezed = column.Squeezed is { } squeezed ? Sorted(squeezed, descendingFirst) : null,
        };

    // The first number a count is worded with (<c>3 live · 1 waiting on you</c>); a dash or none is below every count.
    private static int Lead(string words) =>
        System.Text.RegularExpressions.Regex.Match(words, @"\d+") is { Success: true } m && int.TryParse(m.Value, out var n) ? n : -1;

    // The biggest percentage the usage line states (the window nearest its limit); a node with no usage line sorts below the rest.
    private static double Used(string usage) =>
        System.Text.RegularExpressions.Regex.Matches(usage, @"(\d+(?:\.\d+)?)\s*%").Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).DefaultIfEmpty(-1d).Max();

    // What each column sorts by: the figures as numbers, not as the words they are drawn in; the buttons column has none.
    private static readonly IReadOnlyDictionary<string, Func<FleetLine, object?>> SortKeys = new Dictionary<string, Func<FleetLine, object?>>(StringComparer.Ordinal)
    {
        ["Node"] = l => l.Machine,
        ["Account and usage"] = l => (Used(l.Usage), l.Account),
        ["Sessions"] = l => (Lead(l.Sessions), l.WaitingOnYou),
        ["Flights and jobs"] = l => (Lead(l.Flights), Lead(l.Jobs)),
        ["Rings"] = l => l.Rings,
    };

    // The columns as the page can hold them (ListTable.Fit).
    private IReadOnlyList<ListColumn> FitColumns => Table.Fit(Columns);

    private static float LastKnownUsageHeight(FleetLine line) => !line.Connected && line.Usage.Length > 0 ? 16f : 0f;

    private static float RowHeightOf(FleetLine line, bool confirmingReboot = false) =>
        (confirmingReboot ? RebootConfirmHeight : 0f)
        + (line.WatchtowerSummary is null ? RowHeight : SummaryRowHeight)
        + (line.Connected ? 0f : 16f)
        + (line.StateLines.Length > 1 ? 16f : 0f)
        + (line.Reboot is null ? 0f : 16f)
        + line.TrafficLines.Length * 16f
        + (line.GhShort is null ? 0f : 16f)
        + PlacementLineHeight(line)
        + LastKnownUsageHeight(line);

    // The labels line and the taints line under the row (PlacementLines) each have a line of their own when the node has any (#255), and none
    // when it has none.
    private const float PlacementLineHeightEach = 16f;

    private static float PlacementLineHeight(FleetLine line) => (line.Labels.Length > 0 ? PlacementLineHeightEach : 0f) + (line.Taints.Length > 0 ? PlacementLineHeightEach : 0f);

    private Layout.Node Row(FleetLine line, int index)
    {
        var buttons = new List<Layout.Node>();
        if (!line.Here && OnOpen is { } open)
        {
            // Off unless the host sets it: the merged lists steer every node from this window.
            // Open in its own window stays a word for want of a glyph: SharpAstro/DIR.Lib#151.
            buttons.Add(Pill("Open in its own window", $"fleet:{line.Where}:open", () => open(line)));
        }
        if (line.Connected && line.Watchtower is { } tower && tower != "—" && OnChat is { } chat)
        {
            buttons.Add(Pill("Watchtower", $"fleet:{line.Where}:chat", () => chat(line)));
        }
        if (line.ConnectWord is { } connectWord && OnConnect is { } connect)
        {
            // Pair stays a word for want of a glyph: SharpAstro/DIR.Lib#151.
            var state = $"connect:{connectWord}";
            buttons.Add(StateButton(line, connectWord, "connect", "Asking…", state, () => Press(line, "connect", connect, state)));
        }
        if (line.CanForget && OnForget is { } forget)
        {
            var state = $"canForget:{line.CanForget}";
            buttons.Add(StateButton(line, "Forget", "forget", "Forgetting…", state, () => Press(line, "forget", forget, state)));
        }
        if (line.CanSetMaintenance && OnMaintenance is { } maintenance)
        {
            // The row's menu item: it names what it does, so a node in maintenance offers to end it.
            var leaving = line.Maintenance;
            var state = $"maintenance:{line.Maintenance}";
            buttons.Add(StateButton(line, leaving ? "Take out of maintenance" : "Put into maintenance", "maintenance", leaving ? "Taking out of maintenance…" : "Putting into maintenance…", state,
                () => Press(line, "maintenance", l => maintenance(l, !leaving), state)));
        }
        var confirming = line.CanReboot && OnReboot is not null && line.Reboot is null && _confirmingReboot == line.Where;
        if (line.CanReboot && OnReboot is { } reboot)
        {
            if (line.Reboot is { } request)
            {
                var verb = RebootBand.VerbOf(request);
                var label = RebootBand.LabelOf(request);
                var state = RebootState(line);
                buttons.Add(StateButton(line, label, "reboot-" + verb, verb == "done" ? "Resuming sessions…" : "Cancelling reboot…", state, () => Press(line, "reboot-" + verb, l => reboot(l, verb), state)));
            }
            else if (!confirming)
            {
                // Prepare is pressed in the confirm block, which closes on the click: this button, shown again, reads the press of that block.
                var askHit = $"fleet:{line.Where}:reboot-ask";
                var requestHit = $"fleet:{line.Where}:reboot-request";
                Presses.MarkMade(askHit);
                buttons.Add(Presses.WaitingButton(line.Where, requestHit,
                    () => Pill("Prepare to reboot", askHit, () => { _confirmingReboot = line.Where; Presses.Changed?.Invoke(); }),
                    pressed => CardsView<TSurface>.Dead(pressed ? "Preparing to reboot…" : "Prepare to reboot"), RebootState(line)));
            }
        }
        // A wait whose button is not among the ones just built (its outcome removed it: the request gone, the node connected or forgotten) goes now, so
        // it cannot capture a later button with the same hit and state inside TakenFor.
        var built = new List<string>();
        if (line.ConnectWord is not null && OnConnect is not null)
        {
            built.Add($"fleet:{line.Where}:connect");
        }
        if (line.CanForget && OnForget is not null)
        {
            built.Add($"fleet:{line.Where}:forget");
        }
        if (line.CanSetMaintenance && OnMaintenance is not null)
        {
            built.Add($"fleet:{line.Where}:maintenance");
        }
        if (line.CanReboot && OnReboot is not null)
        {
            built.Add(line.Reboot is { } asked ? $"fleet:{line.Where}:reboot-" + RebootBand.VerbOf(asked) : $"fleet:{line.Where}:reboot-request");
        }
        Presses.KeepWaitFor(line.Where, [.. built]);
        var reached = line.WhereWords;
        var sent = line.EncryptedWord is { } encrypted ? $" · {encrypted}" : "";
        var where = line.Here ? $"{reached} · this window{sent}" : line.CanCommand ? $"{reached}{sent}" : line.ConnectAgain is { } again ? $"{reached} · {again}" : line.Unpaired ? reached : $"{reached} · not paired";
        // A node over SSH says its forward on hover, the one place the loopback address shows.
        var whereWhole = line.Forward is { } forward ? $"{where} (forward {forward})" : where;
        var rings = line.Rings == 0 ? "—" : $"{line.Rings} ringing";
        var cells = new List<Layout.Node>
        {
            Layout.Builder.VStack(
                Layout.Builder.Text(line.Machine, 15f, line.Connected ? Bright : Dim).Selectable().Whole(line.Machine).RowH(22f),
                Layout.Builder.Text(where, 11f, Dim).Selectable().Whole(whereWhole).RowH(18f),
                Layout.Builder.Text(line.TrafficLines is [var http, ..] ? http : "", 11f, Dim).Selectable().RowH(line.TrafficLines.Length > 0 ? 16f : 0f),
                Layout.Builder.Text(line.TrafficLines is [_, var children, ..] ? children : "", 11f, Dim).Selectable().RowH(line.TrafficLines.Length > 1 ? 16f : 0f),
                Layout.Builder.Text(line.TrafficLines is [_, _, var commands, ..] ? commands : "", 11f, Dim).Selectable().RowH(line.TrafficLines.Length > 2 ? 16f : 0f),
                // The gh window has a row of its own, so it neither displaces the commands line nor runs past the column; the whole line is on hover.
                line.GhShort is { } ghShort && line.GhCalls is { } ghCalls ? Layout.Builder.Text(ghShort, 11f, Dim).Selectable().Whole(ghCalls).RowH(16f) : Layout.Builder.Text("", 11f, Dim).RowH(0f),
                // A page too narrow for the account column drops the status with it, and a node that cannot be reached must still say why (a tunnel
                // that is down, PIL672): the status lines then stand under the node's name, each ending in an ellipsis with the whole on hover.
                StateUnderName(line, 0),
                StateUnderName(line, 1)),
            Layout.Builder.VStack(
                Layout.Builder.Text(line.Account, 13f, line.LastKnown ? Dim : Body).Selectable().Whole(line.Account).RowH(22f),
                line.Maintenance || line.AutopilotWord is not null || line.WatchtowerMark is not null
                    ? Layout.Builder.HStack([
                            .. (line.Maintenance ? [Layout.Builder.HStack(
                                Layout.Builder.Text(FleetLine.MaintenanceIcon, 11f, Ringing).Selectable().WFixed(MarkIconWidth),
                                Layout.Builder.Text(FleetLine.MaintenanceWord + (line.AsOf is { } asOf ? " " + asOf : ""), 11f, Ringing).Selectable().WAuto()).WAuto()] : (Layout.Node[])[]),
                            .. (line.WatchtowerMark is { } towerMark ? [Layout.Builder.Text(towerMark, 11f, Ringing).Selectable().WAuto()] : (Layout.Node[])[]),
                            .. (line.AutopilotWord is { } autopilot ? [Layout.Builder.Text(autopilot, 11f, line.Autopilot && !line.LastKnown ? Live : Dim).Selectable().WAuto()] : (Layout.Node[])[]),
                            Layout.Builder.Text(line.Connected ? line.Usage : "", 11f, Dim).Selectable().WStar()]).WithGap(MarkGap).RowH(18f)
                    : Layout.Builder.Text(line.Connected ? line.Usage : line.Unpaired ? line.State : "", 11f, Dim).Selectable().Whole(line.Unpaired ? line.State : "").RowH(18f),
                // An unreachable node's last known usage and its status (when last heard, why) each have a line of their own, so they read in full.
                Layout.Builder.Text(line.Connected ? "" : line.Usage, 11f, Dim).Selectable().RowH(LastKnownUsageHeight(line)),
                // A long state (a tunnel's error) ends in an ellipsis with the whole on hover.
                Layout.Builder.Text(line.Connected || line.Unpaired ? "" : line.StateLines[0], 11f, Dim).Selectable().Whole(line.StateLines[0]).RowH(line.Connected || line.Unpaired ? 0f : 16f),
                Layout.Builder.Text(line.StateLines.Length > 1 ? line.StateLines[1] : "", 11f, Dim).Selectable().Whole(line.StateLines.Length > 1 ? line.StateLines[1] : "").RowH(line.StateLines.Length > 1 ? 16f : 0f),
                // Its own line, so a narrow column clips this one and not the marks above.
                Layout.Builder.Text(line.Watchtower ?? "", 11f, line.WatchtowerChurning ? Ringing : Dim).Selectable().RowH(line.Unpaired ? 0f : 16f),
                // A reboot being made ready says its phase and how far on a line of its own, so it reads in full.
                Layout.Builder.Text(line.RebootWord ?? "", 11f, Ringing).Selectable().Whole(line.RebootWord ?? "").RowH(line.Reboot is null ? 0f : 16f),
                // A churning one says why, on a line of its own under the words.
                Layout.Builder.Text(line.WatchtowerSummary ?? "", 11f, Ringing).Selectable().RowH(line.WatchtowerSummary is null ? 0f : 16f)),
            SessionsCell(line),
            Layout.Builder.VStack(
                Layout.Builder.Text(line.Flights, 13f, line.LastKnown ? Dim : Body).Selectable().Whole(line.Flights).RowH(22f),
                line.JobFailing is { } failing && !line.LastKnown
                    ? Layout.Builder.Text(failing, 11f, Failed).Selectable().RowH(18f)
                    : Layout.Builder.Text(line.JobHolder ?? line.Jobs switch { "—" => "", "none" => "no jobs", var jobs => $"jobs: {jobs}" }, 11f, line.JobHolder is null || line.LastKnown ? Dim : Ringing).Selectable().RowH(18f)),
            ListTable.Top(Layout.Builder.Text(rings, 13f, line.Rings == 0 || line.LastKnown ? Dim : Ringing).Selectable().Whole(rings)),
            Layout.Builder.VStack(
                Layout.Builder.HStack([.. buttons, Layout.Builder.Spacer().WStar()]).WithGap(8f),
                Presses.RefusalLine(line.Where, 11f, Ringing, 3) ?? Layout.Builder.Spacer().RowH(0f),
                confirming ? RebootConfirmBlock(line) : Layout.Builder.Spacer().RowH(0f)),
        };
        var laid = Table.Row(FitColumns, Layout.Builder.Spacer().Bg(line.Connected ? Live : Away), cells, under: PlacementLines(line));
        // The short row of a node that is not paired is as high as what it says, which on a narrow page is a line more (StateUnderName).
        var row = (line.Unpaired ? laid.WStar().HAuto() : laid.RowH(RowHeightOf(line, confirming)))
            .BgHover(RowHoverBg)
            .BgFocus(RowFocusBg)
            .BgFocusHover(RowFocusHoverBg)
            .Clickable(new HitResult.ListItemHit(ListId, index), _ => ListCursor.MoveTo(index));
        return index == Selected ? row.Bg(RowFocusBg) : (index & 1) == 1 ? row.Bg(RowAltBg) : row;
    }

    // The status line under the node's name, only while the account column that holds it is dropped (see Row).
    private Layout.Node StateUnderName(FleetLine line, int index)
    {
        var shown = !line.Connected && index < line.StateLines.Length && !FitColumns.Any(c => c.Header == "Account and usage");
        var text = !shown ? "" : line.Unpaired ? $"{FleetLine.UnpairedWord}: {line.State}" : line.StateLines[index];
        return Layout.Builder.Text(text, 11f, Dim).Selectable().Whole(text).RowH(shown ? 16f : 0f);
    }

    // What the node offers (labels) and refuses (taints) a flight's needs (#255), one line each at the traffic lines' size, under the row across
    // every column: a narrow page drops the account column but never these, and a wide one reads the list in full. A long list ends in an
    // ellipsis, the whole on hover. Null for a node with neither, so its row keeps no room for them.
    private static Layout.Node? PlacementLines(FleetLine line) =>
        line.Labels.Length == 0 && line.Taints.Length == 0
            ? null
            : Layout.Builder.VStack(PlacementLine("labels", line.Labels, line.LastKnown), PlacementLine("taints", line.Taints, line.LastKnown));

    private static Layout.Node PlacementLine(string word, string[] items, bool lastKnown)
    {
        if (items.Length == 0)
        {
            return Layout.Builder.Text("", 11f, Dim).RowH(0f);
        }
        var whole = $"{word}: {string.Join(", ", items)}";
        return Layout.Builder.Text(whole, 11f, lastKnown ? Dim : Body).Selectable().Whole(whole).RowH(PlacementLineHeightEach);
    }

    // The confirm step of Prepare to reboot: what it does in words that wrap, then Prepare (which sends) and Not now.
    private Layout.Node RebootConfirmBlock(FleetLine line)
    {
        return Layout.Builder.VStack(
            WrappedProse.Of(RebootConfirm(line.LiveSessions), 12f, Body),
            Layout.Builder.HStack(
                NodeButton(line, "Prepare", "reboot-request", "asking…", () =>
                {
                    _confirmingReboot = null;
                    if (OnReboot is { } reboot)
                    {
                        Press(line, "reboot-request", l => reboot(l, "request"), RebootState(line));
                    }
                }),
                Pill("Not now", $"fleet:{line.Where}:reboot-no", () => { _confirmingReboot = null; Presses.Changed?.Invoke(); }),
                Layout.Builder.Spacer().WStar()).WithGap(8f)).HAuto();
    }

    // The live count, and the waiting count after it as a button that opens those sessions (when the host says how).
    private Layout.Node SessionsCell(FleetLine line)
    {
        var waiting = line.Sessions.Contains("waiting", StringComparison.Ordinal);
        var split = line.Sessions.IndexOf(" · ", StringComparison.Ordinal);
        if (line.WaitingOnYou <= 0 || OnWaiting is not { } onWaiting || split < 0)
        {
            return ListTable.Top(Layout.Builder.Text(line.Sessions, 13f, line.LastKnown ? Dim : waiting ? Ringing : Body).Selectable());
        }
        return ListTable.Top(Layout.Builder.HStack(
                Layout.Builder.Text(line.Sessions[..split] + " ·", 13f, Body).WAuto(),
                Layout.Builder.Text(line.Sessions[(split + 3)..], 13f, Ringing).WAuto().BgHover(RowHoverBg)
                    .Clickable(new HitResult.ButtonHit($"fleet:{line.Where}:waiting"), _ => onWaiting(line)))
            .WithGap(4f));
    }

    // A narrow buttons column cuts a word like 'Take out of maintenance'; the whole is on hover.
    private static Layout.Node Pill(string label, string action, Action onClick) =>
        Layout.Builder.Button(label, Layout.ButtonKind.Standard, onClick, UiThemes.Current, tooltip: label, hit: new HitResult.ButtonHit(action));
}

/// <summary>What the Home and Flights pages say when this window's node is in maintenance.</summary>
internal static class MaintenanceNotice
{
    public const string Line = "🔧 This node is in maintenance: it takes no new flights (a new flight goes to a willing node of the fleet); flights in the air carry on";
}

/// <summary>The Fleet page's verbs on a row's node, for either host.</summary>
internal static class FleetCommands
{
    /// <summary>What either host says while <c>pilot connect</c> runs for <paramref name="machine"/>: what a person does with the codes of the two.</summary>
    public static string Pairing(string machine, string where) =>
        $"pairing with {FleetLine.NameIn(machine)} ({where}): each of the two shows a code, to be typed on the other one";

    /// <summary>What a window says of a <c>pilot connect</c> that is over: the last line of what it wrote. Those before it said what to type where, and that is done.</summary>
    public static string Paired(string said) => said.TrimEnd().ReplaceLineEndings("\n").Split('\n')[^1].Trim();

    /// <summary>
    /// <c>set node maintenance on|off</c> on <paramref name="line"/>'s node, through the client its grant gives (this window's
    /// own for its node); what became of it in a line, or for a node this user holds no grant for that the two are not paired.
    /// </summary>
    public static async Task<string> SetMaintenanceAsync(FleetClients clients, FleetLine line, bool on, string who, CancellationToken cancellationToken) =>
        (await TrySetMaintenanceAsync(clients, line, on, who, cancellationToken)).Said;

    /// <summary>
    /// <c>set &lt;role&gt;-range &lt;range&gt; [--fleet]</c> on this window's own node, to what another node runs; the node's refusal in its words
    /// (null when it took it) and what it said.
    /// </summary>
    public static async Task<(string? Refused, string Said)> TryTakeRangeAsync(NodeClient here, string role, string range, bool fleet, string who, CancellationToken cancellationToken)
    {
        var reply = await SettingsCommands.SendAsync(here, Verbs.Set, TakeArgs(role, range, fleet), who, cancellationToken);
        return (reply.Kind == ReplyKind.Done ? null : reply.Line, reply.Line);
    }

    /// <summary>
    /// A Take, then (when the node did not refuse it) the feed asks the node what it is again, so this node's line shows the taken range
    /// and drops its Take button as the press's done mark arrives, not at the next reconnect.
    /// </summary>
    public static async Task<(string? Refused, string Said)> TakeRangeAndRefreshAsync(NodeClient here, NodeFeed? feed, string role, string range, bool fleet, string who, CancellationToken cancellationToken)
        => await ThenRefreshAsync(() => TryTakeRangeAsync(here, role, range, fleet, who, cancellationToken), feed, cancellationToken);

    /// <summary>The take-then-refresh itself, with the take as a function (a test's own stands in for the node's client).</summary>
    internal static async Task<(string? Refused, string Said)> ThenRefreshAsync(Func<Task<(string? Refused, string Said)>> take, NodeFeed? feed, CancellationToken cancellationToken)
    {
        var result = await take();
        if (result.Refused is null)
        {
            if (feed is not null)
            {
                await feed.RefreshNodeAsync(cancellationToken);
            }
        }
        return result;
    }

    /// <summary>The <c>set</c> arguments of a Take: the role's range key and value, and <c>--fleet</c> for a range of the fleet layer.</summary>
    internal static string[] TakeArgs(string role, string range, bool fleet) => fleet ? [$"{role}-range", range, "--fleet"] : [$"{role}-range", range];

    /// <summary>As <see cref="SetMaintenanceAsync"/>, and the node's refusal in its words (null when it took it), for the row's button to say where it was pressed.</summary>
    public static async Task<(string? Refused, string Said)> TrySetMaintenanceAsync(FleetClients clients, FleetLine line, bool on, string who, CancellationToken cancellationToken)
    {
        var node = new NodeMark(line.Where, line.Where, line.Machine, line.Here) { HeldName = line.HeldName };
        if (clients.For(node) is not { } client)
        {
            var hint = FleetClients.WatchOnly(node);
            return (hint, hint);
        }
        var reply = await SettingsCommands.SendAsync(client, Verbs.Set, ["maintenance", on ? "on" : "off"], who, cancellationToken);
        return (reply.Kind == ReplyKind.Done ? null : reply.Line, $"{line.Machine}: {reply.Line}");
    }

    /// <summary>
    /// <c>reboot node request|cancel|done</c> on <paramref name="line"/>'s node, through the client its grant gives; the node's refusal in its words
    /// (null when it took it) and what it said.
    /// </summary>
    public static async Task<(string? Refused, string Said)> TryRebootAsync(FleetClients clients, FleetLine line, string verb, string who, CancellationToken cancellationToken)
    {
        var node = new NodeMark(line.Where, line.Where, line.Machine, line.Here) { HeldName = line.HeldName };
        if (clients.For(node) is not { } client)
        {
            var hint = FleetClients.WatchOnly(node);
            return (hint, hint);
        }
        var (refused, said) = await TryRebootAsync(client, verb, who, cancellationToken);
        return (refused, $"{line.Machine}: {said}");
    }

    /// <summary>As above, on a client of the node itself: Home's and Flights' band buttons.</summary>
    public static async Task<(string? Refused, string Said)> TryRebootAsync(NodeClient client, string verb, string who, CancellationToken cancellationToken)
    {
        var reply = await SettingsCommands.SendAsync(client, Verbs.Reboot, [verb], who, cancellationToken);
        return (reply.Kind == ReplyKind.Done ? null : reply.Line, reply.Line);
    }
}
