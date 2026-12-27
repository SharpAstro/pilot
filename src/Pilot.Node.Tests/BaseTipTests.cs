using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The base is the commit that GitHub says its branch is at. A name in the clone that points elsewhere brings nothing into a branch, takes no pass along and hides nothing from a reviewer.
/// </summary>
public sealed class BaseTipTests : ReviewTestsBase
{
    /// <summary>A passed flight, and then a commit on main at the origin.</summary>
    private async Task<(string Read, string Main)> PassedAndMainMovesOn()
    {
        var flight = await NewFlight("6", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA6"), "controller");
        (await Run(Verbs.Review, "flight/TIA6", Reviewer("TIA6"), "pass", "fine")).Ok.ShouldBeTrue();
        File.WriteAllText(Path.Combine(Repo, "later.txt"), "later\n");
        Git(Repo, "add", ".");
        Git(Repo, "commit", "-q", "-m", "later on main");
        Git(Repo, "push", "-q", "origin", "main");
        return (Git(F("TIA6").Worktree, "rev-parse", "HEAD"), Git(Repo, "rev-parse", "main"));
    }

    [Fact]
    public async Task WhatTheCloneCallsTheBaseIsNotBroughtInWhereGitHubSaysAnotherCommit()
    {
        var (read, main) = await PassedAndMainMovesOn();
        // The clone's origin/main holds one commit more, which the origin never had, and a fetch does not put it back in time.
        File.WriteAllText(Path.Combine(Repo, "unread.txt"), "unread\n");
        Git(Repo, "add", ".");
        Git(Repo, "commit", "-q", "-m", "nobody read this");
        Git(Repo, "update-ref", "refs/remotes/origin/main", Git(Repo, "rev-parse", "main"));
        _testGit.Intercept = (args, _) => args[0] == "fetch" ? new GitRun(0, "", "") : null;

        (await _legs.BringUpToDateAsync("TIA6", Ct)).ShouldBeNull();

        var plane = F("TIA6").Worktree;
        File.Exists(Path.Combine(plane, "later.txt")).ShouldBeTrue("the base as GitHub has it came in");
        File.Exists(Path.Combine(plane, "unread.txt")).ShouldBeFalse("and nothing beside it");
        var head = Git(plane, "rev-parse", "HEAD");
        F("TIA6").Review.ShouldNotBeNull().ShouldSatisfyAllConditions(r => r.State.ShouldBe(ReviewState.Passed), r => r.ReviewedHead.ShouldBe(head));
        head.ShouldNotBe(read);
        Git(plane, "rev-parse", "HEAD^2").ShouldBe(main);
    }

    /// <summary>What the node brings in with each push of a flight's branch, before anybody has reviewed it, is that commit too.</summary>
    [Fact]
    public async Task ABranchIsPushedWithTheBaseAsGitHubHasIt()
    {
        var flight = await NewFlight("6", "parser");
        await Fly(flight, "parser");
        var fetched = Git(Repo, "rev-parse", "refs/remotes/origin/main");
        File.WriteAllText(Path.Combine(Repo, "later.txt"), "later\n");
        Git(Repo, "add", ".");
        Git(Repo, "commit", "-q", "-m", "later on main");
        Git(Repo, "push", "-q", "origin", "main");
        var main = Git(Repo, "rev-parse", "main");
        // The clone's own name for the base is where the last fetch left it, as when another clone pushed (a push from this one moves it), and the next fetch fails.
        Git(Repo, "update-ref", "refs/remotes/origin/main", fetched);
        _testGit.Intercept = (args, _) => args is ["fetch", "--quiet", "origin"] ? new GitRun(1, "", "could not resolve host") : null;

        (await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA6"), "controller")).Error.ShouldBeNull();

        var plane = F("TIA6").Worktree;
        File.Exists(Path.Combine(plane, "later.txt")).ShouldBeTrue();
        Git(plane, "rev-parse", "HEAD^2").ShouldBe(main);
    }

    [Fact]
    public async Task NoPassGoesAlongWhereGitHubDoesNotSayWhereTheBaseIs()
    {
        var (read, _) = await PassedAndMainMovesOn();
        _github.TipOf = _ => null;

        (await _legs.BringUpToDateAsync("TIA6", Ct)).ShouldBeNull();

        File.Exists(Path.Combine(F("TIA6").Worktree, "later.txt")).ShouldBeTrue("the branch is brought up to date all the same");
        F("TIA6").Review.ShouldNotBeNull().State.ShouldNotBe(ReviewState.Passed, "and is reviewed afresh");
        Git(F("TIA6").Worktree, "rev-parse", "HEAD").ShouldNotBe(read);
    }

    [Fact]
    public async Task AReviewerComparesWithTheBasesOwnCommit()
    {
        var flight = await NewFlight("6", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA6"), "controller");

        var brief = _workers.Started.Last(s => s.Name == Reviewer("TIA6")).Brief;

        var main = Git(Repo, "rev-parse", "main");
        brief.ShouldContain($"git diff {main}...HEAD");
        brief.ShouldContain($"git show {main}:CLAUDE.md");
        Briefs.Review(F("TIA6"), _state.Legs("TIA6"), new Briefs.PlaneState("", ""), "pilot").ShouldContain("git diff refs/remotes/origin/main...HEAD", customMessage: "where GitHub did not say, the remote's branch in full");
    }

    [Fact]
    public async Task ACommitThatTheCloneLacksIsFetchedAndOneThatDoesNotComeIsNoAnswer()
    {
        var main = Git(Repo, "rev-parse", "main");
        (await BaseTip.AskAsync(_git, _github, Repo, "origin/main", Ct)).ShouldBe(main);
        (await BaseTip.AskAsync(_git, _github, Repo, "refs/remotes/origin/main", Ct)).ShouldBe(main);
        (await BaseTip.AskAsync(_git, _github, Repo, "gone", Ct)).ShouldBeNull();

        const string elsewhere = "0123456789012345678901234567890123456789";
        var fetched = new List<string>();
        _testGit.Intercept = (args, _) => args[0] == "fetch" ? Fetched(args) : null;
        _github.TipOf = _ => elsewhere;
        (await BaseTip.AskAsync(_git, _github, Repo, "main", Ct)).ShouldBeNull();
        fetched.ShouldBe([$"fetch --quiet origin {elsewhere}"]);

        _github.TipOf = _ => "main";
        (await BaseTip.AskAsync(_git, _github, Repo, "main", Ct)).ShouldBeNull("a commit's id and nothing else");
        _github.TipOf = _ => throw new FlightException("gh is out of calls");
        (await BaseTip.AskAsync(_git, _github, Repo, "main", Ct)).ShouldBeNull();
        // gh that hangs is ended by its own time limit, which is no stop of the node's.
        _github.TipOf = _ => throw new OperationCanceledException();
        (await BaseTip.AskAsync(_git, _github, Repo, "main", Ct)).ShouldBeNull();
        await Should.ThrowAsync<OperationCanceledException>(() => BaseTip.AskAsync(_git, _github, Repo, "main", new CancellationToken(canceled: true)));

        GitRun Fetched(IReadOnlyList<string> args)
        {
            fetched.Add(string.Join(' ', args));
            return new GitRun(0, "", "");
        }
    }
}

/// <summary>The remote's branches by their full names (<see cref="RemoteNames"/>), as the node's git gets them.</summary>
public sealed class RemoteNamesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2n-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose() => TestDirs.DeleteTree(_root);

    [Theory]
    [InlineData("merge --no-edit origin/main", "merge --no-edit refs/remotes/origin/main")]
    [InlineData("merge -m origin/main origin/main", "merge -m origin/main refs/remotes/origin/main")]
    [InlineData("diff --stat origin/main...HEAD", "diff --stat refs/remotes/origin/main...HEAD")]
    [InlineData("log --oneline HEAD..origin/a/b", "log --oneline HEAD..refs/remotes/origin/a/b")]
    [InlineData("log origin/x..origin/y -- origin/z", "log refs/remotes/origin/x..refs/remotes/origin/y -- origin/z")]
    [InlineData("rev-list HEAD ^origin/main", "rev-list HEAD ^refs/remotes/origin/main")]
    [InlineData("show origin/main:docs/a..b.md", "show refs/remotes/origin/main:docs/a..b.md")]
    [InlineData("worktree add -B t folder origin/main", "worktree add -B t folder refs/remotes/origin/main")]
    [InlineData("-c core.quotepath=false diff origin/main...HEAD", "-c core.quotepath=false diff refs/remotes/origin/main...HEAD")]
    [InlineData("rev-parse --verify refs/remotes/origin/main", "rev-parse --verify refs/remotes/origin/main")]
    [InlineData("push origin origin/main:refs/heads/x", "push origin origin/main:refs/heads/x")]
    [InlineData("fetch --quiet origin main", "fetch --quiet origin main")]
    public void ABranchOfTheRemoteIsNamedInFull(string args, string full) => string.Join(' ', RemoteNames.InFull(args.Split(' '))).ShouldBe(full);

    [Theory]
    [InlineData("origin/main\n", "origin/main")]
    [InlineData("remotes/origin/main\n", "origin/main")]
    [InlineData("refs/remotes/origin/main\n", "origin/main")]
    [InlineData("", "")]
    public void TheRemotesOwnDefaultIsReadHoweverMuchOfItsNameGitSays(string said, string named) => RemoteNames.Short(said).ShouldBe(named);

    /// <summary>Asked of git itself: a tag and a branch with the short name of the remote's branch, and an object that the clone shows another in place of.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheNodesGitTakesTheRemotesBranchAndTheObjectsThemselves()
    {
        var git = new GitCli();
        await Git("init", "-q", "-b", "main", ".");
        await Git("config", "user.name", "t");
        await Git("config", "user.email", "t@example.com");
        await Git("config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(_root, "a.txt"), "as it is\n");
        await Git("add", ".");
        await Git("commit", "-q", "-m", "the base");
        var main = await Git("rev-parse", "HEAD");
        await Git("update-ref", "refs/remotes/origin/main", main);
        await Git("symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/main");
        File.WriteAllText(Path.Combine(_root, "b.txt"), "one more\n");
        await Git("add", ".");
        await Git("commit", "-q", "-m", "one more");
        await Git("tag", "origin/main", "HEAD");
        await Git("branch", "origin/main", "HEAD");
        File.WriteAllText(Path.Combine(_root, "shown.txt"), "something else\n");
        await Git("replace", await Git("rev-parse", "HEAD:a.txt"), await Git("hash-object", "-w", "shown.txt"));

        (await Git("rev-parse", "origin/main")).ShouldBe(main);
        (await Git("diff", "--name-only", "origin/main...HEAD")).ShouldBe("b.txt");
        (await Git("show", "origin/main:a.txt")).ShouldBe("as it is");
        (await new Planes(git).DefaultRefAsync(_root, Ct)).ShouldBe("origin/main");

        async Task<string> Git(params string[] args)
        {
            var run = await git.RunAsync(args, _root, Ct);
            run.Ok.ShouldBeTrue($"git {string.Join(' ', args)}: {run.Error}");
            return run.Output.Trim();
        }
    }

    /// <summary>A merge of the base reads in the branch's history as it does when somebody types <c>git merge origin/main</c>, whatever the node gives git to merge.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeOfTheBaseIsTitledAsGitTitlesIt()
    {
        string Git(params string[] args) => HelperGit.Run(_root, args).Trim();
        void Commit(string name)
        {
            File.WriteAllText(Path.Combine(_root, name), name);
            Git("add", ".");
            Git("commit", "-q", "-m", name);
        }
        Git("init", "-q", "-b", "main", ".");
        Git("config", "user.name", "t");
        Git("config", "user.email", "t@example.com");
        Commit("a.txt");
        Git("checkout", "-q", "-b", "flight/tia6");
        Commit("b.txt");
        var mine = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "main");
        Commit("c.txt");
        var main = Git("rev-parse", "HEAD");
        Git("update-ref", "refs/remotes/origin/main", main);
        Git("checkout", "-q", "flight/tia6");
        Git("merge", "-q", "--no-edit", "origin/main");
        var title = Git("log", "-1", "--format=%s");

        foreach (var tip in new[] { main, null })
        {
            Git("reset", "-q", "--hard", mine);
            (await BaseTip.MergeAsync(new GitCli(), _root, "origin/main", tip, "flight/tia6", Ct)).Ok.ShouldBeTrue();
            (Git("log", "-1", "--format=%s"), Git("rev-parse", "HEAD^2")).ShouldBe((title, main));
        }
        title.ShouldBe("Merge remote-tracking branch 'origin/main' into flight/tia6");
    }
}
