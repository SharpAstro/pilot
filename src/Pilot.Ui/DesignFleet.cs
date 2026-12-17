using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// A design's row in the window with the node it came from (PIL1164), as the other pages' lines carry theirs: <see cref="Node"/> is null for this window's node while it is the only
/// one. <see cref="Key"/> tells DSN-1 of DE1 from DSN-1 of SE1 and is the bare id for this window's own designs, so what opens a design by its id still works.
/// </summary>
/// <param name="Row">The row as its node listed it.</param>
/// <param name="Node">The node it came from; null for this window's node while it is the only one.</param>
internal sealed record DesignLine(DesignRow Row, NodeMark? Node)
{
    /// <summary>The key a page, a chat and a request name the design by.</summary>
    public string Key => DesignKeys.Of(Node, Row.Id);

    /// <summary>Since when the node has not answered, its rows being as last read; null while it answers or when that is not known.</summary>
    public DateTimeOffset? AwaySince { get; init; }

    /// <summary>Whether the node of this row does not answer now: the row is as last read.</summary>
    public bool Away { get; init; }
}

/// <summary>What could not be read of a node, and why, so a node is named and never silent.</summary>
/// <param name="Node">The node.</param>
/// <param name="Why">The words: no grant, a refused grant, a node too old to know the verb, never read yet, or not answering.</param>
/// <param name="Since">Since when it has not answered; null when it never did or the reason is not about answering.</param>
internal sealed record DesignNodeNote(NodeMark Node, string Why, DateTimeOffset? Since = null)
{
    /// <summary>Whether the cure is a grant: the node is watched, not commanded, or refused the grant it was given. The page then offers Connect.</summary>
    public bool NeedsGrant => Why == DesignNodeReads.NoGrant(Node) || Why == DesignNodeReads.Refused(Node);
}

/// <summary>The one key of a design across the fleet.</summary>
internal static class DesignKeys
{
    /// <summary>The key of design <paramref name="id"/> on <paramref name="node"/>: the bare id for this window's node (or none), else <c>&lt;node key&gt;/&lt;id&gt;</c>.</summary>
    public static string Of(NodeMark? node, string id) => node is null or { Here: true } ? id : $"{node.Key}/{id}";

    /// <summary>The design's id in <paramref name="key"/>: what follows the last <c>/</c>, an id having none.</summary>
    public static string IdOf(string key) => key[(key.LastIndexOf('/') + 1)..];
}

/// <summary>What one node last said of its designs, one immutable value swapped whole.</summary>
/// <param name="Rows">Its list as last read; null before it was ever read.</param>
/// <param name="Reason">Why the last read failed: no grant, refused, too old, not answering; null when it succeeded.</param>
/// <param name="Since">When the node first failed to answer, for a node not answering; null otherwise.</param>
internal sealed record NodeDesigns(DesignRow[]? Rows, string? Reason, DateTimeOffset? Since)
{
    /// <summary>Whether the node's rows are as of its last answer: it answers now.</summary>
    public bool Answers => Reason is null && Rows is not null;
}

/// <summary>The merge of every node's designs into one list.</summary>
internal static class DesignFleet
{
    /// <summary>
    /// Merges <paramref name="nodes"/> (this window's first; the nodes the window shows, with what each last said). One design seen twice is one row: a node mirrors another's designs
    /// from their GitHub issues, so the same issue comes from several nodes. The maker's own row (<see cref="DesignRow.MadeOn"/> null) wins while its node answers; else a mirror
    /// from a node that answers, this window's first; else the maker's row as last read. Newest first.
    /// </summary>
    public static IReadOnlyList<DesignLine> Merge(IReadOnlyList<(NodeMark Mark, NodeMark? Shown, NodeDesigns Said)> nodes)
    {
        var candidates = new List<(DesignLine Line, int Rank, int Order)>();
        for (var n = 0; n < nodes.Count; n++)
        {
            var (mark, shown, said) = nodes[n];
            foreach (var row in said.Rows ?? [])
            {
                var answers = said.Answers;
                var rank = (answers, row.MadeOn is null) switch
                {
                    (true, true) => 0,
                    (true, false) => mark.Here ? 1 : 2,
                    (false, true) => 3,
                    _ => 4,
                };
                candidates.Add((new DesignLine(row, shown) { Away = !answers, AwaySince = answers ? null : said.Since }, rank, n));
            }
        }
        var winners = candidates
            .GroupBy(c => c.Line.Row is { IssueRepo.Length: > 0, IssueNumber: { } number } row ? (object)(row.IssueRepo.ToLowerInvariant(), number) : c)
            .Select(g => g.OrderBy(c => c.Rank).ThenBy(c => c.Order).First())
            .OrderBy(c => c.Order)
            .Select(c => c.Line);
        return [.. winners.OrderByDescending(l => l.Row.At ?? DateTimeOffset.MinValue)];
    }
}
