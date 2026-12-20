using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The CLI's placement commands (#255) against a node in memory: <c>pilot node label|taint &lt;target&gt;</c> name the node first and send each text after it,
/// <c>pilot flight create</c> sends <c>--on</c> and <c>--needs</c> as create-flight's arguments, <c>pilot flight move &lt;code&gt; [&lt;node&gt;]</c> sends the node it
/// names as <c>--to</c>, a bad form is refused naming it, and a node below wire 46 is refused by the CLI in words before anything is sent. What reached the node
/// is read from its answer and its state. A person's commands: the CLI is told it is no agent, whatever the test's environment says.
/// </summary>
public sealed partial class CliTests
{
    // This machine's host name is its own node's socket (NodeTargets.ResolveAsync), the one --node-socket names here: nothing is looked for on the LAN.
    private static string ThisHost => Environment.MachineName;

    private async Task<(int Exit, string Said)> Person(string cwd, params string[] args) => await Person(_node, cwd, args);

    private static async Task<(int Exit, string Said)> Person(NodeHarness node, string cwd, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", node.SocketPath, .. args], cwd, output, error, Ct, agent: false);
        return (exit, output.ToString() + error);
    }

    private async Task PersonOk(string cwd, params string[] args)
    {
        var (exit, said) = await Person(cwd, args);
        exit.ShouldBe(0, $"pilot {string.Join(' ', args)}: {said}");
    }

    [Fact]
    public async Task PilotNodeLabelAndTaintSetAndRemoveOnTheNodeNamedFirstAndABadFormIsRefusedNamingIt()
    {
        await PersonOk(_root, "node", "label", ThisHost, "gpu=rtx4090", "data/star-removal=C:/temp/e2");
        (await _node.Client.GetNodeAsync(Ct)).Labels.ShouldBe(["data/star-removal=C:/temp/e2", "gpu=rtx4090"]);
        await PersonOk(_root, "node", "label", ThisHost, "gpu-");
        (await _node.Client.GetNodeAsync(Ct)).Labels.ShouldBe(["data/star-removal=C:/temp/e2"]);

        await PersonOk(_root, "node", "taint", ThisHost, "gpu-training=true:NoSchedule");
        (await _node.Client.GetNodeAsync(Ct)).Taints.ShouldBe(["gpu-training=true:NoSchedule"]);

        var (badLabel, labelSaid) = await Person(_root, "node", "label", ThisHost, "bad label=2");
        badLabel.ShouldNotBe(0);
        labelSaid.ShouldContain("'bad label=2'");
        var (badTaint, taintSaid) = await Person(_root, "node", "taint", ThisHost, "gpu=1:NoExecute");
        badTaint.ShouldNotBe(0);
        taintSaid.ShouldContain("'gpu=1:NoExecute'");
        taintSaid.ShouldContain("NoSchedule");
        var after = await _node.Client.GetNodeAsync(Ct);
        after.Labels.ShouldBe(["data/star-removal=C:/temp/e2"], "a refused text changes nothing");
        after.Taints.ShouldBe(["gpu-training=true:NoSchedule"]);

        // The node is named first: a label alone is no command.
        (await Person(_root, "node", "label", "gpu=rtx4090")).Exit.ShouldNotBe(0);
    }

    [Fact]
    public async Task PilotFlightCreateSendsOnAndNeedsAndTheNodeRecordsThePlacement()
    {
        var prefix = (await _node.Client.GetNodeAsync(Ct)).MachinePrefix;

        // --needs reaches the node as create-flight's --needs: a node without the label, and no other, refuses naming it.
        var (lacking, lackingSaid) = await Person(Repo, "flight", "create", "1611", "Planets", "--needs", "gpu");
        lacking.ShouldNotBe(0);
        lackingSaid.ShouldContain($"no node has gpu: {prefix}: no label gpu");
        // --on another node, with no fleet: refused naming the node, with something after it.
        var (elsewhere, elsewhereSaid) = await Person(Repo, "flight", "create", "1611", "Planets", "--on", "ZZ9");
        elsewhere.ShouldNotBe(0);
        elsewhereSaid.ShouldContain("--on ZZ9: no such node among the fleet (this node knows no other node)");
        // A need that does not parse is refused naming it.
        var (malformed, malformedSaid) = await Person(Repo, "flight", "create", "1611", "Planets", "--needs", "bad need!");
        malformed.ShouldNotBe(0);
        malformedSaid.ShouldContain("--needs: ");
        malformedSaid.ShouldContain("bad need!");
        _node.State.Flights().ShouldBeEmpty();

        // Labelled, the node takes it and records why; plain pilot status says it on the flight's line.
        await PersonOk(_root, "node", "label", ThisHost, "gpu=rtx4090");
        await PersonOk(Repo, "flight", "create", "1611", "Planets", "--needs", "gpu");
        _node.State.Flights().Single(f => f.Code == "TIA1611").Placement.ShouldNotBeNull().Text.ShouldBe($"placed on {prefix}: needs gpu");
        (await Person(Repo, "status")).Said.ShouldContain($"placed on {prefix}: needs gpu");

        // --on this node places it here by name.
        await PersonOk(Repo, "flight", "create", "1612", "Fonts", "--on", prefix);
        _node.State.Flights().Single(f => f.Code == "TIA1612").Placement.ShouldNotBeNull().Text.ShouldBe($"placed on {prefix} by --on");
        await _node.PlannedAsync();
    }

    [Fact]
    public async Task PilotFlightCreateSaysWhatItCouldNotReadOfTheNeedsOnANoteLine()
    {
        // The repo's origin is on GitHub as the node reads it from the folder, and GitHub does not answer for its properties.
        File.WriteAllText(Path.Combine(Repo, ".git", "config"), "[core]\n\trepositoryformatversion = 0\n[remote \"origin\"]\n\turl = https://github.com/SharpAstro/tianwen.git\n");
        _node.GitHub.RepoPropertiesFail = new FlightException("gh could not say");

        var (exit, said) = await Person(Repo, "flight", "create", "1611", "Planets");

        exit.ShouldBe(0, said);
        said.ShouldContain($"note: TIA1611 was made without all its needs: the repo property {RepoNeeds.PropertyName} of SharpAstro/tianwen could not be read, so the flight is made with no needs from it: gh could not say");
        _node.State.Cards().ShouldContain(c => c.Kind == FlightCommander.NeedsUnreadKind && c.Subject == Verbs.FlightTarget("TIA1611"));
        await _node.PlannedAsync();
    }

    [Fact]
    public async Task PilotFlightMoveSendsTheNodeItNamesAsTo()
    {
        var prefix = (await _node.Client.GetNodeAsync(Ct)).MachinePrefix;
        // A held flight with nothing at work on it: a move of it is judged by the node it names alone.
        _node.State.PutFlight(new FlightRow
        {
            Code = "TIA900", Repo = "tianwen", RepoPath = Repo, Issue = 900, Branch = "flight/tia900", Worktree = Path.Combine(Repo, ".claude", "worktrees", "TIA900"),
            Base = "main", State = FlightState.Held, CreatedAt = DateTimeOffset.UtcNow,
        });

        var (unknown, unknownSaid) = await Person(Repo, "flight", "move", "TIA900", "ZZ9");
        unknown.ShouldNotBe(0);
        unknownSaid.ShouldContain("no such node ZZ9 among the fleet (this node knows no other node)");

        var (self, selfSaid) = await Person(Repo, "flight", "move", "TIA900", prefix);
        self.ShouldNotBe(0);
        selfSaid.ShouldContain($"{prefix} is this node: the flight already flies here");
        _node.State.Flights().Single(f => f.Code == "TIA900").State.ShouldBe(FlightState.Held);
    }

    [Fact]
    public async Task ANodeBelowWire46IsRefusedByTheCliInWordsBeforeAnythingIsSent()
    {
        await using var old = await NodeHarness.StartAsync(Ct, olderWire: 45);

        var (label, labelSaid) = await Person(old, _root, "node", "label", ThisHost, "gpu=rtx4090");
        label.ShouldNotBe(0);
        labelSaid.ShouldContain("wire 45, labels and taints need 46");
        var (create, createSaid) = await Person(old, Repo, "flight", "create", "1611", "Planets", "--on", "DE1");
        create.ShouldNotBe(0);
        createSaid.ShouldContain("wire 45, --on and --needs need 46");
        var (needs, needsSaid) = await Person(old, Repo, "flight", "create", "1611", "Planets", "--needs", "gpu");
        needs.ShouldNotBe(0);
        needsSaid.ShouldContain("wire 45, --on and --needs need 46");
        var (move, moveSaid) = await Person(old, Repo, "flight", "move", "TIA1611", "DE1");
        move.ShouldNotBe(0);
        moveSaid.ShouldContain("wire 45, naming the node to move to needs 46");
        old.State.Flights().ShouldBeEmpty();
        (await old.Client.GetNodeAsync(Ct)).Labels.ShouldBeEmpty();
    }
}
