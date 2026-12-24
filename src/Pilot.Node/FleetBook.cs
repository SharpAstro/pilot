using System.Collections.Immutable;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// Who is in this node's fleet and who was taken out of it, by their keys, kept as <c>fleet.json</c> in its data folder (<see cref="NodeLan"/>'s fleet part says what it is for).
/// Of two words on one machine the later counts, and of two of the same time the one that takes it out. So the machines of a fleet all come to the same book, in whatever order
/// they tell each other.
/// </summary>
internal sealed class FleetBook(string file, ILogger? logger = null)
{
    private readonly Lock _gate = new();
    private ImmutableDictionary<string, FleetMember>? _all;
    private bool _unsaved;

    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "fleet.json");

    /// <summary>Everyone it knows. A file that cannot be opened throws until it can be, so that what is in it is never written over unread.</summary>
    public IEnumerable<FleetMember> All => Loaded().Values;

    /// <summary>The machines that are in the fleet, this one with them.</summary>
    public IEnumerable<FleetMember> In => All.Where(m => m.Out != true);

    public FleetMember? Of(string key) => Loaded().GetValueOrDefault(key);

    public bool IsIn(string key) => Of(key) is { Out: not true };

    /// <summary>Whether <paramref name="told"/> says more than the book does.</summary>
    public bool IsNews(FleetMember told) => Of(told.Key) is not { } known || told.At > known.At || told.At == known.At && told.Out == true && known.Out != true;

    public void Keep(FleetMember member) => Set(Loaded().SetItem(member.Key, member));

    /// <summary>Forgets everyone but <paramref name="own"/>, this machine.</summary>
    public void LeaveOnly(FleetMember own) => Set(ImmutableDictionary.Create<string, FleetMember>(StringComparer.Ordinal).Add(own.Key, own));

    private void Set(ImmutableDictionary<string, FleetMember> all)
    {
        lock (_gate)
        {
            _all = all;
            _unsaved = true;
        }
        Save();
    }

    /// <summary>Writes what the file does not have yet: a write that failed is made up for by the next.</summary>
    public void Save()
    {
        lock (_gate)
        {
            if (!_unsaved || _all is not { } all)
            {
                return;
            }
            try
            {
                Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(file)));
                var temp = file + ".tmp";
                var word = new FleetWord { Members = [.. all.Values.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Key, StringComparer.Ordinal)] };
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(word, PilotJsonContext.Default.FleetWord));
                AtomicFile.Replace(temp, file);
                _unsaved = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning(ex, "fleet: {File} could not be written; that is tried again", file);
            }
        }
    }

    private ImmutableDictionary<string, FleetMember> Loaded()
    {
        lock (_gate)
        {
            return _all ??= Read();
        }
    }

    private ImmutableDictionary<string, FleetMember> Read()
    {
        var all = ImmutableDictionary.CreateBuilder<string, FleetMember>(StringComparer.Ordinal);
        if (File.Exists(file))
        {
            try
            {
                foreach (var member in JsonSerializer.Deserialize(File.ReadAllBytes(file), PilotJsonContext.Default.FleetWord)?.Members ?? [])
                {
                    all[member.Key] = member;
                }
            }
            catch (JsonException ex)
            {
                // The other machines have the same book, and tell it again.
                logger?.LogWarning(ex, "fleet: {File} is damaged and counts as empty", file);
            }
        }
        return all.ToImmutable();
    }
}
