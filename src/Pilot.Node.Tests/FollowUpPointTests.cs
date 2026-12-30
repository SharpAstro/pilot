using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1507: one review point of TIA2580 (R1.6) became three issues in Node.Lib. Two sessions filed it with `pilot follow-up` under two titles (#6 and #7, two
/// minutes apart), and the merge filed it again as a point deferred to that repo (#8). A follow-up is kept by the point it is for: a second one for that
/// point is answered with the first, and the merge links the point to it.
/// </summary>
public sealed class FollowUpPointTests : ReviewTestsBase
{
    public FollowUpPointTests() => FlyingSiblings("pilot");

    private async Task<FlightRow> Flight(string issue = "41")
    {
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "controller", issue, "Flight " + issue)).Ok.ShouldBeTrue();
        return _state.Flights().Single();
    }

    private Task<CommandResult> FollowUp(FlightRow flight, string title, string body, string? point = null) =>
        _flights.RunAsync(new CommandRequest
        {
            Verb = Verbs.FlightFollowUp, Target = Verbs.FlightTarget(flight.Code), Who = "worker",
            Args = point is null ? ["SharpAstro/pilot", title, body] : ["SharpAstro/pilot", title, body, Verbs.PointFlag, point],
        }, Ct);

    [Fact]
    public async Task ASecondFollowUpForTheSamePointUnderAnotherTitleFilesNothing()
    {
        var flight = await Flight();
        (await FollowUp(flight, "ContainedProcess (Windows): child stdio pipe ends are inheritable", "Take the lock.", point: "TIA2580:R1.6")).Ok.ShouldBeTrue();
        var first = _github.Issues.Keys.Single();
        _state.Flights().Single().RepoFollowUps.ShouldHaveSingleItem().Point.ShouldBe("R1.6");
        _github.IssueBodies[first].ShouldContain(":R1.6");

        // The other session names the point only in its body.
        var again = await FollowUp(flight, "ContainedProcess on Windows: child stdio pipe ends stay inheritable", "Found in the review (note R1.6).");

        again.Ok.ShouldBeTrue(again.Error);
        again.Made.ShouldNotBeNull().ShouldContain($"#{first}");
        again.Made.ShouldContain("nothing filed");
        _github.Issues.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AFollowUpNamingNoPointOrSeveralIsKeptByItsTitleAlone()
    {
        FlightCommander.PointOf(null, "Expose the thing", "The renderer needs it.").ShouldBeNull();
        FlightCommander.PointOf(null, "Two points", "R1.2 and R1.3 both want it.").ShouldBeNull();
        FlightCommander.PointOf(null, "One point", "As R2.1 asked.").ShouldBe("R2.1");
        FlightCommander.PointOf("pil5:r1.6", "t", "b").ShouldBe("R1.6");

        var flight = await Flight();
        (await FollowUp(flight, "A first thing", "Needed.")).Ok.ShouldBeTrue();
        (await FollowUp(flight, "A second thing", "Needed too.")).Ok.ShouldBeTrue();
        _github.Issues.Count.ShouldBe(2);
    }

    [Fact]
    public void AMergedPointIsLinkedToTheFollowUpRecordedForItOrNamedInItsAnswer()
    {
        CrossRepoFollowUp[] recorded =
        [
            new() { Repo = "SharpAstro/Node.Lib", Issue = 6, Title = "a", Point = "R1.6" },
            new() { Repo = "SharpAstro/Node.Lib", Issue = 7, Title = "b" },
            new() { Repo = "SharpAstro/DIR.Lib", Issue = 9, Title = "c", Point = "R1.7" },
        ];
        ReviewFollowUp.Item Point(string key, string why) => new(key, "the pipe ends are inheritable", why, "") { Kind = ReviewPoints.DeferReason.OtherRepo };

        DeferredRoutes.FiledAs(recorded, "Node.Lib", Point("R1.6", "belongs in Node.Lib")).ShouldBe(6);
        DeferredRoutes.FiledAs(recorded, "Node.Lib", Point("R1.8", "filed in Node.Lib as Node.Lib#7")).ShouldBe(7);
        // Another repo's record, a number of another repo, and nothing recorded: filed as before.
        DeferredRoutes.FiledAs(recorded, "Node.Lib", Point("R1.7", "belongs in Node.Lib")).ShouldBeNull();
        DeferredRoutes.FiledAs(recorded, "Node.Lib", Point("R1.9", "see tianwen#7, belongs in Node.Lib")).ShouldBeNull();
        DeferredRoutes.FiledAs(null, "Node.Lib", Point("R1.6", "belongs in Node.Lib")).ShouldBeNull();
    }

    [Fact]
    public void APointTheFlightTiedIsResolvedToThatRepoAndIssueBeforeAnyTextIsRead()
    {
        CrossRepoFollowUp[] recorded = [new() { Repo = "SharpAstro/.github", Issue = 32, Title = "t", Point = "R1.6" }];
        var context = new DeferredRoutes.Context(_github, System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nowhere", "pilot"), "PIL1", null);
        ReviewFollowUp.Item Point(string key, string why) => new(key, "a point", why, "") { Kind = ReviewPoints.DeferReason.OtherRepo };

        var tied = DeferredRoutes.Resolve(context, Point("r1.6", "deferred, another repo: tianwen"), recorded);

        tied.Refusal.ShouldBeNull();
        tied.Repo.ShouldBe("SharpAstro/.github");
        tied.Filed.ShouldBe(32);
        DeferredRoutes.Resolve(context, Point("R1.6", "names no repo"), recorded).Filed.ShouldBe(32);
        // No tie for the point: the text is read as before, and a why naming no repo is refused.
        DeferredRoutes.Resolve(context, Point("R1.7", "names no repo"), recorded).Refusal.ShouldNotBeNull();
        DeferredRoutes.Resolve(context, Point("R1.7", "SharpAstro/DIR.Lib: belongs there"), recorded).Repo.ShouldBe("SharpAstro/DIR.Lib");
    }
}
