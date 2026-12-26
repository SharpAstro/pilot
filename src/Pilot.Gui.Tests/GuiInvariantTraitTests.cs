using System.Reflection;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The GUI's page-wide guards carry <c>[Trait("Category", "Invariant")]</c>, so a leg's filtered check of this project runs them too: the node widens
/// every filtered <c>dotnet test</c> with <c>|Category=Invariant</c> (<c>InvariantChecks</c>). Before, they first ran in CI, and each failure cost a CI
/// round and a card (pilot #1168: PIL1160, PIL1152, PIL1171 and PIL1184 each went red on SelectableContent, LayoutDriven or the ButtonFeedback
/// listing). Only cheap guards ride along: all of these took 3.5 s of CPU on DE1 (2026-12-02); the page sweeps (PageTextOverlap, 1,708 rows in
/// 77 s, and the page button-feedback classes, 75 s) stay CI's. This pins the set, so a guard that loses its tag fails here.
/// </summary>
public sealed class GuiInvariantTraitTests
{
    /// <summary>The value of the Category trait on a repo-wide guard, as Pilot.Node.Tests has it.</summary>
    public const string Invariant = "Invariant";

    private static readonly MemberInfo[] Guards =
    [
        typeof(SelectableContentTests),
        typeof(LayoutDrivenTests),
        typeof(EveryTextButtonIsABuilderButtonTests),
        typeof(ButtonWidthIsAnArgumentTests),
        typeof(ButtonFeedbackTests).GetMethod(nameof(ButtonFeedbackTests.EveryNodeBoundButtonOfEveryPageGoesThroughPressesOrIsListedHere)).ShouldNotBeNull(),
        typeof(LegNameSweepTests).GetMethod(nameof(LegNameSweepTests.EveryKnownLegNameOnEveryPageCarriesItsDescriptionInItsTooltipAtTheNarrowSize)).ShouldNotBeNull(),
        typeof(BackRowTests).GetMethod(nameof(BackRowTests.ALeftArrowLabelIsOnlyInBackRowAndTheArchivePagersNewerButton)).ShouldNotBeNull(),
        typeof(BackRowTests).GetMethod(nameof(BackRowTests.TheArrowScanSeesAPlantedBackLabelInEveryWritingAndIgnoresComments)).ShouldNotBeNull(),
        typeof(SystemOpenTests).GetMethod(nameof(SystemOpenTests.TheSystemIsAskedToOpenSomethingInTheseFilesAlone)).ShouldNotBeNull(),
        typeof(SystemOpenTests).GetMethod(nameof(SystemOpenTests.AHostGivesItsPagesTheChromesWaysOutAndNoneOfItsOwn)).ShouldNotBeNull(),
    ];

    [Fact]
    public void EveryNamedGuardCarriesTheInvariantTrait()
    {
        var missing = Guards
            .Where(m => !m.GetCustomAttributesData().Any(a =>
                a.AttributeType == typeof(TraitAttribute)
                && a.ConstructorArguments.Count == 2
                && Equals(a.ConstructorArguments[0].Value, "Category")
                && Equals(a.ConstructorArguments[1].Value, Invariant)))
            .Select(m => m.Name)
            .ToList();

        missing.ShouldBeEmpty("a page-wide guard of the GUI carries [Trait(\"Category\", \"Invariant\")], so a leg's filtered check runs it");
    }
}
