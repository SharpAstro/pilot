using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The owner's rule of 2026-12-30: no wide searches, and online-only files stay online. Every session the node starts is told so in its brief, whatever its role: a search for
/// files opened an archive in OneDrive that was online only, and 5.3 GB of it landed on a nearly full disk (DE1).
/// </summary>
public sealed class SearchRuleBriefTests
{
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

    private static readonly Briefs.PlaneState Plane = new("", "");

    private static string BriefOf(string role) => role switch
    {
        "worker" => Briefs.For(Flight, Leg, [Leg]),
        "planner" => Briefs.Plan(Flight, [], "pilot"),
        "validator" => Briefs.Validate(Flight, Leg, [Leg], "pilot"),
        "ticker" => Briefs.Tick(Flight, Leg, [Leg], "pilot"),
        "reviewer" => Briefs.Review(Flight, [Leg], Plane, "pilot"),
        "PR reviewer" => Briefs.ReviewPr(Review, Plane, null, "pilot"),
        "fixer" => Briefs.FixPr(Review, "topic", null),
        "investigator" => Briefs.Investigator("de1-investigate-pil1", "PIL1", "flight/PIL1", [InvestigationTrigger.Ring], [], "pilot"),
        "designer" => Briefs.Designer(new DesignDetail { Row = new DesignRow { Id = "DSN-1" }, Folder = "f", DraftFolder = "f/draft" }, "{}", null, "pilot"),
        "watchtower" => Briefs.WatchtowerRules("de1-watchtower", "pilot"),
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "there is no such brief"),
    };

    [Theory]
    [InlineData("worker")]
    [InlineData("planner")]
    [InlineData("validator")]
    [InlineData("ticker")]
    [InlineData("reviewer")]
    [InlineData("PR reviewer")]
    [InlineData("fixer")]
    [InlineData("investigator")]
    [InlineData("designer")]
    [InlineData("watchtower")]
    public void EveryBriefSaysToSearchNarrowlyAndToLeaveOnlineOnlyFilesOnline(string role) => BriefOf(role).ShouldContain(Briefs.SearchRule);

    [Fact]
    public void TheRuleNamesThePlacesTheTargetAndTheFlagOfAnOnlineOnlyFile()
    {
        foreach (var said in new[] { "a drive's", "$HOME", "OneDrive", "the closest subfolder", "the file extensions", "online only", "0x400000", "Scripts and jobs keep to this too." })
        {
            Briefs.SearchRule.ReplaceLineEndings(" ").ShouldContain(said);
        }
    }

    /// <summary>The spin rule is for every brief that writes or reviews code, and the fixer, which writes it, had been left out.</summary>
    [Theory]
    [InlineData("worker")]
    [InlineData("planner")]
    [InlineData("reviewer")]
    [InlineData("PR reviewer")]
    [InlineData("fixer")]
    public void EveryBriefThatWritesOrReviewsCodeForbidsBusySpinning(string role) => BriefOf(role).ShouldContain(Briefs.NoSpinRule);
}
