using System.Text.RegularExpressions;

namespace Pilot.Node.Flights;

/// <summary>
/// A failed run whose only failure is a transient network error in a setup step: where it hit (<paramref name="Job"/>, <paramref name="Step"/>)
/// and the first network line (<paramref name="Line"/>, with gh's prefix and the <c>##[error]</c> mark taken off).
/// </summary>
public sealed record NetworkSetupVerdict(string Job, string Step, string Line);

/// <summary>
/// What a failed run's log says of the network, job by job, worked out once (<see cref="NetworkSetupFailure.Jobs"/>), so the log itself (megabytes of it)
/// need not be kept to answer for another set of failed jobs. Empty for a log that names a failed test or a compiler error.
/// </summary>
/// <param name="jobs">Each job the log names, in its order: its network line in a setup step, or null and whether something else is why it failed.</param>
public sealed class NetworkSetupReading(IReadOnlyList<(string Job, NetworkSetupVerdict? InSetup, bool Other)> jobs)
{
    /// <summary>
    /// The verdict for <paramref name="failedJobs"/> (the jobs the log names when none is given), or null: every one is a network setup job or a
    /// reporting job that names no failure past a step's exit code, and at least one is a network setup job. A failed job the log has no line for gives none.
    /// </summary>
    public NetworkSetupVerdict? Verdict(IReadOnlyCollection<string>? failedJobs = null)
    {
        NetworkSetupVerdict? verdict = null;
        foreach (var name in failedJobs is { Count: > 0 } ? failedJobs : [.. jobs.Select(j => j.Job)])
        {
            var at = -1;
            for (var i = 0; i < jobs.Count && at < 0; i++)
            {
                at = string.Equals(jobs[i].Job, name, StringComparison.Ordinal) ? i : -1;
            }
            if (at < 0 || jobs[at] is { InSetup: null, Other: true })
            {
                return null;
            }
            verdict ??= jobs[at].InSetup;
        }
        return verdict;
    }
}

/// <summary>
/// Reads a failed run's <c>gh run view --log-failed</c> log for a failure that is the runner's network, not the PR's code: run 50377446855
/// (PIL1503's PR #1991) failed in <c>actions/checkout</c> on "Could not connect to server" and a broken pack, and was sent round as a code
/// fault where one rerun settles it (pilot #1992). Pure: a log in, a verdict or null out.
/// </summary>
public static partial class NetworkSetupFailure
{
    // The gh prefix's step column when gh does not know the step.
    private const string UnknownStep = "UNKNOWN STEP";

    // The step a line with no step before it belongs to: the job's own set-up.
    private const string SetUpJob = "Set up job";

    // The network error lines, matched case-insensitively (run 50377446855, pilot #1992). The HTTP answers are github.com's 500, 502, 503 and 504.
    private static readonly string[] Signatures =
    [
        "Could not connect to server",
        "Failed to connect to",
        "Could not resolve host",
        "Connection timed out",
        "Connection reset by peer",
        "RPC failed; curl",
        "early EOF",
        "fetch-pack: unexpected disconnect",
        "fetch-pack: invalid index-pack output",
        "bad pack header",
        // Node-based setup actions (setup-*, cache) print these.
        "ETIMEDOUT",
        "ECONNRESET",
        "EAI_AGAIN",
        "socket hang up",
        "Unable to connect to server",
    ];

    [GeneratedRegex(@"The requested URL returned error: 5\d\d|github\.com\S*.*\b(?:500|502|503|504)\b|\b(?:500|502|503|504)\b.*github\.com|\bHTTP/?[\d.]* (?:500|502|503|504)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpFailure();

    // A step that sets the job up. gh's step column is the step's name, so a "uses:" step given a "name:" (this repo's "Cache NuGet packages") reads as a repo step and gives no verdict.
    // A step that sets the job up: "Set up job", or actions/checkout, actions/setup-<x>, actions/cache (gh may print "Run " before it).
    [GeneratedRegex(@"^(?:Set up job|(?:Run )?actions/(?:checkout|setup-[\w.-]+|cache)@)", RegexOptions.CultureInvariant)]
    private static partial Regex SetupStep();

    /// <summary>
    /// The verdict for <paramref name="log"/>, or null. It holds when the log names no failed test and no compiler error, every failed job
    /// (<paramref name="failedJobs"/> when given, else the jobs the log names) is a network setup job or a reporting job that names no failure
    /// past a step's exit code, and at least one is a network setup job. A failed job the log has no line for gives none.
    /// </summary>
    public static NetworkSetupVerdict? Read(string? log, IReadOnlyCollection<string>? failedJobs = null) => Jobs(log).Verdict(failedJobs);

    /// <summary>What <paramref name="log"/> says of the network for each job it names: <see cref="Read"/>'s answer for any set of failed jobs, without the log.</summary>
    public static NetworkSetupReading Jobs(string? log)
    {
        if (string.IsNullOrWhiteSpace(log) || FailureSignature.Tests(log).Count > 0 || FailureSignature.IsBuildError(log))
        {
            return new NetworkSetupReading([]);
        }
        var jobs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var raw in log.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }
            var job = line.Split('\t', 2)[0] is var first && line.Contains('\t') ? first : "";
            if (!jobs.TryGetValue(job, out var lines))
            {
                jobs[job] = lines = [];
                order.Add(job);
            }
            lines.Add(line);
        }
        return new NetworkSetupReading([.. order.Select(job =>
        {
            var lines = jobs[job];
            var (inSetup, anywhere) = Scan(job, lines);
            return (job, inSetup, inSetup is null && (anywhere || FailureSignature.NamesAFailure(string.Join('\n', lines))));
        })]);
    }

    // The job's first network line inside a setup step opened before any repo step; and whether a network line is anywhere in it.
    private static (NetworkSetupVerdict? InSetup, bool Anywhere) Scan(string job, List<string> lines)
    {
        string? current = null;
        var repoOpened = false;
        NetworkSetupVerdict? found = null;
        var anywhere = false;
        foreach (var raw in lines)
        {
            var parts = raw.Split('\t', 3);
            var column = parts.Length == 3 ? parts[1].Trim() : UnknownStep;
            var text = FailureSignature.Clean(raw);
            if (column != UnknownStep && column.Length > 0)
            {
                current = column;
            }
            else if (text.StartsWith("##[group]Run ", StringComparison.Ordinal))
            {
                current = text["##[group]".Length..].Trim();
            }
            var step = current ?? SetUpJob;
            var setup = SetupStep().IsMatch(step);
            if (!setup)
            {
                repoOpened = true;
            }
            var clean = text.Replace("##[error]", "", StringComparison.Ordinal).Trim();
            if (IsNetwork(clean))
            {
                anywhere = true;
                if (found is null && setup && !repoOpened)
                {
                    found = new NetworkSetupVerdict(job, step, clean);
                }
            }
        }
        return (found, anywhere);
    }

    private static bool IsNetwork(string line) =>
        Signatures.Any(s => line.Contains(s, StringComparison.OrdinalIgnoreCase)) || HttpFailure().IsMatch(line);
}
