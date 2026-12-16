using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Designs;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The <c>pilot design</c> and <c>pilot designs</c> commands (PIL1096) through the CLI, against the in-memory node.</summary>
public sealed class DesignCliTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node { get => _nodeOrNull ?? throw new InvalidOperationException("_node is not set: InitializeAsync has not run"); set => _nodeOrNull = value; }

    public async ValueTask InitializeAsync() => _node = await NodeHarness.StartAsync(Ct);

    public async ValueTask DisposeAsync() => await _node.DisposeAsync();

    private string DesignFolder(string id) => Path.Combine(_node.Options.DataFolder, "designs", id);

    private async Task<(int Exit, string Output)> Pilot(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, .. args], _node.Folder, output, error, Ct);
        return (exit, output.ToString() + error);
    }

    [Fact]
    public async Task NewPrintsTheIdOfEachDesignInTurn()
    {
        var (exit, first) = await Pilot("design", "new", "--repo", "pilot", "--", "A login screen with a button");
        exit.ShouldBe(0);
        first.ShouldContain("DSN-1");
        (await Pilot("design", "new", "--title", "Settings", "--", "second")).Output.ShouldContain("DSN-2");

        var (_, shown) = await Pilot("design", "show", "DSN-1");
        shown.ShouldContain("DSN-1" + Environment.NewLine);
        shown.ShouldContain("repo: pilot");
        (await Pilot("design", "show", "DSN-2")).Output.ShouldContain("DSN-2  Settings");
    }

    [Fact]
    public async Task NewInARepoOnGitHubPrintsTheRepoRelativeIdMintedFromItsDesignIssues()
    {
        // A second node on a repo root holding a tianwen clone whose origin is on GitHub, and one TIA-DSN2 another node claimed.
        // The catalog reads .git/config without git, but the node's repo watch runs git in every clone it finds (status,
        // worktree list, origin's HEAD), so the node is given an in-memory git that answers as for no repo (#933, #952):
        // this test is about the mint, not git.
        var roots = Path.Combine(_node.Folder, "roots");
        var clone = Path.Combine(roots, "tianwen", ".git");
        Directory.CreateDirectory(clone);
        File.WriteAllText(Path.Combine(clone, "config"), "[remote \"origin\"]\n\turl = https://github.com/SharpAstro/tianwen.git\n");
        await using var node = await NodeHarness.StartAsync(Ct, repoRoots: [roots], git: new NoGit());
        var claimed = node.GitHub.AddIssue(Path.Combine(roots, "tianwen"), "Design TIA-DSN2: x", null, false, DesignIssueDocument.ClaimBlock("DSN-4", "TIA-DSN2", "ZZ9", "x"));
        node.GitHub.SetIssueLabels(claimed.Number, DesignSyncText.Label);

        var output = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", node.SocketPath, "design", "new", "--repo", "tianwen", "--title", "Disk alert", "--", "brief"], node.Folder, output, output, Ct);

        exit.ShouldBe(0, output.ToString());
        output.ToString().ShouldContain("TIA-DSN3 (DSN-1)");
        var listed = new StringWriter();
        (await PilotCommand.RunAsync(["--node-socket", node.SocketPath, "designs"], node.Folder, listed, listed, Ct)).ShouldBe(0);
        listed.ToString().ShouldStartWith("TIA-DSN3  ");
    }

    /// <summary>A git that starts no process and answers every command as git does outside a repo: the repo watch reads that as "cannot say".</summary>
    private sealed class NoGit : Pilot.Node.Flights.IGit
    {
        public Task<Pilot.Node.Flights.GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken) =>
            Task.FromResult(new Pilot.Node.Flights.GitRun(128, "", "fatal: not a git repository"));
    }

    private void Minted(string id, string repoId) => new DesignStore(_node.Options.DataFolder).Update(id, r => r with { RepoId = repoId });

    [Fact]
    public async Task DesignsListAndShowNameTheRepoRelativeIdAndEveryVerbTakesEitherShape()
    {
        await Pilot("design", "new", "--repo", "pilot", "--title", "Disk alert", "--", "brief");
        Minted("DSN-1", "PIL-DSN3");

        (await Pilot("designs")).Output.ShouldStartWith("PIL-DSN3  ");
        var (_, shown) = await Pilot("design", "show", "PIL-DSN3");
        shown.ShouldStartWith("PIL-DSN3 (DSN-1");
        shown.ShouldContain("  Disk alert");
        (await Pilot("design", "show", "DSN-1")).Output.ShouldStartWith("PIL-DSN3 (DSN-1");
        (await Pilot("design", "show", "pil-dsn3")).Exit.ShouldBe(0);

        var (sayExit, said) = await Pilot("design", "say", "PIL-DSN3", "--", "more words");
        sayExit.ShouldBe(0, said);
        var (oldExit, old) = await Pilot("design", "say", "DSN-1", "--", "and more");
        oldExit.ShouldBe(0, old);
        (await Pilot("design", "draft", "PIL-DSN3")).Exit.ShouldBe(0);
        (await Pilot("design", "title", "PIL-DSN3", "--", "Disk")).Exit.ShouldBe(0);
        var listed = (await Pilot("designs")).Output;
        listed.ShouldStartWith("PIL-DSN3  ");
        listed.ShouldEndWith("Disk" + Environment.NewLine);
        (await Pilot("design", "chat", "PIL-DSN3")).Exit.ShouldBe(0);
        // The brief was kept once under the one folder, whichever shape named it.
        File.ReadAllText(Path.Combine(DesignFolder("DSN-1"), "BRIEF.md")).ShouldContain("and more");
    }

    [Fact]
    public async Task EveryDesignArgumentNamesBothShapes()
    {
        var (_, help) = await Pilot("design", "show", "--help");
        help.ShouldContain("TIA-DSN<n>");
        help.ShouldContain("DSN-<n> for a design with no repo");
    }

    [Fact]
    public async Task ShowOfARepoIdThisNodeDoesNotHoldIsAnsweredFromAnotherNodeWhichIsNamed()
    {
        await using var other = await NodeHarness.StartAsync(Ct);
        var held = new DesignStore(other.Options.DataFolder);
        held.New("tianwen", "Elsewhere", "brief");
        held.Update("DSN-1", r => r with { RepoId = "TIA-DSN3" });
        var output = new StringWriter();
        DesignPeerSource peers = _ => Task.FromResult<IReadOnlyList<DesignPeer>>([new DesignPeer("DE1", () => new NodeClient(other.SocketPath))]);

        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, "design", "show", "TIA-DSN3"], _node.Folder, output, output, Ct, designPeers: peers);

        exit.ShouldBe(0, output.ToString());
        output.ToString().ShouldContain("TIA-DSN3 (DSN-1 on DE1)  Elsewhere");
        output.ToString().ShouldContain("node: DE1");
    }

    [Fact]
    public async Task ShowOfARepoIdNoNodeHoldsSaysSoAndNamesTheNodeThatDidNotAnswer()
    {
        await using var other = await NodeHarness.StartAsync(Ct);
        var output = new StringWriter();
        DesignPeerSource peers = _ => Task.FromResult<IReadOnlyList<DesignPeer>>(
        [
            new DesignPeer("DE1", () => new NodeClient(other.SocketPath)),
            new DesignPeer("OFF1", () => new NodeClient(Path.Combine(_node.Folder, "nobody.sock"))),
        ]);

        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, "design", "show", "TIA-DSN3"], _node.Folder, output, output, Ct, designPeers: peers);

        exit.ShouldBe(1);
        var text = output.ToString();
        text.ShouldContain("There is no design TIA-DSN3");
        text.ShouldContain("OFF1 did not answer");
        text.ShouldNotContain("DE1 did not answer");
    }

    [Fact]
    public async Task ALocalKeyIsNeverAskedOfOtherNodes()
    {
        var asked = 0;
        DesignPeerSource peers = _ => { asked++; return Task.FromResult<IReadOnlyList<DesignPeer>>([]); };
        var output = new StringWriter();

        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, "design", "show", "DSN-7"], _node.Folder, output, output, Ct, designPeers: peers);

        exit.ShouldBe(1);
        asked.ShouldBe(0);
    }

    [Fact]
    public async Task ADesignIsNeverTitledFromItsBriefAndNewRefusesATitleOverForty()
    {
        await Pilot("design", "new", "--", new string('w', 120));
        (await Pilot("design", "show", "DSN-1")).Output.ShouldContain("DSN-1" + Environment.NewLine);
        var (exit, said) = await Pilot("design", "new", "--title", new string('t', 41), "--", "brief");
        exit.ShouldNotBe(0);
        said.ShouldContain("41 characters, over the limit of 40");
    }

    [Fact]
    public async Task ShowPrintsTheBuiltPlaceOfALandedPlacedBuildAndNothingForOneWithout()
    {
        await Pilot("design", "new", "--repo", "SharpAstro/pilot", "--", "brief");
        var (_, before) = await Pilot("design", "show", "DSN-1");
        before.ShouldNotContain("built:");

        // A landed row with no folder (not placed) adds nothing either.
        new DesignStore(_node.Options.DataFolder).Update("DSN-1", r => r with { Record = [new DesignRecordRow { Flight = "PIL1", Version = 1, Landed = "closed", MergeCommit = new string('a', 40) }] });
        (await Pilot("design", "show", "DSN-1")).Output.ShouldNotContain("built:");

        new DesignStore(_node.Options.DataFolder).Update("DSN-1", r => r with
        {
            Record = [.. r.Record, new DesignRecordRow { Flight = "PIL2", Version = 2, Landed = "closed", Folder = "docs/designs/1208", MergeCommit = "0123456789abcdef0123456789abcdef01234567" }],
        });
        var (_, after) = await Pilot("design", "show", "DSN-1");
        after.ShouldContain("built: SharpAstro/pilot docs/designs/1208 at 0123456, v2");
    }

    [Fact]
    public async Task DesignTitleSetsTheRowAndTheDraftsHeadingAndRefusesEmptyOrOverForty()
    {
        await Pilot("design", "new", "--", "brief");
        (await Pilot("design", "draft", "DSN-1")).Exit.ShouldBe(0);

        var (exit, said) = await Pilot("design", "title", "DSN-1", "--", "Disk", "alert");
        exit.ShouldBe(0, said);
        (await Pilot("design", "show", "DSN-1")).Output.ShouldContain("DSN-1  Disk alert");
        File.ReadAllText(Path.Combine(DesignFolder("DSN-1"), "draft", "DESIGN.md")).ShouldStartWith("# Disk alert");

        var exact = new string('t', 40);
        (await Pilot("design", "title", "DSN-1", "--", exact)).Exit.ShouldBe(0);
        var (overExit, over) = await Pilot("design", "title", "DSN-1", "--", exact + "t");
        overExit.ShouldNotBe(0);
        over.ShouldContain("41 characters, over the limit of 40");
        var (emptyExit, empty) = await Pilot("design", "title", "DSN-1", "--", "   ");
        emptyExit.ShouldNotBe(0);
        empty.ShouldContain("title is empty");
        (await Pilot("design", "show", "DSN-1")).Output.ShouldContain("DSN-1  " + exact);
    }

    [Fact]
    public async Task BriefAppendsTheOwnersWordsUnderTheirTimeAndShowReadsThem()
    {
        await Pilot("design", "new", "--", "first words");
        var (exit, said) = await Pilot("design", "brief", "DSN-1", "--", "and", "then", "more");
        exit.ShouldBe(0);
        said.ShouldContain("DSN-1");

        var (_, shown) = await Pilot("design", "show", "DSN-1");
        shown.ShouldContain("brief:");
        var first = shown.IndexOf("first words", StringComparison.Ordinal);
        var second = shown.IndexOf("and then more", StringComparison.Ordinal);
        first.ShouldBeGreaterThan(0);
        second.ShouldBeGreaterThan(first);
        shown.ShouldContain("## 20");
        File.ReadAllText(Path.Combine(DesignFolder("DSN-1"), "BRIEF.md")).ShouldContain("and then more");
    }

    [Fact]
    public async Task SayAppendsToTheBriefKeepsAPictureAndChatReadsItBackWithTheDesignersStatus()
    {
        await Pilot("design", "new", "--", "first words");
        var picture = Path.Combine(_node.Folder, "sketch.png");
        await File.WriteAllBytesAsync(picture, [1, 2, 3], Ct);

        var (exit, said) = await Pilot("design", "say", "DSN-1", "--picture", picture, "--", "wider", "please");
        exit.ShouldBe(0);
        said.ShouldContain("DSN-1");

        File.ReadAllText(Path.Combine(DesignFolder("DSN-1"), "BRIEF.md")).ShouldContain("wider please");
        File.Exists(Path.Combine(DesignFolder("DSN-1"), "pictures", "1-sketch.png")).ShouldBeTrue();

        var (chatExit, chat) = await Pilot("design", "chat", "DSN-1");
        chatExit.ShouldBe(0);
        chat.ShouldContain("you: wider please");
        chat.ShouldContain("[picture: pictures/1-sketch.png]");
        chat.ShouldContain("designer: ");
        (await Pilot("design", "chat", "DSN-1", "--after", "1")).Output.ShouldNotContain("you: wider please");
    }

    [Fact]
    public async Task SayAndChatRefuseADesignThatIsNotThere()
    {
        (await Pilot("design", "say", "DSN-5", "--", "words")).Exit.ShouldBe(1);
        var (exit, said) = await Pilot("design", "chat", "DSN-5");
        exit.ShouldBe(1);
        said.ShouldContain("There is no design DSN-5");
    }

    [Fact]
    public async Task DraftMakesTheStarterRefusesOverItAndReplaceMakesItAgain()
    {
        await Pilot("design", "new", "--", "brief");

        var (exit, made) = await Pilot("design", "draft", "DSN-1");
        exit.ShouldBe(0);
        made.ShouldContain("DSN-1 draft");
        File.Exists(Path.Combine(DesignFolder("DSN-1"), "draft", "prototype.json")).ShouldBeTrue();
        File.Exists(Path.Combine(DesignFolder("DSN-1"), "draft", "DESIGN.md")).ShouldBeTrue();
        File.Exists(Path.Combine(DesignFolder("DSN-1"), "draft", "screens", "home.html")).ShouldBeTrue();

        var (again, refused) = await Pilot("design", "draft", "DSN-1");
        again.ShouldBe(1);
        refused.ShouldContain("refused");
        refused.ShouldContain("--replace");

        (await Pilot("design", "draft", "DSN-1", "--replace")).Exit.ShouldBe(0);
    }

    [Fact]
    public async Task ShowAndBriefRefuseADesignThatIsNotThere()
    {
        var (exit, said) = await Pilot("design", "show", "DSN-5");
        exit.ShouldBe(1);
        said.ShouldContain("There is no design DSN-5");
        (await Pilot("design", "brief", "DSN-5", "--", "words")).Exit.ShouldBe(1);
        (await Pilot("design", "show", "nonsense")).Output.ShouldContain("There is no design nonsense");
    }

    [Fact]
    public async Task NewTakesTerminalTargetsAndTerminalsSetsAndClearsThem()
    {
        var (exit, made) = await Pilot("design", "new", "--terminal", "80x24", "--terminal", "100x30", "--", "a console view");
        exit.ShouldBe(0);
        made.ShouldContain("DSN-1");
        (await Pilot("design", "show", "DSN-1")).Output.ShouldContain("terminals: 80x24 100x30");

        (await Pilot("design", "terminals", "DSN-1", "160x44", "250x60", "160x44")).Exit.ShouldBe(0);
        (await Pilot("design", "show", "DSN-1")).Output.ShouldContain("terminals: 160x44 250x60");

        (await Pilot("design", "terminals", "DSN-1")).Exit.ShouldBe(0);
        (await Pilot("design", "show", "DSN-1")).Output.ShouldNotContain("terminals:");
    }

    [Fact]
    public async Task ASizeThatIsNotColsXRowsIsRefusedAndTheTargetsStay()
    {
        await Pilot("design", "new", "--terminal", "80x24", "--", "brief");

        var (exit, said) = await Pilot("design", "terminals", "DSN-1", "wide");
        exit.ShouldBe(1);
        said.ShouldContain("'wide' is not a terminal size");
        (await Pilot("design", "new", "--terminal", "80", "--", "other")).Exit.ShouldBe(1);
        (await Pilot("design", "show", "DSN-1")).Output.ShouldContain("terminals: 80x24");
        (await Pilot("design", "terminals", "DSN-9", "80x24")).Output.ShouldContain("There is no design DSN-9");
    }

    [Fact]
    public async Task RendersPrintsALinePerPictureAndMarkdownAnImageReferenceAndAMissingDesignIsRefused()
    {
        await Pilot("design", "new", "--", "brief");
        await Pilot("design", "draft", "DSN-1");
        (await Pilot("design", "render", "DSN-1")).Exit.ShouldBe(0);

        var (exit, plain) = await Pilot("design", "renders", "DSN-1", "--draft");
        exit.ShouldBe(0, plain);
        plain.ShouldContain("DSN-1 draft screen home size design sha256 ");
        var (_, markdown) = await Pilot("design", "renders", "DSN-1", "--draft", "--output-format", "markdown");
        markdown.ShouldContain("![DSN-1 draft screen home");
        var (refused, said) = await Pilot("design", "renders", "DSN-9");
        refused.ShouldBe(1);
        said.ShouldContain("There is no design DSN-9");
    }

    [Fact]
    public async Task CheckAndRenderUseTheDesignsTerminalTargets()
    {
        await Pilot("design", "new", "--terminal", "80x24", "--", "brief");
        await Pilot("design", "draft", "DSN-1");
        var draft = Path.Combine(DesignFolder("DSN-1"), "draft");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Designs", "cells-overlap.prototype.json"), Path.Combine(draft, "prototype.json"), overwrite: true);

        var (checkExit, checkText) = await Pilot("design", "check", "DSN-1");
        checkExit.ShouldBe(1);
        checkText.ShouldContain("home | 80x24 cells | ");

        (await Pilot("design", "render", "DSN-1")).Exit.ShouldBe(0);
        File.Exists(Path.Combine(draft, "renders", "home.80x24.txt")).ShouldBeTrue();
        File.Exists(Path.Combine(draft, "renders", "home.80x24.png")).ShouldBeTrue();

        await Pilot("design", "terminals", "DSN-1");
        (await Pilot("design", "check", "DSN-1")).Output.ShouldNotContain(" cells | ");
    }

    [Fact]
    public async Task DesignsListsEveryDesignNewestFirst()
    {
        (await Pilot("designs")).Output.ShouldContain("No designs");

        await Pilot("design", "new", "--title", "older one", "--", "brief");
        await Pilot("design", "new", "--repo", "tianwen", "--title", "newer one", "--", "brief");

        var (exit, list) = await Pilot("designs");
        exit.ShouldBe(0);
        var lines = list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Length.ShouldBe(2);
        lines[0].ShouldStartWith("DSN-2");
        lines[0].ShouldContain("newer one");
        lines[0].ShouldContain("tianwen");
        lines[1].ShouldStartWith("DSN-1");
        lines[1].ShouldContain("no version");
    }

    /// <summary>
    /// pilot design build's options reach the node in the positions DesignBuilds reads (version, repo, milestone; empty when not given), which the node's own
    /// tests, calling DesignBuilds with those positions, cannot catch swapped (#1180 R1.6).
    /// </summary>
    [Fact]
    public void BuildSendsTheVersionRepoAndMilestoneInTheirPositions()
    {
        var root = PilotCommand.Build(Path.GetTempPath(), TextWriter.Null, TextWriter.Null);
        var build = root.Subcommands.Single(c => c.Name == "design").Subcommands.Single(c => c.Name == "build");
        var parsed = root.Parse(["design", "build", "DSN-4", "--version", "2", "--repo", "tianwen", "--milestone", "v1"]);
        parsed.Errors.ShouldBeEmpty();
        int? version = parsed.GetValue<int?>("--version");
        PilotCommand.DesignBuildArgs(version, parsed.GetValue<string?>("--repo"), parsed.GetValue<string?>("--milestone")).ShouldBe(["2", "tianwen", "v1"]);
        PilotCommand.DesignBuildArgs(null, null, null).ShouldBe(["", "", ""]);
        PilotCommand.DesignBuildArgs(null, null, "v1").ShouldBe(["", "", "v1"]);
        build.Options.Select(o => o.Name).ShouldBe(["--version", "--repo", "--milestone"], ignoreOrder: true);
    }
}
