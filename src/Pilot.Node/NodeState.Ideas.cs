using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public sealed partial class NodeState
{
    /// <summary>The ideas of every repo the node reads, newest first.</summary>
    public IdeaRow[] Ideas()
    {
        lock (_gate)
        {
            return _ideas;
        }
    }

    /// <summary>Every idea moved to another repo, oldest first: an old id finds the new one through <see cref="IdeaIds.Follow"/>.</summary>
    public IdeaMoveRow[] IdeaMoves()
    {
        lock (_gate)
        {
            return _ideaMoves;
        }
    }

    /// <summary>Remembers that an idea was moved, so its old id keeps resolving; a move already remembered is no delta.</summary>
    public void PutIdeaMove(IdeaMoveRow move)
    {
        lock (_gate)
        {
            if (!_ideaMoves.Contains(move))
            {
                Publish(new IdeaMovedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Move = move });
            }
        }
    }

    /// <summary>The open milestones of every repo the node reads, the earliest due first within a repo.</summary>
    public MilestoneRow[] Milestones()
    {
        lock (_gate)
        {
            return _milestones;
        }
    }

    /// <summary>The open issues of every repo the node reads, in a milestone or in none, the newest change first.</summary>
    public IssueRow[] Issues()
    {
        lock (_gate)
        {
            return _issues;
        }
    }

    /// <summary>
    /// Puts the open milestones of one repo (<paramref name="repo"/>, its folder name) as just read, leaving every other repo's as they are:
    /// a delta with all the milestones when they differ, nothing when they are the same.
    /// </summary>
    public void PutMilestones(string repo, IEnumerable<MilestoneRow> read)
    {
        lock (_gate)
        {
            var next = IssueIds.OrderMilestones([.. _milestones.Where(m => !string.Equals(m.Repo, repo, StringComparison.OrdinalIgnoreCase)), .. read]).ToArray();
            if (!next.SequenceEqual(_milestones))
            {
                Publish(new MilestonesChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Milestones = next });
            }
        }
    }

    /// <summary>
    /// Puts the open issues of one repo (<paramref name="repo"/>, its folder name) as just read, leaving every other repo's as they are:
    /// a delta with all the issues when they differ, nothing when they are the same. A row read keeps the readiness the issue's row had
    /// (<see cref="PutReadiness"/>): GitHub does not know it, so a read never takes it away. It keeps the suggestion and the Suggesting mark the same way,
    /// except that a suggestion made from an older <c>updated_at</c> than the read's turns from actionable into a note saying so (never a silent drop).
    /// </summary>
    public void PutIssues(string repo, IEnumerable<IssueRow> read)
    {
        lock (_gate)
        {
            var held = _issues.Where(i => string.Equals(i.Repo, repo, StringComparison.OrdinalIgnoreCase) && (i.Readiness is not null || i.Suggestion is not null || i.Suggesting is not null))
                .ToDictionary(i => i.Number);
            var next = IssueIds.OrderIssues([.. _issues.Where(i => !string.Equals(i.Repo, repo, StringComparison.OrdinalIgnoreCase)),
                .. read.Select(i => held.TryGetValue(i.Number, out var row) ? KeepAcrossRead(i, row) : i)]).ToArray();
            // Age moves with the clock alone: a read that changes nothing else is no delta.
            if (next.Length != _issues.Length || next.Zip(_issues).Any(pair => pair.First with { Age = "" } != pair.Second with { Age = "" }))
            {
                Publish(new IssuesChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Issues = next });
            }
        }
    }

    // What a read of GitHub leaves of the row it replaces: the node's own answers (GitHub does not know them).
    private static IssueRow KeepAcrossRead(IssueRow read, IssueRow row)
    {
        var suggestion = read.Suggestion ?? row.Suggestion;
        if (read.Suggestion is null && suggestion is { } kept && IsActionable(kept) && read.UpdatedAt > kept.Item.UpdatedAt)
        {
            suggestion = kept with { Item = kept.Item with { Milestone = null, NewMilestone = null, Note = $"#{read.Number} changed on GitHub after it was suggested: suggest again" } };
        }
        return read with { Readiness = read.Readiness ?? row.Readiness, Suggestion = suggestion, Suggesting = read.Suggesting ?? row.Suggesting };
    }

    /// <summary>Whether a kept suggestion can be accepted: it names a milestone and carries no note saying why not.</summary>
    public static bool IsActionable(IssueSuggestion suggestion) =>
        suggestion.Item.Note is null && (suggestion.Item.Milestone is not null || suggestion.Item.NewMilestone is not null);

    // Changes the rows of <paramref name="repo"/> numbered in <paramref name="numbers"/> through <paramref name="change"/>, one delta when any row differs.
    // Returns the numbers that have no row. Called with the gate not held.
    private int[] ChangeRows(string repo, IEnumerable<int> numbers, Func<IssueRow, IssueRow> change)
    {
        lock (_gate)
        {
            var next = (IssueRow[])_issues.Clone();
            var missing = new List<int>();
            var differs = false;
            foreach (var number in numbers.Distinct())
            {
                var at = Array.FindIndex(next, i => i.Number == number && string.Equals(i.Repo, repo, StringComparison.OrdinalIgnoreCase));
                if (at < 0)
                {
                    missing.Add(number);
                    continue;
                }
                var changed = change(next[at]);
                if (changed != next[at])
                {
                    next[at] = changed;
                    differs = true;
                }
            }
            if (differs)
            {
                Publish(new IssuesChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Issues = next });
            }
            return [.. missing];
        }
    }

    /// <summary>
    /// Marks the issues <paramref name="numbers"/> of <paramref name="repo"/> as being suggested for by <paramref name="who"/> under the run
    /// <paramref name="run"/> (a delta for each row that changes); returns the numbers the node has no row for. Each run writes its own mark, over
    /// any earlier one, so the answer of the earlier run leaves it standing.
    /// </summary>
    public int[] PutSuggesting(string repo, IEnumerable<int> numbers, string who, string run, string? node = null)
    {
        var since = _time.GetUtcNow();
        return ChangeRows(repo, numbers, row => row.Suggesting is { } mark && mark.Run == run ? row : row with { Suggesting = new IssueSuggesting(who, since, node, run) });
    }

    /// <summary>
    /// Keeps <paramref name="kept"/>, the answer of the run <paramref name="run"/>, on the row of issue <paramref name="number"/> and clears its
    /// Suggesting mark when that mark is the run's own; false when the node has no row for it.
    /// </summary>
    public bool PutSuggestion(string repo, int number, IssueSuggestion kept, string run) =>
        ChangeRows(repo, [number], row => row with
        {
            Suggestion = kept,
            // Only the mark this answer was asked under is cleared: a second suggest still running on the issue, by anyone, keeps its own.
            Suggesting = row.Suggesting is { } mark && mark.Run != run ? mark : null,
        }).Length == 0;

    /// <summary>Drops the suggestion and the Suggesting mark of issue <paramref name="number"/> (it was accepted, or moved); false when the node has no row for it.</summary>
    public bool ClearSuggestion(string repo, int number) =>
        ChangeRows(repo, [number], row => row with { Suggestion = null, Suggesting = null }).Length == 0;

    /// <summary>The suggestion kept on the row of issue <paramref name="number"/>; null when there is no row or none kept.</summary>
    public IssueSuggestion? SuggestionOf(string repo, int number)
    {
        lock (_gate)
        {
            return _issues.FirstOrDefault(i => i.Number == number && string.Equals(i.Repo, repo, StringComparison.OrdinalIgnoreCase))?.Suggestion;
        }
    }

    /// <summary>
    /// Keeps <paramref name="readiness"/> on the row of issue <paramref name="number"/> of <paramref name="repo"/> (a delta); false when the node has
    /// no row for it. The answer lives on the row, so it goes when the issue leaves the open ones.
    /// </summary>
    public bool PutReadiness(string repo, int number, IssueReadiness readiness)
    {
        lock (_gate)
        {
            var at = Array.FindIndex(_issues, i => i.Number == number && string.Equals(i.Repo, repo, StringComparison.OrdinalIgnoreCase));
            if (at < 0)
            {
                return false;
            }
            if (_issues[at].Readiness != readiness)
            {
                var next = (IssueRow[])_issues.Clone();
                next[at] = next[at] with { Readiness = readiness };
                Publish(new IssuesChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Issues = next });
            }
            return true;
        }
    }

    /// <summary>The summaries made, one per scope: the fleet's first, then each flight's by code.</summary>
    public SummaryRow[] Summaries()
    {
        lock (_gate)
        {
            return [.. _summaries.Values.OrderBy(s => s.Scope != SummaryRow.FleetScope).ThenBy(s => s.Scope, StringComparer.Ordinal)];
        }
    }

    /// <summary>
    /// Puts the ideas of one repo (<paramref name="repo"/>, its folder name) as just read, leaving every other repo's as they are:
    /// a delta with all the ideas when they differ, nothing when they are the same.
    /// </summary>
    public void PutIdeas(string repo, IEnumerable<IdeaRow> read)
    {
        var designRead = ReadDesigns();
        lock (_gate)
        {
            _ideasRead = true;
            var designs = Freshest(designRead);
            PutIdeasLocked([.. _ideas.Where(i => !string.Equals(i.Repo, repo, StringComparison.OrdinalIgnoreCase)), .. read], designs);
        }
    }

    /// <summary>
    /// Puts the ideas of every repo read at once: the repos named in <paramref name="repos"/> take the rows of <paramref name="read"/>
    /// (so an idea gone from GitHub goes), every other repo's rows stay.
    /// </summary>
    public void PutIdeas(IReadOnlyCollection<string> repos, IEnumerable<IdeaRow> read)
    {
        var designRead = ReadDesigns();
        lock (_gate)
        {
            _ideasRead = true;
            var designs = Freshest(designRead);
            PutIdeasLocked([.. _ideas.Where(i => !repos.Contains(i.Repo, StringComparer.OrdinalIgnoreCase)), .. read], designs);
        }
    }

    // Set by the first read of the repos' ideas since the node started: what was restored from the store is not a read (#518).
    private volatile bool _ideasRead;

    /// <summary>Whether the repos' ideas have been read from GitHub since the node started, for its row (#518).</summary>
    public bool IdeasRead => _ideasRead;

    /// <summary>The designs the node keeps (PIL1152): an idea row names the design started from it and its current version, read from here, not from GitHub.</summary>
    public Func<DesignRow[]>? Designs { get; set; }

    /// <summary>The idea key a design remembers: the repo and the idea's id, e.g. <c>pilot I381</c>.</summary>
    public static string IdeaKey(string repo, string id) => $"{repo} {id}";

    /// <summary>Reads the ideas again with the designs as they are now (a design was started or published): a delta only when a row changes.</summary>
    public void RefreshIdeaDesigns()
    {
        var designRead = ReadDesigns();
        lock (_gate)
        {
            var designs = Freshest(designRead);
            PutIdeasLocked([.. _ideas], designs);
        }
    }

    // The design rows, read from disk before the node's lock is taken (#1170 R1.4): every ideas refresh reads each design's row.json, which
    // held _gate, and so every other reader and writer of the node's state, for the length of tens of file reads.
    private (long Ticket, DesignRow[] Rows) ReadDesigns()
    {
        var ticket = Interlocked.Increment(ref _designReads);
        try
        {
            return (ticket, Designs?.Invoke() ?? []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (ticket, []);
        }
    }

    // Read outside the lock, two refreshes can end out of order: the rows of the later read stand, and an earlier read that ends after them takes the
    // later rows instead of putting its own older ones back. Called under _gate.
    private DesignRow[] Freshest((long Ticket, DesignRow[] Rows) read)
    {
        if (read.Ticket >= _designsAppliedTicket)
        {
            _designsAppliedTicket = read.Ticket;
            _designsApplied = read.Rows;
        }
        return _designsApplied;
    }

    private long _designReads;
    private long _designsAppliedTicket;
    private DesignRow[] _designsApplied = [];

    private IdeaRow[] WithDesigns(IEnumerable<IdeaRow> all, DesignRow[] designs)
    {
        var rows = all.ToArray();
        // List() is newest first; an idea lists its designs oldest first. A link follows its idea through a move or a fold (IdeaIds.Follow), so it is looked up by where the idea is now.
        var moves = _ideaMoves;
        var byIdea = new Dictionary<string, List<DesignRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in designs.Reverse())
        {
            foreach (var key in d.Ideas())
            {
                var followed = Pilot.Node.Designs.DesignStore.Followed(key, moves);
                if (!byIdea.TryGetValue(followed, out var list))
                {
                    byIdea[followed] = list = [];
                }
                if (!list.Any(x => x.Id == d.Id))
                {
                    list.Add(d);
                }
            }
        }
        return [.. rows.Select(r =>
        {
            var linked = byIdea.TryGetValue(IdeaKey(r.Repo, r.Id), out var list) ? list : [];
            var links = linked.Select(d => new IdeaDesignLink(d.ShownId, d.Title, d.Current)).ToArray();
            return r with { Designs = links, Design = links.Length > 0 ? links[0].Id : null, DesignVersion = links.Length > 0 ? links[0].Version : null };
        })];
    }

    private void PutIdeasLocked(IEnumerable<IdeaRow> all, DesignRow[] designs)
    {
        var next = IdeaIds.Order(WithDesigns(all, designs)).ToArray();
        // Age moves with the clock alone: a read that changes nothing else is no delta.
        if (next.Length != _ideas.Length || next.Zip(_ideas).Any(pair => pair.First with { Age = "", Images = [], Designs = [] } != pair.Second with { Age = "", Images = [], Designs = [] } || !pair.First.Designs.SequenceEqual(pair.Second.Designs)))
        {
            Publish(new IdeasChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Ideas = next });
        }
    }

    /// <summary>
    /// Keeps a summary, replacing the older of its scope: one delta, journaled and sent to every client. Always a delta, even for
    /// the same words, as the row says when it was made and what that cost.
    /// </summary>
    public void PutSummary(SummaryRow summary)
    {
        lock (_gate)
        {
            Publish(new SummaryChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Summary = summary });
        }
    }

    /// <summary>
    /// Closes each idea-pictures card of <paramref name="repo"/> whose idea, as read since the card was raised, has no picture left to send: its text was
    /// edited, or it was closed, on GitHub. A read older than the card says nothing.
    /// </summary>
    public void ClosePictureCardsNothingIsLeftFor(string repo, IReadOnlyCollection<IdeaRow> read)
    {
        foreach (var card in Cards(openOnly: true).Where(c => c.Kind == CardKinds.IdeaPictures))
        {
            if (IdeaIds.ReadTarget(card.Subject) is var (of, number) && string.Equals(of, repo, StringComparison.OrdinalIgnoreCase)
                && read.FirstOrDefault(i => i.Id == IdeaIds.Id(number)) is { } row && row.UpdatedAt > card.At
                && (row.State == IdeaState.Dropped || !IdeaImages.MarkLeftNames(row.Body).Contains(IdeaImages.Scheme, StringComparison.OrdinalIgnoreCase)))
            {
                CloseCardsAbout(card.Subject, "nothing is left to send", CardKinds.IdeaPictures);
            }
        }
    }
}
