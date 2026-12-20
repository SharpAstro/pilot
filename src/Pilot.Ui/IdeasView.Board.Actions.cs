using System.Collections.Immutable;
using System.Globalization;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

// The board's verbs on the node: Make flight, Pin, priority, the milestone suggestions and their accept, and the move to a milestone.
internal sealed partial class IdeasView<TSurface>
{
    internal const string MakeFlightLabel = "Make flight";

    /// <summary>
    /// Makes a flight of an open issue that has none (<c>create-flight</c> on the issue, then <c>plan-flight</c> on the flight made, as
    /// the New flight wizard does) and says what the node answered. The issue stays open: the flight links it (create-flight records it
    /// as the flight's work item) and the flight's PR closes it on merge, so nothing here closes it.
    /// </summary>
    internal async Task MakeFlightAsync(BoardItem item)
    {
        var busy = "flight:" + item.Key;
        if (Send is null || !Begin(busy))
        {
            return;
        }
        Changed?.Invoke();
        try
        {
            string? path = null;
            if (LoadRepos is { } load)
            {
                try
                {
                    path = (await load(CancellationToken.None)).FirstOrDefault(r => string.Equals(r.Name, item.Repo, StringComparison.OrdinalIgnoreCase))?.Path;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or System.Text.Json.JsonException)
                {
                    Say($"no flight made of {Label(item)}: {ex.Message}", refusal: true);
                    return;
                }
            }
            if (path is null)
            {
                Say($"no flight made of {Label(item)}: the node has no checkout of {item.Repo}", refusal: true);
                return;
            }
            var made = await RunAsync("making:" + item.Key, "ideas:board:" + Verbs.CreateFlight + ":" + item.Key, "making a flight", Verbs.CreateFlight, Verbs.RepoTarget(path), ["#" + item.Number.ToString(CultureInfo.InvariantCulture), item.Title]);
            if (made is not { Ok: true, Made: { Length: > 0 } code })
            {
                Say($"no flight made of {Label(item)}: {made?.Error ?? "the node did not answer"}", refusal: true);
                return;
            }
            if (made.Way is { Length: > 0 } way)
            {
                // Made on another node of the fleet: this node has no flight of that code to plan.
                Say($"{Label(item)}: {way}", refusal: false);
                return;
            }
            // The node starts the planner itself off the create's reply, so no plan-flight follows.
            Say($"made {code} of {Label(item)}; its planner is planning the legs", refusal: false);
        }
        finally
        {
            End(busy);
        }
    }

    /// <summary>Pins the item (the node puts the pin label on its issue on GitHub), or unpins it when it is pinned; a press again while it runs sends nothing.</summary>
    internal async Task PinAsync(BoardItem item)
    {
        var busy = "pin:" + item.Key;
        if (Send is null || !Begin(busy))
        {
            return;
        }
        Changed?.Invoke();
        try
        {
            var reply = await RunAsync("pinning:" + item.Key, "ideas:board:" + Verbs.PinIssue + ":" + item.Target, "pinning", Verbs.PinIssue, item.Target, item.Pinned ? [Verbs.PinOff] : []);
            if (reply is null)
            {
                Say($"{Label(item)} not {(item.Pinned ? "unpinned" : "pinned")}: the node did not answer", refusal: true);
            }
            else if (reply is { Ok: false })
            {
                Say($"{Label(item)} not {(item.Pinned ? "unpinned" : "pinned")}: {reply.Error}", refusal: true);
            }
        }
        finally
        {
            End(busy);
        }
    }

    /// <summary>Marks the idea as needing a design (the node puts the label on its issue on GitHub), or unmarks it when it is marked; a press again while it runs sends nothing.</summary>
    internal async Task MarkDesignAsync(BoardItem item, IdeaRow idea)
    {
        var busy = "design-mark:" + item.Key;
        if (Send is null || !Begin(busy))
        {
            return;
        }
        Changed?.Invoke();
        try
        {
            var word = idea.NeedsDesign ? "unmarked" : "marked";
            var reply = await RunAsync("marking:" + item.Key, "ideas:board:" + Verbs.MarkDesign + ":" + item.Target, "marking", Verbs.MarkDesign, TargetOf(idea), idea.NeedsDesign ? [Verbs.PinOff] : []);
            if (reply is null)
            {
                Say($"{Label(item)} not {word} for design: the node did not answer", refusal: true);
            }
            else if (reply is { Ok: false })
            {
                Say($"{Label(item)} not {word} for design: {reply.Error}", refusal: true);
            }
        }
        finally
        {
            End(busy);
        }
    }

    private readonly HashSet<string> _priorityOpen = [];

    internal void TogglePriority(string key)
    {
        if (!_priorityOpen.Remove(key))
        {
            _priorityOpen.Add(key);
        }
        Changed?.Invoke();
    }

    /// <summary>The code of the flight that flies the item: the node's own row, or a live flight on this screen that holds its issue (a flight just made shows at once).</summary>
    private string? FlightCodeOf(BoardItem item) =>
        item.Flight ?? _screen.Flights.FirstOrDefault(f => f.Tracker == TrackerKind.GitHub && f.Issue == item.Number && f.State != FlightState.Landed
            && string.Equals(f.Repo, item.Repo, StringComparison.OrdinalIgnoreCase))?.Code;

    /// <summary>Sets the item's Priority field through the node (null clears it); a press again while it runs sends nothing.</summary>
    internal async Task PriorityAsync(BoardItem item, IssuePriority? level)
    {
        var busy = "priority:" + item.Key;
        if (Send is null || !Begin(busy))
        {
            return;
        }
        Changed?.Invoke();
        try
        {
            var reply = await RunAsync("prioritising:" + item.Key, "ideas:board:" + Verbs.SetPriority + ":" + item.Target, "setting the priority", Verbs.SetPriority, item.Target, [level is { } set ? set.ToString().ToLowerInvariant() : "none"]);
            if (reply is null)
            {
                Say($"{Label(item)} priority not set: the node did not answer", refusal: true);
            }
            else if (reply is { Ok: false })
            {
                Say($"{Label(item)} priority not set: {reply.Error}", refusal: true);
            }
        }
        finally
        {
            End(busy);
        }
    }

    /// <summary>Asks the node where the item belongs: an open milestone or a new one, which nothing moves into until it is accepted.</summary>
    internal Task SuggestAsync(BoardItem item) => AskAsync("suggest:" + item.Key, [(item.Repo, item.Target, [item.Key])], Label(item));

    /// <summary>Asks the node where each item of the section belongs, once for each repo its items are in.</summary>
    internal Task SuggestSectionAsync(BoardSection section) =>
        AskAsync("suggest:" + section.Key,
            [.. section.Repos.Select(repo => (repo, IssueIds.SectionTarget(repo, section.Kind == BoardSectionKind.Unsorted ? Verbs.SectionUnsorted : Verbs.NoMilestone),
                (IReadOnlyList<string>)[.. section.Items.Where(i => string.Equals(i.Repo, repo, StringComparison.OrdinalIgnoreCase)).Select(i => i.Key)]))], section.Title);

    // The node's row keeps the answer (a suggestion, or its note saying why none); what a press adds is only how it failed, kept on each item asked about.
    private async Task AskAsync(string busy, IEnumerable<(string Repo, string Target, IReadOnlyList<string> Keys)> asks, string what)
    {
        if (Send is null || !Begin(busy))
        {
            return;
        }
        Changed?.Invoke();
        try
        {
            foreach (var (_, target, keys) in asks)
            {
                Forget(keys);
                var why = await TryAsync(Verbs.SuggestMilestones, target, [], reply => reply.Suggestions?.Note);
                if (why is not null)
                {
                    Fail(keys, why);
                    Say($"no milestone suggested for {what}: {why}", refusal: true);
                }
            }
        }
        finally
        {
            End(busy);
        }
    }

    private void Forget(IEnumerable<string> keys)
    {
        var all = keys.ToArray();
        ImmutableInterlocked.Update(ref _failed, held => held.RemoveRange(all));
        ImmutableInterlocked.Update(ref _failedOn, held => held.RemoveRange(all));
    }

    private void Fail(IEnumerable<string> keys, string why)
    {
        var all = keys.ToArray();
        ImmutableInterlocked.Update(ref _failed, held => held.SetItems(all.Select(k => KeyValuePair.Create(k, why))));
        ImmutableInterlocked.Update(ref _failedOn, held => held.SetItems(all.Select(k => KeyValuePair.Create(k, _board.Find(k)?.Suggestion?.AnsweredAt))));
    }

    /// <summary>
    /// Sends the verb and returns why it did not come to an answer: the node's refusal, no reply (also a press the helper ignored), or a send that
    /// threw; null when the node took it. A reply that is Ok but carries a whole-answer note is said, not failed (the row keeps the note per item).
    /// </summary>
    private async Task<string?> TryAsync(string verb, string target, string[] args, Func<IdeaReply, string?>? note = null)
    {
        IdeaReply? reply;
        try
        {
            reply = await RunAsync(verb, target, args);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message;
        }
        if (reply is null)
        {
            return "the node did not answer";
        }
        if (!reply.Ok)
        {
            return reply.Error is { Length: > 0 } error ? error : "the node refused it";
        }
        if (note?.Invoke(reply) is { Length: > 0 } said)
        {
            Say(said, refusal: reply.Suggestions is { Items.Length: 0 });
        }
        return null;
    }

    /// <summary>Accepts the node's suggestion for the item: the node makes the milestone if it is new, and moves the issue; the row follows the node's read.</summary>
    internal async Task AcceptAsync(BoardItem item)
    {
        var busy = "accept:" + item.Key;
        if (item.Suggestion is not { } kept || !Actionable(kept.Item) || Send is null || !Begin(busy))
        {
            return;
        }
        Forget([item.Key]);
        Changed?.Invoke();
        try
        {
            var why = await TryAsync(Verbs.AcceptMilestones, item.Target, []);
            if (why is not null)
            {
                Fail([item.Key], why);
            }
            Say(why is null ? $"the node moved {Label(item)} to {Where(kept.Item)}" : $"{Label(item)} not moved: {why}", why is not null);
        }
        finally
        {
            End(busy);
        }
    }

    /// <summary>Accepts every suggestion still held for the section's items, the ones declined left out.</summary>
    internal async Task AcceptAllAsync(BoardSection section)
    {
        var busy = "accept-all:" + section.Key;
        if (Send is null || !Begin(busy))
        {
            return;
        }
        Changed?.Invoke();
        try
        {
            foreach (var repo in section.Repos)
            {
                var items = section.Items.Where(i => string.Equals(i.Repo, repo, StringComparison.OrdinalIgnoreCase) && Actionable(i)).ToList();
                if (items.Count == 0)
                {
                    continue;
                }
                var why = await TryAsync(Verbs.AcceptMilestones, Verbs.RepoTarget(repo), [.. items.Select(i => i.Number).Order().Select(n => n.ToString(CultureInfo.InvariantCulture))]);
                if (why is not null)
                {
                    Fail(items.Select(i => i.Key), why);
                }
                Say(why is null ? $"the node moved {items.Count} {(items.Count == 1 ? "issue" : "issues")} of {repo}" : $"not all moved: {why}", why is not null);
            }
        }
        finally
        {
            End(busy);
        }
    }

    /// <summary>Asks the node to drop its suggestion (or note) for the item (<c>decline-milestones</c>); the row follows the node's read, so every window sees it gone, and nothing is accepted.</summary>
    internal async Task DeclineAsync(BoardItem item)
    {
        var busy = "decline:" + item.Key;
        if (Send is null || !Begin(busy))
        {
            return;
        }
        Forget([item.Key]);
        Changed?.Invoke();
        try
        {
            var why = await TryAsync(Verbs.DeclineMilestones, item.Target, []);
            if (why is not null)
            {
                Fail([item.Key], why);
                Say($"{Label(item)} suggestion not declined: {why}", refusal: true);
            }
        }
        finally
        {
            End(busy);
        }
    }

    /// <summary>
    /// Asks the node to move the item into the milestone <paramref name="to"/> (or out of every milestone). The row stays where it is until the
    /// node's read of the repo says it moved: what is shown meanwhile is that the node was asked, and then what it answered.
    /// </summary>
    internal async Task MoveToAsync(BoardItem item, BoardSection to)
    {
        if (Send is null || !to.Accepts || _board.SectionOf(item.Key)?.Key == to.Key)
        {
            return;
        }
        if (to.Kind == BoardSectionKind.Milestone && !string.Equals(to.Repo, item.Repo, StringComparison.OrdinalIgnoreCase))
        {
            Say($"{Label(item)} is an issue of {item.Repo}, and {to.Title} is a milestone of {to.Repo}", refusal: true);
            return;
        }
        var busy = "move:" + item.Key;
        if (!Begin(busy))
        {
            return;
        }
        Say($"asking the node to move {Label(item)} to {to.Title}…", refusal: false);
        try
        {
            var reply = await RunAsync(Verbs.SetMilestone, item.Target, [to.Kind == BoardSectionKind.NoMilestone ? Verbs.NoMilestone : to.Title, item.UpdatedAt.ToString("O", CultureInfo.InvariantCulture)]);
            if (reply is not null)
            {
                Say(reply.Ok ? $"the node moved {Label(item)} to {to.Title}" : $"{Label(item)} not moved: {reply.Error}", !reply.Ok);
            }
        }
        finally
        {
            End(busy);
        }
    }
}
