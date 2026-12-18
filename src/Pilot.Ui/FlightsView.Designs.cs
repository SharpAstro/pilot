using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

// The flight's designs (PIL1185): "DSN-3 is now v4; this flight builds v3" with Re-plan on v4, from the one declared notice.
internal sealed partial class FlightsView<TSurface>
{
    /// <summary>This window's node's designs: setting them replaces <see cref="DesignLines"/> with lines of this node. Empty where the host has none.</summary>
    public IReadOnlyList<DesignRow> Designs
    {
        get => [.. DesignLines.Where(l => DesignMatch.SameNode(l.Node, null)).Select(l => l.Row)];
        set => DesignLines = DesignMatch.Here(value);
    }

    /// <summary>
    /// Every node's designs, as the Designs page reads them (PIL1164): what a flight's recorded versions are compared with. A flight is compared with the designs of its own node where it
    /// names one by the local key, and with any node's where it names it by the repo-relative id (<see cref="DesignMatch"/>). Empty where the host has none.
    /// </summary>
    public IReadOnlyList<DesignLine> DesignLines { get; set; } = [];

    /// <summary>Sets <see cref="Designs"/> (null leaves it empty) and returns the view, for a host that builds the page's tree in one expression.</summary>
    public FlightsView<TSurface> WithDesigns(IReadOnlyList<DesignRow>? designs)
    {
        Designs = designs ?? [];
        return this;
    }

    // One notice a design with a newer version, each with its button (dead while the flight's node is unreachable, "…" while the node has the press).
    private IEnumerable<Layout.Node> DesignNotices(FlightLine line)
    {
        foreach (var newer in DesignVersionNotice.For(line.Row, DesignLines, line.Node))
        {
            var n = newer;
            var label = DesignVersionNotice.ReplanLabel(n);
            var hit = $"flight:{line.Code}:replan:{n.Design}";
            Layout.Node? button = null;
            if (CanCommand && OnAction is not null)
            {
                button = line.Stale is null
                    ? Presses.Button(line.Code, hit,
                        () => Layout.Builder.Button(label, Layout.ButtonKind.Standard, () => _ = Run(DesignVersionNotice.Action(line.Code, n) with { Node = line.Node }, line.Code, hit), UiThemes.Current, hit: new HitResult.ButtonHit(hit)).WithTooltip(DesignVersionNotice.ReplanTip(line.Code, n)),
                        pressed => CardsView<TSurface>.Dead(pressed ? $"{label} …" : label))
                    : CardsView<TSurface>.Dead(label).WithTooltip(StaleWhy(line));
            }
            yield return DesignVersionNotice.Row(n, P, button);
        }
    }
}
