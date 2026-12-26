using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// A plane (a worktree) as a link, decided in one place (PIL261): on this node, with a host that can open a folder, its text is a link that opens
/// the folder the platform's way (the file manager) and ends in <see cref="Followable.Away"/>; a plane of another node is on that machine, so its text
/// is dim, has no click and says where to open it, with or without an opener; a plane of this node in a host with no opener (a window on a node of another machine among them) is plain selectable text. Right-click offers Copy path on every one of them wherever the host
/// has a clipboard. The Repos page's worktree rows build theirs here, and a menu's entry for a folder is <see cref="MenuItem"/>, by the same rule.
/// </summary>
internal static class PlaneLink
{
    /// <summary>What a link's menu copies.</summary>
    public const string CopyPathLabel = "Copy path";

    /// <summary>Whether a plane of <paramref name="node"/> is on this machine: no node mark (a page of one node) or this window's own.</summary>
    public static bool IsHere(NodeMark? node) => node is null or { Here: true };

    /// <summary>Whether a flight has a plane to show: it has not landed and names a worktree. The one rule of the flight's page, its row's panel and its menu.</summary>
    public static bool HasPlane(FlightRow flight) => flight.State != FlightState.Landed && flight.Worktree.Length > 0;

    /// <summary>The folder's own name, the text of a plane's link (the whole path is its tooltip).</summary>
    public static string NameOf(string path) => Path.GetFileName(path.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : path;

    /// <summary>The words of a plane of another node, which this window cannot open (<see cref="FileOpening"/>'s, for a folder).</summary>
    public static string ElsewhereTip(NodeMark node, string path) => ElsewhereTip(node.Name, path);

    /// <summary>As <see cref="ElsewhereTip(NodeMark, string)"/>, for a node known by its name alone.</summary>
    public static string ElsewhereTip(string node, string path) =>
        $"{path} is on {node}'s machine, not this one. Open it from {node}'s own window.";

    /// <summary>A menu's entry that opens the folder at <paramref name="path"/> of <paramref name="node"/>. One of another node is shown and dead, and its tooltip says where the folder is.</summary>
    public static DropdownItem<string> MenuItem(string label, string value, string path, NodeMark? node, Action<OwnPath> open) =>
        OwnPath.Of(node, path) is { } here ? new DropdownItem<string>(label, value) { OnChoose = () => open(here) }
        : DropdownItem<string>.Disabled(label, value, node is { Here: false } ? ElsewhereTip(node, path) : "it names no folder");

    /// <summary>
    /// <paramref name="text"/> as the link for the plane at <paramref name="path"/> of <paramref name="node"/>, whose hit is <paramref name="action"/>:
    /// one line ending in an ellipsis where it is cut, with the whole path as its tooltip.
    /// </summary>
    public static Layout.Node Of(LinkMenu links, string action, string text, string path, NodeMark? node, Action<OwnPath>? open,
        RGBAColor32 color, RGBAColor32 dim, RGBAColor32 hover, float size = 11f)
    {
        if (node is { Here: false })
        {
            return links.OnLink(Layout.Builder.Text(text, size, dim).WithTooltip(ElsewhereTip(node, path)), path, PlaneLink.CopyPathLabel);
        }
        if (open is null || OwnPath.Of(node, path) is not { } here)
        {
            return links.OnLink(Layout.Builder.Text(text, size, dim).Selectable().WithTooltip(path), path, PlaneLink.CopyPathLabel);
        }
        // The ↗ in a cell of its own after the name, as the Pull requests page's repo header has it: a long name is cut to an ellipsis and the mark
        // still shows; appended to the text, the cut took it too. Both cells are content-capped, so a short name's link is no wider than it.
        var link = Layout.Builder.HStack(
                Layout.Builder.Text(text, size, color).WStarUpToContent().HStar(),
                Layout.Builder.Text(Followable.Away.Trim(), size, color).WAuto().HStar())
            .WithGap(2f)
            .WStarUpToContent()
            .BgHover(hover)
            .Follows(new HitResult.ButtonHit(action), _ => open(here))
            .WithTooltip($"Open {path} in the file manager");
        return links.OnLink(link, path, PlaneLink.CopyPathLabel);
    }
}
