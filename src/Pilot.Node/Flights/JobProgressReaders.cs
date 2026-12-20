using System.Globalization;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// One reader of a running job's output (#262): it is fed each line and holds the reading it has so far. A job watch builds the set
/// (<see cref="JobProgressReaders"/>); adding a reader is one entry there.
/// </summary>
public interface IJobProgressReader
{
    /// <summary>Reads one line of the job's output, at <paramref name="now"/>.</summary>
    void Read(string line, DateTimeOffset now);

    /// <summary>The reading so far; null while this reader has nothing to say.</summary>
    JobProgress? Current { get; }
}

/// <summary>
/// The readers a job watch holds, in the order they win: the job's own report, the test results, a build's projects. <see cref="Current"/> is the
/// first reader's reading that has one.
/// </summary>
public sealed class JobProgressReaders
{
    private readonly IJobProgressReader[] _readers;

    /// <param name="tests">The test reader, which the watch keeps for the counts it writes to the row (<c>TestsDone</c>, <c>TestsTotal</c>).</param>
    /// <param name="job">The job being watched.</param>
    /// <param name="jobs">The node's jobs, where a build's expected total is read from the last ended run of the same command.</param>
    public JobProgressReaders(TestProgress tests, JobRow job, IEnumerable<JobRow> jobs) =>
        _readers = [new ReportedProgress(), tests, new BuildProgress(BuildProgress.Expected(jobs, job.Command))];

    /// <summary>Reads one line of the job's output with every reader.</summary>
    public void Read(string line, DateTimeOffset now)
    {
        foreach (var reader in _readers)
        {
            reader.Read(line, now);
        }
    }

    /// <summary>The reading of the first reader that has one; null when none has.</summary>
    public JobProgress? Current => _readers.Select(r => r.Current).FirstOrDefault(p => p is not null);
}

/// <summary>
/// The job's own report lines, at the start of a line after optional whitespace: <c>pilot: progress &lt;done&gt;[/&lt;total&gt;][ &lt;unit&gt;][: &lt;state&gt;]</c>,
/// <c>pilot: progress &lt;percent&gt;%[: &lt;state&gt;]</c> and <c>pilot: state &lt;words&gt;</c> (a state alone keeps the last numbers). Numbers are
/// invariant-culture integers or decimals and the unit is one word; a malformed line is no report and stays a plain line.
/// </summary>
public sealed partial class ReportedProgress : IJobProgressReader
{
    private JobProgress? _current;

    public JobProgress? Current => _current;

    /// <summary>Whether <paramref name="line"/> is a report line, so it is never a job's step.</summary>
    public static bool IsReport(string line) => Percent().IsMatch(line) || Count().IsMatch(line) || StateOnly().IsMatch(line);

    public void Read(string line, DateTimeOffset now)
    {
        if (Percent().Match(line) is { Success: true } percent)
        {
            Put(Number(percent, "n"), 100, JobProgress.PercentUnit, percent.Groups["s"], now);
        }
        else if (Count().Match(line) is { Success: true } count)
        {
            Put(Number(count, "d"), count.Groups["t"].Success ? Number(count, "t") : null, count.Groups["u"].Success ? count.Groups["u"].Value : null, count.Groups["s"], now);
        }
        else if (StateOnly().Match(line) is { Success: true } stateOnly)
        {
            var previous = _current;
            var state = stateOnly.Groups["s"].Value;
            _current = (previous ?? new JobProgress { Source = JobProgress.SourceJob }) with
            {
                State = state,
                MovedAt = previous is { } p && p.State == state ? p.MovedAt : now,
            };
        }
    }

    private void Put(double done, double? total, string? unit, Group state, DateTimeOffset now)
    {
        var next = new JobProgress
        {
            Done = done,
            Total = total,
            Unit = unit,
            State = state.Success ? state.Value : null,
            Source = JobProgress.SourceJob,
        };
        // MovedAt moves only when the numbers or the state changed.
        var moved = _current is not { } p || p.Done != next.Done || p.State != next.State;
        _current = next with { MovedAt = moved || _current?.MovedAt is null ? now : _current.MovedAt };
    }

    private static double Number(Match match, string group) => double.Parse(match.Groups[group].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);

    // ASCII digits only: \d also matches other Unicode digits, which double.Parse rejects.
    private const string Num = @"[0-9]+(?:\.[0-9]+)?";

    [GeneratedRegex(@"^\s*pilot: progress (?<n>" + Num + @")%(?:: (?<s>\S.*?))?\s*$")]
    private static partial Regex Percent();

    [GeneratedRegex(@"^\s*pilot: progress (?<d>" + Num + @")(?:/(?<t>" + Num + @"))?(?: (?<u>[A-Za-z_][\w.-]*))?(?:: (?<s>\S.*?))?\s*$")]
    private static partial Regex Count();

    [GeneratedRegex(@"^\s*pilot: state (?<s>\S.*?)\s*$")]
    private static partial Regex StateOnly();
}

/// <summary>
/// A dotnet build's projects, counted from MSBuild's <c>&lt;project&gt; -&gt; &lt;path&gt;</c> lines, each project once. The total is what the last ended run of the same
/// command counted, as <see cref="TestProgress.Expected"/> does for tests; none when no such run ended.
/// </summary>
public sealed partial class BuildProgress(int? expected) : IJobProgressReader
{
    private readonly HashSet<string> _projects = new(StringComparer.Ordinal);
    private DateTimeOffset? _movedAt;

    public JobProgress? Current => _projects.Count == 0 ? null : new JobProgress
    {
        Done = _projects.Count,
        Total = expected,
        Unit = "projects",
        Source = JobProgress.SourceBuild,
        MovedAt = _movedAt,
    };

    public void Read(string line, DateTimeOffset now)
    {
        if (Built().Match(line) is { Success: true } built && _projects.Add(built.Groups["p"].Value))
        {
            _movedAt = now;
        }
    }

    /// <summary>The projects the last ended run of <paramref name="command"/> counted, or null when none did.</summary>
    public static int? Expected(IEnumerable<JobRow> jobs, string command) =>
        jobs.Where(j => j.EndedAt is not null && j.Progress is { Source: JobProgress.SourceBuild, Done: > 0 } && string.Equals(j.Command, command, StringComparison.Ordinal))
            .OrderByDescending(j => j.EndedAt)
            .Select(j => (int?)(j.Progress?.Done ?? 0))
            .FirstOrDefault();

    // The target must be an assembly path (.dll or .exe), so a line such as `epoch -> 3` from another kind of job is no built project.
    [GeneratedRegex(@"^\s*(?<p>\S+) -> \S.*\.(?:dll|exe)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Built();
}
