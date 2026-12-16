using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1837: origin's main moves a submodule pin, the node merges the base into a flight's plane, and the plane's submodule follows the
/// recorded pin (git submodule update ran in the plane after the merge), so it does not read dirty.
/// </summary>
public sealed class SubmodulePinTests : ReviewTestsBase
{
    [Fact]
    public async Task TheNodesBaseMergeIsFollowedByASubmoduleUpdateInThePlane()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        var plane = F("TIA1").Worktree;
        File.WriteAllText(Path.Combine(plane, ".gitmodules"), "[submodule \"lib\"]\n\tpath = lib\n\turl = https://example.com/lib.git\n");
        Git(plane, "add", ".gitmodules");
        Git(plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "the plane holds a .gitmodules");
        File.WriteAllText(Path.Combine(Repo, "newer.cs"), "class Z {}\n");
        Git(Repo, "add", "newer.cs");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "main moves");
        Git(Repo, "push", "-q", "origin", "main");
        foreach (var leg in _state.Legs("TIA1"))
        {
            _state.PutLeg(leg with { State = LegState.Done });
        }
        var ran = new List<(string Args, string Cwd)>();
        // FakeRepoGit does not model submodules: the commands are answered here and recorded in order.
        _testGit.Intercept = (args, cwd) =>
        {
            if (args is ["submodule", "status"])
            {
                // lib is not initialized in the plane yet, so the sync inits it.
                return new GitRun(0, "-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa lib\n", "");
            }
            if (args is ["submodule", ..])
            {
                ran.Add((string.Join(' ', args), cwd));
                return new GitRun(0, "", "");
            }
            if (args is ["merge", "--no-edit", ..])
            {
                ran.Add(("merge", cwd));
            }
            return null;
        };

        (await _legs.BringUpToDateAsync("TIA1", Ct)).ShouldBeNull();

        var merged = ran.FindIndex(r => r.Args == "merge");
        var updated = ran.FindIndex(r => r.Args == "submodule update --init --recursive -- lib");
        merged.ShouldBeGreaterThanOrEqualTo(0);
        updated.ShouldBeGreaterThan(merged);
        ran[updated].Cwd.ShouldBe(plane);
    }

    private const string OldPin = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string NewPin = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string OtherPin = "cccccccccccccccccccccccccccccccccccccccc";
    private const string AheadPin = "dddddddddddddddddddddddddddddddddddddddd";

    /// <summary>One submodule (lib/sub) in the plane: its checked-out commit, the pin the plane's head records, and which commits descend from which.</summary>
    private sealed class SubmoduleModel(string plane)
    {
        public string CheckedOut { get; set; } = OldPin;

        public string Pin { get; set; } = OldPin;

        public string Sub { get; } = Path.Combine(plane, "lib", "sub");

        /// <summary>Not checked out in the plane at all (git submodule status shows a leading -), as in a plane just made.</summary>
        public bool Uninitialized { get; set; }

        public bool Dirty => !Uninitialized && CheckedOut != Pin;

        // OldPin is an ancestor of NewPin, both of AheadPin; OtherPin descends from neither (diverged); a checkout at NewPin over a pin
        // of OldPin is ahead, and so is one at AheadPin over either.
        public bool IsAncestor(string a, string b) => a == b || (a == OldPin && b == NewPin) || (a is OldPin or NewPin && b == AheadPin);

        public GitRun? Answer(IReadOnlyList<string> args, string cwd)
        {
            if (Path.GetFullPath(cwd) == Path.GetFullPath(Sub))
            {
                return args switch
                {
                    ["rev-parse", "HEAD"] => new GitRun(0, CheckedOut + "\n", ""),
                    ["cat-file", "-e", ..] => new GitRun(0, "", ""),
                    ["merge-base", "--is-ancestor", var a, var b] => new GitRun(IsAncestor(a, b) ? 0 : 1, "", ""),
                    _ => null,
                };
            }
            if (Path.GetFullPath(cwd) != Path.GetFullPath(plane))
            {
                return null;
            }
            switch (args)
            {
                case ["status", "--porcelain"] when Dirty:
                    return new GitRun(0, " M lib/sub\n", "");
                case ["status", "--porcelain=v2"] when Dirty:
                    return new GitRun(0, $"1 .M SC.. 160000 160000 160000 {CheckedOut} {Pin} lib/sub\n", "");
                case ["submodule", "status"]:
                    return new GitRun(0, Uninitialized ? $"-{Pin} lib/sub\n" : $"{(Dirty ? '+' : ' ')}{CheckedOut} lib/sub (heads/main)\n", "");
                case ["submodule", "update", ..]:
                    CheckedOut = Pin;
                    Uninitialized = false;
                    return new GitRun(0, "", "");
                case ["merge", "--no-edit", ..]:
                    Pin = NewPin;
                    return null;
                default:
                    return null;
            }
        }
    }

    private async Task<(FlightRow Flight, SubmoduleModel Model, List<string> Ran)> PlaneWithASubmodule()
    {
        var (flight, _) = await Passed("1");
        var plane = flight.Worktree;
        File.WriteAllText(Path.Combine(plane, ".gitmodules"), "[submodule \"lib/sub\"]\n\tpath = lib/sub\n\turl = https://example.com/lib.git\n");
        Git(plane, "add", ".gitmodules");
        Git(plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "the plane holds a .gitmodules");
        var model = new SubmoduleModel(plane);
        var ran = new List<string>();
        _testGit.Intercept = (args, cwd) =>
        {
            ran.Add(string.Join(' ', args));
            return model.Answer(args, cwd);
        };
        return (F(flight.Code), model, ran);
    }

    private async Task OriginMovesTheBase()
    {
        File.WriteAllText(Path.Combine(Repo, "newer.cs"), "class Z {}\n");
        Git(Repo, "add", "newer.cs");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "main moves the pin");
        Git(Repo, "push", "-q", "origin", "main");
        await Task.CompletedTask;
    }

    [Fact]
    public async Task ABaseThatMovesThePinThenTheNodesMergeLeavesThePlaneClean()
    {
        var (flight, model, _) = await PlaneWithASubmodule();
        await OriginMovesTheBase();

        (await _legs.BringUpToDateAsync(flight.Code, Ct)).ShouldBeNull();

        model.Pin.ShouldBe(NewPin);
        model.CheckedOut.ShouldBe(NewPin);
        model.Dirty.ShouldBeFalse();
        (await _git.RunAsync(["status", "--porcelain"], flight.Worktree, Ct)).Output.Trim().ShouldBeEmpty();
    }

    [Fact]
    public async Task APlaneLeftStaleIsHealedByTheNextBaseMerge()
    {
        var (flight, model, _) = await PlaneWithASubmodule();
        await OriginMovesTheBase();
        model.Pin = NewPin;
        model.Dirty.ShouldBeTrue();

        (await _legs.BringUpToDateAsync(flight.Code, Ct)).ShouldBeNull();

        model.Dirty.ShouldBeFalse();
    }

    [Fact]
    public async Task APlaneLeftStaleIsHealedByTheHeal()
    {
        var (flight, model, _) = await PlaneWithASubmodule();
        model.Pin = NewPin;

        await PlaneSubmodules.HealStaleAsync(_git, flight.Worktree, Ct);

        model.Dirty.ShouldBeFalse();
        (await _git.RunAsync(["status", "--porcelain"], flight.Worktree, Ct)).Output.Trim().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(NewPin, OldPin)]
    [InlineData(OtherPin, NewPin)]
    public async Task ACheckoutAheadOfOrDivergedFromItsPinStillRefuses(string checkedOut, string pin)
    {
        var (flight, model, ran) = await PlaneWithASubmodule();
        await OriginMovesTheBase();
        model.CheckedOut = checkedOut;
        model.Pin = pin;

        var refused = await _legs.BringUpToDateAsync(flight.Code, Ct);

        refused.ShouldNotBeNull().ShouldContain("holds changes not committed");
        model.CheckedOut.ShouldBe(checkedOut);
        ran.ShouldNotContain(r => r.StartsWith("submodule update", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("uninitialized")]
    [InlineData("ahead")]
    public async Task ThePushsBaseMergeSyncsAStaleOrUninitializedSubmoduleAndLeavesOneAheadOfItsPin(string kind)
    {
        // R1.2: FetchAndMergeBaseAsync (under PushAsync) merges with no clean check of its own; the sync after it must not undo a
        // worker's uncommitted bump (a checkout ahead of its pin), while a stale or uninitialized one is still brought to the pin.
        var (flight, model, ran) = await PlaneWithASubmodule();
        await OriginMovesTheBase();
        model.Uninitialized = kind == "uninitialized";
        model.CheckedOut = kind == "ahead" ? AheadPin : OldPin;

        await _legs.PushAsync(flight, Ct);

        ran.ShouldContain(r => r.StartsWith("merge --no-edit", StringComparison.Ordinal));
        model.Pin.ShouldBe(NewPin);
        if (kind == "ahead")
        {
            model.CheckedOut.ShouldBe(AheadPin);
            ran.ShouldNotContain(r => r.StartsWith("submodule update", StringComparison.Ordinal));
        }
        else
        {
            model.CheckedOut.ShouldBe(NewPin);
            model.Uninitialized.ShouldBeFalse();
            ran.ShouldContain("submodule update --init --recursive -- lib/sub");
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RealGitReadsAStaleAndAnAheadCheckoutAsTheScriptedLinesDo()
    {
        // Holds the scripted status and ancestry lines above to git's own answers.
        RealGit();
        var root = Path.Combine(Path.GetDirectoryName(Repo).ShouldNotBeNull(), "heal-real");
        var sub = Path.Combine(root, "sub");
        Directory.CreateDirectory(sub);
        Git(sub, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(sub, "lib.txt"), "one");
        Git(sub, "add", ".");
        Git(sub, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "one");
        var one = Git(sub, "rev-parse", "HEAD");
        var plane = Path.Combine(root, "plane");
        Directory.CreateDirectory(plane);
        Git(plane, "init", "-q", "-b", "main");
        Git(plane, "-c", "protocol.file.allow=always", "submodule", "add", "-q", sub, "lib/sub");
        Git(plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "pin one");
        File.WriteAllText(Path.Combine(sub, "lib.txt"), "two");
        Git(sub, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-a", "-m", "two");
        var two = Git(sub, "rev-parse", "HEAD");
        var inPlane = Path.Combine(plane, "lib", "sub");
        var git = new GitCli();

        // Stale: the checkout stays at one while the plane's commit records two.
        Git(inPlane, "-c", "protocol.file.allow=always", "fetch", "-q", "origin");
        Git(inPlane, "checkout", "-q", two);
        Git(plane, "add", "lib/sub");
        Git(plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "pin two");
        Git(inPlane, "checkout", "-q", one);
        var stale = Git(plane, "status", "--porcelain=v2");
        stale.ShouldContain("1 .M SC.. 160000 160000 160000 ");
        stale.ShouldContain($" {two} {two} lib/sub");
        (await git.RunAsync(["merge-base", "--is-ancestor", one, two], inPlane, Ct)).Ok.ShouldBeTrue();

        await PlaneSubmodules.HealStaleAsync(git, plane, Ct);

        Git(plane, "status", "--porcelain").ShouldBeEmpty();
        Git(inPlane, "rev-parse", "HEAD").ShouldBe(two);

        // Ahead: the checkout holds a commit the plane does not record.
        File.WriteAllText(Path.Combine(inPlane, "lib.txt"), "three");
        Git(inPlane, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-a", "-m", "three");
        var three = Git(inPlane, "rev-parse", "HEAD");
        Git(plane, "status", "--porcelain=v2").ShouldContain($" {two} {two} lib/sub");
        (await git.RunAsync(["merge-base", "--is-ancestor", three, two], inPlane, Ct)).Ok.ShouldBeFalse();

        await PlaneSubmodules.HealStaleAsync(git, plane, Ct);

        Git(inPlane, "rev-parse", "HEAD").ShouldBe(three);
        Git(plane, "status", "--porcelain").ShouldNotBeEmpty();
    }

    private static void Commit(string cwd, string message) =>
        Git(cwd, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-a", "-m", message);

    /// <summary>
    /// Real git: the plane records a submodule pinned at two (committed on the flight's branch), its checkout left at one (stale, as
    /// PDF628's was after the node's base merge) or at a commit three the pin does not record (ahead). Returns the plane's flight and the checkout.
    /// </summary>
    private async Task<(FlightRow Flight, string InPlane, string Two, string Three)> RealPlaneWithAPinnedSubmodule(bool keepOurs)
    {
        RealGit();
        var (flight, _) = await Passed("1");
        var root = Path.Combine(Path.GetDirectoryName(Repo).ShouldNotBeNull(), "heal-lay");
        var sub = Path.Combine(root, "sub");
        Directory.CreateDirectory(sub);
        Git(sub, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(sub, "lib.txt"), "one");
        Git(sub, "add", ".");
        Commit(sub, "one");
        var plane = flight.Worktree;
        Git(plane, "-c", "protocol.file.allow=always", "submodule", "add", "-q", sub, "lib/sub");
        Commit(plane, "pin one");
        File.WriteAllText(Path.Combine(sub, "lib.txt"), "two");
        Commit(sub, "two");
        var two = Git(sub, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(sub, "lib.txt"), "three");
        Commit(sub, "three");
        var three = Git(sub, "rev-parse", "HEAD");
        var inPlane = Path.Combine(plane, "lib", "sub");
        Git(inPlane, "-c", "protocol.file.allow=always", "fetch", "-q", "origin");
        Git(inPlane, "checkout", "-q", two);
        Git(plane, "add", "lib/sub");
        Commit(plane, "pin two");
        // The branch holds a merge of main (rebase shape) or a keep-ours merge of a main whose f.txt it rewrites (lay shape).
        File.WriteAllText(Path.Combine(Repo, "f.txt"), "x\n");
        Git(Repo, "add", "f.txt");
        Commit(Repo, "f");
        if (keepOurs)
        {
            File.WriteAllText(Path.Combine(Repo, "f.txt"), "side\n");
            Commit(Repo, "side");
        }
        Git(Repo, "push", "-q", "origin", "main");
        Git(plane, "fetch", "-q", "origin");
        if (keepOurs)
        {
            File.WriteAllText(Path.Combine(plane, "f.txt"), "mine1\n");
            Git(plane, "add", ".");
            Commit(plane, "mine 1");
            Git(plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "merge", "-q", "-s", "ours", "-m", "keep ours", "origin/main");
            File.WriteAllText(Path.Combine(plane, "f.txt"), "mine2\n");
            Commit(plane, "mine 2");
        }
        else
        {
            Git(plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "merge", "-q", "--no-ff", "-m", "merge main", "origin/main");
        }
        Git(plane, "push", "-q", "origin", flight.Branch);
        var head = Git(plane, "rev-parse", "HEAD");
        _state.UpdateFlight(flight.Code, f => f with { Review = f.Review is { } r ? r with { ReviewedHead = head } : null });
        return (F(flight.Code), inPlane, two, three);
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMergeShapesOrLaysAPlaneLeftWithAStaleSubmoduleCheckout(bool keepOurs)
    {
        _github.MergeQueueMethod = "REBASE";
        _github.Queues = true;
        var (flight, inPlane, two, _) = await RealPlaneWithAPinnedSubmodule(keepOurs);
        var plane = flight.Worktree;
        var old = Git(plane, "rev-parse", "HEAD");
        Git(inPlane, "checkout", "-q", Git(inPlane, "rev-parse", "HEAD~1"));
        Git(plane, "status", "--porcelain").ShouldContain("lib/sub");

        var merge = await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", _github.Pr.ShouldNotBeNull().Head);

        merge.Error.ShouldBeNull();
        Git(plane, "rev-parse", "HEAD").ShouldNotBe(old);
        Git(inPlane, "rev-parse", "HEAD").ShouldBe(two);
        Git(plane, "status", "--porcelain").ShouldBeEmpty();
        _github.Merged.ShouldHaveSingleItem();
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMergeRefusesAPlaneWhoseSubmoduleCheckoutIsAheadOfItsPin(bool keepOurs)
    {
        _github.MergeQueueMethod = "REBASE";
        _github.Queues = true;
        var (flight, inPlane, _, three) = await RealPlaneWithAPinnedSubmodule(keepOurs);
        var plane = flight.Worktree;
        var old = Git(plane, "rev-parse", "HEAD");
        Git(inPlane, "checkout", "-q", three);

        var merge = await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", _github.Pr.ShouldNotBeNull().Head);

        merge.Ok.ShouldBeFalse();
        Git(plane, "rev-parse", "HEAD").ShouldBe(old);
        Git(inPlane, "rev-parse", "HEAD").ShouldBe(three);
        _github.Merged.ShouldBeEmpty();
    }
}
