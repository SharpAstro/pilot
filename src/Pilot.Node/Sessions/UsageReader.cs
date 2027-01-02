using System.Globalization;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>
/// Reads the account's usage once a minute: from the server first, as <c>/usage</c> does (<see cref="UsageApi"/>, which paces
/// itself and reads the login's token for its own request only), and from <c>rate-limits.json</c> in the Claude config folder,
/// which the controller's status line writes, when the server gives nothing. The account itself comes from Claude
/// Code's <c>.claude.json</c> (<see cref="ClaudeAccount"/>). A server read replaces the held windows; a file read is merged
/// only when the server has not answered for <see cref="UsageApi.AfterFailure"/>.
/// Past <see cref="HighPercent"/> of the 5-hour window it raises a For-you card, once per window, since workers stop
/// there and a stop the controller saw coming is no surprise.
/// </summary>
public sealed class UsageReader(NodeState state, string file, TimeProvider time) : BackgroundService
{
    /// <summary>Claude Code's <c>.claude.json</c>, whose login names the account; null reads none.</summary>
    public string? AccountFile { get; init; }

    /// <summary>Told when the login changes, since no session takes a turn on the old one (PIL791); the node sets it.</summary>
    public Flights.TurnOutage? Outage { get; set; }

    public const string HighKind = "usage-high";

    // A 5-hour line's cause, "usage-high:<the window's reset, Unix seconds>:<percent>": the digest lists one line per window from it (#2307).
    // It holds nothing back. The start gate's index (StartGate.EnsureIndexed) reads every Handled cause of the shape "key:number:number",
    // so it lists these lines too, under the key "usage-high": no start asks under that key, as a start's key is "<verb> <target>".
    // The reset is put on the minute, as one window's reads can differ by seconds between the server and the status line. The percent is
    // written as the title writes it.
    private const string HighCauseLead = HighKind + ":";

    private static string HighCause(DateTimeOffset reset, double used) =>
        string.Create(CultureInfo.InvariantCulture, $"{HighCauseLead}{Contracts.UsageWindow.ToMinute(reset).ToUnixTimeSeconds()}:{used:0}");

    /// <summary>The window and percent a 5-hour line's cause says, or false for any other cause (a line from before #2307 has its title).</summary>
    public static bool TryReadHighCause(string? cause, out DateTimeOffset reset, out int percent)
    {
        reset = default;
        percent = 0;
        if (cause is null || !cause.StartsWith(HighCauseLead, StringComparison.Ordinal))
        {
            return false;
        }
        var rest = cause.AsSpan(HighCauseLead.Length);
        var colon = rest.IndexOf(':');
        if (colon < 0 || !long.TryParse(rest[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || !int.TryParse(rest[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out percent))
        {
            return false;
        }
        reset = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return true;
    }

    /// <summary>The 5-hour share past which a card says workers will stop soon.</summary>
    public double HighPercent { get; init; } = 90;

    /// <summary>The live read from the server; null reads the file alone.</summary>
    public UsageApi? Api { get; init; }

    private DateTimeOffset? _warnedFor;

    // When the last server read answered (the node's clock): the file is not read for a while after it.
    private DateTimeOffset? _serverReadAt;

    // The login last read, and when it was seen to change: the status line's file names no account, so after a switch it still
    // holds the last account's figures until the status line writes again, and those were put as the new account's (the owner
    // saw 87% of the week on an account that had used 6%, DE1 2026-10-30).
    private string? _email;
    private DateTimeOffset? _switchedAt;

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                Read(Api is null ? null : await Api.ReadAsync(stopping));
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), time, stopping);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// One read: puts the account and its figures, and warns when the 5-hour window is nearly spent. With no figures the
    /// account is put alone, so a node whose status line writes none still says whose it is; nothing when there is neither.
    /// </summary>
    public void Read(UsageRow? server = null)
    {
        var account = AccountFile is { } path ? ClaudeAccount.Read(path) : null;
        if (account is { Email: var email })
        {
            if ((_email ?? state.Usage()?.Account?.Email) is { } was && was != email)
            {
                _switchedAt = time.GetUtcNow();
                Outage?.AccountChanged(_switchedAt.Value);
            }
            _email = email;
        }
        var figures = server ?? Parse(file);
        // Written before the login changed: the last account's, not this one's. The account is put alone until fresh ones come.
        if (figures is not null && _switchedAt is { } switched && figures.ReadAt < switched)
        {
            figures = null;
        }
        // While the server answers within its pace the file is not read at all: the status line rewrites it each minute from whatever
        // its session last got, so a session that took no turn since a reset still holds the old figure and that write is newer, not
        // fresher. The file only stands in once the server has been silent for a failure's pause.
        if (server is null && figures is not null && _serverReadAt is { } last && time.GetUtcNow() - last < UsageApi.AfterFailure)
        {
            figures = null;
        }
        if (server is not null && figures is not null)
        {
            _serverReadAt = time.GetUtcNow();
        }
        var authoritative = server is not null && figures is not null;
        if ((figures is not null ? figures with { Account = account } : account is null ? null : new UsageRow { Account = account, ReadAt = time.GetUtcNow() }) is not { } read)
        {
            // Nothing new, but the hold is still worked out again: one that held on figures now past the gate's fresh time ends.
            state.RefreshHold();
            return;
        }
        state.PutUsage(read, authoritative);
        // The hold follows every read, not only a start that asks: a used reset ends the start gate's hold within this read, and a
        // node that restarted puts the hold its figures say without waiting for a start (#1193).
        state.RefreshHold();
        // The merged figures, not this read: a stale writer must not raise, or miss, the warning either.
        if (state.Usage() is not { } usage)
        {
            return;
        }

        FollowHighCard(usage);
    }

    private double? _highShown;

    // The 5-hour line follows the figures as the 7-day card does. It is a Handled line (born closed, nothing to answer), so following is
    // a new line: one when a fresh read is under the limit again, one when the figure moved and still holds. Every text says when the
    // figures were read ("as of" an age once past the gate's fresh time).
    private void FollowHighCard(UsageRow usage)
    {
        var now = time.GetUtcNow();
        if (usage.FiveHour is not { UsedPercent: var used, ResetsAt: { } at } || at <= now)
        {
            return;
        }
        var say = Flights.StartGate.ReadSay(usage, now);
        var reset = $"it resets at {at.ToLocalTime():HH:mm}";
        if (_warnedFor == at)
        {
            if (now - usage.ReadAt >= Flights.StartGate.FreshFor)
            {
                return;
            }
            if (used < HighPercent)
            {
                state.RaiseCard(CardBin.Handled, HighKind, Verbs.NodeTarget, $"5-hour usage now reads {used:0}%; {reset}",
                    $"the 5-hour window is under {HighPercent:0}% again ({say})", cause: HighCause(at, used));
                _warnedFor = null;
            }
            else if (Math.Round(used) != _highShown)
            {
                _highShown = Math.Round(used);
                state.RaiseCard(CardBin.Handled, HighKind, Verbs.NodeTarget, $"5-hour usage now reads {used:0}%; {reset}",
                    $"workers stop when it runs out; the node resumes them once it resets ({say})", cause: HighCause(at, used));
            }
            return;
        }
        if (used < HighPercent)
        {
            return;
        }
        _warnedFor = at;
        _highShown = Math.Round(used);
        // A reset-only notice: nothing to decide, the node resumes the workers itself, so it is a Handled line.
        state.RaiseCard(CardBin.Handled, HighKind, Verbs.NodeTarget, $"5-hour usage is at {used:0}%; {reset}",
            $"workers stop when it runs out; the node resumes them once it resets ({say})", cause: HighCause(at, used));
    }

    /// <summary>The usage in <paramref name="path"/>, or null when it is missing, half written or of another shape.</summary>
    public static UsageRow? Parse(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (!root.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var readAt = root.TryGetProperty("written_at", out var written) && written.ValueKind == JsonValueKind.Number && written.TryGetInt64(out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            return new UsageRow { FiveHour = Window(limits, "five_hour"), SevenDay = Window(limits, "seven_day"), ReadAt = readAt, Source = "status line" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>One window: its <c>used_percentage</c>, and its <c>resets_at</c> in epoch seconds (or ISO 8601, which the status line also takes).</summary>
    private static UsageWindow? Window(JsonElement limits, string name)
    {
        if (!limits.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object
            || !window.TryGetProperty("used_percentage", out var used) || used.ValueKind != JsonValueKind.Number)
        {
            return null;
        }
        DateTimeOffset? resets = null;
        if (window.TryGetProperty("resets_at", out var at))
        {
            if (at.ValueKind == JsonValueKind.Number && at.TryGetInt64(out var epoch))
            {
                // An epoch is already a whole second the status line wrote; kept as it is (Newest compares on the minute).
                resets = DateTimeOffset.FromUnixTimeSeconds(epoch);
            }
            else if (at.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(at.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed))
            {
                resets = UsageWindow.ToMinute(parsed);
            }
        }
        return new UsageWindow { UsedPercent = used.GetDouble(), ResetsAt = resets };
    }
}
