using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A repo's <c>PILOT.md</c>: its short rules for pilot, read as it stands at the flight's base (so a flight cannot rewrite its
/// own rules) and quoted whole into the planner, worker and reviewer briefs. A file over <see cref="MaxLines"/> lines is not
/// quoted: a rule list that long is no longer short, and a brief should not carry it.
/// </summary>
public static class PilotMd
{
    public const string FileName = "PILOT.md";

    public const int MaxLines = 150;

    /// <summary>The card kind raised once per flight and line count when a repo's PILOT.md is over the limit.</summary>
    public const string TooLongKind = "pilot-md-too-long";

    /// <summary>The fixed start of the refusal of a repo without the file, which code recognises in another node's answer.</summary>
    public const string MissingPhrase = "the repo has no " + FileName + " on ";

    /// <summary>The refusal of a repo with no file at <paramref name="baseRef"/>: it does not fly.</summary>
    public static string Missing(string baseRef) =>
        $"{MissingPhrase}{baseRef}, so it does not fly; run pilot repo setup there and commit the file through a PR";

    /// <summary>The refusal when the file could not be read, in git's words: that says nothing about whether it is there.</summary>
    public static string Unread(string why) => $"{FileName} could not be read ({why}), so nothing was made; try again";

    /// <summary>
    /// The one question before a flight is made or taken over: does the repo at <paramref name="repoPath"/> fly, which is whether the base a plane would
    /// be cut from holds the file (committed: a file in the checkout alone does not count). Returns that base, so it is not read twice. A read that
    /// failed is tried once more at once, and is then said as a failed read, never as a missing file.
    /// </summary>
    /// <exception cref="FlightException">The file is not there (<see cref="Missing"/>) or could not be read (<see cref="Unread"/>).</exception>
    public static async Task<RemoteBase> RequireAsync(Planes planes, string repoPath, CancellationToken cancellationToken)
    {
        var why = "";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var read = await planes.ReadRemoteBaseAsync(repoPath, cancellationToken);
                var listed = await planes.Git.RunAsync(["ls-tree", "--name-only", read.Ref, "--", FileName], repoPath, cancellationToken);
                // Listed, it is there, even at a base that may be behind.
                if (listed.Ok && listed.Output.Trim().Length > 0)
                {
                    return read;
                }
                if (listed.Ok && read.FetchFailed is null)
                {
                    throw new FlightException(Missing(read.Ref));
                }
                why = listed.Ok ? read.FetchFailed ?? "" : listed.Why;
            }
            // A run past its budget is a cancel of git's own, not of the command's.
            catch (Exception ex) when (ex is not FlightException && (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
            {
                why = ex.Message.Split('\n')[0].Trim();
            }
        }
        throw new FlightException(Unread(why));
    }

    /// <summary>
    /// <see cref="RequireAsync"/> for a caller that goes on without a flight: null when the repo flies, else the <see cref="Missing"/> words.
    /// </summary>
    /// <exception cref="FlightException">The file could not be read (<see cref="Unread"/>), which says nothing about whether it is there.</exception>
    public static async Task<string?> WhyNotAsync(Planes planes, string repoPath, CancellationToken cancellationToken)
    {
        try
        {
            await RequireAsync(planes, repoPath, cancellationToken);
            return null;
        }
        catch (FlightException ex) when (ex.Message.StartsWith(MissingPhrase, StringComparison.Ordinal))
        {
            return ex.Message;
        }
    }

    /// <summary>What reading the file gave: its text, nothing (absent), or a refusal with the line count it was over.</summary>
    public readonly record struct Read(string? Text, int? TooLongBy)
    {
        public static Read None { get; } = new(null, null);
    }

    /// <summary>
    /// How many lines the node counts in a PILOT.md: trailing whitespace is dropped, then the text is split on <c>\n</c> (a CRLF
    /// line still counts once). The limit and its guard test both use it, so they count the same way (#1013).
    /// </summary>
    public static int LineCount(string text) => text.TrimEnd().Split('\n').Length;

    public static async Task<Read> ReadAsync(IGit git, FlightRow flight, CancellationToken cancellationToken)
    {
        GitRun run;
        try
        {
            run = await git.RunAsync(["show", $"{flight.Base}:{FileName}"], flight.Worktree, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No plane to read from (git cannot start in a folder that is not there): the brief goes out without rules.
            return Read.None;
        }
        if (!run.Ok || string.IsNullOrWhiteSpace(run.Output))
        {
            return Read.None;
        }
        var lines = LineCount(run.Output);
        return lines > MaxLines ? new Read(null, lines) : new Read(run.Output.TrimEnd(), null);
    }
}
