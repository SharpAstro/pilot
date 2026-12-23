using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using LAN.Lib;
using SharpAstro.AppShell;

namespace Pilot.Contracts;

/// <summary>This machine's key is there and cannot be read, or cannot be kept: said in words for the person, who has to decide.</summary>
public sealed class DeviceKeyException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// This machine's own key (<see cref="LanDeviceKey"/>), which it proves itself with to the machines it was paired with: one for a user on a machine,
/// shared by the node, the windows and the command line, and made at the first pairing.
/// <para><b>Where it is.</b> Windows' Credential Manager (<c>pilot/device-key</c>), elsewhere a file only the user can read. A data folder other than
/// the user's own (a second node's, a test's) has a key of its own, in a file in that folder.</para>
/// <para><b>It is never replaced in silence.</b> A new key is a stranger to every machine that was paired. The credential store says nothing for a key it does not
/// have and nothing for one it cannot give, so <c>device-key.json</c> beside the grants notes that there is one, with its public half: with the note and
/// without the key, the person is told and decides.</para>
/// </summary>
public sealed class DeviceKeys
{
    private const string Entry = "device-key";

    /// <summary>How long another process has to finish making the key.</summary>
    private static readonly TimeSpan MakingLimit = TimeSpan.FromSeconds(10);

    private static readonly ConcurrentDictionary<string, DeviceKeys> ByFolder = new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    private readonly Lock _gate = new();
    private readonly string _folder;
    private readonly ICredentialStore _store;
    private readonly string _where;
    private LanDeviceKey? _key;

    internal DeviceKeys(string folder, ICredentialStore store, string where)
    {
        _folder = folder;
        _store = store;
        _where = where;
    }

    /// <summary>
    /// Set by the test assemblies; null in production. Called before the user's own key is touched, it throws to refuse: a test has a folder of its own
    /// (its node's data folder, or the one <c>PILOT_CLIENT_GRANTS</c> names a file in).
    /// </summary>
    public static Action? Guard { get; set; }

    /// <summary>The key that goes with what this user holds for other nodes (<see cref="HeldGrantFile.OfUser"/>).</summary>
    public static DeviceKeys OfUser => Beside(HeldGrantFile.OfUser);

    /// <summary>The key that goes with the grants held in <paramref name="grantsFile"/>: that of its folder.</summary>
    public static DeviceKeys Beside(string grantsFile) => For(Path.GetDirectoryName(Path.GetFullPath(grantsFile)) ?? NodeSocket.DefaultDataFolder);

    /// <summary>The key that goes with the data folder <paramref name="folder"/>: the user's own for the default one.</summary>
    public static DeviceKeys For(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (ByFolder.Comparer.Equals(folder, Path.TrimEndingDirectorySeparator(Path.GetFullPath(NodeSocket.DefaultDataFolder))))
        {
            Guard?.Invoke();
            if (OperatingSystem.IsWindows())
            {
                return ByFolder.GetOrAdd(folder, InCredentialManager);
            }
        }
        return ByFolder.GetOrAdd(folder, static at => new DeviceKeys(at, new FileCredentialStore(at), Path.Combine(at, Entry + ".cred")));
    }

    [SupportedOSPlatform("windows")]
    private static DeviceKeys InCredentialManager(string folder) => new(folder, new WindowsCredentialStore("pilot"), $"Windows' Credential Manager (pilot/{Entry})");

    /// <summary>The note that there is a key: <c>{ "public": …, "madeAt": … }</c>. Nothing in it is secret.</summary>
    private string NotePath => Path.Combine(_folder, Entry + ".json");

    /// <summary>The key, or null when this machine has none yet, which means that it was never paired.</summary>
    /// <exception cref="DeviceKeyException">There is one, and it cannot be read.</exception>
    public LanDeviceKey? Read()
    {
        lock (_gate)
        {
            return _key ??= ReadStored();
        }
    }

    /// <summary>The key, made now if this machine has none: for a pairing, which is the only reason to have one.</summary>
    /// <exception cref="DeviceKeyException">There is one and it cannot be read, or a new one cannot be kept.</exception>
    public async Task<LanDeviceKey> ReadOrMakeAsync(CancellationToken cancellationToken)
    {
        if (Read() is { } there)
        {
            return there;
        }
        // Held while a key is made: two programs of this user that pair for the first time at once must not make two.
        await using var making = await LockAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            return _key ??= ReadStored() ?? Make();
        }
    }

    private LanDeviceKey? ReadStored()
    {
        string? text;
        try
        {
            text = _store.Get(Entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            throw new DeviceKeyException($"This machine's key cannot be read from {_where}: {ex.Message}", ex);
        }
        if (text is null)
        {
            return File.Exists(NotePath)
                ? throw new DeviceKeyException($"This machine's key is not in {_where} any more, or cannot be read from there. Every pairing rests on it, so it is not replaced by itself: "
                    + $"to have a new one made, delete {NotePath}, restart the node, and pair each machine again")
                : null;
        }
        if (!LanDeviceKey.TryImport(text, out var key))
        {
            throw new DeviceKeyException($"What {_where} holds as this machine's key is none that this pilot can read. Every pairing rests on it, so it is not replaced by itself: "
                + $"to have a new one made, delete that and {NotePath}, restart the node, and pair each machine again");
        }
        // A program that ended between keeping the key and noting it left no note.
        if (!File.Exists(NotePath))
        {
            Note(key);
        }
        return key;
    }

    private LanDeviceKey Make()
    {
        var key = LanDeviceKey.Create();
        try
        {
            _store.Set(Entry, key.Export());
            // Read back, as a pairing made with a key that was not kept is lost at the next start.
            if (_store.Get(Entry) is not { } kept || !LanDeviceKey.TryImport(kept, out var read) || read.Public != key.Public)
            {
                throw new DeviceKeyException($"{_where} did not keep this machine's new key, so nothing was paired");
            }
            read.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            key.Dispose();
            throw new DeviceKeyException($"This machine's new key cannot be kept in {_where}: {ex.Message}", ex);
        }
        Note(key);
        return key;
    }

    private void Note(LanDeviceKey key)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("public", key.Public.ToString());
            writer.WriteString("madeAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }
        try
        {
            File.WriteAllBytes(NotePath, stream.ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another program is writing the same note, or the folder takes none: the key is kept either way, and the next read notes it.
        }
    }

    private async Task<FileStream> LockAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, Entry + ".lock");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(MakingLimit);
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another program has it, or is just deleting it.
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(25), limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new DeviceKeyException($"This machine's key could not be made: {path} stayed locked for {MakingLimit.TotalSeconds:0} s ({ex.Message})", ex);
                }
            }
        }
    }
}
