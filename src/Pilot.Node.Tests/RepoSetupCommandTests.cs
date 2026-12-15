using System.Text.Json.Nodes;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// <c>setup-repo</c> on fakes: a scripted git, FakeGitHub, a temp profile with its own Claude settings and a fake <c>claude</c>, so nothing
/// touches the real ~/.claude, ~/.claude.json, gh or claude, and no process starts.
/// </summary>
public sealed class RepoSetupCommandTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2sr-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose() => TestDirs.DeleteTree(_root);

    private string Org => Path.Combine(_root, "org");

    private string Profile => Path.Combine(_root, ".claude");

    private string ClaudeJson => Path.Combine(_root, ".claude.json");

    private string NodePath => Path.Combine(_root, "bin", "pilot-node");

    /// <summary>A clone with a GitHub origin (or none) under the org folder, a repo root.</summary>
    private string Clone(string name, bool github = true, string? under = null)
    {
        var folder = Path.Combine(under ?? Org, name);
        var git = Directory.CreateDirectory(Path.Combine(folder, ".git")).FullName;
        File.WriteAllText(Path.Combine(git, "config"), github ? $"[remote \"origin\"]\n\turl = https://github.com/SharpAstro/{name}.git\n" : "[core]\n\tbare = false\n");
        return folder;
    }

    /// <summary>What git says: the common dir of whatever folder under a clone, the default ref and whether origin's default branch holds PILOT.md. Anything else fails.</summary>
    private sealed class ScriptedGit : IGit
    {
        public bool OriginHasPilotMd { get; set; }

        public List<string> Calls { get; } = [];

        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            var command = string.Join(' ', args);
            lock (Calls)
            {
                Calls.Add(command);
            }
            GitRun Fail() => new(128, "", "fatal: not scripted");
            if (command.StartsWith("rev-parse --path-format=absolute --git-common-dir", StringComparison.Ordinal))
            {
                for (var dir = new DirectoryInfo(cwd); dir is not null; dir = dir.Parent)
                {
                    if (Directory.Exists(Path.Combine(dir.FullName, ".git")))
                    {
                        return Task.FromResult(new GitRun(0, Path.Combine(dir.FullName, ".git"), ""));
                    }
                }
                return Task.FromResult(new GitRun(128, "", "fatal: not a git repository"));
            }
            return Task.FromResult(command switch
            {
                "symbolic-ref --short refs/remotes/origin/HEAD" => new GitRun(0, "origin/main\n", ""),
                "cat-file -e origin/main:PILOT.md" => OriginHasPilotMd ? new GitRun(0, "", "") : new GitRun(128, "", "fatal: path does not exist"),
                _ => Fail(),
            });
        }
    }

    /// <summary>The claude CLI as a fake that edits the temp .claude.json as claude would; every other program is not found.</summary>
    private sealed class FakeClaude(string file)
    {
        public bool AddFails { get; set; }

        public List<string> Calls { get; } = [];

        public (int Exit, string Output) Run(string program, IReadOnlyList<string> args, TimeSpan budget)
        {
            lock (Calls)
            {
                Calls.Add($"{program} {string.Join(' ', args)}");
            }
            var list = args.ToList();
            if (program != "claude" || list.Count < 8 || !list[..4].SequenceEqual(["mcp", "add", "--scope", "user"]))
            {
                return (-1, "not found");
            }
            if (AddFails)
            {
                return (1, "boom");
            }
            var root = new JsonObject
            {
                ["mcpServers"] = new JsonObject { [list[4]] = new JsonObject { ["type"] = "stdio", ["command"] = list[6], ["args"] = new JsonArray([.. list.Skip(7).Select(a => (JsonNode?)JsonValue.Create(a))]) } },
            };
            File.WriteAllText(file, root.ToJsonString());
            return (0, "");
        }
    }

    private sealed class Rig
    {
        public required RepoSetupCommand Command { get; init; }

        public required FakeGitHub GitHub { get; init; }

        public required ScriptedGit Git { get; init; }

        public required FakeClaude Claude { get; init; }

        public required NodeState State { get; init; }
    }

    private Rig NewRig()
    {
        Directory.CreateDirectory(Org);
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var git = new ScriptedGit();
        var github = new FakeGitHub { FieldCreateFails = null };
        var claude = new FakeClaude(ClaudeJson);
        var options = new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data"), RepoRootsGiven: [Org]);
        var catalog = new RepoCatalog(state, options);
        var planes = new Planes(git);
        var watch = new RepoWatch(state, catalog, planes, github, TimeProvider.System) { IssuesOff = new(TimeProvider.System), Parallelism = 1 };
        var setup = new NodeSetup(options, NodePath, Profile)
        {
            SettingsFile = Path.Combine(Profile, "settings.json"),
            FindRunawayAgent = () => null,
            ProgramExists = _ => true,
            Run = claude.Run,
        };
        return new Rig
        {
            GitHub = github,
            Git = git,
            Claude = claude,
            State = state,
            Command = new RepoSetupCommand(state, planes, catalog, watch, github, setup),
        };
    }

    private static CommandRequest Request(string target) => new() { Verb = Verbs.SetupRepo, Target = Verbs.RepoTarget(target), Who = "tests" };

    private static async Task<(RepoSetupOutcome[] Outcomes, string? Error)> RunAsync(Rig rig, string target)
    {
        var result = await rig.Command.RunAsync(Request(target), Ct);
        return (RepoSetupOutcome.Parse(result.Made), result.Error);
    }

    private static RepoSetupOutcome Item(RepoSetupOutcome[] outcomes, string item) => outcomes.Single(o => o.Item == item);

    [Fact]
    public async Task AFirstRunMakesTheLabelsFieldMilestoneStarterAndMachineFixesAndASecondFindsEverythingPresent()
    {
        var repo = Clone("tianwen");
        var rig = NewRig();

        var (first, error) = await RunAsync(rig, repo);

        error.ShouldBeNull();
        first.Where(o => o.Status == RepoSetupStatus.Failed).ShouldBeEmpty(string.Join('\n', first.Select(o => o.Line())));
        Item(first, "Priority field").Status.ShouldBe(RepoSetupStatus.Made);
        foreach (var label in new[] { PilotMarks.Recheck, PilotMarks.Hold, PilotMarks.HumanVerification, PilotMarks.SiblingSource, PilotMarks.SkipReview })
        {
            Item(first, $"label {label}").Status.ShouldBe(RepoSetupStatus.Made);
        }
        Item(first, $"milestone {IdeaIds.Milestone}").Status.ShouldBe(RepoSetupStatus.Made);
        var pilotMd = Item(first, "PILOT.md");
        pilotMd.Status.ShouldBe(RepoSetupStatus.Made);
        pilotMd.Detail.ShouldContain("through a PR");
        pilotMd.Detail.ShouldContain("only from the default branch");
        pilotMd.Detail.ShouldContain("pilot repos sync");
        foreach (var key in RepoSetupCommand.MachineChecks)
        {
            Item(first, $"check {key}").Status.ShouldBe(RepoSetupStatus.Made);
        }
        Item(first, "repo root").Status.ShouldBe(RepoSetupStatus.Present);
        File.Exists(Path.Combine(repo, "PILOT.md")).ShouldBeTrue();
        File.Exists(Path.Combine(Profile, "settings.json")).ShouldBeTrue();
        rig.GitHub.MilestonesMade.Count.ShouldBe(1);

        var labelsMade = rig.GitHub.LabelsEnsured.Count;
        var second = (await RunAsync(rig, repo)).Outcomes;

        second.ShouldAllBe(o => o.Status == RepoSetupStatus.Present, string.Join('\n', second.Select(o => o.Line())));
        rig.GitHub.LabelsEnsured.Count.ShouldBe(labelsMade);
        rig.GitHub.FieldsCreated.ShouldBe(1);
        rig.GitHub.MilestonesMade.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheStarterIsShortFreeOfEmDashesMarksTheOwnersLinesAndNeverReplacesAFile()
    {
        var lines = RepoSetupCommand.Starter.TrimEnd().Split('\n');
        lines.Length.ShouldBeLessThan(40);
        RepoSetupCommand.Starter.ShouldNotContain('—');
        RepoSetupCommand.Starter.ShouldContain("TODO");
        RepoSetupCommand.Starter.ShouldNotContain("MCP servers for legs");
        RepoSetupCommand.Starter.Split('\n').Length.ShouldBeLessThanOrEqualTo(PilotMd.MaxLines);

        var repo = Clone("tianwen");
        File.WriteAllText(Path.Combine(repo, "PILOT.md"), "mine\n");
        var rig = NewRig();

        var outcomes = (await RunAsync(rig, repo)).Outcomes;

        Item(outcomes, "PILOT.md").Status.ShouldBe(RepoSetupStatus.Present);
        File.ReadAllText(Path.Combine(repo, "PILOT.md")).ShouldBe("mine\n");
    }

    [Fact]
    public async Task APilotMdOnOriginsDefaultBranchIsPresentAndTheCheckoutIsToldItIsBehind()
    {
        var repo = Clone("tianwen");
        var rig = NewRig();
        rig.Git.OriginHasPilotMd = true;

        var outcomes = (await RunAsync(rig, repo)).Outcomes;

        var line = Item(outcomes, "PILOT.md");
        line.Status.ShouldBe(RepoSetupStatus.Present);
        line.Detail.ShouldContain("behind");
        line.Detail.ShouldContain("pilot repos sync");
        File.Exists(Path.Combine(repo, "PILOT.md")).ShouldBeFalse();
    }

    [Fact]
    public async Task ARepoWithNoGitHubOriginHasTheGitHubItemsSkippedWithTheReasonAndTheRestStillRuns()
    {
        var repo = Clone("local", github: false);
        var rig = NewRig();

        var outcomes = (await RunAsync(rig, repo)).Outcomes;

        foreach (var item in new[] { "Priority field", "labels", $"milestone {IdeaIds.Milestone}" })
        {
            var line = Item(outcomes, item);
            line.Status.ShouldBe(RepoSetupStatus.Skipped);
            line.Detail.ShouldContain("no GitHub origin");
        }
        rig.GitHub.LabelsEnsured.ShouldBeEmpty();
        Item(outcomes, "PILOT.md").Status.ShouldBe(RepoSetupStatus.Made);
        Item(outcomes, "check hooks").Status.ShouldBe(RepoSetupStatus.Made);
    }

    [Fact]
    public async Task ARefusedLabelIsItsOwnFailedLineAndTheOtherItemsStillRun()
    {
        var repo = Clone("tianwen");
        var rig = NewRig();
        rig.GitHub.EnsureFails = "Resource not accessible by personal access token";

        var outcomes = (await RunAsync(rig, repo)).Outcomes;

        outcomes.Where(o => o.Item.StartsWith("label ", StringComparison.Ordinal)).ShouldAllBe(o => o.Status == RepoSetupStatus.Failed && o.Detail.Contains("not accessible"));
        Item(outcomes, "Priority field").Status.ShouldBe(RepoSetupStatus.Made);
        Item(outcomes, $"milestone {IdeaIds.Milestone}").Status.ShouldBe(RepoSetupStatus.Made);
        Item(outcomes, "PILOT.md").Status.ShouldBe(RepoSetupStatus.Made);
        Item(outcomes, "check mcp").Status.ShouldBe(RepoSetupStatus.Made);
    }

    [Fact]
    public async Task AFailedMachineFixIsItsOwnFailedLineWithTheCommandToRunByHandAndTheRestStillRuns()
    {
        var repo = Clone("tianwen");
        var rig = NewRig();
        rig.Claude.AddFails = true;

        var outcomes = (await RunAsync(rig, repo)).Outcomes;

        var mcp = Item(outcomes, "check mcp");
        mcp.Status.ShouldBe(RepoSetupStatus.Failed);
        mcp.Detail.ShouldContain("claude mcp add");
        Item(outcomes, "check hooks").Status.ShouldBe(RepoSetupStatus.Made);
        Item(outcomes, "check merge-guard").Status.ShouldBe(RepoSetupStatus.Made);
        Item(outcomes, "check claude-permissions").Status.ShouldBe(RepoSetupStatus.Made);
        Item(outcomes, "PILOT.md").Status.ShouldBe(RepoSetupStatus.Made);
    }

    [Fact]
    public async Task ASubfolderOfACheckoutMeansTheMainCheckout()
    {
        var repo = Clone("tianwen");
        var sub = Directory.CreateDirectory(Path.Combine(repo, ".claude", "worktrees", "pil1", "src")).FullName;
        var rig = NewRig();

        var (outcomes, error) = await RunAsync(rig, sub);

        error.ShouldBeNull();
        File.Exists(Path.Combine(repo, "PILOT.md")).ShouldBeTrue();
        File.Exists(Path.Combine(sub, "PILOT.md")).ShouldBeFalse();
        Item(outcomes, "PILOT.md").Detail.ShouldContain(repo);
    }

    [Fact]
    public async Task ACheckoutUnderNoRepoRootGetsASkippedLineSayingHowToListItAndNoSettingChanges()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        var repo = Clone("loose", under: elsewhere);
        var rig = NewRig();

        var outcomes = (await RunAsync(rig, repo)).Outcomes;

        var line = Item(outcomes, "repo root");
        line.Status.ShouldBe(RepoSetupStatus.Skipped);
        line.Detail.ShouldContain("pilot settings set repo-roots");
        line.Detail.ShouldContain(elsewhere);
        File.Exists(Path.Combine(_root, "data", "settings.json")).ShouldBeFalse();
    }

    [Fact]
    public async Task AFolderOutsideAnyGitRepoIsRefusedInPlainWordsNamingTheNameForm()
    {
        var rig = NewRig();
        var outside = Directory.CreateDirectory(Path.Combine(_root, "plain")).FullName;

        var (outcomes, error) = await RunAsync(rig, outside);

        outcomes.ShouldBeEmpty();
        error.ShouldNotBeNull().ShouldContain("not inside a git repository");
        error.ShouldContain("pilot repos setup <repo>");
    }

    [Fact]
    public async Task ANameOrOwnerNameIsLookedUpAndAnUnknownOneIsRefusedListingTheKnownRepos()
    {
        var repo = Clone("tianwen");
        Clone("pilot");
        var rig = NewRig();

        (await RunAsync(rig, "tianwen")).Error.ShouldBeNull();
        File.Exists(Path.Combine(repo, "PILOT.md")).ShouldBeTrue();
        (await RunAsync(rig, "sharpastro/pilot")).Error.ShouldBeNull();

        var (_, error) = await RunAsync(rig, "nosuch");
        error.ShouldNotBeNull().ShouldContain("nosuch is not a repo the node knows");
        error.ShouldContain("tianwen");
        error.ShouldContain("pilot");
    }

    [Fact]
    public async Task RepoSetupAndReposSetupAreBothRefusedByTheNodeInPlainWordsAndExitOne()
    {
        await using var node = await NodeHarness.StartAsync(Ct, watchtower: false);
        var missing = Path.Combine(_root, "not-there");

        // The folder the command runs in is no git checkout (and no folder at all, so no git starts), and an unknown name: neither reaches gh or claude.
        var folder = new StringWriter();
        (await PilotCommand.RunAsync(["--node-socket", node.SocketPath, "repo", "setup"], missing, folder, new StringWriter(), Ct)).ShouldBe(1);
        folder.ToString().ShouldContain("not inside a git repository");
        folder.ToString().ShouldContain("pilot repos setup <repo>");

        var named = new StringWriter();
        (await PilotCommand.RunAsync(["--node-socket", node.SocketPath, "repos", "setup", "nosuch"], _root, named, new StringWriter(), Ct)).ShouldBe(1);
        named.ToString().ShouldContain("nosuch is not a repo the node knows");
    }

    [Fact]
    public async Task ANameWithALeadingDotIsSentAsANameAndOnlyADotPathIsMadeFull()
    {
        await using var node = await NodeHarness.StartAsync(Ct, watchtower: false);
        Directory.CreateDirectory(Path.Combine(_root, ".github"));

        // .github is a repo's name here, though the folder the command runs in has a .github folder: it must reach the node as the name.
        var named = new StringWriter();
        (await PilotCommand.RunAsync(["--node-socket", node.SocketPath, "repos", "setup", ".github"], _root, named, new StringWriter(), Ct)).ShouldBe(1);
        named.ToString().ShouldContain(".github is not a repo the node knows");

        // ./sub is a path: it goes as the full path, so the node does not look it up as a name.
        var path = new StringWriter();
        (await PilotCommand.RunAsync(["--node-socket", node.SocketPath, "repos", "setup", "./sub"], _root, path, new StringWriter(), Ct)).ShouldBe(1);
        path.ToString().ShouldNotContain("is not a repo the node knows");
    }
}
