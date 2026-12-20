using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The spend alert: a leg whose rounds have spent more than the alert share of the 7-day window rings with its tokens and share
/// before its next round starts, once per round. Real commanders on a real plane, a seeded ledger and a manual clock.
/// </summary>
/// <remarks>Slow: both tests fly a real leg and send it round again on a real plane (6.1 s in a loaded fast step).</remarks>
[Trait("Category", "Slow")]
public sealed class SpendAlertTests : LegHoldTestsBase
{
    private void Seed(long parser, long others)
    {
        var ledger = new SpendLedger(null, _time);
        var at = Start - TimeSpan.FromHours(1);
        void Spend(string session, string flight, string leg, long output) =>
            ledger.Record(session, session, new SessionRoleInfo(SessionRole.Worker, flight, leg, null), "worker", 0,
                [new SpendMessage(session + "-m", new MessageUsage(0, 0, 0, output), at, "claude-sonnet-5-5", "high")], at);
        Spend("s1", "TIA1", "parser", parser);
        Spend("s2", "XYZ1", "other", others);
        _legs.Ledger = ledger;
    }

    private async Task GoAround() =>
        (await Leg(Verbs.GoAround, "flight/TIA1/parser", "it", "went", "in", "circles")).Ok.ShouldBeTrue();

    private CardRow[] Alerts() => [.. _state.Cards().Where(c => c.Kind == LegCommander.SpendAlertKind)];

    [Fact]
    public async Task ALegPastTheAlertShareRingsWithItsTokensAndShareBeforeItsNextRoundOncePerRound()
    {
        await FlyingParser();
        Seed(parser: 1000, others: 9000);

        await GoAround();

        var ring = Alerts().ShouldHaveSingleItem();
        // A note with nothing to press is Handled (#797); the tokens and the round are the detail's.
        ring.Bin.ShouldBe(CardBin.Handled);
        ring.Kind.ShouldBe(LegCommander.SpendAlertKind);
        ring.Title.ShouldBe("TIA1/parser has used 10 % of the week's budget");
        ring.Detail.ShouldNotBeNull().ShouldStartWith("The leg's rounds so far spent 1,000 tokens before round 2,");
        ring.Detail.ShouldNotBeNull().ShouldContain("claude-sonnet-5-5, high");
        ring.Detail.ShouldContain("weighted tokens this machine's ledger holds for the 7-day window, not of the account's weekly figure");

        // Asked again in the same round (a retry of the start), it does not ring again.
        _legs.RingSpendAlert(_state.Flights().Single(), L("parser"), 1);
        Alerts().ShouldHaveSingleItem();

        // The next round rings again, with its own number.
        await GoAround();
        Alerts().Select(c => c.Detail).ShouldContain(d => d != null && d.StartsWith("The leg's rounds so far spent 1,000 tokens before round 3,", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALegUnderTheAlertShareRingsNothingAndTheShareIsASetting()
    {
        await FlyingParser();
        Seed(parser: 200, others: 9800);

        await GoAround();
        Alerts().ShouldBeEmpty();

        _legs.Models = new RoleModels(new NodeSettings { SpendAlert = 1 });
        await GoAround();
        Alerts().ShouldHaveSingleItem().Title.ShouldBe("TIA1/parser has used 2 % of the week's budget");

        new RoleModels(null).SpendAlert.ShouldBe(3);
        NodeSettings.With(new NodeSettings(), "spend-alert", ["5"]).Settings.ShouldNotBeNull().SpendAlert.ShouldBe(5);
        NodeSettings.With(new NodeSettings(), "spend-alert", ["0"]).Error.ShouldNotBeNull();
    }
}
