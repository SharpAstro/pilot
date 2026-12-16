namespace Pilot.Ui;

/// <summary>
/// The Settings pane's one view of <c>buddy-settings.json</c>: what the file says now, as one immutable record swapped whole (the render thread reads it,
/// a change lands from the watcher's timer thread, neither waits). A change is written through <see cref="BuddySettings.Save"/> and the answer is read
/// back from the file, so the pane shows the file's state and not the click. The cat's right-click card writes the same file; the shared
/// <see cref="BuddySettingsWatcher"/> brings that in with no polling. Disposed with the page's owner.
/// </summary>
public sealed class BuddySettingsSource : IDisposable
{
    private readonly string _path;
    private readonly BuddySettingsWatcher _watcher;
    private BuddySettings _current;

    /// <summary>Reads <paramref name="path"/> (default: <see cref="BuddySettings.DefaultPath"/>) and watches it.</summary>
    public BuddySettingsSource(string? path = null, TimeProvider? time = null, TimeZoneInfo? zone = null, TimeSpan? debounce = null)
    {
        _path = Path.GetFullPath(path ?? BuddySettings.DefaultPath);
        Time = time ?? TimeProvider.System;
        Zone = zone ?? TimeZoneInfo.Local;
        _current = BuddySettings.Load(_path);
        _watcher = new BuddySettingsWatcher(_path, changed =>
        {
            Volatile.Write(ref _current, changed);
            Changed?.Invoke();
        }, debounce, time);
    }

    /// <summary>The clock a snooze is counted from.</summary>
    public TimeProvider Time { get; }

    /// <summary>The zone "Until tomorrow" ends midnight in.</summary>
    public TimeZoneInfo Zone { get; }

    /// <summary>What the file says now.</summary>
    public BuddySettings Current => Volatile.Read(ref _current);

    /// <summary>Called when the file changed under the page (from a timer thread): the host redraws.</summary>
    public Action? Changed { get; set; }

    /// <summary>The rename of a save and the clock and waits of its retries: a test's seams (passed to <see cref="BuddySettings.TrySave"/>), null in the app. Not <see cref="Time"/>, which a test fixes for the snooze.</summary>
    public Action<string, string>? SaveRename { get; init; }

    /// <summary>See <see cref="SaveRename"/>.</summary>
    public TimeProvider? SaveClock { get; init; }

    /// <summary>Applies <paramref name="change"/> to what the file says, saves it and shows what the file then holds. False when it could not be written.</summary>
    public bool Update(Func<BuddySettings, BuddySettings> change) => TryUpdate(change).Saved;

    /// <summary><see cref="Update"/> with the reason when the file could not be written. A save may wait up to <see cref="Pilot.Contracts.AtomicFile.Deadline"/> for a held file: call it off the render thread.</summary>
    public BuddySaveResult TryUpdate(Func<BuddySettings, BuddySettings> change)
    {
        var next = change(BuddySettings.Load(_path));
        var result = next.TrySave(_path, SaveRename, time: SaveClock);
        if (!result.Saved)
        {
            return result;
        }
        _watcher.Remember(next);
        Volatile.Write(ref _current, BuddySettings.Load(_path));
        Changed?.Invoke();
        return result;
    }

    /// <inheritdoc />
    public void Dispose() => _watcher.Dispose();
}
