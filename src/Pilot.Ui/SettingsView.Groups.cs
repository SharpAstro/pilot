using System.Collections.Immutable;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The Settings page's groups (PIL1896): a heading per group of the node's settings that folds, a setting drawn only where it applies, the line that
/// says hidden settings hold a saved value, the line of what a switch's group still needs, and the list of groups beside the page. What applies is
/// <see cref="SettingApplies"/>'s answer from the rows (the one rule, shared with the CLI), never a rule of the page's own.
/// </summary>
internal sealed partial class SettingsView<TSurface>
{
    /// <summary>The group that is open when nothing is remembered; every other starts folded.</summary>
    internal const string DefaultOpenGroup = "machine";

    /// <summary>
    /// The page's width, in design units, from which the list of groups stands beside the settings. Chosen from the captures: at 760 it would take
    /// a quarter of the page and wrap every description, at 1600 it costs the rows nothing; 1100 leaves them 900 design units, which is what they were drawn for.
    /// </summary>
    internal const float JumpListMinPage = 1100f;

    /// <summary>The width of the list of groups, design units.</summary>
    internal const float JumpListWidth = 200f;

    // Below this room the heading's hint goes under its title; the indent lines it up with the title, past the fold mark and the gap.
    private const float HintBesideMin = 700f;
    private const float HintIndent = 26f;
    /// <summary>The left inset of a line that sits under a row's stripe and gutter (the Gutter, the stripe and 6 of air), one constant so no Pad computes.</summary>
    private const float RowInset = 26f;

    private const float JumpRowHeight = 28f;
    private const float JumpMark = 3f;

    // The open groups the person chose (null until they choose: then DefaultOpenGroup alone is open). Swapped whole, as the page's other state is.
    private ImmutableHashSet<string>? _openGroups;

    // The groups whose hidden settings with a saved value the person asked to see this run; not kept across a restart.
    private ImmutableHashSet<string> _hiddenShown = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);

    /// <summary>Raised when the person folds or opens a group: the window keeps the open ones (<see cref="GuiSettingsFile"/>).</summary>
    internal event Action? OpenGroupsChanged;

    /// <summary>The groups that are open, as the page stands: what the person chose, or only <see cref="DefaultOpenGroup"/> when they chose nothing.</summary>
    internal IReadOnlyList<string> OpenGroups => [.. (Volatile.Read(ref _openGroups) ?? [DefaultOpenGroup])];

    /// <summary>Whether the person chose which groups are open (so the file has something to keep).</summary>
    internal bool OpenGroupsChosen => Volatile.Read(ref _openGroups) is not null;

    /// <summary>Opens what <paramref name="keys"/> names and folds the rest; null (a file from an older build, or no file) leaves the default.</summary>
    internal void RestoreOpenGroups(IEnumerable<string>? keys) =>
        Volatile.Write(ref _openGroups, keys is null ? null : [.. keys.Where(k => !string.IsNullOrEmpty(k))]);

    /// <summary>Whether the group <paramref name="key"/> is open.</summary>
    internal bool IsGroupOpen(string key) => (Volatile.Read(ref _openGroups) ?? [DefaultOpenGroup]).Contains(key);

    /// <summary>Folds or opens the group <paramref name="key"/>, and tells whoever keeps the open ones.</summary>
    internal void ToggleGroup(string key)
    {
        ImmutableInterlocked.Update(ref _openGroups, open =>
        {
            var now = open ?? [DefaultOpenGroup];
            return now.Contains(key) ? now.Remove(key) : now.Add(key);
        });
        OpenGroupsChanged?.Invoke();
        Changed?.Invoke();
    }

    /// <summary>Whether the hidden settings of <paramref name="key"/> that hold a saved value are drawn.</summary>
    internal bool HiddenShown(string key) => Volatile.Read(ref _hiddenShown).Contains(key);

    /// <summary>Shows or hides again the hidden settings of the group <paramref name="key"/> that hold a saved value.</summary>
    internal void ToggleHidden(string key)
    {
        ImmutableInterlocked.Update(ref _hiddenShown, shown => shown.Contains(key) ? shown.Remove(key) : shown.Add(key));
        Changed?.Invoke();
    }

    /// <summary>The line that offers the hidden settings of a group, which the tests press and read.</summary>
    internal static string HiddenLine(int count) => $"{count} hidden setting{(count == 1 ? " has" : "s have")} a saved value, show";

    /// <summary>The line that takes the shown hidden settings away again.</summary>
    internal static string HiddenShownLine(int count) => $"{count} hidden setting{(count == 1 ? "" : "s")} shown, hide again";

    /// <summary>The line of what a group still needs: the needed settings that apply and have no value; null when none lacks one.</summary>
    internal static string? StillNeeded(IReadOnlyList<SettingRow> all, IEnumerable<SettingRow> group)
    {
        var missing = group.Where(r => r.Needed == true && SettingApplies.Applies(all, r.Key) && NoValue(r)).Select(r => r.Label).ToArray();
        return missing.Length == 0 ? null : $"Still needed: {string.Join(", ", missing)}";
    }

    private static bool NoValue(SettingRow row) => row.Value.Trim() is "" or "none";

    // --- the headings' keyboard --------------------------------------------------------------------------------------------------------

    // The heading the keyboard stands at, by its group's key, and whether the arrows put it there since the last press of the pointer: only then is it
    // lit and only then do Enter and Space act on it, so a bar pressed last keeps its own Enter.
    private string? _groupAt;
    private bool _groupLit;

    /// <summary>The group whose heading the keyboard stands on and lights; null while it stands on none.</summary>
    internal string? GroupAtKeyboard => _groupLit ? _groupAt : null;

    // Up and Down walk the headings the page has, from the one last stood on or pressed; with none, from the first or the last. A field keeps its keys.
    private bool MoveGroup(InputEvent.KeyDown key)
    {
        if (key is not { Key: InputKey.Up or InputKey.Down, Modifiers: InputModifier.None } || Ui.Focus.Current is not null)
        {
            return false;
        }
        var groups = _jumps.Where(j => j.Key.StartsWith(GroupJump, StringComparison.Ordinal)).Select(j => j.Key[GroupJump.Length..]).ToList();
        if (groups.Count == 0)
        {
            return false;
        }
        var down = key.Key == InputKey.Down;
        var at = _groupAt is { } stood ? groups.IndexOf(stood) : -1;
        // The first arrow after a press lights the heading last stood on; the next ones step.
        var to = at < 0 ? (down ? 0 : groups.Count - 1) : _groupLit ? Math.Clamp(at + (down ? 1 : -1), 0, groups.Count - 1) : at;
        _groupAt = groups[to];
        _groupLit = true;
        _jumpTo = GroupJump + _groupAt;
        _jumpToTop = false;
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Enter and Space fold or open the heading the arrows lit, ahead of the router (which would give Enter to the bar pressed last); a press of the pointer
    /// takes the light away. True for a key taken. <paramref name="overlayOpen"/>: a menu stands over the page and has the keys.
    /// </summary>
    internal bool HandleGroupKey(InputEvent evt, bool overlayOpen = false)
    {
        switch (evt)
        {
            case InputEvent.MouseDown:
                _groupLit = false;
                return false;
            case InputEvent.KeyDown { Key: InputKey.Enter or InputKey.Space, Modifiers: InputModifier.None } when !overlayOpen && Ui.Focus.Current is null && GroupAtKeyboard is { } group:
                ToggleGroup(group);
                return true;
            default:
                return false;
        }
    }

    // --- the page's jump list -------------------------------------------------------------------------------------------------------

    private readonly ListScrollController _jumpScroll = new() { Mode = ScrollBarMode.Interactive };

    // The nodes a jump goes to, by key, rebuilt with the page's tree; and the keys in the page's order.
    private Dictionary<string, Layout.Node> _anchors = [];
    private List<(string Key, string Title)> _jumps = [];
    private string? _jumpTo;
    // Whether the section gone to comes to the top of the view (a jump), or the list moves only as far as it takes to see it (an arrow).
    private bool _jumpToTop = true;
    private string? _here;
    private bool _jumpShown;

    /// <summary>The entry of the jump list the page stands at (the last section whose top is above the view's); null before a frame is drawn.</summary>
    internal string? JumpHere => _here;

    /// <summary>The keys of the jump list in order: <c>group:&lt;key&gt;</c> for a group, <c>section:&lt;name&gt;</c> for the page's other sections.</summary>
    internal IReadOnlyList<string> JumpKeys => [.. DisplayJumps().Select(j => j.Key)];

    // The groups first, then the page's other sections (Setup, Desktop cat, Notifications, Grants) in the page's order. Setup stands above the groups on the
    // page, so what is not set up is seen first, yet the list is there for the groups, so they lead it: at the top of the page the mark is on Setup, below them.
    private IEnumerable<(string Key, string Title)> DisplayJumps() =>
        _jumps.Where(j => !IsOtherSection(j.Key)).Concat(_jumps.Where(j => IsOtherSection(j.Key)));

    private static bool IsOtherSection(string key) => key is "section:setup" or "section:cat" or "section:notifications" or "section:grants";

    /// <summary>Whether the last tree had the list of groups beside the settings.</summary>
    internal bool JumpListShown => _jumpShown;

    /// <summary>The room the rows have, in design units: the page's width less the list of groups when it stands beside them.</summary>
    private float RowRoom => (PageWidth ?? WideRoom) - (_jumpShown && !AuditShown ? JumpListWidth : 0f);

    private const string GroupJump = "group:";

    private Layout.Node Anchor(string key, string title, Layout.Node node)
    {
        _anchors[key] = node;
        _jumps.Add((key, title));
        return node;
    }

    /// <summary>Opens the group (or goes to the section) <paramref name="key"/> and scrolls to it on the next frame.</summary>
    internal void JumpTo(string key)
    {
        if (key.StartsWith(GroupJump, StringComparison.Ordinal) && !IsGroupOpen(key[GroupJump.Length..]))
        {
            ToggleGroup(key[GroupJump.Length..]);
        }
        _jumpTo = key;
        _jumpToTop = true;
        Changed?.Invoke();
    }

    // Scrolls to the section asked for, from the arrangement just made; true when the offset moved and the page wants painting again.
    private bool RevealJump(ImmutableArray<Layout.ArrangedNode<float>> arranged)
    {
        if (_jumpTo is not { } key)
        {
            return false;
        }
        if (!_anchors.TryGetValue(key, out var wanted))
        {
            // Not on the page (the query hides it): nothing to go to.
            _jumpTo = null;
            return false;
        }
        foreach (var a in arranged)
        {
            if (ReferenceEquals(a.Node, wanted))
            {
                _jumpTo = null;
                var before = _scroll.AtomOffset;
                var (start, _) = _scroll.ContentExtentOf(new RectF32(a.Bounds.X, a.Bounds.Y, a.Bounds.Width, a.Bounds.Height));
                // A span as tall as the view aligns by its start: the heading at the top.
                _scroll.RevealExtent(start, start + (_jumpToTop ? MathF.Max(a.Bounds.Height, _scroll.Viewport.Height + 1f) : a.Bounds.Height));
                return _scroll.AtomOffset != before;
            }
        }
        var order = _jumps.Select(j => j.Key).ToList();
        var seen = order.Select((k, i) => (k, i)).Where(j => _anchors.TryGetValue(j.k, out var n) && arranged.Any(a => ReferenceEquals(a.Node, n))).Select(j => j.i);
        if (StepToward(order.IndexOf(key), seen))
        {
            return true;
        }
        _jumpTo = null;
        return false;
    }

    // Marks where the page stands: the last arranged section whose top is at or above the top of the view.
    private void NoteHere(ImmutableArray<Layout.ArrangedNode<float>> arranged)
    {
        string? here = null;
        foreach (var (key, _) in _jumps)
        {
            if (!_anchors.TryGetValue(key, out var node))
            {
                continue;
            }
            foreach (var a in arranged)
            {
                if (ReferenceEquals(a.Node, node))
                {
                    var (start, _) = _scroll.ContentExtentOf(new RectF32(a.Bounds.X, a.Bounds.Y, a.Bounds.Width, a.Bounds.Height));
                    // A jump puts a heading under the list's own margin, which grows with the display's scale; a pixel is the layout's rounding.
                    if (start <= _scroll.Offset + _scroll.ContentInsetPx + 1f || here is null)
                    {
                        here = key;
                    }
                    break;
                }
            }
        }
        if (here is not null && here != _here)
        {
            _here = here;
            Changed?.Invoke();
        }
    }

    private Layout.Node JumpList()
    {
        var shown = DisplayJumps().ToArray();
        if (shown.Length == 0)
        {
            return Layout.Builder.Spacer().WFixed(JumpListWidth).HStar();
        }
        var rows = shown.Select(j =>
        {
            var here = j.Key == (_here ?? shown[0].Key);
            var label = Layout.Builder.Text(j.Title, 13f, here ? Bright : Body).WStar().HFixed(JumpRowHeight).WithTooltip(j.Title);
            var row = Layout.Builder.HStack(
                    Layout.Builder.Spacer().Bg(here ? Chosen : Palette.Current.Ground).WFixed(JumpMark).HStar(),
                    label)
                .WithGap(8f).CrossCenter().WStar().HFixed(JumpRowHeight)
                .BgHover(Palette.Current.RowHoverBg)
                .Follows(new HitResult.ButtonHit($"settings:jump:{j.Key}"), _ => JumpTo(j.Key))
                .Activatable(_ => JumpTo(j.Key));
            return row;
        });
        return Layout.Builder.VStack([.. rows]).WStar().HAuto().WithScroll(_jumpScroll).Pad(8f, 8f).WFixed(JumpListWidth).HStar();
    }

    // --- the settings, in their groups ---------------------------------------------------------------------------------------------------

    // <paramref name="state"/>: how the group's own thing stands, in the place of how many of its settings differ.
    private Layout.Node GroupHeading(SettingGroup group, int differ, bool open, (string Text, RGBAColor32 Ink)? state = null)
    {
        var count = state?.Text ?? (differ == 0 ? null : $"{differ} changed");
        var tip = open ? $"Fold {group.Title} away" : $"Show the settings of {group.Title}";
        var parts = new List<Layout.Node>
        {
            Layout.Builder.Icon(open ? Layout.IconKind.CaretDown : Layout.IconKind.CaretRight, 12f, Body).WFixed(16f).HStar(),
            Layout.Builder.Text(group.Title, 15f, Bright).WAuto(),
        };
        if (count is not null)
        {
            parts.Add(Layout.Builder.Text(count, 12f, state?.Ink ?? Body).WAuto());
        }
        // On the lit ground the Dim ink is 3.7:1, so the hint takes the Body ink there.
        var lit = GroupAtKeyboard == group.Key;
        var hint = WrappedProse.Of(group.Hint, 12f, lit ? Body : Dim, selectable: false).WStar().HAuto();
        // Beside the title when the page is wide; on a narrow one it goes under, with the row's whole width, so the title and count never leave it
        // a sliver where a long word would hang past the page's edge (a wrap puts one word on a line whatever the room).
        var body = RowRoom < HintBesideMin
            ? Layout.Builder.VStack(Layout.Builder.HStack([.. parts]).WithGap(10f).CrossCenter().WStar().HAuto(), hint.Pad(HintIndent, 0f)).WithGap(2f).WStar().HAuto()
            : Layout.Builder.HStack([.. parts, hint]).WithGap(10f).CrossCenter().WStar().HAuto();
        var heading = body
            .Pad(8f, 10f).WStar().HAuto()
            .Bg(lit ? Palette.Current.RowFocusBg : Palette.Current.Ground)
            .BgHover(Palette.Current.RowHoverBg)
            .Follows(new HitResult.ButtonHit($"settings:group:{group.Key}"), _ =>
            {
                _groupAt = group.Key;
                ToggleGroup(group.Key);
            })
            .Activatable(_ => ToggleGroup(group.Key))
            .WithTooltip(tip);
        return Anchor(GroupJump + group.Key, group.Title, heading);
    }

    // A setting that does not apply but is drawn (a search found it, or the person asked to see it): why it is hidden is its first line.
    private Layout.Node WithWhy(Layout.Node row, string why) =>
        Layout.Builder.VStack(WrappedProse.Of($"Hidden: {why}", 11f, Todo).HAuto().Pad(RowInset, 0f), row).WStar().HAuto();

    private Layout.Node LinkLine(string text, string action, Action onClick) =>
        Layout.Builder.Text(text, 12f, Body).WStar().HFixed(26f).Pad(RowInset, 0f)
            .BgHover(Palette.Current.RowHoverBg)
            .Follows(new HitResult.ButtonHit(action), _ => onClick())
            .Activatable(_ => onClick())
            .WithTooltip(text);

    private void GroupedSettings(SettingsPage page, string query, Action<Part, Layout.Node, string?[]> add, DateTimeOffset now)
    {
        var searching = query.Length > 0;
        var index = 0;
        void AddRow(SettingRow setting, string? why = null)
        {
            var node = SettingRowNode(setting, index++);
            add(Part.Row, why is null ? node : WithWhy(node, why), [setting.Label, setting.Detail, setting.Key]);
        }

        if (page.Groups.Length == 0)
        {
            // A node from before the groups: one list, open, as it always was.
            add(Part.Section, Anchor("section:settings", "Settings", Section("Settings", SettingsHint)), []);
            foreach (var setting in page.Settings)
            {
                AddRow(setting);
            }
            return;
        }
        foreach (var group in page.Groups)
        {
            var rows = page.Settings.Where(s => s.Group == group.Key).ToArray();
            if (rows.Length == 0)
            {
                continue;
            }
            var open = IsGroupOpen(group.Key);
            if (Remote is { } remote && rows.FirstOrDefault(r => r.Key == RemoteKeys.Setting) is { } allow)
            {
                add(Part.Section, GroupHeading(group, 0, open, RemoteState(remote)), []);
                if (open || searching)
                {
                    index++;
                    RemotePieces(allow, rows.FirstOrDefault(r => r.Key == RemoteKeys.InClaude), remote, add, now);
                }
                continue;
            }
            add(Part.Section, GroupHeading(group, rows.Count(r => r.Differs == true), open), []);
            var why = rows.ToDictionary(r => r.Key, r => SettingApplies.Why(page.Settings, r.Key));
            var hidden = rows.Where(r => why[r.Key] is not null).ToArray();
            var kept = hidden.Where(r => r.Saved is { Length: > 0 }).ToArray();
            if (searching)
            {
                // A query ignores folds and conditions: every row is a candidate, a hidden one says why.
                foreach (var setting in rows)
                {
                    AddRow(setting, why[setting.Key]);
                }
                continue;
            }
            if (!open)
            {
                continue;
            }
            var shownKept = kept.Length > 0 && HiddenShown(group.Key);
            foreach (var setting in rows)
            {
                if (why[setting.Key] is null)
                {
                    AddRow(setting);
                }
                else if (shownKept && kept.Contains(setting))
                {
                    AddRow(setting, why[setting.Key]);
                }
            }
            if (StillNeeded(page.Settings, rows) is { } needed)
            {
                add(Part.Row, Layout.Builder.Text(needed, 12f, Todo).WStar().HFixed(26f).Pad(RowInset, 0f).Selectable(), [needed]);
            }
            if (kept.Length > 0)
            {
                var text = shownKept ? HiddenShownLine(kept.Length) : HiddenLine(kept.Length);
                add(Part.Row, LinkLine(text, $"settings:hidden:{group.Key}", () => ToggleHidden(group.Key)), [text]);
            }
        }
        // A setting whose group the node did not name still shows, so none is lost.
        var strays = page.Settings.Where(s => page.Groups.All(g => g.Key != s.Group)).ToArray();
        if (strays.Length > 0)
        {
            add(Part.Section, Anchor("section:other", "Other settings", Section("Other settings", "settings the node did not put in a group")), []);
            foreach (var setting in strays)
            {
                AddRow(setting);
            }
        }
    }

    private const string SettingsHint = "the node restarts to run with a change at once; its sessions, flights and jobs carry on";
}
