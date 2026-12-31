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

    /// <summary>
    /// The choices whose args, or whose PR's owner, change what their verb does, as their raisers write them: a probe of the verb with no args cannot
    /// see these. <c>Says</c> is a part of the line that tells this choice from the verb's usual one, <c>Paid</c> whether it starts a paid session.
    /// </summary>
    private sealed record RealChoice(string Kind, string Label, string Verb, string[] Args, string Says, bool Paid, bool FlightsPr = false, string? Consequence = null)
    {
        public CardChoice Choice => new() { Label = Label, Verb = Verb, Target = FlightsPr ? "pr/SharpAstro/pilot#1" : "flight/PIL1", Args = Args, Consequence = Consequence };

        public string? Line => ChoiceConsequences.Put([Choice], Kind, _ => FlightsPr ? Flight : null)[0].Consequence;
    }

    private static readonly FlightRow Flight = new()
    {
        Code = "PIL1", Repo = "pilot", RepoPath = "/r", Issue = 1, Branch = "flight/PIL1", Worktree = "/r/PIL1", Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private static readonly RealChoice[] Real =
    [
        new("review-loop", "Pass with notes", Verbs.Review, ["pass", "passed with the findings noted"], "starts no reviewer", false),
        new("review-loop", "Allow one more round", Verbs.AllowRound, ["the watchtower allowed it"], "last leg", true, FlightsPr: true),
        new("review-notes-cap", "Land it without the notes", Verbs.Clear, ["the owner's word"], "no session starts", false),
        new("reboot-ready", "Cancel reboot", Verbs.Reboot, ["cancel"], "Cancels the reboot", false),
        new("reboot-ready", "Resume sessions", Verbs.Reboot, ["done"], "after the reboot", false),
        new("stopped-uncommitted", "Tell it to commit", Verbs.Say, ["Commit real work"], "commit what it left", false),
        new("stopped-uncommitted", "Tell it to revert them", Verbs.Say, ["Revert these scratch edits"], "revert its edits", false, Consequence: ChoiceConsequences.RevertLine),
        new("stopped-uncommitted", "Tell it to delete them", Verbs.Say, ["Delete these untracked files"], "delete the files", false, Consequence: ChoiceConsequences.DeleteLine),
        new("pr-fixer-work-held", "Keep as a patch", Verbs.KeepFixPatch, [], "as a patch file", false),
        new("pr-fixer-work-held", "Hand to a new fixer", Verbs.KeepFixPatch, [PrReviews.HandOnArg], "starts a new fixer", true),
        new("pr-fix-failed", "Start the fixer again", Verbs.FixPr, [], "Starts a fixer", true),
        new("pr-fix-failed", "Redo the last leg", Verbs.FixPr, [], "no fixer starts", true, FlightsPr: true),
        new("pr-review-design", "Answer in your own words", Verbs.FixPr, [], "no fixer starts", true, FlightsPr: true),
        new("push-blocked", "Overwrite origin's branch", Verbs.FinishLeg, [LegCommander.PushedWithLease, "abc"], "Replaces origin's branch", false),
        new("push-blocked", "Merge origin's branch in", Verbs.FinishLeg, [LegCommander.MergedWithOrigin], "nothing is overwritten", false),
        new("over-budget", "Raise the budget", Verbs.ExtendBudget, ["900"], "never stopped", false),
        new("holding-timeout", "Clear the hold and merge", Verbs.Merge, ["abc", "squash", LegCommander.MergeAsIs], "Ends the flight's hold", false),
        new("leg-no-go", "Correct parser", Verbs.PlanFlight, [Verbs.CorrectArg + "parser"], "corrects this one leg", true),
        new("validation-stalled", "Start without validation", Verbs.StartLeg, ["anyway"], "without what it waited for", true),
        new("ci-cap", "Let it go on", Verbs.CiBudget, [Verbs.CiContinue], "push again", false),
        new("ci-cap", "Land the green legs", Verbs.CiBudget, [Verbs.CiLandGreen], "only the legs that pass", false),
        new("ci-cap", "Break it up", Verbs.CiBudget, [Verbs.CiSplit], "split the flight", false),
        new("watchtower-ask", "Allow once", Verbs.AnswerAsk, ["id-1", "allow"], "this one call", false),
        new("watchtower-ask", "Always allow", Verbs.AnswerAsk, ["id-1", "always"], "keeps a rule", false),
        new("watchtower-ask", "Deny it", Verbs.AnswerAsk, ["id-1", "deny"], "nothing runs", false),
        new("pair-asked", "Pair with SE2", Verbs.AnswerGrant, ["id-1", "code"], "Pairs the two machines", false),
        new("pair-asked", "Refuse SE2", Verbs.AnswerGrant, ["id-1", "deny"], "can run nothing on this one", false),
        new("pair-code", "Pair with SE1", Verbs.AnswerGrant, ["id-1", "code"], "Pairs the two machines", false),
        new("pair-code", "Stop the pairing", Verbs.AnswerGrant, ["id-1", "deny"], "Ends it here", false),
        new("remote-ask", "Deny it", Verbs.Dismiss, ["denied"], "Nothing runs", false),
        new("remote-ask", "Block this device", Verbs.Setup, [RemoteKeys.Block, "LE1"], "cannot connect again", false),
        new("disk-low", "Lower the disk alert", Verbs.Set, [NodeSettings.DiskAlertGbKey], "free space", false),
        new("toasts-broken", "Turn toasts off", Verbs.Set, [NodeSettings.ToastsKey, "off"], "Stops the desktop toasts", false),
    ];

    [Fact]
    public void AChoiceWhoseArgsOrPrChangeWhatItDoesSaysWhatItDoesAndWhetherItStartsAPaidSession()
    {
        var wrong = Real.SelectMany(r => new[]
        {
            r.Line?.Contains(r.Says, StringComparison.Ordinal) == true ? null : $"{r.Label}: \"{r.Line}\" does not say \"{r.Says}\"",
            ChoiceConsequences.StartsPaidSession(r.Choice) == r.Paid ? null : $"{r.Label}: starts a paid session reads {!r.Paid}",
        }.Concat(CardLint.Consequence(r.Label, r.Line).Select(rule => $"{r.Label}: {rule}"))).OfType<string>().ToList();
        wrong.ShouldBeEmpty(string.Join(Environment.NewLine, wrong));
        // Two choices of one card never read the same: the person chooses by the line.
        Real.GroupBy(r => (r.Kind, r.FlightsPr)).SelectMany(g => g.GroupBy(r => r.Line).Where(l => l.Count() > 1)).ShouldBeEmpty();
    }

    /// <summary>The verbs the source offers on a kind whose catalogue entry names none, read from its raising calls (it may name more than one call offers).</summary>
    private static readonly Lazy<ILookup<string, string>> Raised = new(() => CardKindTests.Calls.Value
        .SelectMany(c => (c.ChoiceVerbs ?? []).Select(v => (Kind: CardKindTests.Resolve(c.File, c.KindExpr)?.Value, Verb: typeof(Verbs).GetField(v)?.GetRawConstantValue() as string)))
        .Where(c => c.Kind is not null && c.Verb is not null && ChoiceConsequences.KnowsVerb(c.Verb))
        .Distinct()
        .ToLookup(c => c.Kind ?? "", c => c.Verb ?? "", StringComparer.Ordinal));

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
    public void EveryRealChoiceNamesACataloguedKindSoTheGoldenFileShowsIt() =>
        Real.Select(r => r.Kind).Distinct().Except(CardKindCatalog.All.Select(e => e.Kind)).ShouldBeEmpty();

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
                verbs = [.. Raised.Value[entry.Kind].Order(StringComparer.Ordinal)];
            }
            var real = Real.Where(r => r.Kind == entry.Kind).ToList();
            if (verbs.Count == 0 && real.Count == 0)
            {
                text.AppendLine("  (no choice names a verb in its raising call)");
            }
            foreach (var verb in verbs)
            {
                text.AppendLine($"  {verb}: {ChoiceConsequences.For(Probe(verb), entry.Kind)}");
            }
            foreach (var r in real)
            {
                text.AppendLine($"  \"{r.Label}\"{(r.FlightsPr ? " on a flight's PR" : "")} ({string.Join(' ', r.Args.Take(2).Prepend(r.Verb))}): {r.Line}");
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
