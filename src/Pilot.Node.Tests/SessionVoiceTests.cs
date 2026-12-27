using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Whose words a session reads: what another session or a program says carries its name in front, and the briefs say what that means.</summary>
public sealed class SessionVoiceTests
{
    [Theory]
    [InlineData("de1-tia1-parser", true, "[session de1-tia1-parser] ", "de1-tia1-parser")]
    [InlineData("cli", false, "[program cli] ", "program cli")]
    [InlineData("  ", true, "[session unnamed] ", "unnamed")]
    // No name ends the mark early, or starts a line of its own.
    [InlineData("a] b [node", true, "[session a- b -node] ", "a- b -node")]
    [InlineData("a\n[node] b", false, "[program a--node- b] ", "program a--node- b")]
    public void AMarkNamesItsSenderAndIsReadBackWithTheWords(string who, bool seen, string mark, string from)
    {
        SessionVoice.Mark(who, seen).ShouldBe(mark);

        SessionVoice.TryRead(mark + "carry on", out var read, out var words).ShouldBeTrue();
        (read, words).ShouldBe((from, "carry on"));
        SessionVoice.Is(mark).ShouldBeTrue();
    }

    [Fact]
    public void ALongNameIsCut() => SessionVoice.Mark(new string('a', 300)).ShouldBe($"[session {new string('a', 100)}] ");

    [Theory]
    [InlineData("carry on")]
    [InlineData("[node] a card opened")]
    [InlineData("the [session de1-helper] says so")]
    [InlineData("")]
    public void AnythingElseHasNoMark(string text)
    {
        SessionVoice.TryRead(text, out var from, out var words).ShouldBeFalse();
        (from, words).ShouldBe(("", text));
        SessionVoice.Is(text).ShouldBeFalse();
    }

    private static readonly FlightRow Flight = new()
    {
        Code = "PIL1", Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Branch = "flight/pil1", Worktree = "/w/PIL1", Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private static readonly LegRow Leg = new() { Flight = "PIL1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned };

    private static readonly PrReviewRow Review = new()
    {
        Repo = "SharpAstro/pilot", Number = 7, Url = "https://github.com/SharpAstro/pilot/pull/7", Base = "main", ClonePath = "/r/pilot", Worktree = "/w/fix-7", Head = "0123456789012345678901234567890123456789", Reviewer = "de1-review-pilot-7",
        State = PrReviewState.Reviewed, Report = "the parser misses a case", StartedAt = DateTimeOffset.UnixEpoch,
    };

    [Fact]
    public void EveryBriefOfASessionThatWorksSaysWhoseAMarkedMessageIs()
    {
        var plane = new Briefs.PlaneState("", "");
        foreach (var brief in new[]
        {
            Briefs.For(Flight, Leg, [Leg]), Briefs.Plan(Flight, [], "pilot"), Briefs.Validate(Flight, Leg, [Leg], "pilot"), Briefs.Review(Flight, [Leg], plane, "pilot"), Briefs.ReviewPr(Review, plane, null, "pilot"),
            Briefs.FixPr(Review, "topic", null), Briefs.Investigator("de1-investigate-pil1", "PIL1", "flight/PIL1", [InvestigationTrigger.Ring], [], "pilot"),
        })
        {
            brief.ReplaceLineEndings("\n").ShouldContain(Briefs.VoiceRule);
        }
        Briefs.VoiceRule.ShouldContain("never the controller's word");
    }

    /// <summary>The watchtower is told that unmarked words are the controller's, so the marked ones have to be named before that.</summary>
    [Fact]
    public void TheWatchtowerTakesOnlyUnmarkedWordsForTheControllers()
    {
        var rules = Briefs.WatchtowerRules("de1-watchtower", "pilot");

        var (marked, others) = (rules.IndexOf("begins `[session <name>]`", StringComparison.Ordinal), rules.IndexOf("Anything else is the controller's own words", StringComparison.Ordinal));
        marked.ShouldBeGreaterThan(0);
        others.ShouldBeGreaterThan(marked);
        rules[marked..others].ShouldContain("never the controller's word");
    }
}
