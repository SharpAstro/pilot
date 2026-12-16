using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #867: a PR GitHub's merge queue dropped twice for its check timeout at one head is the person's. With the whole node wired (the
/// commander's merge entries, the PR-ready restore, merge-when-green, autopilot's merge of a passed flight), no path queues it again until a
/// person answers or the head moves.
/// </summary>
public sealed class QueueTimeoutPathsTests : ReviewTestsBase
{
    private void Dropped(string head, DateTimeOffset at) =>
        _github.Queue = GhAnswers.MergeQueue("dropped", head, removedAt: at, removedReason: "CHECKS_TIMED_OUT");

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ASecondTimeoutDropIsQueuedByNoPathUntilAPersonAnswers()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        // A repo with a merge queue: a merge queues the PR, and the queue holds it.
        _github.Queues = true;
        var (flight, _) = await Passed("47");
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);
        await checks.LookAsync(Ct);
        var head = _github.Pr.ShouldNotBeNull().Head;
        _github.Queue = GhAnswers.MergeQueue("queued", head, 1);
        await checks.LookAsync(Ct);
        var queued = _github.Merged.Count;
        queued.ShouldBeGreaterThan(0);

        // The first timeout drop is queued again once; the second at the same head rings. Both after the head was pushed, as a removal
        // before it is an earlier head's (#1407).
        var pushed = DateTimeOffset.UtcNow;
        Dropped(head, pushed.AddSeconds(1));
        await checks.LookAsync(Ct);
        _github.Merged.Count.ShouldBe(queued + 1, string.Join(" || ", _state.Cards().Select(c => $"{c.Kind} [{c.State}]: {c.Title}")));
        Dropped(head, pushed.AddSeconds(30));
        await checks.LookAsync(Ct);
        _state.Cards().Where(c => c.Kind == PrChecks.QueueDropped && c.State == CardState.Open).ShouldHaveSingleItem().Title.ShouldContain("a second time");

        // Look after look, every path that merges or queues a passed flight leaves it alone: no merge, no merge card, no armed wait.
        foreach (var _ in Enumerable.Range(0, 4))
        {
            await checks.LookAsync(Ct);
            await _legs.LookAtMergesAsync(Ct);
        }
        _github.Merged.Count.ShouldBe(queued + 1);
        _state.Cards().ShouldNotContain(c => c.State == CardState.Open && (c.Kind == LegCommander.PrReady || c.Kind == LegCommander.MergeFailed));
        _state.Flights().Single(f => f.Code == flight.Code).MergeWhenGreen.ShouldBeNull();
        _state.Merges().Where(m => m.Flight == flight.Code).Select(m => m.State).ShouldAllBe(s => s == MergeEntryState.Merged || s == MergeEntryState.Dropped);

        // The person's answer, the card's own choice, queues it again.
        var card = _state.Cards().Single(c => c.Kind == PrChecks.QueueDropped && c.State == CardState.Open);
        var choice = card.Choices.ShouldHaveSingleItem();
        (await Run(choice.Verb, choice.Target, "controller", choice.Args ?? [])).Ok.ShouldBeTrue();
        _github.Merged.Count.ShouldBe(queued + 2);
    }
}
