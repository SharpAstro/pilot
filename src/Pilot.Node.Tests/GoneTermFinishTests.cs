using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A leg whose check names a test class a commit of the base removed after it was planned finishes, and its report says what became of the term
/// (#2288). The fake check answers as the job runner does: a term matching no test fails it.
/// </summary>
public sealed class GoneTermFinishTests : LegCommanderTestsBase
{
    private const string Project = "dotnet test Tests/Tests.csproj --filter ";

    public GoneTermFinishTests()
    {
        _checks.Judge = (command, cwd) => FilterTerms.Unmatched(command, cwd) is { } miss ? new CheckRun(1, $"no test matched {miss.Term.Text}") : null;
    }

    private static string Class(string name, params string[] methods) =>
        $"namespace N.Tests;\npublic class {name}\n{{\n{string.Concat(methods.Select(m => $"    [Fact] public void {m}() {{ }}\n"))}}}\n";

    private static void Write(string root, string relative, string text)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? root);
        File.WriteAllText(path, text);
    }

    // A flight whose base holds ATests, BTests and CTests, with the leg planned and started; returns the plane.
    private async Task<string> Started(string filter, params string[] planArgs)
    {
        Write(Repo, "Tests/Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        Write(Repo, "Tests/ATests.cs", Class("ATests", "FromA"));
        Write(Repo, "Tests/BTests.cs", Class("BTests", "FromB"));
        Write(Repo, "Tests/CTests.cs", Class("CTests", "FromC"));
        Git(Repo, "add", ".");
        Commit(Repo, "the test project");
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Planets"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        var planned = await Leg(Verbs.PlanLeg, "flight/TIA1", ["name=parser", "goal=Parse", "done-when=It passes", "check=" + Project + filter, .. planArgs]);
        planned.Ok.ShouldBeTrue(planned.Error);
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        return _state.Flights().Single().Worktree;
    }

    // The base commits what change does, and the plane merges it; returns the commit's short sha.
    private string BaseCommit(string plane, Action change)
    {
        change();
        Git(Repo, "add", ".");
        Commit(Repo, "the base changes the tests");
        var sha = Git(Repo, "rev-parse", "HEAD");
        Git(plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "merge", "--no-edit", "-q", "main");
        return CommitRefs.Short(sha);
    }

    private Task<CommandResult> Finish() => Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "ok");

    private const string Both = "'FullyQualifiedName~ATests|FullyQualifiedName~BTests'";

    [Fact]
    public async Task AClassTheBaseDeletedIsDroppedAndTheReportSaysWhichCommit()
    {
        var plane = await Started(Both);
        var sha = BaseCommit(plane, () => File.Delete(Path.Combine(Repo, "Tests/ATests.cs")));

        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        _checks.Runs.Single().Command.ShouldNotContain("ATests");
        L("parser").Check.ShouldBe(_checks.Runs.Single().Command);
        L("parser").Report.ShouldNotBeNull().ShouldContain($"check term FullyQualifiedName~ATests was dropped: commit {sha}");
    }

    [Fact]
    public async Task AClassFoldedIntoAnotherIsReplacedByIt()
    {
        var plane = await Started(Both);
        var sha = BaseCommit(plane, () =>
        {
            File.Delete(Path.Combine(Repo, "Tests/ATests.cs"));
            Write(Repo, "Tests/CTests.cs", Class("CTests", "FromC", "FromA"));
        });

        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        _checks.Runs.Single().Command.ShouldContain("FullyQualifiedName~N.Tests.CTests.|FullyQualifiedName~BTests");
        L("parser").Report.ShouldNotBeNull().ShouldContain($"check term FullyQualifiedName~ATests was replaced by FullyQualifiedName~N.Tests.CTests.: commit {sha}");
    }

    private async Task RefusedNaming(string term)
    {
        var finished = await Finish();

        finished.Ok.ShouldBeFalse();
        finished.Error.ShouldNotBeNull().ShouldContain($"no test matched FullyQualifiedName~{term}");
        _checks.Runs[^1].Command.ShouldContain(term);
        L("parser").Check.ShouldNotBeNull().ShouldContain(term);
        L("parser").GoneTerms.ShouldBeNull();
    }

    [Fact]
    public async Task ATermThatNeverMatchedIsStillRefused()
    {
        await Started(Both);
        var leg = L("parser");
        _state.PutLeg(leg with { Check = leg.Check?.Replace("ATests", "NeverTests", StringComparison.Ordinal) });

        await RefusedNaming("NeverTests");
    }

    [Fact]
    public async Task ATermTheLegDeclaredIsStillRefused()
    {
        var plane = await Started("'FullyQualifiedName~ATests|FullyQualifiedName~BTests'", "new-tests=ATests");
        BaseCommit(plane, () => File.Delete(Path.Combine(Repo, "Tests/ATests.cs")));

        await RefusedNaming("ATests");
    }

    [Fact]
    public async Task AClassTheFlightsOwnCommitDeletedIsStillRefused()
    {
        var plane = await Started(Both);
        File.Delete(Path.Combine(plane, "Tests/ATests.cs"));
        Git(plane, "add", ".");
        Commit(plane, "the flight deletes a class");

        await RefusedNaming("ATests");
    }

    // An older base commit removed something else the term matches; the flight's own commit then deletes the class.
    private async Task RefusedAfterTheBaseRemoved(string other, string text)
    {
        var plane = await Started(Both);
        BaseCommit(plane, () => Write(Repo, other, text));
        BaseCommit(plane, () => File.Delete(Path.Combine(Repo, other)));
        File.Delete(Path.Combine(plane, "Tests/ATests.cs"));
        Git(plane, "add", ".");
        Commit(plane, "the flight deletes a class");

        await RefusedNaming("ATests");
    }

    [Fact]
    public Task TheFlightsOwnDeletionIsRefusedWhenTheBaseOnceRemovedALongerName() =>
        RefusedAfterTheBaseRemoved("Tests/PushATests.cs", Class("PushATests", "FromPush"));

    [Fact]
    public Task TheFlightsOwnDeletionIsRefusedWhenTheBaseOnceRemovedAPartOfTheClass() =>
        RefusedAfterTheBaseRemoved("Tests/ATests.More.cs", "namespace N.Tests;\npublic partial class ATests\n{\n    [Fact] public void More() { }\n}\n");

    [Fact]
    public async Task TestsFoldedIntoAClassALaterCommitRenamedAreFoundThere()
    {
        var plane = await Started(Both);
        BaseCommit(plane, () =>
        {
            File.Delete(Path.Combine(Repo, "Tests/ATests.cs"));
            Write(Repo, "Tests/CTests.cs", Class("CTests", "FromC", "FromA"));
        });
        BaseCommit(plane, () =>
        {
            File.Delete(Path.Combine(Repo, "Tests/CTests.cs"));
            Write(Repo, "Tests/DTests.cs", Class("DTests", "FromC", "FromA"));
        });

        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        _checks.Runs.Single().Command.ShouldContain("FullyQualifiedName~N.Tests.DTests.|FullyQualifiedName~BTests");
        L("parser").Report.ShouldNotBeNull().ShouldContain("its tests are declared there now");
    }

    [Fact]
    public async Task AWidenedCheckStillSaysNoTestItNamedIsLeft()
    {
        var plane = await Started("FullyQualifiedName~ATests");
        var leg = L("parser");
        _state.PutLeg(leg with { Check = Project + "'((FullyQualifiedName~ATests)|Category=Invariant)|((FullyQualifiedName~N.Tests.BTests.)&Category!=Slow)'" });
        BaseCommit(plane, () => File.Delete(Path.Combine(Repo, "Tests/ATests.cs")));

        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        L("parser").Report.ShouldNotBeNull().ShouldContain("so it runs only what the node added to it");
    }

    // PILOT.md's form: the segment's project path is read from the folder the cd before it leads to.
    [Fact]
    public async Task ACheckWrittenWithCdSaysNoTestItNamedIsLeft()
    {
        var plane = await Started("FullyQualifiedName~ATests");
        _state.PutLeg(L("parser") with { Check = "cd Tests && dotnet test Tests.csproj --filter '((FullyQualifiedName~ATests)|Category=Invariant)|((FullyQualifiedName~N.Tests.BTests.)&Category!=Slow)'" });
        BaseCommit(plane, () => File.Delete(Path.Combine(Repo, "Tests/ATests.cs")));

        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        L("parser").Report.ShouldNotBeNull().ShouldContain("so it runs only what the node added to it");
    }

    // A planned term that ends in a dot looks like a reach group once the invariants wrap it; the flight's own change makes the finish widen the check.
    [Fact]
    public async Task ADotEndedTermTheInvariantsWrapIsReportedAndNotTakenForAReachTerm()
    {
        var plane = await Started("FullyQualifiedName~N.Tests.ATests.");
        L("parser").Check.ShouldNotBeNull().ShouldContain("'(FullyQualifiedName~N.Tests.ATests.)|Category=Invariant'");
        Write(plane, "Lib/Own.cs", "namespace N;\npublic class Own { }\n");
        Git(plane, "add", ".");
        Commit(plane, "the flight's own change");
        var sha = BaseCommit(plane, () => File.Delete(Path.Combine(Repo, "Tests/ATests.cs")));

        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        var report = L("parser").Report.ShouldNotBeNull();
        report.ShouldContain($"check term FullyQualifiedName~N.Tests.ATests. was dropped: commit {sha}");
        report.ShouldContain("no test the check named is left in Tests");
    }

    // CTests has its own RoundTrips, before the base deletes ATests; the commit may even touch its file.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletedClassWhoseMethodNameAnotherClassHasIsDropped(bool touched)
    {
        var plane = await Started(Both);
        BaseCommit(plane, () =>
        {
            Write(Repo, "Tests/ATests.cs", Class("ATests", "RoundTrips"));
            Write(Repo, "Tests/CTests.cs", Class("CTests", "RoundTrips"));
        });
        BaseCommit(plane, () =>
        {
            File.Delete(Path.Combine(Repo, "Tests/ATests.cs"));
            if (touched)
            {
                Write(Repo, "Tests/CTests.cs", Class("CTests", "RoundTrips", "Another"));
            }
        });
        // Renamed since: still not where the deleted test went.
        BaseCommit(plane, () =>
        {
            File.Delete(Path.Combine(Repo, "Tests/CTests.cs"));
            Write(Repo, "Tests/DTests.cs", Class("DTests", "RoundTrips"));
        });

        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        _checks.Runs.Single().Command.ShouldNotContain("CTests");
        _checks.Runs.Single().Command.ShouldNotContain("DTests");
        L("parser").Report.ShouldNotBeNull().ShouldContain("check term FullyQualifiedName~ATests was dropped");
    }

    // The finish passes with ATests replaced by the class its tests run in now; the report says so and names the commit.
    private async Task FinishesWith(string now, string sha)
    {
        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        _checks.Runs.Single().Command.ShouldContain($"'(FullyQualifiedName~{now}.|FullyQualifiedName~BTests)|Category=Invariant'");
        L("parser").Report.ShouldNotBeNull().ShouldContain($"check term FullyQualifiedName~ATests was replaced by FullyQualifiedName~{now}.: commit {sha}");
    }

    private const string Shared = "namespace N.Tests;\npublic abstract class SharedTests\n{\n    [Fact] public void FromShared() { }\n}\n";

    private const string SharedWithA = "namespace N.Tests;\npublic abstract class SharedTests\n{\n    [Fact] public void FromShared() { }\n    [Fact] public void FromA() { }\n}\n";

    // CTests inherits SharedTests from before the move and its own file is not touched by it. The base class may be renamed since.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TestsMovedToTheBaseClassOfAnUntouchedClassAreFoundInIt(bool renamed)
    {
        var plane = await Started(Both);
        BaseCommit(plane, () =>
        {
            Write(Repo, "Tests/SharedTests.cs", Shared);
            Write(Repo, "Tests/CTests.cs", Class("CTests : SharedTests", "FromC"));
        });
        var sha = BaseCommit(plane, () =>
        {
            File.Delete(Path.Combine(Repo, "Tests/ATests.cs"));
            Write(Repo, "Tests/SharedTests.cs", SharedWithA);
        });
        if (renamed)
        {
            BaseCommit(plane, () =>
            {
                File.Delete(Path.Combine(Repo, "Tests/SharedTests.cs"));
                Write(Repo, "Tests/CommonTests.cs", SharedWithA.Replace("SharedTests", "CommonTests", StringComparison.Ordinal));
                Write(Repo, "Tests/CTests.cs", Class("CTests : CommonTests", "FromC"));
            });
        }

        await FinishesWith("N.Tests.CTests", sha);
    }

    [Fact]
    public async Task ADeletedClassThatInheritedItsTestsIsDropped()
    {
        var plane = await Started(Both);
        BaseCommit(plane, () =>
        {
            Write(Repo, "Tests/SharedTests.cs", Shared);
            Write(Repo, "Tests/ATests.cs", "namespace N.Tests;\npublic class ATests : SharedTests { }\n");
        });
        var sha = BaseCommit(plane, () => File.Delete(Path.Combine(Repo, "Tests/ATests.cs")));

        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        L("parser").Report.ShouldNotBeNull().ShouldContain($"check term FullyQualifiedName~ATests was dropped: commit {sha}");
    }

    private string FoldedIntoC(string plane) => BaseCommit(plane, () =>
    {
        File.Delete(Path.Combine(Repo, "Tests/ATests.cs"));
        Write(Repo, "Tests/CTests.cs", Class("CTests", "FromC", "FromA"));
    });

    [Fact]
    public async Task TestsFoldedIntoAClassWhoseNamespaceALaterCommitRenamedInPlaceAreFoundThere()
    {
        var plane = await Started(Both);
        var sha = FoldedIntoC(plane);
        BaseCommit(plane, () => Write(Repo, "Tests/CTests.cs", Class("CTests", "FromC", "FromA").Replace("N.Tests", "N.Moved", StringComparison.Ordinal)));
        BaseCommit(plane, () => Write(Repo, "Tests/BTests.cs", Class("BTests", "FromB", "More")));

        await FinishesWith("N.Moved.CTests", sha);
    }

    // CTests stays, in the same file even: only the test goes on.
    [Fact]
    public async Task ATestALaterCommitMovedOnFromTheClassItWasFoldedIntoIsFoundThere()
    {
        var plane = await Started(Both);
        var sha = FoldedIntoC(plane);
        BaseCommit(plane, () => Write(Repo, "Tests/CTests.cs", Class("CTests", "FromC") + "public class ETests\n{\n    [Fact] public void FromA() { }\n}\n"));

        await FinishesWith("N.Tests.ETests", sha);
    }

    [Fact]
    public async Task ATestMovedAndThenDeletedIsDropped()
    {
        var plane = await Started(Both);
        var sha = FoldedIntoC(plane);
        BaseCommit(plane, () => Write(Repo, "Tests/CTests.cs", Class("CTests", "FromC")));

        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        _checks.Runs.Single().Command.ShouldNotContain("CTests");
        L("parser").Report.ShouldNotBeNull().ShouldContain($"check term FullyQualifiedName~ATests was dropped: commit {sha} of the base moved its tests, and a later one removed them");
    }

    // Moved on more often than the node follows: it cannot say they are gone, so the term stays.
    [Fact]
    public async Task ATermWhoseTestsCannotBeFollowedToTheBaseIsStillRefused()
    {
        var plane = await Started(Both);
        FoldedIntoC(plane);
        for (var i = 0; i < 6; i++)
        {
            var space = $"N.Moved{i}";
            BaseCommit(plane, () => Write(Repo, "Tests/CTests.cs", Class("CTests", "FromC", "FromA").Replace("N.Tests", space, StringComparison.Ordinal)));
        }

        await RefusedNaming("ATests");
    }

    // The commit leaves the name as often in the file as it was: the namespace renamed in place, or the class emptied and kept.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATermGoneWithItsClassNameStillThereIsReplaced(bool emptied)
    {
        var plane = await Started(emptied ? Both : "'FullyQualifiedName~N.Tests.ATests|FullyQualifiedName~BTests'");
        var sha = BaseCommit(plane, () =>
        {
            Write(Repo, "Tests/ATests.cs", emptied ? Class("ATests") : Class("ATests", "FromA").Replace("N.Tests", "N.Moved", StringComparison.Ordinal));
            Write(Repo, "Tests/CTests.cs", emptied ? Class("CTests", "FromC", "FromA") : Class("CTests", "FromC"));
        });
        BaseCommit(plane, () => Write(Repo, "Tests/BTests.cs", Class("BTests", "FromB", "More")));

        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        var now = emptied ? "N.Tests.CTests." : "N.Moved.ATests.";
        _checks.Runs.Single().Command.ShouldContain($"FullyQualifiedName~{now}|FullyQualifiedName~BTests");
        L("parser").Report.ShouldNotBeNull().ShouldContain($"was replaced by FullyQualifiedName~{now}: commit {sha}");
    }

    // A check that names the invariants itself is stored as it was planned, and reads as planned, not as a segment the node added.
    [Theory]
    [InlineData("'Category=Invariant|FullyQualifiedName~ATests'")]
    [InlineData("'Category=Invariant|(FullyQualifiedName~N.Tests.ATests.)'")]
    [InlineData("'(Category=Invariant)|FullyQualifiedName~ATests'")]
    public async Task ACheckPlannedWithTheInvariantsFirstSaysNoTestItNamedIsLeft(string filter)
    {
        Write(Repo, "Tests/Guards.cs", "namespace N.Tests;\n[Trait(\"Category\", \"Invariant\")]\npublic class Guards\n{\n    [Fact] public void Holds() { }\n}\n");
        var plane = await Started(filter);
        L("parser").Check.ShouldBe(Project + filter);
        // The flight's own change makes the finish widen the check, which first takes out the reach terms that are gone.
        Write(plane, "Lib/Own.cs", "namespace N;\npublic class Own { }\n");
        Git(plane, "add", ".");
        Commit(plane, "the flight's own change");
        var sha = BaseCommit(plane, () => File.Delete(Path.Combine(Repo, "Tests/ATests.cs")));

        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        _checks.Runs.Single().Command.ShouldBe(Project + "Category=Invariant");
        var report = L("parser").Report.ShouldNotBeNull();
        report.ShouldContain($"was dropped: commit {sha}");
        report.ShouldContain("no test the check named is left in Tests, so it runs its invariant tests instead");
    }

    [Fact]
    public async Task ALegWhoseOnlyTermIsGoneFinishesOnWhatIsLeft()
    {
        var plane = await Started("FullyQualifiedName~ATests");
        BaseCommit(plane, () => File.Delete(Path.Combine(Repo, "Tests/ATests.cs")));

        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        _checks.Runs.Single().Command.ShouldBe("dotnet build Tests/Tests.csproj");
        L("parser").Report.ShouldNotBeNull().ShouldContain("no test the check named is left in Tests");
    }

    [Fact]
    public async Task TheLineStaysInTheReportWhenTheFirstFinishFailedForAnotherReason()
    {
        var plane = await Started(Both);
        var sha = BaseCommit(plane, () => File.Delete(Path.Combine(Repo, "Tests/ATests.cs")));
        _checks.Script.Enqueue(new CheckRun(1, "a test failed"));

        (await Finish()).Ok.ShouldBeFalse();
        var finished = await Finish();

        finished.Ok.ShouldBeTrue(finished.Error);
        L("parser").Report.ShouldNotBeNull().ShouldContain($"check term FullyQualifiedName~ATests was dropped: commit {sha}");
    }
}
