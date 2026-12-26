using System.Collections.Immutable;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

// A flight page's sessions, waits and per-leg block, split out of FlightsView.Detail.cs to keep it under the file size limit.
internal sealed partial class FlightsView<TSurface>
{
    // A session as a link: name, model and effort, state (or how it ended and when) in words; dead with the stale tooltip while its node is unreachable.
    private Layout.Node SessionLink(FlightLine line, string? leg, LegSessionLine s, bool earlier)
    {
        var text = $"{s.Name} · {s.Model} · {s.Ended ?? s.State}";
        var tip = leg is null ? null : line.TipOf(leg);
        var hit = leg is null ? $"flight:{line.Code}:flight-session:{s.Row.Id}" : $"flight:{line.Code}:leg:{leg}:session:{s.Row.Id}";
        if (OnSession is not { } open)
        {
            return Layout.Builder.Text(text, 12f, earlier ? Dim : Body).WAuto().Selectable().WithLegTip(null, tip);
        }
        var row = s.Row;
        if (line.Stale is not null)
        {
            return OwnThenLeg(CardsView<TSurface>.Dead(text), StaleWhy(line), tip);
        }
        return Layout.Builder.Button(text, Layout.ButtonKind.Standard, () => open(row, line.Node), UiThemes.Current, hit: new HitResult.ButtonHit(hit)).WAuto().WithLegTip(null, tip);
    }

    // The sessions of a leg (leg set) or of the flight (planner and reviewer), one line each, labelled with the role; the current one first, earlier ones dim.
    private IEnumerable<Layout.Node> SessionRows(FlightLine line, IReadOnlyList<LegSessionLine> sessions, string? leg)
    {
        foreach (var s in sessions)
        {
            var label = char.ToUpperInvariant(s.Role[0]) + s.Role[1..];
            yield return FlowRow.Of(6f, 10f, [Layout.Builder.Text(label, 11f, Faint).WFixed(DetailLabelWidth), SessionLink(line, leg, s, false)]);
        }
    }

    // "Waits for": each follow-up's flight as a link in chain order with its state in words, then what happens next. The row wraps at a narrow width, each part whole.
    private Layout.Node WaitsRow(FlightLine line, LegWaitsFor waits)
    {
        var parts = new List<Layout.Node> { Layout.Builder.Text("Waits for", 11f, Faint).WFixed(DetailLabelWidth) };
        for (var i = 0; i < waits.Items.Count; i++)
        {
            var item = waits.Items[i];
            if (i > 0)
            {
                parts.Add(Layout.Builder.Text(LegWaitsFor.Separator, 12f, Dim).WAuto());
            }
            if (!item.Known)
            {
                // Its flight is not in the snapshot, so there is nothing to open: plain text, not a link that does nothing.
                parts.Add(Layout.Builder.Text(item.Text, 12f, Body).WAuto().Selectable().WithTooltip($"{item.Code}: {item.State}"));
                continue;
            }
            var open = item.Code;
            // The state in the tooltip already names a peer's node, so the node is said once.
            parts.Add(Layout.Builder.Text(item.Text, 12f, P.Link).WAuto().BgHover(RowHoverBg)
                .Follows(new HitResult.ButtonHit($"flight:{line.Code}:wait:{item.Code}"), _ => OpenDetail(open))
                .WithTooltip($"{item.Code}: {item.State}"));
        }
        parts.Add(Layout.Builder.Text(": " + waits.Tail, 12f, Body).WAuto().Selectable());
        return FlowRow.Of(4f, 6f, parts);
    }

    private Layout.Node LegBlock(FlightLine line, LegDetail leg)
    {
        var code = line.Code;
        var color = LegColor(leg.Row);
        var names = NamesOf(line);
        var head = new List<Layout.Node>
        {
            WrappedProse.Of($"{leg.Order}. {leg.Name}", 15f, Bright, selectable: true).WAuto().WithLegTip(null, LegTip.Of(leg.Row, line)),
            Layout.Builder.Text(leg.State, 13f, color).WAuto().Selectable(),
        };
        if (leg.StepsText is { } steps)
        {
            head.Add(Layout.Builder.Text(steps, 12f, Dim).WAuto().Selectable());
        }
        if (leg.GoArounds is { } goArounds)
        {
            head.Add(Layout.Builder.Text(goArounds, 12f, Held).WAuto().Selectable());
        }
        if (leg.Attempt is { } attempt)
        {
            head.Add(Layout.Builder.Text(attempt, 12f, Dim).WAuto().Selectable());
        }
        if (leg.Times is { } times)
        {
            // Started, finished and how long it took (#259), wrapped by the head's FlowRow, never cut.
            head.Add(WrappedProse.Of(times, 12f, Dim, selectable: true).WAuto());
        }

        var rows = new List<Layout.Node> { FlowRow.Of(4f, 12f, head) };
        if (leg.Session is { } current)
        {
            rows.Add(FlowRow.Of(6f, 10f, [Layout.Builder.Text("session", 11f, Faint).WFixed(DetailLabelWidth), SessionLink(line, leg.Name, current, false)]));
        }
        foreach (var old in leg.Earlier)
        {
            rows.Add(FlowRow.Of(6f, 10f, [Layout.Builder.Text("earlier", 11f, Faint).WFixed(DetailLabelWidth), SessionLink(line, leg.Name, old, true)]));
        }
        rows.Add(Field("Goal", leg.Goal, names));
        rows.Add(Field("Done when", leg.DoneWhen, names));
        if (leg.Check is { } check)
        {
            rows.Add(Field("Check", check, names, Dim));
        }
        // PIL987: which side the check ran on and why, in the node's words, wrapped whole; the CI run is a link that leaves the app.
        if (leg.Side is { } side)
        {
            rows.Add(Field("Check side", side, names, Dim));
            if (leg.SideUrl is { } runUrl)
            {
                rows.Add(FlowRow.Of(2f, 10f, [Layout.Builder.Text("CI run", 11f, Faint).WFixed(DetailLabelWidth), Link("CI run", runUrl, $"check-run:{code}:{leg.Name}").WAuto()]));
            }
        }
        foreach (var step in leg.Steps)
        {
            rows.Add(Labelled(Layout.Builder.Text(step.Done ? "[x]" : "[ ]", 12f, step.Done ? Flying : Dim).Selectable(), 28f, 8f, Prose(step.Text, 12f, step.Done ? Dim : Body, names)));
        }
        if (leg.Waits is { } waits)
        {
            rows.Add(WaitsRow(line, waits));
        }
        if (leg.Report is { } report)
        {
            rows.Add(Field(leg.Row.State == LegState.Failed ? "Why it failed" : leg.Row.Hold is not null ? "Holding" : "Report", report, names, leg.Row.State == LegState.Failed ? Failed : leg.Row.Hold is not null ? Held : Body));
        }
        foreach (var artifact in leg.Artifacts)
        {
            var links = new List<Layout.Node>
            {
                Layout.Builder.Text("artifact", 11f, Faint).WFixed(DetailLabelWidth),
                ArtifactLink(line, artifact.Title, artifact.Location, artifact.MadeOn, $"artifact:{code}:{leg.Name}:{artifact.Title}", LegOfTitle(line, artifact.Title)).WAuto(),
            };
            if (artifact.Folder is { } folder)
            {
                links.Add(ArtifactLink(line, "folder", folder, artifact.MadeOn, $"artifact-folder:{code}:{leg.Name}:{artifact.Title}").WAuto());
            }
            rows.Add(FlowRow.Of(2f, 10f, links));
            var where = $"{artifact.When} · {artifact.Location}";
            rows.Add(Layout.Builder.Text(where, 11f, Faint, trim: TextTrim.Start).WithTooltip(where).RowH(20f).Selectable());
        }
        var block = Layout.Builder.VStack([.. rows])
            .WithGap(4f)
            .Pad(12f, 8f)
            .Bg(PanelBg)
            .WStar()
            .HAuto();
        _legBlocks[leg.Name] = block;
        return block;
    }

    private const float DetailLabelWidth = 76f;

    private Layout.Node Field(string label, string text, LegText names, RGBAColor32? color = null) =>
        Labelled(Layout.Builder.Text(label, 11f, Faint), DetailLabelWidth, 10f, Prose(text, 13f, color ?? Body, names));

    /// <summary>
    /// A label beside wrapped text, as a two-column grid with rows as tall as their content: a grid measures each cell at
    /// its own column's width, where a stack measured the text as if it had the label's room too, so it came out a line
    /// short and ran into the row under it (Goal over Done when, and the last row cut off at the end of the scroll).
    /// </summary>
    private static Layout.Node Labelled(Layout.Node label, float labelWidth, float gap, Layout.Node text) =>
        Layout.Builder.Grid(2, label, text)
            .WithColumns(Layout.Sizing.Fixed(labelWidth), Layout.Sizing.Star())
            .WithGaps(0f, gap)
            .WithAutoRows()
            .WStar()
            .HAuto();
}
