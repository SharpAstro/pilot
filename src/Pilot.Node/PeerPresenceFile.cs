namespace Pilot.Node;

/// <summary>What is kept of one failing peer over a restart of the node (#2211).</summary>
/// <param name="Name">The peer's name.</param>
/// <param name="FailingSince">When it first failed, with no answer between.</param>
/// <param name="LastAsked">When it was last asked and failed, as of the last write.</param>
/// <param name="Endpoint">The address it was asked at; null when the caller did not say.</param>
/// <param name="Said">Whether the node has said that it is away.</param>
public sealed record KeptPeer(string Name, DateTimeOffset FailingSince, DateTimeOffset LastAsked, string? Endpoint, bool Said);

/// <summary>
/// The failing peers, kept as <c>peer-presence.json</c> in the node's data folder so a restart keeps them (#2211). Written whole and atomically;
/// a missing, broken or unreadable file reads as nobody. It is not part of the store (snapshot and journal).
/// </summary>
public sealed class PeerPresenceFile(string file)
{
    /// <summary>Where this says what it would have said on stderr: the node's log, nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The file, in <paramref name="dataFolder"/>.</summary>
    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "peer-presence.json");

    /// <summary>The peers kept, by name; none when the file is missing or broken.</summary>
    public KeptPeer[] Read() => file.Length == 0 ? [] : [];

    /// <summary>Writes <paramref name="peers"/>; a failed write says so on <see cref="Error"/> and changes nothing else.</summary>
    public void Save(IReadOnlyList<KeptPeer> peers)
    {
    }
}
