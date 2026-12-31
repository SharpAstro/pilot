using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Node.Remote;

/// <summary>What is kept of a paired device: whether the person switched it off for remote connections, and when it last had one.</summary>
internal sealed record KeptDevice
{
    public bool Off { get; init; }

    public DateTimeOffset? Connected { get; init; }

    public DateTimeOffset? Ended { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(ImmutableDictionary<string, KeptDevice>))]
internal sealed partial class RemoteJsonContext : JsonSerializerContext;

/// <summary>
/// Which of the paired devices may connect remotely, and when each last did (<c>remote-devices.json</c> under the data folder). A paired device may, unless the person switched it off: they allowed remote
/// connections, and paired it in person. A file that cannot be read allows nobody.
/// </summary>
internal sealed class RemoteDevices(string dataFolder)
{
    private readonly Lock _gate = new();
    private ImmutableDictionary<string, KeptDevice>? _kept;

    private string File { get; } = Path.Combine(dataFolder, "remote-devices.json");

    /// <summary>What is kept of <paramref name="device"/>.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public KeptDevice Of(LanPeerKey device)
    {
        lock (_gate)
        {
            return Read().GetValueOrDefault(device.ToString()) ?? new KeptDevice();
        }
    }

    /// <summary>Keeps something else of it.</summary>
    /// <exception cref="IOException">The file cannot be read, or written.</exception>
    public void Change(LanPeerKey device, Func<KeptDevice, KeptDevice> change)
    {
        lock (_gate)
        {
            var kept = Read();
            var changed = kept.SetItem(device.ToString(), change(kept.GetValueOrDefault(device.ToString()) ?? new KeptDevice()));
            try
            {
                Directory.CreateDirectory(dataFolder);
                System.IO.File.WriteAllBytes(File + ".tmp", JsonSerializer.SerializeToUtf8Bytes(changed, RemoteJsonContext.Default.ImmutableDictionaryStringKeptDevice));
                AtomicFile.Replace(File + ".tmp", File);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new IOException($"{File} could not be written: {ex.Message}", ex);
            }
            _kept = changed;
        }
    }

    /// <summary>The devices that were connected when pilot last ended without a word: it crashed, or the computer went off.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public LanPeerKey[] LeftOpen()
    {
        lock (_gate)
        {
            return [.. Read().Where(d => d.Value is { Connected: not null, Ended: null }).Select(d => LanPeerKey.TryParse(d.Key, out var device) ? device : null).OfType<LanPeerKey>()];
        }
    }

    private ImmutableDictionary<string, KeptDevice> Read()
    {
        if (_kept is { } kept)
        {
            return kept;
        }
        try
        {
            return _kept = !System.IO.File.Exists(File) ? ImmutableDictionary<string, KeptDevice>.Empty
                : JsonSerializer.Deserialize(System.IO.File.ReadAllBytes(File), RemoteJsonContext.Default.ImmutableDictionaryStringKeptDevice) ?? throw new JsonException("it is empty");
        }
        catch (Exception ex) when (ex is JsonException or UnauthorizedAccessException or IOException)
        {
            throw new IOException($"{File} cannot be read: {ex.Message}", ex);
        }
    }
}
