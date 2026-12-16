using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The phone table (#1861): every Ring kind and every question kind has a verdict, and the kinds that reach the phone are pinned.</summary>
public sealed class PhonePushTests
{
    private static readonly string[] QuestionKinds = ["assistant-ask", "session-waiting", "worker-waiting", "grant-asked"];

    [Fact]
    [Trait("Category", "Invariant")]
    public void EveryRingKindOfTheCatalogAndEveryQuestionKindHasAVerdict()
    {
        var ring = CardKindCatalog.All.Where(e => e.Bins.Split('|').Contains("Ring")).Select(e => e.Kind).ToArray();
        ring.ShouldNotBeEmpty();
        var undecided = ring.Concat(QuestionKinds).Append("watchtower-ask").Distinct().Where(kind => PhonePush.Of(kind) is null).ToArray();
        undecided.ShouldBeEmpty($"these kinds need a verdict in PhonePush: {string.Join(", ", undecided)}");
    }

    [Fact]
    [Trait("Category", "Invariant")]
    public void EveryKindTheTableListsIsRaisedByTheNodeAndHasAReason()
    {
        var raised = CardKindCatalog.All.Select(e => e.Kind).ToHashSet(StringComparer.Ordinal);
        foreach (var (kind, _) in PhonePush.All)
        {
            raised.ShouldContain(kind);
            PhonePush.ReasonOf(kind).ShouldNotBeNullOrWhiteSpace(kind);
        }
    }

    [Theory]
    [InlineData("assistant-ask")]
    [InlineData("session-waiting")]
    [InlineData("worker-waiting")]
    [InlineData("grant-asked")]
    [InlineData("leg-failed")]
    [InlineData("conflict-decision")]
    [InlineData("go-around-cap")]
    [InlineData("watchtower")]
    public void ThePersonsQuestionsAndFailuresPushAsSoonAsTheyRing(string kind)
    {
        PhonePush.Of(kind).ShouldBe(PhoneVerdict.AtOpen);
        PhonePush.Pushes(kind, CardBin.Ring, stillOpen: false).ShouldBeTrue();
        PhonePush.Pushes(kind, CardBin.Ring, stillOpen: true).ShouldBeTrue();
        // From For you only a question is pushed: a failure there waits for a verdict, or was judged quiet.
        PhonePush.Pushes(kind, CardBin.ForYou, stillOpen: false).ShouldBe(QuestionKinds.Contains(kind));
        PhonePush.Pushes(kind, CardBin.Handled, stillOpen: true).ShouldBeFalse();
    }

    [Fact]
    public void TheWatchtowersOwnAskAndItsAbsenceAreNeverMarked()
    {
        PhonePush.Of("watchtower-ask").ShouldBe(PhoneVerdict.BeforeAsking);
        foreach (var kind in new[] { "watchtower-ask", "watchtower-down", "watchtower-stopped" })
        {
            PhonePush.Pushes(kind, CardBin.Ring, stillOpen: true).ShouldBeFalse(kind);
            PhonePush.Pushes(kind, CardBin.ForYou, stillOpen: false).ShouldBeFalse(kind);
        }
    }

    [Fact]
    public void OverlapPushesOnlyAtItsRetell()
    {
        PhonePush.Of("overlap").ShouldBe(PhoneVerdict.AtRetell);
        PhonePush.Pushes("overlap", CardBin.Ring, stillOpen: false).ShouldBeFalse();
        PhonePush.Pushes("overlap", CardBin.Ring, stillOpen: true).ShouldBeTrue();
        PhonePush.Pushes("overlap", CardBin.ForYou, stillOpen: true).ShouldBeFalse();
        CardKindCatalog.All.Single(e => e.Kind == "overlap").NodePressed.ShouldBeTrue();
    }

    [Fact]
    public void EveryNodePressedRingKindIsSettleFirst()
    {
        foreach (var entry in CardKindCatalog.All.Where(e => e.NodePressed && e.Bins.Split('|').Contains("Ring")))
        {
            PhonePush.Of(entry.Kind).ShouldBe(PhoneVerdict.AtRetell, entry.Kind);
        }
    }

    [Fact]
    public void HandledKindsTheDigestAndPlainForYouKindsNeverPush()
    {
        PhonePush.For("digest").ShouldBe(PhoneVerdict.Never);
        var quiet = CardKindCatalog.All.Where(e => !e.Bins.Split('|').Contains("Ring") && !QuestionKinds.Contains(e.Kind) && e.Kind is not ("watchtower" or "watchtower-ask")).ToArray();
        quiet.ShouldNotBeEmpty();
        foreach (var entry in quiet)
        {
            PhonePush.For(entry.Kind).ShouldBe(PhoneVerdict.Never, entry.Kind);
            PhonePush.Pushes(entry.Kind, CardBin.ForYou, stillOpen: false).ShouldBeFalse(entry.Kind);
            PhonePush.Pushes(entry.Kind, CardBin.ForYou, stillOpen: true).ShouldBeFalse(entry.Kind);
        }
        PhonePush.For("no-such-kind").ShouldBe(PhoneVerdict.Never);
        PhonePush.Of("no-such-kind").ShouldBeNull();
    }
}
