using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The guards before a leg start, a plan or a push ask GitHub nothing about auto-merge on a repo whose allow_auto_merge is off, since no PR
/// there can be armed (PIL1438, #1419's comment): off skips the armed read and the disarm; unknown or on keeps today's check; a PR the node
/// itself armed on GitHub is still disarmed. In memory, no process.
/// </summary>
public sealed class AutoMergeOffGuardTests : LegCommanderTestsBase
{
    private const string PrHead = "cafe0000aaaabbbbccccdddd";
    private const string PrUrl = "https://github.com/x/tianwen/pull/63";

    public AutoMergeOffGuardTests() => _legs.Models = new RoleModels(null);

    private async Task<FlightRow> PrOpenNextLegPlanned(string[]? armedBy = null)
    {
        await FlightWithTwoLegs();
        _state.PutLeg(L("parser") with { State = LegState.Done });
        _state.PutFlight(_state.Flights().Single() with
        {
            PullRequest = 63, PullRequestUrl = PrUrl, MergeWhenGreen = armedBy,
            Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", ReviewedHead = PrHead, StartedAt = DateTimeOffset.UtcNow },
        });
        _github.Pr = GhAnswers.PullRequestByBranch(number: 63, head: PrHead, url: PrUrl);
        return _state.Flights().Single();
    }

    private int ArmedReads => _github.Reads.Where(r => r.Key.Call == nameof(IGitHub.AutoMergeArmedAsync)).Sum(r => r.Value);

    private static string[] Plan => ["name=ship", "goal=Ship it", "done-when=It ships", "item=The step"];

    // Each case: the setting, whether the armed read and a disarm are expected.
    public static TheoryData<bool?, bool> Settings => new()
    {
        { false, false },
        { null, true },
        { true, true },
    };

    [Theory]
    [MemberData(nameof(Settings))]
    public async Task AStartLegAsksAboutAutoMergeOnlyWhenTheSettingIsNotOff(bool? setting, bool asks)
    {
        await PrOpenNextLegPlanned();
        _github.AutoMergeSetting = setting;
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));

        var result = await Leg(Verbs.StartLeg, "flight/TIA1/render");

        result.Error.ShouldBeNull();
        (ArmedReads > 0).ShouldBe(asks);
        _github.AutoMergeDisarmed.Any().ShouldBe(asks);
    }

    [Theory]
    [MemberData(nameof(Settings))]
    public async Task APlanLegAsksAboutAutoMergeOnlyWhenTheSettingIsNotOff(bool? setting, bool asks)
    {
        var flight = await PrOpenNextLegPlanned();
        _github.AutoMergeSetting = setting;
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));

        var result = await Leg(Verbs.PlanLeg, Verbs.FlightTarget(flight.Code), Plan);

        result.Error.ShouldBeNull();
        (ArmedReads > 0).ShouldBe(asks);
        _github.AutoMergeDisarmed.Any().ShouldBe(asks);
    }

    [Theory]
    [MemberData(nameof(Settings))]
    public async Task APushAsksAboutAutoMergeOnlyWhenTheSettingIsNotOff(bool? setting, bool asks)
    {
        var flight = await PrOpenNextLegPlanned();
        _state.PutLeg(L("render") with { State = LegState.Done });
        _github.AutoMergeSetting = setting;
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));

        // The push itself may go on or stop on the fake git; what is checked is the guard before it.
        await Leg(Verbs.OpenPr, Verbs.FlightTarget(flight.Code));

        (ArmedReads > 0).ShouldBe(asks);
        _github.AutoMergeDisarmed.Any().ShouldBe(asks);
    }

    [Fact]
    public async Task AStartLegOnAPrTheNodeArmedOnGitHubStillAsksAndDisarmsWithTheSettingOff()
    {
        await PrOpenNextLegPlanned(["abc12345", "squash", LegCommander.ArmedByGitHub]);
        _github.AutoMergeSetting = false;
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));

        var result = await Leg(Verbs.StartLeg, "flight/TIA1/render");

        result.Error.ShouldBeNull();
        (ArmedReads > 0).ShouldBeTrue();
        _github.AutoMergeDisarmed.ShouldContain(63);
    }

    [Fact]
    public async Task APushOnAPrTheNodeArmedOnGitHubStillAsksAndDisarmsWithTheSettingOff()
    {
        var flight = await PrOpenNextLegPlanned(["abc12345", "squash", LegCommander.ArmedByGitHub]);
        _state.PutLeg(L("render") with { State = LegState.Done });
        _github.AutoMergeSetting = false;
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));

        await Leg(Verbs.OpenPr, Verbs.FlightTarget(flight.Code));

        (ArmedReads > 0).ShouldBeTrue();
        _github.AutoMergeDisarmed.ShouldContain(63);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("true\n", true)]
    [InlineData("TRUE", true)]
    [InlineData("false", false)]
    [InlineData("false\n", false)]
    [InlineData("null", null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    public void TheRestAnswerReadsThreeWays(string output, bool? expected)
    {
        GhCli.ParseAllowAutoMergeSetting(output).ShouldBe(expected);
        GhCli.ParseAllowAutoMerge(output).ShouldBe(expected == true);
    }

    [Theory]
    [InlineData(0, "true", true)]
    [InlineData(0, "false", false)]
    [InlineData(0, "null", null)]
    [InlineData(1, "true", null)]
    [InlineData(1, "false", null)]
    [InlineData(4, "", null)]
    public void AFailedCallIsUnknownWhateverItPrinted(int exit, string output, bool? expected) =>
        GhCli.SettingOf(exit, output).ShouldBe(expected);

    [Fact]
    public void AnUnknownReadIsRememberedForAMinuteAndAnAnswerForTenMinutes()
    {
        var cache = new GhCli.AutoMergeSettingCache();
        var at = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

        cache.TryGet("repo", at, out _).ShouldBeFalse();

        // A failed or null read: unknown, asked again only once the minute is over.
        cache.Put("repo", null, at);
        cache.TryGet("repo", at.AddSeconds(30), out var unknown).ShouldBeTrue();
        unknown.ShouldBeNull();
        cache.TryGet("repo", at + GhCli.AutoMergeSettingCache.UnknownFor, out _).ShouldBeFalse();

        // An answer (off) is kept ten minutes, well past the unknown's minute.
        var then = at.AddMinutes(2);
        cache.Put("repo", false, then);
        cache.TryGet("repo", then.AddMinutes(9), out var off).ShouldBeTrue();
        off.ShouldBe(false);
        cache.TryGet("repo", then.AddMinutes(10), out _).ShouldBeFalse();

        // Per repo folder, folders compared without case.
        cache.TryGet("REPO", then.AddMinutes(1), out var same).ShouldBeTrue();
        same.ShouldBe(false);
        cache.TryGet("other", then, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(0, "", "", false)]
    [InlineData(1, "", "auto-merge is not enabled for this pull request", false)]
    [InlineData(1, "not enabled", "", false)]
    [InlineData(1, "", "HTTP 502 bad gateway", true)]
    [InlineData(1, "boom on stdout", "", true)]
    public void ADisarmFailsOnlyWhenItWasNotAlreadyOff(int exit, string output, string error, bool fails)
    {
        var said = GhCli.DisarmFailureSaid(exit, output, error);
        (said is not null).ShouldBe(fails);
        if (fails)
        {
            said.ShouldBe(error.Length > 0 ? error : output);
        }
    }
}
