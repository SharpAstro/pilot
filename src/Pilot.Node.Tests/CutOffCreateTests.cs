using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A create-flight cut off by a restart or a crash leaves nothing behind (#2126): the create notes what it is about to make, and the next
/// node removes what was half made, the noted branch and folder only, and raises a card that offers the same create again.
/// </summary>
public sealed class CutOffCreateTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2c-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly TestGit _git;

    public CutOffCreateTests() => _git = new TestGit(_root, realGit: false, () => { }, withOrigin: false);

    public void Dispose()
    {
        _git.Release();
        TestDirs.DeleteTree(_root);
        _git.Verify();
    }

    private string Repo => Path.Combine(_root, "tianwen");

    private string Plane => Path.Combine(Repo, ".claude", "worktrees", "tia7");

    private const string Branch = "flight/tia7";

    private CreateNotes Notes => new(CreateNotes.FileIn(Path.Combine(_root, "data")));

    private FlightCommander Commander() => new(_state, new Planes(_git), TimeProvider.System) { CutOffNotes = Notes };

    private static CommandRequest Create(string repo, string[] args, string? why = null) =>
        new() { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(repo), Args = args, Why = why, Who = "tests" };

    private bool HasBranch(string branch) => _git.Fake?.Run(["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"], Repo).Ok == true;

    private bool HasEntry(string worktree) =>
        _git.Fake?.Run(["worktree", "list", "--porcelain"], Repo).Output.Contains(Path.GetFileName(worktree) + "\n", StringComparison.Ordinal) == true;

    /// <summary>A create cut off as git made its worktree: the node is stopping, so what was made stays, with its note.</summary>
    private async Task CutOff(string[]? args = null, string? why = null)
    {
        using var stopping = new CancellationTokenSource();
        _git.Intercept = (run, cwd) =>
        {
            if (run is ["worktree", "add", ..])
            {
                _git.Fake?.Run(run, cwd);
                stopping.Cancel();
                throw new OperationCanceledException(stopping.Token);
            }
            return null;
        };
        await Should.ThrowAsync<OperationCanceledException>(() => Commander().RunAsync(Create(Repo, args ?? ["7", "Moons"], why), stopping.Token));
        _git.Intercept = null;
        Directory.Exists(Plane).ShouldBeTrue("the cut-off create left its plane");
        Notes.All().Single().Code.ShouldBe("TIA7");
    }

    /// <summary>The next node's start, without the node around it: clears what the cut-off creates left.</summary>
    private async Task<FlightCommander> Restart()
    {
        var next = Commander();
        next.ClearCutOffCreates(Ct);
        await next.WhenCutOffsClearedAsync();
        return next;
    }

    private CardRow CutOffCard() => _state.Cards().Single(c => c.Kind == FlightCommander.CutOffCreateKind && c.State == CardState.Open);

    private void NothingLeft()
    {
        Directory.Exists(Plane).ShouldBeFalse();
        HasEntry(Plane).ShouldBeFalse();
        HasBranch(Branch).ShouldBeFalse();
    }

    [Fact]
    public async Task ANodeStartedAfterACutOffCreateRemovesWhatItLeftAndItsCardMakesTheFlight()
    {
        await CutOff(["7", "Moons", Verbs.AnywayFlag], "the first went wrong");

        await using var node = await NodeHarness.StartAsync(Ct, folder: _root, git: _git);
        await node.App.Services.GetRequiredService<FlightCommander>().WhenCutOffsClearedAsync();

        NothingLeft();
        Notes.All().ShouldBeEmpty();
        var card = node.State.Cards().Single(c => c.Kind == FlightCommander.CutOffCreateKind);
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Subject.ShouldBe(Verbs.FlightTarget("TIA7"));
        card.Title.ShouldBe("TIA7's create was cut off: what it left is removed");
        card.Detail.ShouldNotBeNull().ShouldContain("tests asked for a flight on issue #7");
        card.Detail.ShouldContain($"the folder {Plane}");
        card.Detail.ShouldContain($"the branch {Branch}");
        var choice = card.Choices.ShouldHaveSingleItem();
        choice.Label.ShouldBe("Create TIA7 again");
        choice.Verb.ShouldBe(Verbs.CreateFlight);
        choice.Args.ShouldBe(["7", "Moons", Verbs.AnywayFlag]);
        choice.Why.ShouldBe("the first went wrong");
        // A second flight on the issue, so the press needs the noted --anyway and its why to be taken.
        node.State.PutFlight(new FlightRow
        {
            Code = "TIA9", Repo = "tianwen", RepoPath = Repo, Issue = 7, Branch = "flight/tia9", Worktree = Path.Combine(Repo, ".claude", "worktrees", "tia9"),
            Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow,
        });

        var pressed = await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [choice.Label], Who = "controller" }, Ct);

        pressed.Success.ShouldBeTrue(pressed.Error);
        node.State.Flights().ShouldContain(f => f.Code == "TIA7" && f.Title == "Moons");
        node.State.Cards().Single(c => c.Id == card.Id).State.ShouldBe(CardState.Closed);
        node.State.Cards().ShouldContain(c => c.Kind == "second-flight-made" && c.Detail != null && c.Detail.Contains("the first went wrong", StringComparison.Ordinal));
        Directory.Exists(Plane).ShouldBeTrue();
    }

    [Fact]
    public async Task SendingTheSameCreateByHandMakesTheFlightAndClosesTheCard()
    {
        await CutOff();
        var next = await Restart();
        var card = CutOffCard();

        var result = await next.RunAsync(Create(Repo, ["7", "Moons"]), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        result.Made.ShouldBe("TIA7");
        var closed = _state.Cards().Single(c => c.Id == card.Id);
        closed.State.ShouldBe(CardState.Closed);
        closed.Outcome.ShouldBe("TIA7 was made");
        Notes.All().ShouldBeEmpty();
    }

    [Fact]
    public async Task ABranchWithCommitsOfItsOwnIsKeptAndTheCardSaysSo()
    {
        await CutOff();
        File.WriteAllText(Path.Combine(Plane, "work.txt"), "mine\n");
        _git.Fake?.Run(["add", "."], Plane);
        _git.Fake?.Run(["commit", "-m", "work"], Plane);

        await Restart();

        HasBranch(Branch).ShouldBeTrue();
        Directory.Exists(Plane).ShouldBeFalse();
        var card = CutOffCard();
        card.Title.ShouldEndWith("what it left is partly kept");
        card.Detail.ShouldNotBeNull().ShouldContain($"Kept: the branch {Branch}: it has commits of its own");
        Notes.All().ShouldBeEmpty("nothing is held, so nothing is tried again");
    }

    [Theory]
    [InlineData("", "the commit it was made from was not noted")]
    [InlineData("0123456789012345678901234567890123456789", "git could not say whether it has commits of its own")]
    public async Task ABranchWhoseStartIsNotKnownIsKeptAndTheCardSaysThatAndNoMore(string start, string why)
    {
        await CutOff();
        Notes.Add(Notes.All().Single() with { Base = start });

        await Restart();

        HasBranch(Branch).ShouldBeTrue();
        var detail = CutOffCard().Detail.ShouldNotBeNull();
        detail.ShouldContain($"Kept: the branch {Branch}: {why}");
        detail.ShouldNotContain("past what it was made from");
    }

    [Fact]
    public async Task AWorktreeAnotherProgramIsMakingIsLeftAlone()
    {
        await CutOff();
        var other = Path.Combine(Repo, ".claude", "worktrees", "other");
        _git.Fake?.Run(["worktree", "add", "-b", "other", other, "main"], Repo);

        await Restart();

        NothingLeft();
        Directory.Exists(other).ShouldBeTrue();
        HasEntry(other).ShouldBeTrue();
        HasBranch("other").ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFolderOrBranchThereBeforeTheCreateIsNeverRemoved(bool folder)
    {
        if (folder)
        {
            Directory.CreateDirectory(Plane);
            File.WriteAllText(Path.Combine(Plane, "theirs.txt"), "theirs\n");
        }
        else
        {
            _git.Fake?.Run(["branch", Branch, "main"], Repo);
        }

        var result = await Commander().RunAsync(Create(Repo, ["7", "Moons"]), Ct);
        await Restart();

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("git could not make TIA7's plane");
        Notes.All().ShouldBeEmpty();
        if (folder)
        {
            File.Exists(Path.Combine(Plane, "theirs.txt")).ShouldBeTrue();
        }
        else
        {
            HasBranch(Branch).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task ACreateCutOffAfterItsFlightWasWrittenLosesOnlyItsNote()
    {
        var made = await Commander().RunAsync(Create(Repo, ["7", "Moons"]), Ct);
        made.Ok.ShouldBeTrue(made.Error);
        var flight = _state.Flights().Single();
        // As if the node died between writing the flight and dropping the note.
        Notes.Add(new CreateNote("TIA7", flight.RepoPath, flight.Worktree, flight.Branch, "main", DateTimeOffset.UtcNow, "tianwen", TrackerKind.GitHub, 7,
            Verbs.RepoTarget(Repo), ["7", "Moons"], null, "tests"));

        await Restart();

        Notes.All().ShouldBeEmpty();
        Directory.Exists(Plane).ShouldBeTrue();
        HasBranch(Branch).ShouldBeTrue();
        _state.Cards().ShouldNotContain(c => c.Kind == FlightCommander.CutOffCreateKind);
    }

    [Fact]
    public async Task AFolderStillHeldKeepsItsNoteAndIsTriedAgainBeforeTheNextCreate()
    {
        await CutOff();
        _git.Intercept = (run, _) => run is ["worktree", "remove", ..] ? new GitRun(255, "", "error: failed to delete: Invalid argument") : null;

        var next = await Restart();

        Directory.Exists(Plane).ShouldBeTrue();
        HasBranch(Branch).ShouldBeTrue();
        Notes.All().ShouldHaveSingleItem();
        CutOffCard().Detail.ShouldNotBeNull().ShouldContain("tried again");
        _git.Intercept = null;

        var result = await next.RunAsync(Create(Repo, ["7", "Moons"]), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        result.Made.ShouldBe("TIA7");
        Notes.All().ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == FlightCommander.CutOffCreateKind && c.State == CardState.Open);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACreateThatFailsWhileTheNodeLivesOnIsClearedAtOnce(bool pastItsBudget)
    {
        _git.Intercept = (run, cwd) =>
        {
            if (run is not ["worktree", "add", ..])
            {
                return null;
            }
            _git.Fake?.Run(run, cwd);
            // GitCli's budget throws with its own token, not the create's.
            return pastItsBudget ? throw new OperationCanceledException("git ran past its budget") : new GitRun(128, "", "fatal: disk full");
        };
        var commander = Commander();

        if (pastItsBudget)
        {
            await Should.ThrowAsync<OperationCanceledException>(() => commander.RunAsync(Create(Repo, ["7", "Moons"]), Ct));
        }
        else
        {
            (await commander.RunAsync(Create(Repo, ["7", "Moons"]), Ct)).Ok.ShouldBeFalse();
        }

        _git.Intercept = null;
        NothingLeft();
        Notes.All().ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == FlightCommander.CutOffCreateKind, "the caller is told, so there is no card");
    }

    [Fact]
    [Trait("Category", "Slow")] // Real git: its worktree lock, its index.lock and its refusal of a folder with no .git file are what is under test.
    public async Task OnRealGitALockedAndAHalfWrittenWorktreeAreClearedAndAnotherLockedOneStays()
    {
        _git.UseReal();
        var repo = Path.Combine(_root, "real");
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo, "README.md"), "hello\n");
        Git(repo, "add", ".");
        Git(repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "first");
        var sha = Git(repo, "rev-parse", "main");
        string Add(string name)
        {
            var path = Path.Combine(repo, ".claude", "worktrees", name);
            Git(repo, "worktree", "add", "-q", "-b", "flight/" + name, path, "main");
            Git(repo, "worktree", "lock", "--reason", "initializing", path);
            return path;
        }
        var locked = Add("tia7");
        var halfWritten = Add("tia8");
        var others = Add("tia9");
        foreach (var name in new[] { "tia7", "tia8" })
        {
            File.WriteAllText(Path.Combine(repo, ".git", "worktrees", name, "index.lock"), "");
        }
        File.Delete(Path.Combine(halfWritten, ".git"));
        var planes = new Planes(new GitCli());

        foreach (var (name, path) in new[] { ("tia7", locked), ("tia8", halfWritten) })
        {
            var cleared = await planes.ClearCutOffAsync(new CreateNote(name.ToUpperInvariant(), repo, path, "flight/" + name, sha, DateTimeOffset.UtcNow,
                "real", TrackerKind.GitHub, 7, Verbs.RepoTarget(repo), ["7"], null, "tests"), Ct);

            cleared.Done.ShouldBeTrue(string.Join("; ", cleared.Kept));
            cleared.Kept.ShouldBeEmpty();
            Directory.Exists(path).ShouldBeFalse();
        }

        var list = Git(repo, "worktree", "list", "--porcelain");
        list.ShouldNotContain("tia7");
        list.ShouldNotContain("tia8");
        list.ShouldContain("tia9");
        list.ShouldContain("locked initializing");
        Directory.Exists(others).ShouldBeTrue();
        Git(repo, "for-each-ref", "--format=%(refname)", "refs/heads/").Split('\n').ShouldBe(["refs/heads/flight/tia9", "refs/heads/main"]);
    }

    private static string Git(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        using var process = TestEnvironment.Start(start).ShouldNotBeNull();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output.Trim() : throw new InvalidOperationException($"git {string.Join(' ', args)}: {error}");
    }
}
