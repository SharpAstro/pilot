using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The held grants as the dashboard reads them: a node's is found by its machine name (<c>SE1</c>), not the address a row was heard at, so a node
/// that changed network keeps its grant, its Held mark and its steering. An entry of the old file has no name and is found by its address. A token is good at the
/// end of its SSH forward on this machine only (<see cref="HeldGrant.GoesTo"/>).
/// </summary>
internal sealed class HeldView(IReadOnlyList<HeldGrant> entries, IReadOnlyList<HeldGrant>? outOfUse = null)
{
    public static readonly HeldView None = new([]);

    public IReadOnlyList<HeldGrant> Entries => entries;

    /// <summary>The entries whose tokens are out of use: they hold nothing here (<see cref="Find"/>), and their nodes are ones to pair with.</summary>
    public IReadOnlyList<HeldGrant> OutOfUse => outOfUse ?? [];

    /// <summary>Whether a token out of use is kept for the node at <paramref name="where"/> or called <paramref name="name"/>.</summary>
    public bool KeptOutOfUse(string where, string? name) => OutOfUse.Any(e => Same(e.Name, name) || Same(e.Address, where));

    private static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The node's machine name: its own word (<c>MachinePrefix</c>) once heard, else the machine its beacon announced; null before either.</summary>
    public static string? NameOf(NodeSummary summary, string? announcedMachine) =>
        summary.Node is { MachinePrefix.Length: > 0 } node ? node.MachinePrefix : announcedMachine is { Length: > 0 } ? announcedMachine : null;

    /// <summary>What the row of a paired node says that it is, while the node has not said so itself (<c>SE1 · DESKTOP-7</c>): what it is held under, whatever is announced where it is.</summary>
    public static string TitleOf(HeldGrant paired) => paired.Host is { Length: > 0 } host ? $"{paired.Name} · {host}" : paired.Key;

    /// <summary>
    /// The entry for the node called <paramref name="name"/> (when known), else the one whose address is <paramref name="where"/>. An entry of another name is not it: that node
    /// had the address before, and what is held for it is neither sent to this one nor asked of it. Nor is a token for a node seen anywhere but at its SSH forward.
    /// </summary>
    public HeldGrant? Find(string where, string? name) =>
        (name is null ? null : entries.FirstOrDefault(e => Same(e.Name, name) && e.GoesTo(where)))
        ?? entries.FirstOrDefault(e => e.Address.Length > 0 && Same(e.Address, where) && (name is null || e.Name is null));

    /// <summary>
    /// The nodes to know: every paired one once, whatever the LAN announces, at the end of its SSH forward or where it was proved last, or by its name alone when it is nowhere on record (its connection finds it,
    /// <see cref="Pilot.Commands.Whereabouts"/>); then the others that something is held for, and every node heard on the LAN with its name. A paired one is known with no announced name: that is how
    /// <see cref="FleetWatch.Know(IEnumerable{ValueTuple{string, string, string}})"/> tells it from what is announced as it.
    /// </summary>
    /// <remarks>
    /// An <paramref name="ssh"/> entry (a node reached over an SSH forward, PIL672) is known at its forward under its name, as a LAN node is,
    /// without a grant, unless the LAN announces that node now. A node held by a token is
    /// watched where the token goes, at its forward, whatever the LAN announces: at the LAN's address it could not be commanded.
    /// An entry whose token is <paramref name="outOfUse"/> is known at its hint, unless the LAN announces its node somewhere else or another one there, so that its node, which may be on no network this machine hears,
    /// keeps a row to pair from.
    /// </remarks>
    internal static IEnumerable<(string Endpoint, string? Name, string? Machine)> Known(IReadOnlyList<HeldGrant> entries, IReadOnlyList<LanNode> lan, IReadOnlyList<SshNode>? ssh = null,
        IReadOnlyList<HeldGrant>? outOfUse = null)
    {
        ssh ??= [];
        var paired = entries.Where(e => e.Paired).Select(e => (Entry: e, Forward: ssh.FirstOrDefault(s => Same(s.Name, e.Name)))).ToList();
        lan = [.. lan.Where(n => !entries.Any(e => !e.Paired && Same(e.Name, n.Machine) && (NodeClient.IsLoopback(e.Address) || ssh.Any(s => Same(s.Name, e.Name)))))];
        var forwards = ssh.Where(s => !lan.Any(n => Same(n.Machine, s.Name)) && !paired.Any(p => p.Forward == s)).ToList();
        return paired.Select(p => (p.Forward?.Local ?? (p.Entry.Address.Length > 0 ? p.Entry.Address : p.Entry.Key), (string?)null, p.Forward?.Name ?? p.Entry.Name))
            .Concat(entries.Where(e => !e.Paired).Concat(outOfUse ?? []).Where(e => e.Address.Length > 0 && !lan.Any(n => Same(n.Machine, e.Name) && !Same(n.Endpoint, e.Address)) && !forwards.Any(s => Same(s.Name, e.Name))
                && !(e.Name is not null && lan.Any(n => Same(n.Endpoint, e.Address) && n.Machine is { Length: > 0 } && !Same(n.Machine, e.Name))))
                .Select(e => (e.Address, (string?)null, e.Name)))
            .Concat(forwards.Select(s => (s.Local, (string?)null, (string?)s.Name)))
            .Concat(lan.Select(n => (n.Endpoint, (string?)n.Name, n.Machine)));
    }

    public bool Holds(string where, string? name) => Find(where, name) is not null;

    public string? TokenFor(string where, string? name) => Find(where, name)?.Token;

    /// <summary>What is held now under <paramref name="key"/>, a node's name or, for one that has not said it, its address.</summary>
    public string? HeldUnder(string key) => (entries.FirstOrDefault(e => Same(e.Name, key)) ?? entries.FirstOrDefault(e => e.Address.Length > 0 && Same(e.Address, key)))?.Token;

    /// <summary>
    /// The address of an old (unnamed) entry that a node of <paramref name="name"/> at <paramref name="where"/> may have moved from: none when the node has an
    /// entry, or when the old address answers (is in <paramref name="reached"/>) or was already offered to another row (<paramref name="spoken"/>).
    /// </summary>
    public static string? OldAddress(IReadOnlyList<HeldGrant> entries, string where, string name, ISet<string> reached, ISet<string> spoken)
    {
        if (entries.Any(e => Same(e.Name, name) || Same(e.Address, where)))
        {
            return null;
        }
        return entries.FirstOrDefault(e => e.Name is null && e.Address.Length > 0 && !reached.Contains(e.Address) && !spoken.Contains(e.Address))?.Address;
    }
}
