namespace Pilot.Contracts;

/// <summary>
/// A reboot request as the node keeps it on disk (<c>&lt;data&gt;/reboot/request.json</c>, #916), so a restart of the node carries it on:
/// a session told stays told, a saved one stays saved, maintenance mode stays on. Every member is nullable or defaulted, as a stored record's
/// must be (PILOT.md, "Stored records"): the reader sets a member missing from an older file to null.
/// </summary>
public sealed record RebootRequestRecord
{
    /// <summary>When the request was made.</summary>
    public DateTimeOffset? At { get; init; }

    /// <summary>Who asked.</summary>
    public string? By { get; init; }

    /// <summary>Why, as the person said.</summary>
    public string? Why { get; init; }

    /// <summary>Whether maintenance mode was on before the request, so cancel and done leave it on.</summary>
    public bool? MaintenanceWasOn { get; init; }

    /// <summary>Each session told, with its file, when and how it ended.</summary>
    public RebootToldRecord[]? Told { get; init => field = value ?? []; } = [];

    /// <summary>Each flight in the air that was moved or stays, with why (#916).</summary>
    public RebootMoveRecord[]? Moves { get; init => field = value ?? []; } = [];
}

/// <summary>What a reboot request did about one flight in the air: moved to a node, or stays here with the reason.</summary>
public sealed record RebootMoveRecord
{
    /// <summary>The flight's code.</summary>
    public string? Flight { get; init; }

    /// <summary>The node it moved to; null when it stays.</summary>
    public string? To { get; init; }

    /// <summary>Why it stays; null when it moved.</summary>
    public string? Stays { get; init; }

    /// <summary>Whether it is not known if the other node took it (the flight stays, flown by nobody, until that is known).</summary>
    public bool? Unknown { get; init; }

    /// <summary>A note on the reboot files: that the receiver took them, or did not (an older node), so the sender kept its own.</summary>
    public string? FilesNote { get; init; }
}

/// <summary>One session a reboot request waits on.</summary>
public sealed record RebootToldRecord
{
    /// <summary>The session's row id.</summary>
    public string? SessionId { get; init; }

    /// <summary>The session's name.</summary>
    public string? Name { get; init; }

    /// <summary>The flight it works for, if any.</summary>
    public string? Flight { get; init; }

    /// <summary>The file it writes.</summary>
    public string? File { get; init; }

    /// <summary>When it was told (before the request when the tell did not reach it, so the bound has run out).</summary>
    public DateTimeOffset? ToldAt { get; init; }

    /// <summary>How it ended; null while it is open.</summary>
    public string? Outcome { get; init; }

    /// <summary>What the node read of its work when it was saved (<c>2 commits not pushed</c>); null when none was found.</summary>
    public string? Work { get; init; }
}
