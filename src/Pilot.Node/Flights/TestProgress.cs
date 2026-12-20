using System.Globalization;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// How far a running test job is, read from its output (#263): each test's result line counted, and the run's total from its summary. A leg's
/// check showed only running, passed or failed; it now shows done of total, the total being what the last run of the same command counted.
/// The node runs a test with the console logger at normal verbosity (<see cref="TestRunReporting"/>), which prints a line per test.
/// </summary>
public sealed partial class TestProgress : IJobProgressReader
{
    private DateTimeOffset? _movedAt;

    private int _totalTests;
    private int _totalSummaries;
    private bool _sawTotalTests;

    /// <summary>The tests whose result has been read: passed, failed or skipped.</summary>
    public int Done { get; private set; }

    /// <summary>
    /// The run's total once its summary has been read: the "Total tests: N" lines (one per test assembly, added up), or where a run printed none,
    /// the "Passed!  - ... Total: N" lines. Null until a summary is read, so a run that was cut short has none.
    /// </summary>
    public int? Total => _sawTotalTests ? _totalTests : _totalSummaries > 0 ? _totalSummaries : null;

    /// <summary>The expected total a run is shown against while it has read no summary: what the last run of the same command counted (#263).</summary>
    public int? ExpectedTotal { get; init; }

    /// <summary>The tests read so far as a progress reading, against its summary's total or the expected one; null before the first result.</summary>
    public JobProgress? Current => Done == 0 ? null : new JobProgress
    {
        Done = Done,
        Total = Total ?? ExpectedTotal,
        Unit = "tests",
        Source = JobProgress.SourceTests,
        MovedAt = _movedAt,
    };

    /// <summary>Reads one line of the job's output, noting when the count moved.</summary>
    public void Read(string line, DateTimeOffset now)
    {
        var before = Done;
        Read(line);
        if (Done != before)
        {
            _movedAt = now;
        }
    }

    /// <summary>Reads one line of the job's output.</summary>
    public void Read(string line)
    {
        if (Result().IsMatch(line))
        {
            Done++;
        }
        else if (TotalTests().Match(line) is { Success: true } total)
        {
            _sawTotalTests = true;
            _totalTests += int.Parse(total.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        else if (Summary().Match(line) is { Success: true } summary)
        {
            _totalSummaries += int.Parse(summary.Groups[1].Value, CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// The total a run of <paramref name="command"/> is expected to reach: what the last run of the same command that read its summary counted,
    /// or null when none did. A filter in the command makes it the same set of tests.
    /// </summary>
    public static int? Expected(IEnumerable<JobRow> jobs, string command) =>
        jobs.Where(j => j.EndedAt is not null && j.TestsTotal is > 0 && string.Equals(j.Command, command, StringComparison.Ordinal))
            .OrderByDescending(j => j.EndedAt)
            .FirstOrDefault()?.TestsTotal;

    // "  Passed Pilot.Node.Tests.X.Y [12 ms]", "  Failed ...", "  Skipped ...": the line a console logger at normal verbosity or above prints a test.
    [GeneratedRegex(@"^\s+(?:Passed|Failed|Skipped) \S")]
    private static partial Regex Result();

    [GeneratedRegex(@"^\s*Total tests:\s*(\d+)")]
    private static partial Regex TotalTests();

    [GeneratedRegex(@"^\s*(?:Passed|Failed)!\s+-.*\bTotal:\s*(\d+)")]
    private static partial Regex Summary();
}
