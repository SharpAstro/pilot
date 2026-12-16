using System.Reflection;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #937: what each merge-choice status is (a chip or a button, and its tone) is one table, ChoiceStatus.Rows, that the node and every client
/// read. A status constant with no row fails here, so a new status is one row; the rows keep what the views' switches said before the move.
/// </summary>
public sealed class ChoiceStatusTableTests
{
    private static string[] Statuses() =>
        [.. typeof(ChoiceStatus).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f is { IsLiteral: true, FieldType.Name: "String" }).Select(f => (string)f.GetRawConstantValue().ShouldNotBeNull())];

    [Fact]
    public void EveryStatusHasARowAndEveryRowIsAStatus()
    {
        var statuses = Statuses();
        statuses.Where(s => !ChoiceStatus.Rows.ContainsKey(s)).ShouldBeEmpty("give each ChoiceStatus constant its row in ChoiceStatus.Rows");
        ChoiceStatus.Rows.Keys.Where(k => !statuses.Contains(k)).ShouldBeEmpty();
    }

    [Fact]
    public void TheRowsSayWhatTheViewsSaidBeforeTheMove()
    {
        // The chips IsChip listed, and the tones CardsView.StatusTint gave, before #937 moved them here.
        Statuses().Where(ChoiceStatus.IsChip).Order().ShouldBe(new[]
        {
            ChoiceStatus.Armed, ChoiceStatus.Queued, ChoiceStatus.Blocked, ChoiceStatus.ChangesRequested, ChoiceStatus.WaitsForLegs, ChoiceStatus.Merged, ChoiceStatus.Merging,
        }.Order());
        Statuses().ToDictionary(s => s, ChoiceStatus.ToneOf).ShouldBe(new Dictionary<string, ChoiceTone>
        {
            [ChoiceStatus.Passing] = ChoiceTone.Pass, [ChoiceStatus.Merged] = ChoiceTone.Pass,
            [ChoiceStatus.Pending] = ChoiceTone.Pending, [ChoiceStatus.WaitsForLegs] = ChoiceTone.Pending,
            [ChoiceStatus.Failing] = ChoiceTone.Fail, [ChoiceStatus.Conflicting] = ChoiceTone.Fail, [ChoiceStatus.Behind] = ChoiceTone.Fail,
            [ChoiceStatus.Blocked] = ChoiceTone.Fail, [ChoiceStatus.ChangesRequested] = ChoiceTone.Fail,
            [ChoiceStatus.Armed] = ChoiceTone.OnItsWay, [ChoiceStatus.Queued] = ChoiceTone.OnItsWay, [ChoiceStatus.Merging] = ChoiceTone.OnItsWay,
            [ChoiceStatus.Unavailable] = ChoiceTone.None,
        }, ignoreOrder: true);
        ChoiceStatus.IsChip(null).ShouldBeFalse();
        ChoiceStatus.ToneOf("a status from a newer node").ShouldBe(ChoiceTone.None);
    }
}
