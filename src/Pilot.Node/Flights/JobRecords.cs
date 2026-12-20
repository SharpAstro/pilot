using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The rows of jobs the node took out of its live state (#2038), one file each beside the job's log: <c>jobs/&lt;id&gt;.row.json</c> in the node's
/// data folder. <c>pilot job &lt;id&gt;</c> and the job's log and artifact routes read a dropped job from here. A row is written before the event that drops it,
/// so a crash between leaves a file for a job still live, which the next drop overwrites.
/// </summary>
public sealed class JobRecords(string dataFolder) : IJobRecords
{
    /// <summary>Where this says what it would have said on stderr: the node's log, nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    private string FileOf(string id) => Path.Combine(dataFolder, "jobs", $"{id}.row.json");

    /// <summary>Writes the row of each job in <paramref name="rows"/>, each by a file beside it moved into place.</summary>
    public void Save(IEnumerable<JobRow> rows)
    {
        Directory.CreateDirectory(Path.Combine(dataFolder, "jobs"));
        foreach (var row in rows)
        {
            var file = FileOf(row.Id);
            var beside = file + ".tmp";
            File.WriteAllText(beside, JsonSerializer.Serialize(row, PilotJsonContext.Default.JobRow));
            AtomicFile.Replace(beside, file);
        }
    }

    /// <summary>The kept row of job <paramref name="id"/>, or null when none is kept (or its file cannot be read).</summary>
    public JobRow? Read(string id)
    {
        // An id is j<n>; anything else would name a path, so it is refused here.
        if (id.Length < 2 || id[0] != 'j' || id.AsSpan(1).ContainsAnyExceptInRange('0', '9'))
        {
            return null;
        }
        try
        {
            var file = FileOf(id);
            return File.Exists(file) ? JsonSerializer.Deserialize(File.ReadAllText(file), PilotJsonContext.Default.JobRow) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Error.WriteLine($"jobs: {id} is not read: {ex.Message}");
            return null;
        }
    }
}
