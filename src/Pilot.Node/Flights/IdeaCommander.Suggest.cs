using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The verbs that judge and sort the open issues of a repo, ideas among them: <c>check-ready</c>, <c>suggest-milestones</c> and
/// <c>accept-milestones</c>. The first two ask Claude and write nothing to GitHub; only accepting moves an issue, through the guarded move
/// <c>set-milestone</c> makes.
/// </summary>
public sealed partial class IdeaCommander
{
    /// <summary>How many issues of a section are suggested for at once: what Claude can weigh in one answer.</summary>
    public const int SectionLimit = 25;

    /// <summary>The repo and issue number an issue or idea target names; refused for any other.</summary>
    private async Task<(string Name, string Path, int Number)> IssueTargetAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        if (IssueIds.ReadTarget(command.Target) is { } issue)
        {
            var (name, path) = await MilestoneRepoOfAsync(command.Verb, issue.Repo, cancellationToken);
            return (name, path, issue.Number);
        }
        if (IdeaIds.ReadTarget(command.Target) is { } idea)
        {
            return await ResolveAsync(idea.Repo, idea.Number, cancellationToken);
        }
        throw new FlightException($"{command.Verb} takes an issue target, {Verbs.IssueTargetPrefix}<repo>/#<issue number> (or an idea's, {Verbs.IdeaTargetPrefix}<repo>/I<n>), not {command.Target}");
    }

    /// <summary>
    /// <see cref="RepoOfAsync"/>, but for the milestone verbs a repo this node does not read is refused naming the node: the suggestion is this node's, and another node may read the repo.
    /// </summary>
    private async Task<(string Name, string Path)> MilestoneRepoOfAsync(string verb, string given, CancellationToken cancellationToken)
    {
        try
        {
            return await RepoOfAsync(given, cancellationToken);
        }
        catch (FlightException ex) when (verb is Verbs.SuggestMilestones or Verbs.AcceptMilestones or Verbs.DeclineMilestones && Machine is { Length: > 0 } machine)
        {
            throw new FlightException($"{machine} does not read {given}: {ex.Message}");
        }
    }

    /// <summary>What the node.log line says of an answer: each issue's result, or the refusal.</summary>
    private static string MilestoneOutcome(CommandRequest command, CommandResult result)
    {
        if (result.Error is { } error)
        {
            return command.Verb == Verbs.AcceptMilestones && error.Contains("not moved:", StringComparison.Ordinal) ? error : $"refused: {error}";
        }
        switch (command.Verb)
        {
            case Verbs.SuggestMilestones when result.Suggestions is { } suggested:
                var parts = suggested.Items.Select(i => $"#{i.Number.ToString(CultureInfo.InvariantCulture)} " + (i.Note is { } note
                    ? $"none: {note}"
                    : $"suggested {(i.NewMilestone is { } fresh ? $"new {fresh}" : i.Milestone)}")).ToList();
                if (parts.Count == 0)
                {
                    parts.Add($"none: {suggested.Note}");
                }
                return string.Join("; ", parts);
            case Verbs.AcceptMilestones:
                return $"moved {result.Made}";
            case Verbs.DeclineMilestones:
                return $"declined {result.Made}";
            default:
                return "done";
        }
    }

    /// <summary>
    /// <c>decline-milestones issue/&lt;repo&gt;/#&lt;n&gt;</c> or <c>repo/&lt;repo&gt; &lt;n&gt;…</c>: the suggestion (or note) kept on each issue's row is dropped, so every
    /// window sees the refusal and a later accept is refused. Nothing is written to GitHub. Each issue with none kept is refused by name, and the others are not declined.
    /// </summary>
    private async Task<CommandResult> DeclineMilestonesAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        string name;
        int[] numbers;
        var args = command.Args ?? [];
        if (command.Target.StartsWith(Verbs.RepoTargetPrefix, StringComparison.Ordinal) && command.Target.Length > Verbs.RepoTargetPrefix.Length)
        {
            (name, _) = await MilestoneRepoOfAsync(command.Verb, command.Target[Verbs.RepoTargetPrefix.Length..], cancellationToken);
            if (args.Length == 0)
            {
                throw new FlightException("decline-milestones on a repo needs the numbers of the issues to decline");
            }
            numbers = [.. args.Select(a => IssueIds.Parse(a)?.Number ?? throw new FlightException($"{a} is no issue: write #12 or 12"))];
        }
        else
        {
            var (repoName, _, number) = await IssueTargetAsync(command, cancellationToken);
            (name, numbers) = (repoName, [number]);
        }
        numbers = [.. numbers.Distinct()];
        var none = numbers.Where(n => state.SuggestionOf(name, n) is null).ToArray();
        if (none.Length > 0)
        {
            throw new FlightException($"nothing is declined: no suggestion is kept for {string.Join(", ", none.Select(n => "#" + n.ToString(CultureInfo.InvariantCulture)))} of {name}");
        }
        foreach (var n in numbers)
        {
            state.ClearSuggestion(name, n);
        }
        return state.Complete(command, null, made: $"{name} {string.Join(' ', numbers.Select(n => "#" + n.ToString(CultureInfo.InvariantCulture)))}");
    }

    private async Task<MilestoneIssue> OpenIssueAsync(string name, string path, int number, CancellationToken cancellationToken)
    {
        var issue = await github.IssueNowAsync(path, number, cancellationToken)
            ?? throw new FlightException($"{name} has no issue #{number}");
        return issue.Open ? issue : throw new FlightException($"#{number} of {name} is closed, so there is nothing to do with it");
    }

    /// <summary>
    /// <c>check-ready issue/&lt;repo&gt;/#&lt;n&gt;</c>: Claude's judgement of the issue as GitHub has it now, kept on its row. Claude failing (or no one to ask)
    /// leaves the row as it was and says why in the answer's note; the command still succeeds.
    /// </summary>
    private async Task<CommandResult> CheckReadyAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var (name, path, number) = await IssueTargetAsync(command, cancellationToken);
        var issue = await OpenIssueAsync(name, path, number, cancellationToken);
        var made = $"{name} #{number.ToString(CultureInfo.InvariantCulture)}";
        if (readiness is null)
        {
            return state.Complete(command, null, made: made, readiness: new ReadinessResult(null, "not checked: this node has no one to check with"));
        }
        ReadinessAnswer answer;
        try
        {
            answer = await readiness.CheckAsync(new IdeaText(issue.Title, issue.Body), path, cancellationToken);
        }
        catch (FlightException ex)
        {
            return state.Complete(command, null, made: made, readiness: new ReadinessResult(null, $"not checked: {ex.Message}"));
        }
        var kept = new IssueReadiness(answer.Ready, answer.Reasons, time.GetUtcNow());
        if (!state.PutReadiness(name, number, kept))
        {
            // The node has not read this issue yet (a repo it does not watch): read it, so the answer has a row to be kept on.
            await RefreshBoardAsync(name, path, cancellationToken);
            state.PutReadiness(name, number, kept);
        }
        return state.Complete(command, null, made: made, readiness: new ReadinessResult(kept));
    }

    /// <summary>The open milestones but Ideas, each with a few of its open issues: what Claude weighs an issue against.</summary>
    private async Task<MilestoneContext[]> ContextsAsync(string path, CancellationToken cancellationToken)
    {
        var open = await OpenMilestonesAsync(path, cancellationToken);
        return await Task.WhenAll(open.Select(async m =>
        {
            var titles = (await github.MilestoneIssuesAsync(path, m.Title, cancellationToken))
                .Where(i => i.Open).Take(ClaudeIdeaMilestoner.IssuesShown).Select(i => i.Title).ToArray();
            return new MilestoneContext(m, titles);
        }));
    }

    /// <summary>
    /// <c>suggest-milestones issue/&lt;repo&gt;/#&lt;n&gt;</c> or <c>section/&lt;repo&gt;/unsorted|none</c>: a suggestion for each open issue, an open milestone or a
    /// new one that groups the issues that would go in it, kept for <see cref="AcceptMilestonesAsync"/>. Nothing is moved and nothing is made.
    /// Claude failing gives no suggestion and the reason as a note.
    /// </summary>
    private async Task<CommandResult> SuggestMilestonesAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        using var ghScope = Pilot.Node.Flights.GhCallCounter.Scope("IdeaCommander.Suggest");
        string name, path;
        MilestoneIssue[] issues;
        string? note = null;
        if (IssueIds.ReadSection(command.Target) is { } section)
        {
            (name, path) = await MilestoneRepoOfAsync(command.Verb, section.Repo, cancellationToken);
            var open = (await github.OpenMilestoneIssuesAsync(path, cancellationToken)).Where(i => i.Open)
                .Where(i => section.Section == Verbs.SectionUnsorted
                    ? string.Equals(i.Milestone, IdeaIds.Milestone, StringComparison.OrdinalIgnoreCase)
                    : i.Milestone is null)
                .OrderBy(i => i.Number).ToArray();
            if (open.Length > SectionLimit)
            {
                note = $"suggested for the {SectionLimit} oldest of {open.Length} open issues: suggest again once those are sorted";
            }
            issues = [.. open.Take(SectionLimit)];
            if (issues.Length == 0)
            {
                return state.Complete(command, null, made: name,
                    suggestions: new MilestoneSuggestions(name, [], [], $"no open issue is {(section.Section == Verbs.SectionUnsorted ? $"in {IdeaIds.Milestone}" : "in no milestone")}", Machine));
            }
        }
        else
        {
            var (repoName, repoPath, number) = await IssueTargetAsync(command, cancellationToken);
            (name, path) = (repoName, repoPath);
            issues = [await OpenIssueAsync(name, path, number, cancellationToken)];
        }

        var who = command.Who;
        // This run's own id: its answer clears only the mark it wrote, never one a later suggest of the same issue put on the row.
        var run = Guid.NewGuid().ToString("N");
        // The mark goes on each row before Claude is asked, so every window sees it and a restart finds it. A repo the node does not watch has no rows yet: read the board first.
        if (state.PutSuggesting(name, issues.Select(i => i.Number), who, run, Machine) is { Length: > 0 })
        {
            await RefreshBoardAsync(name, path, cancellationToken);
            state.PutSuggesting(name, issues.Select(i => i.Number), who, run, Machine);
        }

        // Every outcome is written to every row: the suggestion, or a note saying why there is none.
        CommandResult Reply(MilestoneSuggestions suggestions, IReadOnlyDictionary<int, ItemSuggestion> items, IReadOnlyDictionary<int, string> descriptions)
        {
            var answered = time.GetUtcNow();
            foreach (var issue in issues)
            {
                var item = items.TryGetValue(issue.Number, out var one) ? one : new ItemSuggestion(issue.Number, issue.Title, null, null, "", issue.UpdatedAt, "no suggestion was made");
                state.PutSuggestion(name, issue.Number, new IssueSuggestion(item, descriptions.TryGetValue(issue.Number, out var d) ? d : "", who, answered, Machine), run);
            }
            return state.Complete(command, null, made: name, suggestions: suggestions);
        }

        CommandResult NoSuggestion(string why)
        {
            var items = issues.ToDictionary(i => i.Number, i => new ItemSuggestion(i.Number, i.Title, null, null, "", i.UpdatedAt, why));
            return Reply(new MilestoneSuggestions(name, [], [], why, Machine), items, new Dictionary<int, string>());
        }

        // The mark must not outlive the work: every exit, a cancel and any unexpected exception included, leaves a note on the rows.
        try
        {
            return await AnswerAsync();
        }
        catch (OperationCanceledException)
        {
            NoSuggestion("the suggestion was cancelled: suggest again");
            throw;
        }
        catch (Exception ex)
        {
            return NoSuggestion($"no suggestion: {ex.Message}");
        }

        async Task<CommandResult> AnswerAsync()
        {
        MilestoneContext[] contexts;
        try
        {
            contexts = await ContextsAsync(path, cancellationToken);
        }
        catch (FlightException ex)
        {
            return NoSuggestion($"the milestones could not be read: {ex.Message}");
        }
        if (suggester is null)
        {
            return NoSuggestion("no suggestion: this node has no one to suggest with");
        }
        SuggestAnswer answer;
        try
        {
            answer = await suggester.SuggestAsync([.. issues.Select(i => new SuggestItem(i.Number, new IdeaText(i.Title, i.Body)))], contexts, path, cancellationToken);
        }
        catch (FlightException ex)
        {
            return NoSuggestion($"no suggestion: {ex.Message}");
        }

        var items = new List<ItemSuggestion>();
        var byNumber = new Dictionary<int, ItemSuggestion>();
        var descriptions = new Dictionary<int, string>();
        foreach (var issue in issues)
        {
            var one = answer.Items.FirstOrDefault(i => i.Number == issue.Number);
            ItemSuggestion item;
            if (one is null)
            {
                item = new ItemSuggestion(issue.Number, issue.Title, null, null, "", issue.UpdatedAt, "Claude gave no suggestion for it");
            }
            else if (one.Milestone is not null && string.Equals(one.Milestone, issue.Milestone, StringComparison.OrdinalIgnoreCase))
            {
                item = new ItemSuggestion(issue.Number, issue.Title, null, null, one.Reason, issue.UpdatedAt, $"it is in {one.Milestone} already");
            }
            else if (one.Milestone is null && one.NewMilestone is null)
            {
                item = new ItemSuggestion(issue.Number, issue.Title, null, null, one.Reason, issue.UpdatedAt, "Claude named no open milestone that exists");
            }
            else
            {
                item = new ItemSuggestion(issue.Number, issue.Title, one.Milestone, one.NewMilestone, one.Reason, issue.UpdatedAt);
                descriptions[issue.Number] = answer.New.FirstOrDefault(n => string.Equals(n.Title, one.NewMilestone, StringComparison.OrdinalIgnoreCase))?.Description ?? "";
            }
            items.Add(item);
            byNumber[issue.Number] = item;
        }
        var groups = items.SelectMany(i => i.NewMilestone is { } newMilestone ? new[] { (Milestone: newMilestone, Item: i) } : []).GroupBy(x => x.Milestone, x => x.Item, StringComparer.OrdinalIgnoreCase)
            .Select(g => new NewMilestoneSuggestion(g.Key, descriptions[g.First().Number], [.. g.Select(i => i.Number)])).ToArray();
        return Reply(new MilestoneSuggestions(name, [.. items], groups, note, Machine), byNumber, descriptions);
        }
    }

    /// <summary>
    /// <c>accept-milestones issue/&lt;repo&gt;/#&lt;n&gt;</c>, or <c>accept-milestones repo/&lt;repo&gt; all|&lt;n&gt;…</c>: the suggestions kept are applied. A new
    /// milestone is made on GitHub first, once however many issues go in it (or the open one of that title is used); each issue is then moved the way
    /// <c>set-milestone</c> moves it, guarded on the <c>updated_at</c> the suggestion was made from. One that cannot be moved is told, stays suggested, and
    /// does not stop the others.
    /// </summary>
    private async Task<CommandResult> AcceptMilestonesAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        string name, path;
        int[]? numbers;
        var args = command.Args ?? [];
        if (command.Target.StartsWith(Verbs.RepoTargetPrefix, StringComparison.Ordinal) && command.Target.Length > Verbs.RepoTargetPrefix.Length)
        {
            (name, path) = await MilestoneRepoOfAsync(command.Verb, command.Target[Verbs.RepoTargetPrefix.Length..], cancellationToken);
            if (args.Length == 0)
            {
                throw new FlightException($"accept-milestones on a repo needs {Verbs.AllArg}, or the numbers of the issues to accept");
            }
            numbers = args.Length == 1 && string.Equals(args[0].Trim(), Verbs.AllArg, StringComparison.OrdinalIgnoreCase)
                ? null
                : [.. args.Select(a => IssueIds.Parse(a)?.Number ?? throw new FlightException($"{a} is no issue: write #12 or 12"))];
        }
        else
        {
            var (repoName, repoPath, number) = await IssueTargetAsync(command, cancellationToken);
            (name, path, numbers) = (repoName, repoPath, new[] { number });
        }

        var failed = new List<string>();
        // The suggestions are read from the issues' rows, so they are there after a restart and in every window.
        var rows = state.Issues().Where(i => string.Equals(i.Repo, name, StringComparison.OrdinalIgnoreCase)).ToDictionary(i => i.Number);
        IssueSuggestion? SuggestionOf(int number) => rows.TryGetValue(number, out var row) ? row.Suggestion : null;
        IssueSuggestion[] chosen;
        if (numbers is null)
        {
            chosen = [.. rows.OrderBy(r => r.Key).Select(r => r.Value.Suggestion).OfType<IssueSuggestion>().Where(NodeState.IsActionable)];
        }
        else
        {
            var picked = new List<IssueSuggestion>();
            foreach (var n in numbers.Distinct())
            {
                if (SuggestionOf(n) is not { } kept)
                {
                    failed.Add($"#{n} (no suggestion is kept for it: suggest-milestones first)");
                }
                else if (!NodeState.IsActionable(kept))
                {
                    failed.Add($"#{n} (its suggestion is only a note, nothing to accept: {kept.Item.Note})");
                }
                else
                {
                    picked.Add(kept);
                }
            }
            chosen = [.. picked];
        }
        if (chosen.Length == 0)
        {
            throw new FlightException(failed.Count > 0 ? $"nothing is accepted: {string.Join(", ", failed)}" : $"no suggestion is kept for {name}: suggest-milestones first");
        }

        var open = await github.MilestonesAsync(path, cancellationToken);
        string? Open(string title) => open.FirstOrDefault(m => string.Equals(m.Title, title, StringComparison.OrdinalIgnoreCase))?.Title;
        var made = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var moved = new List<int>();
        var changed = false;
        foreach (var suggestion in chosen)
        {
            var (item, description) = (suggestion.Item, suggestion.NewDescription);
            var number = item.Number;
            try
            {
                string target;
                if (item.NewMilestone is { } fresh)
                {
                    if (errors.TryGetValue(fresh, out var why))
                    {
                        throw new FlightException(why);
                    }
                    if (!made.TryGetValue(fresh, out var resolved))
                    {
                        // Made once for the whole group; one an earlier look already made is used as it is.
                        try
                        {
                            resolved = Open(fresh) ?? (await github.CreateMilestoneAsync(path, fresh, description, cancellationToken)).Title;
                        }
                        catch (FlightException ex)
                        {
                            errors[fresh] = $"the milestone {fresh} could not be made: {ex.Message}";
                            throw new FlightException(errors[fresh]);
                        }
                        made[fresh] = resolved;
                        changed = true;
                    }
                    target = resolved;
                }
                else
                {
                    target = (item.Milestone is { } milestone ? Open(milestone) : null) ?? throw new FlightException($"{name} has no open milestone {item.Milestone} any more");
                }
                await MoveToMilestoneAsync(name, path, number, target, item.UpdatedAt, refresh: false, cancellationToken);
                moved.Add(number);
                changed = true;
                state.ClearSuggestion(name, number);
            }
            catch (FlightException ex)
            {
                failed.Add($"#{number} ({ex.Message})");
            }
        }
        if (changed)
        {
            await RefreshBoardAsync(name, path, cancellationToken);
        }
        if (failed.Count > 0)
        {
            throw new FlightException($"{(moved.Count > 0 ? $"moved {string.Join(", ", moved.Select(n => "#" + n.ToString(CultureInfo.InvariantCulture)))}; " : "")}not moved: {string.Join("; ", failed)}");
        }
        return state.Complete(command, null, made: $"{name} {string.Join(' ', moved.Select(n => "#" + n.ToString(CultureInfo.InvariantCulture)))}");
    }
}
