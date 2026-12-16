using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class LegCommander
{
    /// <summary>A reason whole on one line (line breaks and tabs become spaces), so GitHub's words reach node.log uncut.</summary>
    private static string LogText(string text) => text.ReplaceLineEndings(" ").Replace('\t', ' ').Trim();

    /// <summary>One node.log line for a merge command: the flight, its PR, who asked and what became of it (#1460).</summary>
    private void MergeLine(CommandRequest command, string what)
    {
        var code = Verbs.FlightCodeOf(command.Target) ?? command.Target;
        var pr = state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase))?.PullRequest;
        Error.WriteLine($"merge {code} PR #{(pr is { } n ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?")}, asked by {command.Who}: {what}");
    }

    private void LogMerge(CommandRequest command, bool merged, string? way, string? made, string? error, MergeRefusal? refusal, string? how)
    {
        string what;
        if (merged && error is null)
        {
            what = $"{how ?? "merged"}; the flight lands";
        }
        else if (merged && error is { } landError)
        {
            what = $"{how ?? "merged"}, but the flight did not land: {LogText(landError)}";
        }
        else if (error is not null)
        {
            what = $"refused ({refusal?.Class.ToString() ?? "unclassified"}): {LogText(error)}";
        }
        else if (way == MergeWays.Armed)
        {
            var code = Verbs.FlightCodeOf(command.Target) ?? command.Target;
            var by = state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase))?.MergeWhenGreen?.ElementAtOrDefault(2) == ArmedByGitHub ? "GitHub waits" : "the node waits";
            what = $"armed, {by} for the checks: {LogText(made ?? "")}";
        }
        else if (way == MergeWays.Queued)
        {
            what = $"joined the merge queue: {LogText(made ?? "")}";
        }
        else
        {
            what = $"not merged, {LogText(made ?? way ?? "no news")}";
        }
        MergeLine(command, what);
    }

    /// <summary>Records how the merge command under way merged, for its one node.log line.</summary>
    private void MergedBy(string how)
    {
        if (_held.Value is { } held)
        {
            held.How = how;
        }
    }
}
