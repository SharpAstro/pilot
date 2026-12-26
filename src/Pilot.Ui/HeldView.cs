using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The nodes this user is paired with as the dashboard reads them: one is found by its machine name (<c>SE1</c>), not the address a row was heard at, so a node
/// that changed network keeps its pairing, its Held mark and its steering.
/// </summary>
internal sealed class HeldView(IReadOnlyList<HeldGrant> entries)
{
    public static readonly HeldView None = new([]);

    public IReadOnlyList<HeldGrant> Entries => entries;

    private static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The node's machine name: its own word (<c>MachinePrefix</c>) once heard, else the machine its beacon announced; null before either.</summary>
    public static string? NameOf(NodeSummary summary, string? announcedMachine) =>
        summary.Node is { MachinePrefix.Length: > 0 } node ? node.MachinePrefix : announcedMachine is { Length: > 0 } ? announcedMachine : null;

    /// <summary>
    /// The entry for the node called <paramref name="name"/>, and while that is not known the one whose address is <paramref name="where"/>. An entry of another name is not it: that node
    /// had the address before, and what is held for it is not this one's.
    /// </summary>
    public HeldGrant? Find(string where, string? name) =>
        name is not null ? entries.FirstOrDefault(e => Same(e.Name, name)) : entries.FirstOrDefault(e => e.Address.Length > 0 && Same(e.Address, where));

    /// <summary>
    /// The nodes to know: every held entry at its hint, except one whose name the LAN announces at another address (that node moved, and is
    /// watched where it is now) and one at whose address it announces another node, and every node heard on the LAN with its machine name.
    /// </summary>
    /// <remarks>
    /// An <paramref name="ssh"/> entry (a node reached over an SSH forward, PIL672) is known at its forward under its name, as a LAN node is,
    /// without a grant. A held grant of the same name is not known a second time at its hint: the forward wins, unless the LAN announces that node
    /// now (the same order <c>HeldTokenFleet</c> uses), in which case the LAN's address is the one watched and the forward is left out. A node that was paired through its forward is
    /// watched there, whatever the LAN announces under its name.
    /// </remarks>
    internal static IEnumerable<(string Endpoint, string? Name, string? Machine)> Known(IReadOnlyList<HeldGrant> entries, IReadOnlyList<LanNode> lan, IReadOnlyList<SshNode>? ssh = null)
    {
        ssh ??= [];
        lan = [.. lan.Where(n => !entries.Any(e => Same(e.Name, n.Machine) && ssh.Any(s => Same(s.Local, e.Address))))];
        var forwards = ssh.Where(s => !lan.Any(n => Same(n.Machine, s.Name))).ToList();
        return entries.Where(e => e.Address.Length > 0 && !lan.Any(n => Same(n.Machine, e.Name) && !Same(n.Endpoint, e.Address)) && !forwards.Any(s => Same(s.Name, e.Name))
                && !lan.Any(n => Same(n.Endpoint, e.Address) && n.Machine is { Length: > 0 } && !Same(n.Machine, e.Name)))
            .Select(e => (e.Address, (string?)null, (string?)e.Name))
            .Concat(forwards.Select(s => (s.Local, (string?)null, (string?)s.Name)))
            .Concat(lan.Select(n => (n.Endpoint, (string?)n.Name, n.Machine)));
    }

    public bool Holds(string where, string? name) => Find(where, name) is not null;

    public string? TokenFor(string where, string? name) => Find(where, name)?.Token;

    /// <summary>What is held now under <paramref name="key"/>, a node's name or, for one that has not said it, its address.</summary>
    public string? HeldUnder(string key) => (entries.FirstOrDefault(e => Same(e.Name, key)) ?? entries.FirstOrDefault(e => e.Address.Length > 0 && Same(e.Address, key)))?.Token;
}
