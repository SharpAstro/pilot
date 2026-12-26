using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// Keeps who is in this node's fleet (<see cref="FleetRoll"/>) as <c>fleet.json</c> in its data folder. NodeLan's fleet part says what it is for.
/// </summary>
internal sealed class FleetBook(string file, ILogger? logger = null)
{
    private readonly Lock _gate = new();
    private Kept? _kept;
    private bool _unsaved;

    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "fleet.json");

    /// <param name="Ending">The machines that are in the fleet no more, and whose grant and pairing were not both ended yet.</param>
    /// <param name="Before">What a pilot from before <see cref="NodeWire.FleetByPairings"/> left there, which has to be taken over (<see cref="TakeOver"/>); empty when the file was damaged or never written. Null once that is done.</param>
    private sealed record Kept(FleetRoll Roll, ImmutableHashSet<string> Ending, FleetMemberBefore[]? Before);

    /// <summary>A file that cannot be opened throws until it can be, so that what is in it is never written over unread.</summary>
    public FleetRoll Roll => Loaded().Roll;

    /// <summary>The machines whose grant and pairing here have to end still: they are in the fleet no more. Kept, so that a node that stops in between does it when it is back.</summary>
    public ImmutableHashSet<string> Ending => Loaded().Ending;

    /// <summary>Whether nothing in this form is here yet, so that <see cref="TakeOver"/> has to come before all else.</summary>
    public bool IsNew => Loaded().Before is not null;

    public void Keep(FleetRoll roll, IEnumerable<string>? ending = null)
    {
        var kept = Loaded();
        Set(kept with { Roll = roll, Ending = ending is null ? kept.Ending : kept.Ending.Union(ending), Before = null });
    }

    /// <summary>What the machine <paramref name="key"/> had here has ended, or it is to keep it.</summary>
    public void Ended(string key)
    {
        if (Loaded() is var kept && kept.Ending.Contains(key))
        {
            Set(kept with { Ending = kept.Ending.Remove(key) });
        }
    }

    /// <summary>
    /// Makes the first roll of what was here before: each machine that was in the fleet becomes one that <paramref name="own"/>, this machine, was paired with, at the time it was, and so does each of <paramref name="paired"/>.
    /// Those that were taken out are so still, and a pairing from before that does not count.
    /// </summary>
    /// <param name="paired">The machines that are paired with this one both ways, as its grants and what it holds say, and since when.</param>
    /// <param name="now">What is dated later than that is dated back to it.</param>
    public void TakeOver(string own, string machine, IEnumerable<(FleetMachine Machine, DateTimeOffset At)> paired, DateTimeOffset now)
    {
        if (Loaded().Before is not { } before)
        {
            return;
        }
        var roll = FleetRoll.Empty;
        foreach (var gone in before.Where(m => m.Out == true && m.Key != own))
        {
            var at = gone.At > now ? now : gone.At;
            // The same id on each machine that kept the same removal.
            roll = roll with { Out = roll.Out.SetItem(gone.Key, new FleetOut { Key = gone.Key, Name = gone.Name, At = at, By = gone.By, Ids = [$"{at.UtcTicks:x16}"], Since = at }) };
        }
        var known = before.Where(m => m.Out != true).Select(m => (new FleetMachine { Key = m.Key, Name = m.Name, Host = m.Host, Address = m.Address ?? "" }, m.At));
        foreach (var (other, since) in known.Concat(paired))
        {
            var at = since > now ? now : since;
            if (other.Key != own && !roll.Pairings.ContainsKey((own, other.Key)) && !(roll.Out.GetValueOrDefault(other.Key)?.At >= at))
            {
                roll = roll.Pair(own, other, at);
            }
        }
        logger?.LogInformation("fleet: {File} is kept in a new form; {Machine} is paired with {Count} of it", file, machine, roll.Pairings.Count);
        Keep(roll);
    }

    /// <summary>A person has dismissed the card of who has not heard of these removals (<see cref="FleetOut.Own"/>). Kept here, as a card that is closed does not stay for good.</summary>
    public void Dismissed(IReadOnlySet<string> removals)
    {
        lock (_gate)
        {
            var kept = Loaded();
            FleetOut[] now = [.. kept.Roll.Out.Values.Where(o => !o.IsDismissed && removals.Contains(o.Own)).Select(o => o with { IsDismissed = true })];
            if (now is [])
            {
                return;
            }
            _kept = kept with { Roll = kept.Roll with { Out = kept.Roll.Out.SetItems(now.Select(o => KeyValuePair.Create(o.Key, o))) } };
            _unsaved = true;
        }
        Save();
    }

    private void Set(Kept kept)
    {
        lock (_gate)
        {
            _kept = kept;
            _unsaved = true;
        }
        Save();
    }

    /// <summary>Writes what the file does not have yet: a write that failed is made up for by the next.</summary>
    public void Save()
    {
        lock (_gate)
        {
            if (!_unsaved || _kept is not { } kept)
            {
                return;
            }
            try
            {
                Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(file)));
                var temp = file + ".tmp";
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new FleetFile
                {
                    Machines = [.. kept.Roll.Machines.Values.Where(m => kept.Roll.Knows(m.Key)).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Key, StringComparer.Ordinal)],
                    Pairings = [.. kept.Roll.Pairings.OrderBy(p => p.Value.At).Select(p => new FleetPair { By = p.Key.By, Key = p.Key.Key, At = p.Value.At, Knew = [.. p.Value.Knew], Stands = [.. p.Value.Stands] })],
                    TakenOut = [.. kept.Roll.Out.Values.OrderBy(o => o.At)],
                    Ending = [.. kept.Ending.Order(StringComparer.Ordinal)],
                }, FleetJsonContext.Default.FleetFile));
                AtomicFile.Replace(temp, file);
                _unsaved = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning(ex, "fleet: {File} could not be written; that is tried again", file);
            }
        }
    }

    private Kept Loaded()
    {
        lock (_gate)
        {
            return _kept ??= Read();
        }
    }

    private Kept Read()
    {
        var none = new Kept(FleetRoll.Empty, [], []);
        if (!File.Exists(file))
        {
            return none;
        }
        try
        {
            var bytes = File.ReadAllBytes(file);
            using var json = JsonDocument.Parse(bytes);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("members", out _))
            {
                var before = JsonSerializer.Deserialize(bytes, FleetJsonContext.Default.FleetFileBefore)?.Members ?? [];
                return none with { Before = [.. before.Where(m => LanPeerKey.TryParse(m.Key, out _))] };
            }
            if (JsonSerializer.Deserialize(bytes, FleetJsonContext.Default.FleetFile) is { } kept)
            {
                return new Kept(new FleetRoll
                {
                    Machines = FleetRoll.Empty.Machines.SetItems(kept.Machines.Select(m => KeyValuePair.Create(m.Key, m))),
                    Pairings = FleetRoll.Empty.Pairings.SetItems(kept.Pairings.Select(p => KeyValuePair.Create((p.By, p.Key), new FleetPaired { At = p.At, Knew = [.. p.Knew], Stands = [.. p.Stands] }))),
                    Out = FleetRoll.Empty.Out.SetItems(kept.TakenOut.Select(o => KeyValuePair.Create(o.Key, o))),
                }, [.. kept.Ending ?? []], null);
            }
        }
        catch (JsonException ex)
        {
            // What it holds for the others and grants them says who is paired with it, as it does where there is no file.
            logger?.LogWarning(ex, "fleet: {File} is damaged and counts as empty", file);
        }
        return none;
    }
}

/// <summary><c>fleet.json</c>.</summary>
internal sealed record FleetFile
{
    public required FleetMachine[] Machines { get; init; }

    public required FleetPair[] Pairings { get; init; }

    public required FleetOut[] TakenOut { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Ending { get; init; }
}

/// <summary>That the machine <see cref="By"/> says it was paired with <see cref="Key"/>, both ways.</summary>
internal sealed record FleetPair
{
    public required string By { get; init; }

    public required string Key { get; init; }

    public required DateTimeOffset At { get; init; }

    /// <summary><see cref="FleetPairing.Knew"/>.</summary>
    public string[] Knew { get; init => field = value ?? []; } = [];

    /// <summary><see cref="FleetPairing.Stands"/>.</summary>
    public string[] Stands { get; init => field = value ?? []; } = [];
}

/// <summary><c>fleet.json</c> as pilots wrote it before <see cref="NodeWire.FleetByPairings"/>: who was in the fleet and who was taken out, whoever had said so.</summary>
internal sealed record FleetFileBefore
{
    public FleetMemberBefore[] Members { get; init => field = value ?? []; } = [];
}

internal sealed record FleetMemberBefore
{
    public string Key { get; init => field = value ?? ""; } = "";

    public string Name { get; init => field = value ?? ""; } = "";

    public string? Host { get; init; }

    public string? Address { get; init; }

    public DateTimeOffset At { get; init; }

    public string By { get; init => field = value ?? ""; } = "";

    public bool? Out { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(FleetFile))]
[JsonSerializable(typeof(FleetFileBefore))]
internal sealed partial class FleetJsonContext : JsonSerializerContext;
