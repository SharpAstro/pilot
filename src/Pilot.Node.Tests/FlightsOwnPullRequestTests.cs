using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A flight's PR is the one it opened from its branch in the repo, and the node merges it at the head its review read. A PR of a fork whose
/// branch has the same name, a second PR of the branch, and a head pushed after the review change neither. Git is real where a head is compared.
/// </summary>
[Trait("Category", "Slow")]
public sealed class FlightsOwnPullRequestTests() : ReviewTestsBase(realGit: true)
{
    private const string OtherHead = "0bad0bad0bad0bad0bad0bad0bad0bad0bad0bad";

    private const int Other = 666;

    // As GitHub's batch lists it: an open PR whose branch has the name of the flight's, updated last, so listed first.
    private static OpenPullRequest Of(FlightRow flight, bool fork, string head = OtherHead) =>
        GhBatchFixtures.One(new GhBatchFixtures.Scenario(QueueEnabled: false, Checks: [GhBatchFixtures.Passed()], Number: Other, Fork: fork, Branch: flight.Branch, Head: head));

    private PrChecks Looks(FlightRow flight)
    {
        _github.OpenBranches.GetOrAdd(flight.RepoPath, _ => new()).Enqueue(flight.Branch);
        return new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);
    }

    private async Task Look(PrChecks checks, FlightRow flight, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            _state.PrPolls.MarkDue(flight.RepoPath, flight.Branch, TimeSpan.Zero);
            await checks.LookAsync(Ct);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACheckThatGoesGreenOnItsSecondRunMergesTheFlightsPrAtTheHeadThatWasRead(bool fork)
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Pending;
        var (flight, number) = await Passed("40");
        var read = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull();
        var checks = Looks(flight);
        (await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", read)).Error.ShouldBeNull();
        _github.Checks = null;
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 2, 3, "build", "https://github.com/x/tianwen/actions/runs/1/job/2");
        await Look(checks, flight);

        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 3, 3);
        _github.ListedFirst = [Of(flight, fork)];
        await Look(checks, flight, times: 3);

        _github.Merged.ShouldAllBe(m => m.Number == number && m.Head == read);
        Open().SelectMany(c => c.Choices).Where(c => c.Verb == Verbs.Merge).ShouldAllBe(c => c.Args[0] == read);
        F(flight.Code).PullRequest.ShouldBe(number);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABranchBroughtUpToDateIsMergedAsTheFlightsPr(bool fork)
    {
        _legs.Models = new RoleModels(new NodeSettings { MergeMethod = "squash" });
        _github.Checks = ChoiceStatus.Passing;
        var (flight, number) = await Passed("41");
        var checks = Looks(flight);
        MainMoves();
        _github.MergeOf[number] = GhAnswers.MergeState(MergeKinds.Behind);
        _github.ListedFirst = [Of(flight, fork)];
        await Look(checks, flight);
        PrHeadAsPushed(flight);
        _github.MergeOf.Remove(number);

        await Look(checks, flight, times: 2);

        _github.Merged.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            m => m.Number.ShouldBe(number),
            m => m.Head.ShouldBe(_github.PrOrThrow.Head));
        F(flight.Code).State.ShouldBe(FlightState.Landed);
    }

    [Fact]
    public async Task APrOfTheSameHeadIsNotMergedInTheFlightsPlace()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, number) = await Passed("42");
        _github.ListedFirst = [Of(flight, fork: true, _github.PrOrThrow.Head)];

        await Look(Looks(flight), flight, times: 2);

        _github.Merged.ShouldHaveSingleItem().Number.ShouldBe(number);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMergeThatWaitsForItsChecksGoesOnWaitingBesideAnotherPrOfTheBranch(bool fork)
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Pending;
        var (flight, number) = await Passed("43");
        var checks = Looks(flight);
        (await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", _github.PrOrThrow.Head)).Error.ShouldBeNull();
        _github.ListedFirst = [Of(flight, fork)];

        await Look(checks, flight);

        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();
        _github.Checks = ChoiceStatus.Passing;
        await Look(checks, flight, times: 2);
        _github.Merged.ShouldHaveSingleItem().Number.ShouldBe(number);
    }

    [Fact]
    public async Task AfterAWriteToTheFlightsPrTheLookStillReadsThatOne()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, number) = await Passed("44");
        _github.OpenBranches.GetOrAdd(flight.RepoPath, _ => new()).Enqueue(flight.Branch);
        _github.ListedFirst = [Of(flight, fork: true)];
        using var look = LookSnapshot.Begin();
        // As a class that knows no flights reads: by the branch alone.
        var github = LookGitHub.Of(_github);

        (await github.PullRequestAsync(flight.RepoPath, flight.Branch, Ct)).ShouldNotBeNull().Number.ShouldBe(number);
        await github.SetPilotLabelAsync(flight.RepoPath, number, PilotMarks.Passed, Ct);

        (await github.PullRequestAsync(flight.RepoPath, flight.Branch, Ct)).ShouldNotBeNull().Number.ShouldBe(number);
    }

    [Fact]
    public async Task AMergeAskedForWhileTheBranchHasAnotherPrOpenIsRefusedWithBothNamed()
    {
        _github.Checks = ChoiceStatus.Passing;
        var (flight, number) = await Passed("45");
        var own = _github.PrOrThrow;
        _github.Pr = own with { Number = Other };

        var merge = await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", own.Head);

        merge.Error.ShouldNotBeNull().ShouldContain($"#{Other}");
        merge.Error.ShouldContain($"#{number}");
        _github.Merged.ShouldBeEmpty();
    }

    // A push made somewhere else than in the flight's plane (on GitHub's page, or by another machine) after the review passed: the node has it
    // read before it merges, and takes it into the plane for that. A merge commit is no exception where it holds more than the two sides; the base
    // alone, as GitHub's "Update branch" brings it, is.
    [Theory]
    [InlineData("a commit", true)]
    [InlineData("the base and a file more in its merge commit", true)]
    [InlineData("the base alone", false)]
    public async Task AHeadPushedFromOutsideThePlaneAfterThePassIsReadBeforeItIsMergedButForItsBase(string what, bool isRead)
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("46");
        var read = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull();
        var elsewhere = Path.Combine(_root, "elsewhere");
        Git(_root, "clone", "-q", "-b", flight.Branch, Git(Repo, "remote", "get-url", "origin"), elsewhere);
        if (what != "a commit")
        {
            Git(elsewhere, "checkout", "-q", "-b", "main", "origin/main");
            File.WriteAllText(Path.Combine(elsewhere, "base.cs"), "class Base { }\n");
            Git(elsewhere, "add", ".");
            Git(elsewhere, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "the base moves on");
            Git(elsewhere, "push", "-q", "origin", "main");
            Git(elsewhere, "checkout", "-q", flight.Branch);
            Git(elsewhere, "-c", "user.email=t@example.com", "-c", "user.name=t", "merge", "-q", "--no-ff", "--no-commit", "main");
        }
        if (what != "the base alone")
        {
            File.WriteAllText(Path.Combine(elsewhere, "more.cs"), "class More { }\n");
        }
        Git(elsewhere, "add", ".");
        Git(elsewhere, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", what);
        Git(elsewhere, "push", "-q", "origin", flight.Branch);
        var pushed = Git(elsewhere, "rev-parse", "HEAD");
        _github.Pr = _github.PrOrThrow with { Head = pushed };

        var started = _workers.Started.Count;

        await Look(Looks(flight), flight, times: 2);
        await Started(_legs, flight.Code);

        pushed.ShouldNotBe(read);
        if (!isRead)
        {
            _workers.Started.Count.ShouldBe(started);
            _github.Merged.ShouldHaveSingleItem().Head.ShouldBe(pushed);
            return;
        }
        _github.Merged.ShouldBeEmpty();
        _workers.Started.Count.ShouldBe(started + 1);
        Git(flight.Worktree, "rev-parse", "HEAD").ShouldBe(pushed);
        var review = F(flight.Code).Review.ShouldNotBeNull();
        review.State.ShouldBe(ReviewState.Reviewing);
        review.ReviewedHead.ShouldBe(pushed);
    }

    // A file of the flight's own that the base changed too, at its other end: git merges the two by itself, and nobody read them together. Whether a
    // worker took the base in or somebody elsewhere, the head is read before it is merged.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABaseThatChangedAFileOfTheFlightsOwnIsReadBeforeItIsMerged(bool elsewhere)
    {
        static string Lines(string first, string last) => $"// 1{first}\n// 2\n// 3\n// 4\n// 5\n// 6\n// 7\n// 8\n// 9{last}\n";
        void Committed(string folder, string text)
        {
            File.WriteAllText(Path.Combine(folder, "both.cs"), text);
            Git(folder, "add", ".");
            Git(folder, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "both.cs");
        }
        Committed(Repo, Lines("", ""));
        Git(Repo, "push", "-q", "origin", "main");
        _github.Checks = ChoiceStatus.Passing;
        var flight = await NewFlight("49", "parser");
        await Fly(flight, "parser");
        Committed(flight.Worktree, Lines(" of the flight", ""));
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        PrHeadAsPushed(flight);
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "fine")).Error.ShouldBeNull();
        var read = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull();
        Committed(Repo, Lines("", " of the base"));
        Git(Repo, "push", "-q", "origin", "main");
        var where = flight.Worktree;
        if (elsewhere)
        {
            where = Path.Combine(_root, "elsewhere");
            Git(_root, "clone", "-q", "-b", flight.Branch, Git(Repo, "remote", "get-url", "origin"), where);
        }
        Git(where, "fetch", "-q", "origin");
        Git(where, "-c", "user.email=t@example.com", "-c", "user.name=t", "merge", "-q", "--no-edit", "origin/main");
        File.ReadAllText(Path.Combine(where, "both.cs")).ReplaceLineEndings("\n").ShouldBe(Lines(" of the flight", " of the base"));
        Git(where, "push", "-q", "origin", flight.Branch);
        var pushed = Git(where, "rev-parse", "HEAD");
        _github.Pr = _github.PrOrThrow with { Head = pushed };
        var started = _workers.Started.Count;

        (await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", read)).Error.ShouldNotBeNull().ShouldContain("a review of it starts");
        await Started(_legs, flight.Code);

        _github.Merged.ShouldBeEmpty();
        _workers.Started.Count.ShouldBe(started + 1);
        var review = F(flight.Code).Review.ShouldNotBeNull();
        (review.State, review.ReviewedHead).ShouldBe((ReviewState.Reviewing, pushed));
        _state.Cards().ShouldNotContain(c => c.Kind == "review-kept");
    }

    // The person may merge a head that they looked at themselves. What a session sends, the watchtower's and an assistant's too, is a merge of the head that
    // the review read, whichever it names: one pushed since is read first.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHeadThatNoReviewReadIsMergedAtThePersonsWordAlone(bool session)
    {
        _legs.Models = new RoleModels(new NodeSettings { MergeMethod = "squash" });
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("48");
        File.WriteAllText(Path.Combine(flight.Worktree, "more.cs"), "class More { }\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "more");
        Git(flight.Worktree, "push", "-q", "origin", flight.Branch);
        var unread = Git(flight.Worktree, "rev-parse", "HEAD");
        _github.Pr = _github.PrOrThrow with { Head = unread };

        var merge = await _legs.RunAsync(new CommandRequest { Verb = Verbs.Merge, Target = Verbs.FlightTarget(flight.Code), Args = [unread], Who = session ? "du1-helper" : "cli", Agent = session, Autopilot = session }, Ct);

        if (session)
        {
            merge.Error.ShouldNotBeNull().ShouldContain("a review of it starts");
            _github.Merged.ShouldBeEmpty();
        }
        else
        {
            merge.Error.ShouldBeNull();
            _github.Merged.ShouldHaveSingleItem().Head.ShouldBe(unread);
        }
    }

    [Theory]
    [InlineData("node")]
    [InlineData("cli")]
    public async Task APrPointedAtAnotherBaseIsNotMergedOnTheReviewOfThisOne(string who)
    {
        _github.Checks = ChoiceStatus.Passing;
        var (flight, number) = await Passed("49");
        _github.Pr = _github.PrOrThrow with { Base = "pages" };

        var merge = await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), who, _github.PrOrThrow.Head);

        merge.Error.ShouldNotBeNull().ShouldContain($"#{number} goes into pages now");
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheFlightsPrIsOpenedBesideOneOfItsBranchThatGoesIntoAnotherBase()
    {
        var flight = await NewFlight("47", "parser");
        await Fly(flight, "parser");
        _github.Pr = GhAnswers.PullRequestByBranch("draft", number: Other, draft: false, raw: ("baseRefName", "pages"));

        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();

        _github.Created.ShouldHaveSingleItem().Base.ShouldBe("main");
        F(flight.Code).PullRequest.ShouldNotBe(Other);
    }
}
