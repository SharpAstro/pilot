using System.Text.RegularExpressions;

namespace Pilot.Node;

/// <summary>
/// The places a search must not start at (#2256): the user's home folder, the folder that holds the homes and the OneDrive folders, and the paths as they are
/// read against them. The places work on the text of a path alone, so they read a Windows path on any machine and a test gives them places of its own; the one thing
/// looked up on disk is a file's <see cref="Attributes"/>, through a lookup that a test replaces.
/// </summary>
/// <param name="Home">The home folder of the user.</param>
/// <param name="Windows">Whether the machine is a Windows one: drive letters, Git Bash's <c>/c</c> and no difference of case.</param>
public sealed partial record SearchPlaces(string Home, bool Windows, string? OneDrive = null, string? OneDriveConsumer = null, string? OneDriveCommercial = null)
{
    /// <summary>The attributes of the file at a full path, or null when they cannot be read. Unless given, none can be.</summary>
    public Func<string, FileAttributes?> Attributes { get; init; } = _ => null;

    // Reading the attributes of a file that is online only downloads nothing.
    private static FileAttributes? AttributesOf(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>This machine's places, the OneDrive folders from the variables that its client sets.</summary>
    public static SearchPlaces Real()
    {
        static string? Variable(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
        return new(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), OperatingSystem.IsWindows(),
            Variable(nameof(OneDrive)), Variable(nameof(OneDriveConsumer)), Variable(nameof(OneDriveCommercial)))
        { Attributes = AttributesOf };
    }

    private sealed record Parsed(string Root, List<string> Segments);

    private StringComparison Case => Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private IEnumerable<string> OneDrives => new[] { OneDrive, OneDriveConsumer, OneDriveCommercial }.OfType<string>().Where(d => d.Length > 0);

    /// <summary><paramref name="path"/> as a shell wrote it, from <paramref name="folder"/>, as a full path: the variables and <c>~</c> that stand for a place put in.</summary>
    internal string Resolve(string folder, string path) => Text(Read(Expand(path), Read(folder, null)));

    /// <summary>Whether <paramref name="path"/>, as a shell wrote it, says where it starts, so the folder it is read from does not matter.</summary>
    internal bool Rooted(string path) => Expand(path) is ['/' or '\\', ..] || Windows && Expand(path) is [_, ':', ..];

    // ~, $HOME, $env:USERPROFILE, %OneDrive% and the like at the start of a path, in every spelling.
    [GeneratedRegex(@"^(?:~|\$\{?(?:env:)?(?<name>HOME|USERPROFILE|OneDrive(?:Consumer|Commercial)?)\}?|%(?<name>USERPROFILE|OneDrive(?:Consumer|Commercial)?)%)(?=$|[/\\])", RegexOptions.IgnoreCase)]
    private static partial Regex Place();

    private string Expand(string path) => Place().Replace(path, m => m.Groups["name"].Value.ToLowerInvariant() switch
    {
        "onedrive" => OneDrive ?? m.Value,
        "onedriveconsumer" => OneDriveConsumer ?? m.Value,
        "onedrivecommercial" => OneDriveCommercial ?? m.Value,
        _ => Home,
    }, 1);

    private Parsed Read(string path, Parsed? from)
    {
        var (root, rest) = ("", path);
        if (Windows && path is [var drive, ':', ..] && char.IsAsciiLetter(drive))
        {
            (root, rest) = (path[..2], path[2..]);
        }
        else if (Windows && path is ['\\' or '/', '\\' or '/', ..])
        {
            var share = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            root = @"\\" + string.Join('\\', share.Take(2));
            rest = string.Join('/', share.Skip(2));
        }
        else if (path is ['/', ..] || Windows && path is ['\\', ..])
        {
            // Git Bash's /c/Users/x; any other rooted path is of the drive it is asked from.
            if (Windows && path.Length >= 2 && char.IsAsciiLetter(path[1]) && (path.Length == 2 || path[2] == '/'))
            {
                (root, rest) = (path[1] + ":", path[2..]);
            }
            else
            {
                root = Windows ? from?.Root ?? "" : "/";
                // Git Bash's / alone is the whole of it.
                if (path.Length == 1)
                {
                    return new(root, []);
                }
            }
        }
        else if (from is not null)
        {
            return Add(new(from.Root, [.. from.Segments]), path);
        }
        return Add(new(root, []), rest);
    }

    private static Parsed Add(Parsed to, string path)
    {
        foreach (var segment in path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                if (to.Segments.Count > 0)
                {
                    to.Segments.RemoveAt(to.Segments.Count - 1);
                }
            }
            else if (segment != ".")
            {
                to.Segments.Add(segment);
            }
        }
        return to;
    }

    private string Text(Parsed path) =>
        Windows ? path.Root + "\\" + string.Join('\\', path.Segments) : "/" + string.Join('/', path.Segments);

    // Whether <path> is <other> or a folder that holds it.
    private bool Holds(Parsed path, Parsed other) =>
        (!Windows || path.Root.Length == 0 || other.Root.Length == 0 || path.Root.Equals(other.Root, Case)) && path.Segments.Count <= other.Segments.Count
        && path.Segments.Zip(other.Segments).All(pair => pair.First.Equals(pair.Second, Case));

    // The hyphen form is matched as OneDrive writes it, so a clone named onedrive-sync is no OneDrive folder.
    private bool IsOneDrive(string segment) =>
        segment.Equals("OneDrive", Case) || segment.StartsWith("OneDrive ", Case) || segment.StartsWith("OneDrive-", StringComparison.Ordinal);

    /// <summary>What makes a recursive search that starts at the full path <paramref name="path"/> too wide, as words for the refusal; null when it is not.</summary>
    internal string? Wide(string path)
    {
        var start = Read(path, null);
        if (start.Segments.Count == 0)
        {
            return "a drive's root";
        }
        var home = Read(Home, null);
        var users = new Parsed(home.Root, [.. home.Segments.SkipLast(1)]);
        if (Holds(start, home))
        {
            return start.Segments.Count == home.Segments.Count ? "your home folder" : start.Segments.Count == users.Segments.Count ? "the folder of all home folders" : "a folder that holds your home folder";
        }
        // Another user's home, unless the homes stand at the drive's root.
        if (users.Segments.Count > 0 && start.Segments.Count == users.Segments.Count + 1 && Holds(users, start))
        {
            return "a home folder";
        }
        if (IsOneDrive(start.Segments[^1]))
        {
            return "a OneDrive folder";
        }
        foreach (var drive in OneDrives.Select(d => Read(d, null)))
        {
            if (Holds(start, drive))
            {
                return start.Segments.Count == drive.Segments.Count ? "a OneDrive folder" : "a folder that holds a OneDrive folder";
            }
        }
        return null;
    }

    /// <summary>Whether the full path <paramref name="path"/> is a OneDrive folder or lies in one.</summary>
    internal bool UnderOneDrive(string path)
    {
        var at = Read(path, null);
        return at.Segments.Any(IsOneDrive) || OneDrives.Any(d => Holds(Read(d, null), at));
    }
}
