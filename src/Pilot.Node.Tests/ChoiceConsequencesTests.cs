using System.Text;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Every choice of every card carries its consequence line (#953, #955): from the one table (<see cref="ChoiceConsequences"/>) put on where
/// choices are written, or the raiser's own. The golden file lists each kind of <see cref="CardKindCatalog"/> with its choices and their lines,
/// so a reworded line or a new verb shows in a review; the lint holds the words (<see cref="CardLint.Consequence"/>).
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed class ChoiceConsequencesTests
{
    /// <summary>The environment variable that rewrites the golden file instead of failing on a difference.</summary>
    private const string Refresh = "PILOT_UPDATE_GOLDEN";

    private static string GoldenPath => Path.Combine(CardKindTests.Src.Value, "Pilot.Node.Tests", "Fixtures", "ChoiceConsequences.golden.txt");

    private static string VerbValue(string name) =>
        typeof(Verbs).GetField(name)?.GetRawConstantValue() as string
        ?? throw new InvalidOperationException($"CardKindCatalog names Verbs.{name}, which is no verb constant");

    /// <summary>The verbs a catalogued kind offers, by the value of the constant.</summary>
    private static IEnumerable<string> Offered(CardKindEntry entry) => (entry.Choices ?? []).Select(VerbValue);

    private static CardChoice Probe(string verb) => new() { Label = "Probe", Verb = verb, Target = "" };

    /// <summary>Every verb a <c>CardChoice</c> in Pilot.Node's source is built with, as <c>Verbs.X</c> names.</summary>
    private static SortedSet<string> VerbsInSource()
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (_, source) in CardKindTests.Sources.Value)
        {
            foreach (Match m in Regex.Matches(source, @"new\s+CardChoice\s*(?:\(\s*\))?\s*\{[^{}]*?\bVerb\s*=\s*Verbs\.(\w+)", RegexOptions.Singleline))
            {
                found.Add(m.Groups[1].Value);
            }
        }
        return found;
    }

    [Fact]
    public void EveryVerbACatalogedKindOffersHasALine()
    {
        var missing = CardKindCatalog.All
            .SelectMany(e => Offered(e).Where(v => ChoiceConsequences.For(Probe(v), e.Kind) is null).Select(v => $"{e.Kind}: {v}"))
            .ToList();
        missing.ShouldBeEmpty($"a verb a catalogued card offers has no consequence line in ChoiceConsequences: {string.Join(", ", missing)}");
    }

    [Fact]
    public void EveryVerbACardChoiceIsBuiltWithInSourceHasALine()
    {
        var missing = VerbsInSource()
            .Select(name => (Name: name, Value: typeof(Verbs).GetField(name)?.GetRawConstantValue() as string))
            .Where(v => v.Value is not null && !ChoiceConsequences.KnowsVerb(v.Value))
            .Select(v => $"Verbs.{v.Name}")
            .ToList();
        missing.ShouldBeEmpty($"a choice is built with a verb that has no line in ChoiceConsequences.ByVerb: {string.Join(", ", missing)}");
    }

    [Fact]
    public void EveryLineKeepsTheWordsRules()
    {
        var broken = ChoiceConsequences.AllLines()
            .SelectMany(line => CardLint.Consequence(null, line).Select(rule => $"\"{line}\": {rule}"))
            .ToList();
        broken.ShouldBeEmpty(string.Join(Environment.NewLine, broken));
    }

    [Fact]
    public void TheLintFailsAMissingVagueBannedOrLongLine()
    {
        CardLint.Consequence("Merge it", null).ShouldContain(CardLint.Rules.ConsequenceMissing);
        CardLint.Consequence("Merge it", "Handles it.").ShouldContain(CardLint.Rules.ConsequenceVague);
        CardLint.Consequence("Merge it", "The node does a go-around now.").ShouldContain(r => r.StartsWith(CardLint.Rules.BannedWord));
        CardLint.Consequence("Merge it", "Stops the worker without a full stop").ShouldContain(CardLint.Rules.ConsequenceSentence);
        CardLint.Consequence("Merge it", "Merge it.").ShouldContain(CardLint.Rules.ConsequenceRepeatsLabel);
        CardLint.Consequence("Merge it", new string('a', 170) + ". Stops.").ShouldContain(CardLint.Rules.ConsequenceLength);
        CardLint.Consequence("Merge it", "Queues the merge. You see the flight land.").ShouldBeEmpty();
    }

    [Fact]
    public void EveryVerbOfTheTableIsHeldToAYesOrANoOnStartingAPaidSession()
    {
        var lines = ChoiceConsequences.LineVerbs().Order(StringComparer.Ordinal).ToList();
        var paid = ChoiceConsequences.PaidTableVerbs().Order(StringComparer.Ordinal).ToList();
        paid.ShouldBe(lines, "the paid-session table must answer yes or no for every verb the consequence table has a line for, and no other");
    }

    [Theory]
    [InlineData(Verbs.GoAround, true)]
    [InlineData(Verbs.StartLeg, true)]
    [InlineData(Verbs.FlyAnyway, true)]
    [InlineData(Verbs.PlanFlight, true)]
    [InlineData(Verbs.PlanLeg, true)]
    [InlineData(Verbs.StartReview, true)]
    [InlineData(Verbs.ReviewPr, true)]
    [InlineData(Verbs.FixPr, true)]
    [InlineData(Verbs.AllowRound, true)]
    [InlineData(Verbs.Merge, false)]
    [InlineData(Verbs.Land, false)]
    [InlineData(Verbs.Dismiss, false)]
    [InlineData(Verbs.Say, false)]
    [InlineData(Verbs.Run, false)]
    [InlineData("a-verb-nobody-knows", false)]
    public void TheVerbsThatStartASessionAreThePaidOnes(string verb, bool paid) =>
        ChoiceConsequences.StartsPaidSession(verb).ShouldBe(paid);

    [Fact]
    public void ARaisersOwnLineWinsAndTheTableFillsTheRest()
    {
        var own = new CardChoice { Label = "Pick A", Verb = Verbs.FixPr, Target = "pr/1", Consequence = "Starts the fixer on option A." };
        var bare = new CardChoice { Label = "Merge it", Verb = Verbs.Merge, Target = "pr/1" };
        var put = ChoiceConsequences.Put([own, bare], "pr-ready");
        put[0].Consequence.ShouldBe("Starts the fixer on option A.");
        put[1].Consequence.ShouldBe(ChoiceConsequences.For(bare, "pr-ready"));
        ChoiceConsequences.Put(put, "pr-ready").ShouldBeSameAs(put, "a second pass changes nothing, so comparisons stay stable");
    }

    [Fact]
    public void TheCardKindChangesWhatSayAndGoAroundSay()
    {
        var say = Probe(Verbs.Say);
        ChoiceConsequences.For(say, "stopped-uncommitted").ShouldNotBe(ChoiceConsequences.For(say, "worker-idle"));
        ChoiceConsequences.For(Probe(Verbs.GoAround), "worker-ended").ShouldNotBeNull();
    }

    [Fact]
    public void TheGoldenFileListsEveryKindWithItsChoicesAndLines()
    {
        var text = new StringBuilder();
        text.AppendLine("# Every card kind of CardKindCatalog with the choices it offers and their consequence lines (#953).");
        text.AppendLine($"# Refresh with: PowerShell `$env:{Refresh}='1'; dotnet test Pilot.Node.Tests -c Release --filter FullyQualifiedName~ChoiceConsequencesTests` (or set it on a pilot run).");
        foreach (var entry in CardKindCatalog.All.OrderBy(e => e.Kind, StringComparer.Ordinal))
        {
            text.AppendLine().AppendLine($"{entry.Kind} [{entry.Bins}]");
            var verbs = Offered(entry).ToList();
            if (verbs.Count == 0)
            {
                text.AppendLine("  (choices not catalogued: raised with the verbs of its callers)");
            }
            foreach (var verb in verbs)
            {
                text.AppendLine($"  {verb}: {ChoiceConsequences.For(Probe(verb), entry.Kind)}");
            }
        }
        var actual = text.ToString().Replace("\r\n", "\n");
        if (Environment.GetEnvironmentVariable(Refresh) == "1")
        {
            File.WriteAllText(GoldenPath, actual);
            return;
        }
        var expected = File.Exists(GoldenPath) ? File.ReadAllText(GoldenPath).Replace("\r\n", "\n") : "";
        actual.ShouldBe(expected,
            $"the consequence lines no longer match {GoldenPath}. If the change is meant, refresh it the one way: set {Refresh}=1 and run ChoiceConsequencesTests again, then commit the file.");
    }
}
