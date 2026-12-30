using System.Text.Json;
using System.Text.Json.Serialization;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// What the buddy is set to (DSN-2 v5 settings card), kept in <c>buddy-settings.json</c> beside the GUI's <c>gui-settings.json</c>. Every member is nullable
/// and the accessors below give the default, so a file written by another build, or a hand-edited one, reads (the repo's stored-records rule).
/// </summary>
public sealed record BuddySettings
{
    /// <summary>The "Sit in corner" choices.</summary>
    public static readonly IReadOnlyList<string> CornerChoices = ["Bottom right", "Bottom left", "Top right"];

    /// <summary>The "Placement" choices: the cat snaps to a corner when dropped, or stays where it is dropped.</summary>
    public static readonly IReadOnlyList<string> PlacementChoices = ["Corner", "Free"];

    /// <summary>The "Size" choices.</summary>
    public static readonly IReadOnlyList<string> SizeChoices = ["Small", "Medium", "Large"];

    /// <summary>The cat's scale per <see cref="SizeChoices"/>, against the first cat (1.0): Medium is about two thirds of it, Small and Large either side.</summary>
    public static readonly IReadOnlyList<float> SizeScales = [0.5f, 0.67f, 0.85f];

    /// <summary>The "Snooze" choices.</summary>
    public static readonly IReadOnlyList<string> SnoozeChoices = ["Off", "1 hour", "Until tomorrow"];

    /// <summary>Whether there is a cat on this desktop at all; null is on. Off, a running one leaves, one that is started (as at logon) ends at once, and of the Settings page's section only this switch is left.</summary>
    public bool? On { get; init; }

    /// <summary>A session asks me something wakes the cat; null is on.</summary>
    public bool? WakeAsk { get; init; }

    /// <summary>A PR merged or a flight landed wakes the cat; null is on.</summary>
    public bool? WakeMerged { get; init; }

    /// <summary>CI failed or a session got stuck wakes the cat; null is on.</summary>
    public bool? WakeFailed { get; init; }

    /// <summary>Index into <see cref="CornerChoices"/>; null is the bottom right.</summary>
    public int? Corner { get; init; }

    /// <summary>Clicks pass through to the window below while the cat sleeps; null is off, so the shape alone limits clicks and a sleeping cat can be hovered and clicked.</summary>
    public bool? ClickThrough { get; init; }

    /// <summary>Index into <see cref="SnoozeChoices"/>; null is off. The choice is what the card shows; <see cref="SnoozedUntil"/> is what holds.</summary>
    public int? Snooze { get; init; }

    /// <summary>The name of the monitor the cat sits on (SDL's display name), so a drag to another monitor is where it returns; null is the primary one.</summary>
    public string? Monitor { get; init; }

    /// <summary>Index into <see cref="PlacementChoices"/>; null is Corner.</summary>
    public int? Placement { get; init; }

    /// <summary>Index into <see cref="SizeChoices"/>; null is Medium.</summary>
    public int? Size { get; init; }

    /// <summary>Where the cat was dropped in Free placement, per monitor name (SDL's display name); null is none yet.</summary>
    public Dictionary<string, FreePosition>? FreePositions { get; init; }

    /// <summary>The moment the snooze ends; null or past is awake.</summary>
    public DateTimeOffset? SnoozedUntil { get; init; }

    /// <summary>How many minutes of quiet sleep before the cat goes away and leaves a badge at the edge (0 is never); null is <see cref="DefaultLongSleepMinutes"/>.</summary>
    public int? LongSleepMinutes { get; init; }

    /// <summary>
    /// How many minutes without mouse or keyboard before the person counts as away (the screen locked always does); 0 is never, only a lock; null is
    /// <see cref="DefaultAwayAfterMinutes"/>. While away the cat holds its notices and shows one digest on return (#1846).
    /// </summary>
    public int? AwayAfterMinutes { get; init; }

    /// <summary>Whether the cat shows inside a remote desktop session; null is off (it stays hidden there and the node's toasts carry on).</summary>
    public bool? ShowInRemoteSessions { get; init; }

    /// <summary>The "Wake hotkey" choices (Windows only): the last one switches the key off.</summary>
    public static readonly IReadOnlyList<string> HotkeyChoices = ["Win+'", "Win+Shift+'", "Off"];

    /// <summary>Index into <see cref="HotkeyChoices"/>; null is Win+'. Nullable so a file written before it existed reads the default.</summary>
    public int? Hotkey { get; init; }

    /// <summary>See <see cref="Hotkey"/>.</summary>
    [JsonIgnore] public int HotkeyIndex => Math.Clamp(Hotkey ?? 0, 0, HotkeyChoices.Count - 1);

    /// <summary>The words of the chosen hotkey.</summary>
    [JsonIgnore] public string HotkeyLabel => HotkeyChoices[HotkeyIndex];

    /// <summary>The Win32 modifiers and virtual key of the chosen hotkey (MOD_NOREPEAT always added), or null when it is off.</summary>
    [JsonIgnore] public (uint Modifiers, uint VirtualKey)? HotkeyBinding => HotkeyBindingOf(HotkeyIndex);

    /// <summary>The Win32 binding of the choice <paramref name="index"/> of <see cref="HotkeyChoices"/>: MOD_WIN (0x8), MOD_SHIFT (0x4), MOD_NOREPEAT (0x4000) and VK_OEM_7 (0xDE, the apostrophe key); null for Off.</summary>
    public static (uint Modifiers, uint VirtualKey)? HotkeyBindingOf(int index) => index switch
    {
        0 => (0x8u | 0x4000u, 0xDEu),
        1 => (0x8u | 0x4u | 0x4000u, 0xDEu),
        _ => null,
    };

    /// <summary>The Click-through description, shared by the Settings row and the cat's own card: names the hotkey as the way back to a click-through cat, or says there is none (off, or not Windows).</summary>
    [JsonIgnore] public string ClickThroughHint => ClickThroughHintFor(OperatingSystem.IsWindows());

    /// <summary><see cref="ClickThroughHint"/> for a platform that does or does not have the global hotkey.</summary>
    public string ClickThroughHintFor(bool hotkeySupported) => !hotkeySupported
        ? "clicks pass through to the window below while the cat sleeps; there is no wake hotkey here, so a click on the cat is the way back"
        : HotkeyBinding is null
            ? "clicks pass through to the window below while the cat sleeps; the wake hotkey is off, so nothing wakes it from the keyboard"
            : $"clicks pass through to the window below while the cat sleeps; {HotkeyLabel} wakes it and opens its chat";

    /// <summary>The short form of <see cref="ClickThroughHint"/> for the cat's own card, which is narrow: the way back, or that there is none.</summary>
    [JsonIgnore] public string ClickThroughCardHint => ClickThroughCardHintFor(OperatingSystem.IsWindows());

    /// <summary><see cref="ClickThroughCardHint"/> for a platform that does or does not have the global hotkey.</summary>
    public string ClickThroughCardHintFor(bool hotkeySupported) =>
        !hotkeySupported ? "no wake hotkey on this platform" : HotkeyBinding is null ? "the wake hotkey is off" : $"{HotkeyLabel} wakes the cat";

    /// <summary>The default long sleep, in minutes.</summary>
    public const int DefaultLongSleepMinutes = 30;

    /// <summary>The "Go away after" choices, in minutes (0 is never): the first is the label's own words in <see cref="LongSleepLabels"/>.</summary>
    public static readonly IReadOnlyList<int> LongSleepChoices = [15, 30, 60, 120, 0];

    /// <summary>The words for <see cref="LongSleepChoices"/>.</summary>
    public static readonly IReadOnlyList<string> LongSleepLabels = ["15 min", "30 min", "1 hour", "2 hours", "Never"];

    /// <summary>See <see cref="LongSleepMinutes"/>.</summary>
    [JsonIgnore] public int LongSleepMinutesOrDefault => Math.Max(0, LongSleepMinutes ?? DefaultLongSleepMinutes);

    /// <summary>The long sleep as a span, or null for never.</summary>
    [JsonIgnore] public TimeSpan? LongSleep => LongSleepMinutesOrDefault is > 0 and var m ? TimeSpan.FromMinutes(m) : null;

    /// <summary>The index into <see cref="LongSleepChoices"/> of the chosen minutes, or the nearest choice at or below it.</summary>
    [JsonIgnore] public int LongSleepIndex
    {
        get
        {
            var minutes = LongSleepMinutesOrDefault;
            var best = 0;
            for (var i = 0; i < LongSleepChoices.Count; i++)
            {
                if (LongSleepChoices[i] == minutes)
                {
                    return i;
                }
                if (LongSleepChoices[i] > 0 && LongSleepChoices[i] <= minutes && (LongSleepChoices[best] == 0 || LongSleepChoices[i] > LongSleepChoices[best]))
                {
                    best = i;
                }
            }
            return best;
        }
    }

    /// <summary>The index into <see cref="AwayAfterChoices"/> of the chosen minutes; an unlisted value shows the default's choice.</summary>
    [JsonIgnore] public int AwayAfterIndex
    {
        get
        {
            var i = AwayAfterChoices.ToList().IndexOf(AwayAfterMinutesOrDefault);
            return i >= 0 ? i : AwayAfterChoices.ToList().IndexOf(DefaultAwayAfterMinutes);
        }
    }

    /// <summary>The default away time, in minutes.</summary>
    public const int DefaultAwayAfterMinutes = 5;

    /// <summary>The "Away after" choices, in minutes (0 is only a lock).</summary>
    public static readonly IReadOnlyList<int> AwayAfterChoices = [1, 5, 10, 15, 30, 0];

    /// <summary>The words for <see cref="AwayAfterChoices"/>.</summary>
    public static readonly IReadOnlyList<string> AwayAfterLabels = ["1 min", "5 min", "10 min", "15 min", "30 min", "Only when locked"];

    /// <summary>See <see cref="AwayAfterMinutes"/>.</summary>
    [JsonIgnore] public int AwayAfterMinutesOrDefault => Math.Max(0, AwayAfterMinutes ?? DefaultAwayAfterMinutes);

    /// <summary>The away time as a span, or null when only a lock counts.</summary>
    [JsonIgnore] public TimeSpan? AwayAfter => AwayAfterMinutesOrDefault is > 0 and var m ? TimeSpan.FromMinutes(m) : null;

    /// <summary>See <see cref="ShowInRemoteSessions"/>.</summary>
    [JsonIgnore] public bool ShowsInRemoteSessions => ShowInRemoteSessions ?? false;

    /// <summary>See <see cref="On"/>.</summary>
    [JsonIgnore] public bool IsOn => On ?? true;

    /// <summary>See <see cref="WakeAsk"/>.</summary>
    [JsonIgnore] public bool WakesForAsk => WakeAsk ?? true;

    /// <summary>See <see cref="WakeMerged"/>.</summary>
    [JsonIgnore] public bool WakesForMerged => WakeMerged ?? true;

    /// <summary>See <see cref="WakeFailed"/>.</summary>
    [JsonIgnore] public bool WakesForFailed => WakeFailed ?? true;

    /// <summary>See <see cref="Corner"/>.</summary>
    [JsonIgnore] public int CornerIndex => Math.Clamp(Corner ?? 0, 0, CornerChoices.Count - 1);

    /// <summary>See <see cref="Placement"/>.</summary>
    [JsonIgnore] public int PlacementIndex => Math.Clamp(Placement ?? 0, 0, PlacementChoices.Count - 1);

    /// <summary>Whether the cat stays where it is dropped (Free) instead of snapping to a corner.</summary>
    [JsonIgnore] public bool IsFree => PlacementIndex == 1;

    /// <summary>See <see cref="Size"/>.</summary>
    [JsonIgnore] public int SizeIndex => Math.Clamp(Size ?? 1, 0, SizeChoices.Count - 1);

    /// <summary>The cat's scale at the chosen size.</summary>
    [JsonIgnore] public float SizeScale => SizeScales[SizeIndex];

    /// <summary>The corner the scene draws the cat in for Corner placement: the chosen one. In Free the host works it out from where the cat sits (BuddyPlacement.FreeCorner), so the bubble and cards open towards the room there; this is then only the start.</summary>
    [JsonIgnore] public int SceneCorner => IsFree ? 0 : CornerIndex;

    /// <summary>The stored free position for the monitor <paramref name="name"/>, or null when none (or an incomplete one).</summary>
    public (double X, double Y)? FreeAt(string name) =>
        FreePositions is { } map && map.TryGetValue(name, out var p) && p.X is { } x && p.Y is { } y ? (x, y) : null;

    /// <summary>The settings with the free position of monitor <paramref name="name"/> set; the other monitors keep theirs.</summary>
    public BuddySettings WithFreeAt(string name, double x, double y) =>
        this with { FreePositions = new Dictionary<string, FreePosition>(FreePositions ?? []) { [name] = new FreePosition { X = x, Y = y } } };

    /// <summary>See <see cref="ClickThrough"/>.</summary>
    [JsonIgnore] public bool ClicksPassThrough => ClickThrough ?? false;

    /// <summary>See <see cref="Snooze"/>.</summary>
    [JsonIgnore] public int SnoozeIndex => Math.Clamp(Snooze ?? 0, 0, SnoozeChoices.Count - 1);

    /// <summary>Whether the cat is snoozed at <paramref name="now"/>: nothing wakes it.</summary>
    public bool IsSnoozed(DateTimeOffset now) => SnoozedUntil is { } until && now < until;

    /// <summary>Chooses a snooze: "1 hour" ends an hour from <paramref name="now"/>, "Until tomorrow" at the next midnight of <paramref name="zone"/>.</summary>
    public BuddySettings WithSnooze(int index, DateTimeOffset now, TimeZoneInfo zone)
    {
        index = Math.Clamp(index, 0, SnoozeChoices.Count - 1);
        DateTimeOffset? until = index switch
        {
            1 => now.AddHours(1),
            2 => TomorrowMidnight(now, zone),
            _ => null,
        };
        return this with { Snooze = index, SnoozedUntil = until };
    }

    private static DateTimeOffset TomorrowMidnight(DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var midnight = new DateTime(local.Year, local.Month, local.Day, 0, 0, 0, DateTimeKind.Unspecified).AddDays(1);
        return new DateTimeOffset(midnight, zone.GetUtcOffset(midnight));
    }

    /// <summary>The file beside the GUI's settings.</summary>
    public static string DefaultPath => Path.Combine(NodeSocket.DefaultDataFolder, "buddy-settings.json");

    /// <summary>Reads the file; a missing or unreadable one gives the defaults (a damaged file must not stop the cat).</summary>
    public static BuddySettings Load(string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), BuddyJson.Default.BuddySettings) ?? new BuddySettings() : new BuddySettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new BuddySettings();
        }
    }

    /// <summary>Writes the file, through a temporary one so a crash never leaves half of it. False when it could not be written. <paramref name="move"/> is the rename and <paramref name="time"/> the clock and wait of its retries (a test's seams, passed to <see cref="AtomicFile.Replace"/>).</summary>
    public bool Save(string? path = null, Action<string, string>? move = null, TimeSpan? deadline = null, TimeProvider? time = null) =>
        TrySave(path, move, deadline, time).Saved;

    /// <summary><see cref="Save"/> with the reason it could not write, in plain words, for the Settings pane to show beside the cat's controls (#1788).</summary>
    public BuddySaveResult TrySave(string? path = null, Action<string, string>? move = null, TimeSpan? deadline = null, TimeProvider? time = null)
    {
        path ??= DefaultPath;
        var file = Path.GetFileName(path);
        var temporary = path + ".tmp";
        try
        {
            Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(path)));
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, BuddyJson.Default.BuddySettings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BuddySaveResult(false, BuddySaveResult.WhyWriting(ex, file));
        }
        try
        {
            AtomicFile.Replace(temporary, path, move, deadline, time);
            return new BuddySaveResult(true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BuddySaveResult(false, BuddySaveResult.WhyReplacing(ex, file));
        }
    }
}

/// <summary>Whether <see cref="BuddySettings.Save"/> wrote the file and, when it did not, why in plain words (the file named, what to do).</summary>
public readonly record struct BuddySaveResult(bool Saved, string? Why)
{
    // Windows' ERROR_HANDLE_DISK_FULL and ERROR_DISK_FULL, and ENOSPC on Unix: a full disk, however the runtime words it.
    private static bool DiskFull(Exception ex) => (ex.HResult & 0xFFFF) is 0x27 or 0x70 || ex.HResult == 28;

    /// <summary>Why the temporary file could not be written beside the settings file.</summary>
    internal static string WhyWriting(Exception ex, string file) => ex switch
    {
        _ when DiskFull(ex) => $"the disk is full, so {file} could not be written. Free some space and try again.",
        UnauthorizedAccessException => $"the folder of {file} is read-only or not yours to write. Try again after fixing its permissions.",
        _ => $"{file} could not be written ({ex.Message.ReplaceLineEndings(" ").Trim()}). Try again.",
    };

    /// <summary>Why the new file could not take the old one's place, after the retries of <see cref="AtomicFile.Replace"/> ran out.</summary>
    internal static string WhyReplacing(Exception ex, string file) =>
        DiskFull(ex) ? $"the disk is full, so {file} could not be written. Free some space and try again." : $"{file} is held by another program. Try again.";
}

/// <summary>How the cat's wake hotkey stands, written by the cat beside <c>buddy-settings.json</c> as <c>buddy-hotkey.json</c> for the GUI's Settings row to read. Members nullable (stored-records rule).</summary>
public sealed record BuddyHotkeyStatus
{
    /// <summary>The states <see cref="State"/> takes.</summary>
    public const string Registered = "registered", Taken = "taken", Off = "off", Unsupported = "unsupported";

    /// <summary>One of <see cref="Registered"/>, <see cref="Taken"/> (another program holds the key), <see cref="Off"/> (chosen off) or <see cref="Unsupported"/> (not Windows).</summary>
    public string? State { get; init; }

    /// <summary>The words of the key the state is about (an entry of <see cref="BuddySettings.HotkeyChoices"/>).</summary>
    public string? Key { get; init; }

    /// <summary>The file beside the buddy's settings.</summary>
    public static string DefaultPath => Path.Combine(NodeSocket.DefaultDataFolder, "buddy-hotkey.json");

    /// <summary>Reads the file; a missing or unreadable one gives null (the cat has not said).</summary>
    public static BuddyHotkeyStatus? Load(string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), BuddyJson.Default.BuddyHotkeyStatus) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes the file through a temporary one, as <see cref="BuddySettings.Save"/> does. False when it could not be written. <paramref name="move"/> is the rename and <paramref name="time"/> the clock and wait of its retries (a test's seams, passed to <see cref="AtomicFile.Replace"/>).</summary>
    public bool Save(string? path = null, Action<string, string>? move = null, TimeSpan? deadline = null, TimeProvider? time = null)
    {
        try
        {
            path ??= DefaultPath;
            Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(path)));
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, BuddyJson.Default.BuddyHotkeyStatus));
            AtomicFile.Replace(temporary, path, move, deadline, time);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>Where the window sits on a monitor in Free placement, as fractions (0 to 1) of the distance the window can travel across the work area. Members are nullable (stored-records rule).</summary>
public sealed record FreePosition
{
    /// <summary>Across: 0 is the work area's left edge, 1 its right.</summary>
    public double? X { get; init; }

    /// <summary>Down: 0 is the work area's top edge, 1 its bottom.</summary>
    public double? Y { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BuddySettings))]
[JsonSerializable(typeof(FreePosition))]
[JsonSerializable(typeof(BuddyHotkeyStatus))]
internal sealed partial class BuddyJson : JsonSerializerContext;
