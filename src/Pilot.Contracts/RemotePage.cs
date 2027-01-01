using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>What has a name in the settings and the setup of remote connections (#774).</summary>
public static class RemoteKeys
{
    /// <summary>The setting that allows them, <c>on</c> or <c>off</c>. Off ends every one that is open.</summary>
    public const string Setting = "remote-connections";

    /// <summary>The setting that has what needs the person's approval asked in the Claude app too, <c>on</c> or <c>off</c>.</summary>
    public const string InClaude = "remote-approve-in-claude";

    /// <summary>The step of the relay (<see cref="SetupCheck.Key"/>), and what asks it for access: <c>settings setup remote-access</c>.</summary>
    public const string Access = "remote-access";

    /// <summary><c>settings setup remote-allow &lt;name&gt;</c>: lets a paired device connect remotely that was kept out of it.</summary>
    public const string Allow = "remote-allow";

    /// <summary><c>settings setup remote-block &lt;name&gt;</c>: keeps a paired device from connecting remotely, and ends what it has open. It stays paired.</summary>
    public const string Block = "remote-block";

    /// <summary><c>settings setup remote-disconnect &lt;name&gt;</c>: ends what a device has open now. It may connect again.</summary>
    public const string Disconnect = "remote-disconnect";

    /// <summary><c>settings setup remote-revoke &lt;name&gt;</c>: takes back what a device may do for its session without asking (<see cref="RemoteDevice.May"/>). It stays connected.</summary>
    public const string Revoke = "remote-revoke";
}

/// <summary>How the remote connections of a node stand (<see cref="RemotePage.State"/>).</summary>
public static class RemoteStates
{
    /// <summary>They are not allowed.</summary>
    public const string Off = "off";

    /// <summary>The node is on its way to the relay for the first time.</summary>
    public const string Connecting = "connecting";

    /// <summary>The node waits at the relay, and no device is connected.</summary>
    public const string Ready = "ready";

    /// <summary>At least one device is connected.</summary>
    public const string Connected = "connected";

    /// <summary>The relay cannot be reached; the node tries again by itself.</summary>
    public const string NoNetwork = "no-network";

    /// <summary>The relay or the sign-in refuses this machine; the person has to do something.</summary>
    public const string Refused = "refused";

    /// <summary>The audit log cannot be written, so nobody may connect.</summary>
    public const string NoLog = "no-log";
}

/// <summary><c>GET /api/v1/remote</c>, for this machine's person alone: whether devices may connect remotely, what is still to do for it, which are connected, and the end of the audit log.</summary>
public sealed record RemotePage
{
    /// <summary>Whether the person allowed it.</summary>
    public required bool On { get; init; }

    /// <summary>One of <see cref="RemoteStates"/>.</summary>
    public required string State { get; init; }

    /// <summary>The same in words, for a state that has more to say than its name: why, and what to do.</summary>
    public string Line { get; init => field = value ?? ""; } = "";

    /// <summary>The step (<see cref="SetupCheck.Key"/>) that helps where the state is <see cref="RemoteStates.Refused"/>; null for any other.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Fix { get; init; }

    /// <summary>Since when it is so; null while it is off.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Since { get; init; }

    /// <summary>What it needs before it can be allowed, in order: signed in, known to the relay, a paired device.</summary>
    public SetupCheck[] Steps { get; init => field = value ?? []; } = [];

    /// <summary>The paired devices, by name.</summary>
    public RemoteDevice[] Devices { get; init => field = value ?? []; } = [];

    /// <summary>The newest entries of the audit log, the newest first.</summary>
    public RemoteAuditEntry[] Audit { get; init => field = value ?? []; } = [];

    /// <summary>How many entries it has.</summary>
    public long AuditCount { get; init; }

    /// <summary>The folder it is kept in, a file for each month.</summary>
    public string AuditFolder { get; init => field = value ?? ""; } = "";
}

/// <summary>A paired device, and how it stands with remote connections.</summary>
public sealed record RemoteDevice
{
    public required string Name { get; init; }

    /// <summary>The start of its key's fingerprint, which tells two devices apart whatever they are called.</summary>
    public required string Key { get; init; }

    /// <summary>Whether it may connect remotely.</summary>
    public required bool Allowed { get; init; }

    /// <summary>Since when it is connected; null when it is not.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ConnectedSince { get; init; }

    /// <summary>When it last asked for something.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastRequest { get; init; }

    /// <summary>When it was last connected, before now; null when it never was.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastConnected { get; init; }

    /// <summary>When that ended.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastEnded { get; init; }

    /// <summary>What it may do for its session without asking, as the person allowed it.</summary>
    public RemotePermission[] May { get; init => field = value ?? []; } = [];
}

/// <summary>What a device may do without asking until it disconnects, or until a time at the latest.</summary>
public sealed record RemotePermission
{
    /// <summary>As it follows "LE1 may": <c>run jobs</c>.</summary>
    public required string What { get; init; }

    public required DateTimeOffset Until { get; init; }
}

/// <summary>What an entry of the audit log is about.</summary>
public static class RemoteAuditKinds
{
    /// <summary>A device connected, or tried to.</summary>
    public const string Connect = "connect";

    /// <summary>A connection ended.</summary>
    public const string Disconnect = "disconnect";

    /// <summary>A request, written before it is carried out.</summary>
    public const string Request = "request";

    /// <summary>What came of a command, written after it: <see cref="RemoteAuditEntry.Of"/> says of which.</summary>
    public const string Result = "result";

    /// <summary>The person changed who may connect.</summary>
    public const string Change = "change";
}

/// <summary>How a request ended, as the audit log has it.</summary>
public static class RemoteAuditResults
{
    public const string Allowed = "allowed";
    public const string Refused = "refused";
    public const string Failed = "failed";
    public const string Changed = "changed";

    /// <summary>It waits for the person's approval.</summary>
    public const string Waiting = "waiting";
}

/// <summary>Who or what made a <see cref="RemoteAuditKinds.Change"/> that nobody made at this machine (<see cref="RemoteAuditEntry.Doer"/>).</summary>
public static class RemoteAuditDoers
{
    /// <summary>The fleet: a person did it at another machine of theirs.</summary>
    public const string Fleet = "fleet";

    /// <summary>pilot itself: it started or stopped, or something had its time.</summary>
    public const string Pilot = "pilot";
}

/// <summary>One line of the audit log.</summary>
public sealed record RemoteAuditEntry
{
    /// <summary>Its number: one more than the line before has, over all the files. A gap says that a line is missing.</summary>
    public required long No { get; init; }

    public required DateTimeOffset At { get; init; }

    /// <summary>One of <see cref="RemoteAuditKinds"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>What the device is called here; empty for one that is not paired, and for this machine's own person.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Device { get; init; }

    /// <summary>The start of its key's fingerprint (<see cref="RemoteDevice.Key"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; init; }

    /// <summary>What it did, in words.</summary>
    public required string What { get; init; }

    /// <summary>The same as it was sent: the method and path of a request, the verb and target of a command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sent { get; init; }

    /// <summary>One of <see cref="RemoteAuditResults"/>.</summary>
    public required string Result { get; init; }

    /// <summary>Why it was refused or failed; what a connection came to.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Why { get; init; }

    /// <summary>For a <see cref="RemoteAuditKinds.Change"/> that a session made for this machine's person, its name; null for one of the person's own, and for one that has a <see cref="Doer"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? By { get; init; }

    /// <summary>For a <see cref="RemoteAuditKinds.Change"/> that neither the person made at this machine nor a session of theirs, one of <see cref="RemoteAuditDoers"/>; else null.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Doer { get; init; }

    /// <summary>For a <see cref="RemoteAuditKinds.Result"/>, the number of its request; for a <see cref="RemoteAuditKinds.Disconnect"/>, that of the line with which the connection began.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Of { get; init; }
}

/// <summary><c>GET /api/v1/remote/audit</c>: a part of the audit log, the newest first. A command and what came of it are one entry.</summary>
public sealed record RemoteAuditPage
{
    public RemoteAuditEntry[] Entries { get; init => field = value ?? []; } = [];

    /// <summary>What to ask for next (<c>?before=</c>); null when this is the end.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Next { get; init; }

    /// <summary>How many lines are missing or cannot be read, up to here: something else changed a file.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Unreadable { get; init; }
}
