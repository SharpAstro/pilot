using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// What a create-flight wrote before it made its plane: the flight it was making, what git was asked to make and from what, and the
/// whole command, so a node that finds it after a restart or a crash can remove what was half made and offer the create again (#2126).
/// </summary>
/// <param name="Base">The commit the branch was to be made from; empty when git could not name it, and then no branch is deleted.</param>
/// <param name="Repo">The repo's folder name, with <paramref name="Tracker"/> and <paramref name="Issue"/> the work item of the create.</param>
public sealed record CreateNote(string Code, string RepoPath, string Worktree, string Branch, string Base, DateTimeOffset At,
    string Repo, TrackerKind Tracker, int Issue, string Target, string[] Args, string? Why, string Who);

/// <summary>
/// The creates being made now, <c>pending-creates.json</c> in the node's data folder, written whole and atomically as
/// <see cref="RemovalQueue"/> writes its queue. A note is dropped once its flight is written; one still there belongs to a
/// create that was cut off. Not a stored record: <c>FileJournal.StoreContract</c> does not change with it.
/// </summary>
public sealed class CreateNotes(string file)
{
    /// <summary>Where this says what it would have said on stderr: the node's log.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    private readonly object _lock = new();

    /// <summary>The notes' file, in <paramref name="dataFolder"/>.</summary>
    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "pending-creates.json");

    public IReadOnlyList<CreateNote> All()
    {
        lock (_lock)
        {
            return Read();
        }
    }

    /// <summary>Keeps <paramref name="note"/>, in place of one of the same code and repo.</summary>
    public void Add(CreateNote note)
    {
        lock (_lock)
        {
            var notes = Read();
            notes.RemoveAll(n => Same(n, note.Code, note.RepoPath));
            notes.Add(note);
            Write(notes);
        }
    }

    public void Remove(string code, string repoPath)
    {
        lock (_lock)
        {
            var notes = Read();
            if (notes.RemoveAll(n => Same(n, code, repoPath)) > 0)
            {
                Write(notes);
            }
        }
    }

    private static bool Same(CreateNote note, string code, string repoPath) =>
        string.Equals(note.Code, code, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Path.TrimEndingDirectorySeparator(note.RepoPath), Path.TrimEndingDirectorySeparator(repoPath), StringComparison.OrdinalIgnoreCase);

    private List<CreateNote> Read()
    {
        var notes = new List<CreateNote>();
        try
        {
            if (!File.Exists(file))
            {
                return notes;
            }
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                string Text(string name) => item.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
                if (Text("code") is not { Length: > 0 } code || Text("worktree") is not { Length: > 0 } worktree || Text("branch") is not { Length: > 0 } branch)
                {
                    continue;
                }
                notes.Add(new CreateNote(code, Text("repoPath"), worktree, branch, Text("base"),
                    item.TryGetProperty("at", out var at) && at.TryGetDateTimeOffset(out var when) ? when : default,
                    Text("repo"), Enum.TryParse<TrackerKind>(Text("tracker"), out var tracker) ? tracker : TrackerKind.GitHub,
                    item.TryGetProperty("issue", out var issue) && issue.TryGetInt32(out var id) ? id : 0,
                    Text("target"),
                    item.TryGetProperty("args", out var args) ? [.. args.EnumerateArray().Select(a => a.GetString() ?? "")] : [],
                    Text("why") is { Length: > 0 } why ? why : null, Text("who")));
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // A broken or unreadable file holds no note: it is written afresh by the next change.
            Error.WriteLine($"create notes: could not read {file}: {ex.Message}");
        }
        return notes;
    }

    private void Write(List<CreateNote> notes)
    {
        try
        {
            Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(file)));
            var temp = file + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                json.WriteStartArray();
                foreach (var n in notes)
                {
                    json.WriteStartObject();
                    json.WriteString("code", n.Code);
                    json.WriteString("repoPath", n.RepoPath);
                    json.WriteString("worktree", n.Worktree);
                    json.WriteString("branch", n.Branch);
                    json.WriteString("base", n.Base);
                    json.WriteString("at", n.At);
                    json.WriteString("repo", n.Repo);
                    json.WriteString("tracker", n.Tracker.ToString());
                    json.WriteNumber("issue", n.Issue);
                    json.WriteString("target", n.Target);
                    json.WriteStartArray("args");
                    foreach (var arg in n.Args)
                    {
                        json.WriteStringValue(arg);
                    }
                    json.WriteEndArray();
                    json.WriteString("why", n.Why);
                    json.WriteString("who", n.Who);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            AtomicFile.Replace(temp, file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error.WriteLine($"create notes: could not write {file}: {ex.Message}");
        }
    }
}
