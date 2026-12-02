using Pilot.Contracts;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A hold card stored by the previous release says "pilot flight unground"; the release of the hold still takes its note off after an update (#1691).</summary>
public sealed class HeldCardWordingTests
{
    private const string Said = "on hold by the owner";

    [Theory]
    [InlineData("pilot flight unground ")]
    [InlineData("mcp__pilot__flight_unground ")]
    public void ReleasingTheHoldTakesTheNoteOffACardInEitherWording(string press)
    {
        var state = new NodeState(new InMemoryJournal(), new ManualTime(new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero)));
        var detail = $"The flight is {Said}. The node takes no step for it until it is released ({press}TIA1); a choice below that would is refused with the hold's words. The PR fails.";
        var card = state.RaiseCard(CardBin.ForYou, "needs-you", "flight/TIA1", $"TIA1 needs you ({Said})", detail);

        state.LiftHoldFromCards("TIA1");

        var after = state.Cards(openOnly: true).Single(c => c.Id == card.Id);
        after.Detail.ShouldBe("The PR fails.");
        after.Title.ShouldBe("TIA1 needs you");
    }
}
