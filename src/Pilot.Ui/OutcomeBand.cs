using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>One line of an <see cref="OutcomeBand"/>: what was looked at, its status in words, and what happened.</summary>
internal readonly record struct OutcomeLine(string Label, string Status, string Detail, RGBAColor32 Color);

/// <summary>
/// What a page's action did, under its header: a summary line with a way to put it away, then one line per item. The sync's outcomes and a
/// repo's setup share it, so both say a status in words as well as colour, end a long detail in an ellipsis with the whole line on hover, and
/// put away the same way (<c>SharpAstro/.github</c> ui-changes: never cut text silently, one source for a component).
/// </summary>
internal static class OutcomeBand
{
    /// <summary>The lines under a header for <paramref name="lines"/>: the summary with its ×, then the items. Empty for no lines.</summary>
    public static IEnumerable<Layout.Node> Of(string summary, IReadOnlyList<OutcomeLine> lines, string clearHit, string clearTooltip, Action clear)
    {
        if (lines.Count == 0)
        {
            yield break;
        }
        yield return Layout.Builder.HStack(
                Layout.Builder.Text(summary, 12f, Palette.Current.Body).WStar().Whole(summary),
                Away(clearHit, clearTooltip, clear))
            .RowH(20f);
        foreach (var line in lines)
        {
            var text = $"{line.Label}  {line.Status}  {line.Detail}".TrimEnd();
            yield return Layout.Builder.Text(text, 12f, line.Color).Whole(text).RowH(18f);
        }
    }

    // The × that puts a band away: one component for both bands.
    private static Layout.Node Away(string clearHit, string clearTooltip, Action clear) =>
        Layout.Builder.Text("×", 14f, Palette.Current.Dim).WAuto().BgHover(Palette.Current.RowHoverBg)
            .Follows(new HitResult.ButtonHit(clearHit), _ => clear())
            .WithTooltip(clearTooltip);

    /// <summary>A refusal in the node's words, with the same way to put it away.</summary>
    public static Layout.Node Refused(string text, string clearHit, string clearTooltip, Action clear) =>
        Layout.Builder.HStack(
                Layout.Builder.Text(text, 12f, Palette.Current.Failed).WStar().Whole(text),
                Away(clearHit, clearTooltip, clear))
            .RowH(20f);

    /// <summary>The colour of a setup item's status.</summary>
    public static RGBAColor32 SetupColor(string status) => status switch
    {
        RepoSetupStatus.Made => Palette.Current.Flying,
        RepoSetupStatus.Failed => Palette.Current.Failed,
        RepoSetupStatus.Skipped => Palette.Current.Held,
        _ => Palette.Current.Dim,
    };

    /// <summary><c>set up SharpAstro/pilot: 2 made, 4 present</c>: what a setup's items add up to.</summary>
    public static string SetupSummary(string repo, IReadOnlyList<RepoSetupOutcome> outcomes)
    {
        var counts = outcomes.GroupBy(o => o.Status).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Count()} {g.Key}");
        return $"set up {repo}: {string.Join(", ", counts)}";
    }
}
