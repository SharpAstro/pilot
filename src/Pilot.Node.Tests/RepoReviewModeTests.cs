using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The repo's pilot-review mode: the reader of GitHub's properties answer, its cache, and the label rule that keeps a person's skip-review.</summary>
public sealed class RepoReviewModeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Answer(string value) => $$"""[{"property_name":"team","value":"x"},{"property_name":"pilot-review","value":{{value}}}]""";

    [Theory]
    [InlineData("\"open-prs\"", RepoReviewMode.OpenPrs)]
    [InlineData("\"flights\"", RepoReviewMode.Flights)]
    [InlineData("\"off\"", RepoReviewMode.Off)]
    [InlineData("null", RepoReviewMode.Flights)]
    [InlineData("\"Off\"", RepoReviewMode.Flights)]
    [InlineData("\"open_prs\"", RepoReviewMode.Flights)]
    [InlineData("[\"off\"]", RepoReviewMode.Flights)]
    public void OnlyTheExactWordsCountAndTheRestIsFlights(string value, RepoReviewMode expected) =>
        RepoReviewModes.ModeOf(GhCli.ParseProperties(Answer(value))).ShouldBe(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""[{"property_name":"team","value":"x"}]""")]
    [InlineData("""{"message":"Not Found","status":"404"}""")]
    [InlineData("not json")]
    public void AnUnsetPropertyAnEmptyListOrNoAnswerIsFlights(string? json) =>
        RepoReviewModes.ModeOf(json is null ? null : GhCli.ParseProperties(json)).ShouldBe(RepoReviewMode.Flights);

    [Fact]
    public void ThePropertiesAnswerIsReadAsNameToValueLeavingOutAnythingThatIsNoString()
    {
        var properties = GhCli.ParseProperties("""[{"property_name":"pilot-review","value":"off"},{"property_name":"unset","value":null},{"property_name":"many","value":["a"]}]""");
        properties.ShouldNotBeNull().ShouldBe(new Dictionary<string, string> { ["pilot-review"] = "off" });
        GhCli.ParseProperties("""{"message":"Not Found"}""").ShouldBeNull();
        GhCli.ParseProperties("nope").ShouldBeNull();
    }

    [Fact]
    public async Task ARepoIsReadOnceAndTheAnswerKeptTenMinutes()
    {
        var github = new FakeGitHub();
        github.RepoProperties["o/r"] = new Dictionary<string, string> { ["pilot-review"] = "open-prs" };
        var clock = new Clock();
        var cache = new RepoReviewModeCache(github, clock);

        (await cache.ModeAsync("o/r", Ct)).ShouldBe(RepoReviewMode.OpenPrs);
        clock.Now += TimeSpan.FromMinutes(9);
        (await cache.ModeAsync("O/R", Ct)).ShouldBe(RepoReviewMode.OpenPrs);
        github.RepoPropertiesRead.ShouldBe(1);

        github.RepoProperties["o/r"] = new Dictionary<string, string> { ["pilot-review"] = "off" };
        clock.Now += TimeSpan.FromMinutes(1);
        (await cache.ModeAsync("o/r", Ct)).ShouldBe(RepoReviewMode.Off);
        github.RepoPropertiesRead.ShouldBe(2);
    }

    [Fact]
    public async Task AFailedOrNullReadIsFlightsAndAskedAgainAfterAMinute()
    {
        var github = new FakeGitHub();
        var clock = new Clock();
        var cache = new RepoReviewModeCache(github, clock);

        // A repo GitHub cannot read (a 404, a user-owned repo): null.
        (await cache.ModeAsync("u/r", Ct)).ShouldBe(RepoReviewMode.Flights);
        clock.Now += TimeSpan.FromSeconds(59);
        (await cache.ModeAsync("u/r", Ct)).ShouldBe(RepoReviewMode.Flights);
        github.RepoPropertiesRead.ShouldBe(1);

        github.RepoProperties["u/r"] = new Dictionary<string, string> { ["pilot-review"] = "open-prs" };
        clock.Now += TimeSpan.FromSeconds(1);
        (await cache.ModeAsync("u/r", Ct)).ShouldBe(RepoReviewMode.OpenPrs);
        github.RepoPropertiesRead.ShouldBe(2);

        // A failed call counts the same.
        github.RepoPropertiesFail = new FlightException("gh failed");
        (await cache.ModeAsync("f/r", Ct)).ShouldBe(RepoReviewMode.Flights);
        github.RepoPropertiesRead.ShouldBe(3);
        clock.Now += TimeSpan.FromMinutes(1);
        (await cache.ModeAsync("f/r", Ct)).ShouldBe(RepoReviewMode.Flights);
        github.RepoPropertiesRead.ShouldBe(4);
    }

    [Fact]
    public async Task ARateLimitIsNotSwallowed()
    {
        var github = new FakeGitHub { RepoPropertiesFail = new RateLimitedException("limited", null) };
        await Should.ThrowAsync<RateLimitedException>(() => new RepoReviewModeCache(github, new Clock()).ModeAsync("o/r", Ct));
    }

    [Fact]
    public void TheLabelSwapTakesOffThePilotLabelsButNotSkipReviewAndRecheckStillGoes()
    {
        string[] have = [PilotMarks.Passed, PilotMarks.Recheck, PilotMarks.SkipReview, "bug", PilotMarks.Reviewing];
        PilotMarks.LabelsToRemove(have, PilotMarks.Changes).ShouldBe([PilotMarks.Passed, PilotMarks.Recheck, PilotMarks.Reviewing], ignoreOrder: true);
        PilotMarks.LabelsToRemove(have, PilotMarks.Passed).ShouldNotContain(PilotMarks.Passed);
        PilotMarks.ReadFromPeople.ShouldContain(PilotMarks.SkipReview);
        PilotMarks.LabelStyle(PilotMarks.SkipReview).Description.ShouldNotBe("set by pilot");
    }

    [Fact]
    public async Task TheFakeGitHubSwapKeepsSkipReviewWhileItReplacesTheOtherPilotLabels()
    {
        var github = new FakeGitHub();
        github.SetLabels(4, PilotMarks.Passed, PilotMarks.Recheck, PilotMarks.SkipReview, "bug");
        await github.SetPilotLabelAsync("repo", 4, PilotMarks.Reviewing, Ct);
        github.Labels[4].Keys.ShouldBe([PilotMarks.Reviewing, PilotMarks.SkipReview, "bug"], ignoreOrder: true);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
