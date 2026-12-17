namespace Pilot.Node.Flights;

/// <summary>
/// Whether a reboot request stands (#916), as every start of the node asks it: one flag, set by <see cref="RebootPrep"/> when a request is
/// made or read back from disk and cleared by cancel and done. While it stands nothing new starts on the machine and no ended session is woken.
/// </summary>
public sealed class RebootHold
{
    /// <summary>What a held start says: what it is and how it ends, with no clock time.</summary>
    public const string Words = "the machine is being made ready to reboot, so nothing new starts until pilot node reboot cancel or done";

    private long _since;

    /// <summary>When the request was made; null when none stands.</summary>
    public DateTimeOffset? Since => Volatile.Read(ref _since) is var ticks and not 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    /// <summary>Whether a request stands.</summary>
    public bool Stands => Volatile.Read(ref _since) != 0;

    /// <summary>The hold as a start sees it (keyed on the request's time, so it is said once per request); null when none stands.</summary>
    public StartHeld? Held => Since is { } since ? new StartHeld(Words, since, Reboot: true) : null;

    /// <summary>The words a refused start throws; null when none stands.</summary>
    public string? Refusal => Stands ? Words : null;

    internal void Set(DateTimeOffset? since) => Volatile.Write(ref _since, since is { } at ? at.UtcTicks : 0);
}
