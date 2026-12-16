namespace Pilot.Node.Flights;

/// <summary>
/// Where Claude Code keeps what it knows of a checkout: <c>&lt;config dir&gt;/projects/&lt;the checkout's path with every character that is not
/// an ASCII letter or digit turned into '-'&gt;</c>, and in it the <c>memory</c> folder and its <c>MEMORY.md</c> index. The dev sessions of
/// a repo share that store, but the watchtower runs in its own folder outside every repo, so it names the checkout's folder from here
/// (PIL1862) to read the owner's standing rules and to keep new ones. Pure: nothing here touches the disk.
/// </summary>
public static class ClaudeProjectFolders
{
    /// <summary>The name of a memory folder's index file.</summary>
    public const string MemoryIndexName = "MEMORY.md";

    /// <summary>Claude Code's config folder: <c>CLAUDE_CONFIG_DIR</c> when set, else <c>~/.claude</c>.</summary>
    public static string ConfigDir() =>
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    /// <summary>The folder name Claude Code gives a checkout: every character that is not an ASCII letter or digit becomes '-'.</summary>
    public static string NameOf(string checkout) =>
        string.Create(checkout.Length, checkout, static (span, path) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = char.IsAsciiLetterOrDigit(path[i]) ? path[i] : '-';
            }
        });

    /// <summary>The project folder of <paramref name="checkout"/> under <paramref name="configDir"/> (this machine's when null).</summary>
    public static string ProjectOf(string checkout, string? configDir = null) =>
        Path.Combine(configDir ?? ConfigDir(), "projects", NameOf(checkout));

    /// <summary>The memory folder of <paramref name="checkout"/>'s dev sessions.</summary>
    public static string MemoryOf(string checkout, string? configDir = null) =>
        Path.Combine(ProjectOf(checkout, configDir), "memory");

    /// <summary>The index of <paramref name="checkout"/>'s dev memory.</summary>
    public static string MemoryIndexOf(string checkout, string? configDir = null) =>
        Path.Combine(MemoryOf(checkout, configDir), MemoryIndexName);

    /// <summary>
    /// Whether <paramref name="path"/> (relative to <paramref name="cwd"/>) is a file or folder inside the memory folder of some repo, that is a
    /// folder <c>projects/&lt;name&gt;/memory</c> under <paramref name="configDir"/>. A <c>..</c> that climbs out is resolved first, so it
    /// is outside. Never throws: a path that cannot be read is outside.
    /// </summary>
    public static bool IsInAMemoryFolder(string path, string cwd, string? configDir = null)
    {
        try
        {
            var projects = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(configDir ?? ConfigDir(), "projects")));
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, Path.GetFullPath(cwd)));
            if (!full.StartsWith(projects + Path.DirectorySeparatorChar, StopGate.PathComparison))
            {
                return false;
            }
            // <projects>/<name>/memory[/...]: the second segment under projects is memory, and the file sits below it.
            var rest = full[(projects.Length + 1)..].Split(Path.DirectorySeparatorChar);
            return rest.Length >= 3 && rest[0].Length > 0 && string.Equals(rest[1], "memory", StopGate.PathComparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
