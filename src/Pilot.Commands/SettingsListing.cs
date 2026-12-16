using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// What <c>pilot settings</c> prints of the settings (PIL1896): a heading per group, in the order the node sends them, with how many of its settings
/// differ from the default; under it the settings that apply, then a line for the hidden ones that hold a saved value, so none is lost silently.
/// <c>--all</c> prints every setting, a hidden one with why. The key and value columns are what they always were, since scripts and sessions read them.
/// The rows alone decide what applies (<see cref="SettingApplies"/>), as they do for the GUI and the terminal UI.
/// </summary>
internal static class SettingsListing
{
    /// <summary>The width of the key column, which every row keeps.</summary>
    internal const int KeyWidth = 16;

    internal static IEnumerable<string> Lines(SettingsPage page, bool all)
    {
        // A node from before the groups sends none: its settings are one list, as they were.
        if (page.Groups.Length == 0)
        {
            foreach (var setting in page.Settings)
            {
                foreach (var line in RowLines(setting, hiddenBecause: null))
                {
                    yield return line;
                }
            }
            yield break;
        }
        var first = true;
        var groups = page.Groups.Select(g => (Group: g, Rows: page.Settings.Where(s => s.Group == g.Key).ToArray())).ToList();
        // A setting whose group the node did not name still shows, after the groups, so none is lost.
        var strays = page.Settings.Where(s => page.Groups.All(g => g.Key != s.Group)).ToArray();
        if (strays.Length > 0)
        {
            groups.Add((new SettingGroup("", "Other", ""), strays));
        }
        foreach (var (group, rows) in groups)
        {
            var hidden = rows.Select(r => (Row: r, Why: SettingApplies.Why(page.Settings, r.Key))).Where(r => r.Why is not null).ToArray();
            var shown = rows.Where(r => hidden.All(h => h.Row.Key != r.Key)).ToArray();
            var kept = hidden.Where(h => h.Row.Saved is { Length: > 0 }).ToArray();
            if (rows.Length == 0 || (shown.Length == 0 && kept.Length == 0 && !all))
            {
                continue;
            }
            if (!first)
            {
                yield return "";
            }
            first = false;
            var differ = rows.Count(r => r.Differs == true);
            yield return $"{group.Title}  ({(differ == 0 ? "none differ from the default" : $"{differ} differ from the default")})";
            foreach (var row in all ? rows : shown)
            {
                var why = all ? hidden.FirstOrDefault(h => h.Row.Key == row.Key).Why : null;
                foreach (var line in RowLines(row, why))
                {
                    yield return line;
                }
            }
            if (!all && kept.Length > 0)
            {
                yield return $"{"",-KeyWidth} {kept.Length} hidden setting{(kept.Length == 1 ? " has" : "s have")} a saved value: {string.Join("; ", kept.Select(h => $"{h.Row.Key} ({h.Why})"))}";
            }
        }
    }

    private static IEnumerable<string> RowLines(SettingRow setting, string? hiddenBecause)
    {
        var value = setting.Value.Replace('\n', ';');
        var note = setting.Source == SettingSources.CommandLine ? "command line"
            : setting.Pending ? $"saved as {(setting.Saved ?? "default").Replace('\n', ';')}, at the next start"
            : setting.Source;
        yield return $"{setting.Key,-KeyWidth} {(value.Length == 0 ? "-" : value)}  ({note})";
        if (hiddenBecause is not null)
        {
            yield return $"{"",-KeyWidth} hidden: {hiddenBecause}";
        }
        if (setting.FleetValue is { Length: > 0 } fleetValue)
        {
            yield return $"{"",-KeyWidth} fleet: {fleetValue.Replace('\n', ';')}";
        }
        if (setting.Deviations.Length > 0)
        {
            yield return $"{"",-KeyWidth} differs: {string.Join("; ", setting.Deviations.Select(d => $"{d.Node} runs {d.Value}"))}";
        }
    }
}
