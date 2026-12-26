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

    /// <summary>What the row of a paired node says that it is, while the node has not said so itself (<c>SE1 · DESKTOP-7</c>): what it is held under, whatever is announced where it is.</summary>
    public static string TitleOf(HeldGrant paired) => paired.Host is { Length: > 0 } host ? $"{paired.Name} · {host}" : paired.Name;

    /// <summary>
    /// The entry for the node called <paramref name="name"/>, and while that is not known the one whose address is <paramref name="where"/>. An entry of another name is not it: that node
    /// had the address before, and what is held for it is not this one's.
    /// </summary>
    public HeldGrant? Find(string where, string? name) =>
        name is not null ? entries.FirstOrDefault(e => Same(e.Name, name)) : entries.FirstOrDefault(e => e.Address.Length > 0 && Same(e.Address, where));

    /// <summary>
    /// The nodes to know: every paired one once, whatever the LAN announces, at the end of its SSH forward or where it was proved last, or by its name alone when it is nowhere on record (its connection finds it,
    /// <see cref="Pilot.Commands.Whereabouts"/>); then every forward to one that this machine is not paired with, and every node heard on the LAN with its name. A paired one is known with no announced name: that is how
    /// <see cref="FleetWatch.Know(IEnumerable{ValueTuple{string, string, string}})"/> tells it from what is announced as it.
    /// </summary>
    /// <remarks>
    /// An <paramref name="ssh"/> entry (a node reached over an SSH forward, PIL672) is known at its forward under its name, as a LAN node is,
    /// without a grant, unless the LAN announces that node now.
    /// </remarks>
    internal static IEnumerable<(string Endpoint, string? Name, string? Machine)> Known(IReadOnlyList<HeldGrant> entries, IReadOnlyList<LanNode> lan, IReadOnlyList<SshNode>? ssh = null)
    {
        ssh ??= [];
        var paired = entries.Select(e => (Entry: e, Forward: ssh.FirstOrDefault(s => Same(s.Name, e.Name)))).ToList();
        var forwards = ssh.Where(s => !lan.Any(n => Same(n.Machine, s.Name)) && !paired.Any(p => p.Forward == s)).ToList();
        return paired.Select(p => (p.Forward?.Local ?? (p.Entry.Address.Length > 0 ? p.Entry.Address : p.Entry.Name), (string?)null, (string?)(p.Forward?.Name ?? p.Entry.Name)))
            .Concat(forwards.Select(s => (s.Local, (string?)null, (string?)s.Name)))
            .Concat(lan.Select(n => (n.Endpoint, (string?)n.Name, n.Machine)));
    }

    public bool Holds(string where, string? name) => Find(where, name) is not null;

    public string? TokenFor(string where, string? name) => Find(where, name)?.Token;

    /// <summary>What is held now under <paramref name="key"/>, a node's name or, for one that has not said it, its address.</summary>
    public string? HeldUnder(string key) => (entries.FirstOrDefault(e => Same(e.Name, key)) ?? entries.FirstOrDefault(e => e.Address.Length > 0 && Same(e.Address, key)))?.Token;
}
