using Pilot.Commands;
using Pilot.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Node labels and taints (#255): the pure parse and match rules, the label-node and taint-node verbs on an in-memory node, the settings
/// file keeping them, NodeInfo and NodeRow carrying them, and the lines <c>pilot nodes</c> prints. In memory: no process, no network, no wait.
/// </summary>
public sealed class NodeLabelsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2l-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            TestDirs.DeleteTree(_root);
        }
    }

    private static Dictionary<string, string> Labels(params string[] said) => NodeLabels.ReadLabels(said);

    private static List<NodeLabels.Taint> Taints(params string[] said) => NodeLabels.ReadTaints(said);

    private static NodeLabels.Need Need(string text) => NodeLabels.TryParseNeed(text, out var need, out _) ? need : throw new InvalidOperationException(text);

    private static async Task<CommandResult> Send(NodeHarness node, string verb, bool agent, params string[] args) =>
        (await node.Client.SendAsync(new CommandRequest { Verb = verb, Target = Verbs.NodeTarget, Args = args, Who = agent ? "some-assistant" : "cli", Agent = agent }, Ct)).Response.ShouldNotBeNull();

    [Theory]
    [InlineData("gpu=rtx4090", "gpu", "rtx4090")]
    [InlineData("data/star-removal=C:/temp/e2", "data/star-removal", "C:/temp/e2")]
    [InlineData("os=windows", "os", "windows")]
    [InlineData("fast", "fast", "")]
    [InlineData("a.b_c-d=", "a.b_c-d", "")]
    public void ALabelIsKeyEqualsValueAndABareKeyHasAnEmptyValue(string text, string key, string value)
    {
        NodeLabels.TryParseLabel(text, out var label, out var error).ShouldBeTrue(error);
        label.ShouldBe(new NodeLabels.Label(key, value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("=x")]
    [InlineData("a b=c")]
    [InlineData("gpu=a b")]
    [InlineData("gpu-")]
    [InlineData("gp$u=1")]
    public void ABadLabelIsRefusedNamingTheTextAndTheForm(string text)
    {
        NodeLabels.TryParseLabel(text, out _, out var error).ShouldBeFalse();
        error.ShouldContain($"'{text}'");
        error.ShouldContain(NodeLabels.LabelForm);
    }

    [Theory]
    [InlineData("gpu-training=true:NoSchedule", "gpu-training", "true")]
    [InlineData("gpu-training:NoSchedule", "gpu-training", "")]
    [InlineData("data=C:/temp/e2:NoSchedule", "data", "C:/temp/e2")]
    public void ATaintReadsItsEffectAfterTheLastColon(string text, string key, string value)
    {
        NodeLabels.TryParseTaint(text, out var taint, out var error).ShouldBeTrue(error);
        taint.ShouldBe(new NodeLabels.Taint(key, value));
        taint.ToString().ShouldBe(value.Length == 0 ? $"{key}:NoSchedule" : $"{key}={value}:NoSchedule");
    }

    [Theory]
    [InlineData("gpu=1:NoExecute")]
    [InlineData("gpu=1:PreferNoSchedule")]
    public void AnyOtherEffectIsRefusedNamingNoSchedule(string text)
    {
        NodeLabels.TryParseTaint(text, out _, out var error).ShouldBeFalse();
        error.ShouldContain($"'{text}'");
        error.ShouldContain("NoSchedule");
    }

    [Theory]
    [InlineData("gpu=1")]
    [InlineData("gpu=1:")]
    [InlineData(":NoSchedule")]
    [InlineData("a b:NoSchedule")]
    public void ATaintWithNoEffectOrAnEmptyKeyIsRefusedNamingTheTextAndTheForm(string text)
    {
        NodeLabels.TryParseTaint(text, out _, out var error).ShouldBeFalse();
        error.ShouldContain($"'{text}'");
        error.ShouldContain(NodeLabels.TaintForm);
    }

    [Fact]
    public void ARemovalIsAKeyAndADash()
    {
        NodeLabels.IsRemoval("gpu-", out var key).ShouldBeTrue();
        key.ShouldBe("gpu");
        NodeLabels.IsRemoval("gpu-training-", out key).ShouldBeTrue();
        key.ShouldBe("gpu-training");
        NodeLabels.IsRemoval("gpu=1", out _).ShouldBeFalse();
        NodeLabels.IsRemoval("gpu", out _).ShouldBeFalse();
    }

    [Fact]
    public void ANeedIsMetByALabelOfItsKeyAndItsValueIgnoringCaseOrByATaintOfItsKey()
    {
        var labels = Labels("gpu=RTX4090", "os=windows", "fast");
        var taints = Taints("gpu-training=true:NoSchedule");

        NodeLabels.Meets(Need("gpu"), labels, taints).ShouldBeTrue();
        NodeLabels.Meets(Need("gpu=rtx4090"), labels, taints).ShouldBeTrue();
        NodeLabels.Meets(Need("gpu=rtx3080"), labels, taints).ShouldBeFalse();
        NodeLabels.Meets(Need("fast"), labels, taints).ShouldBeTrue();
        NodeLabels.Meets(Need("data/star-removal"), labels, taints).ShouldBeFalse();
        // A taint of the need's key meets it, whatever value the need gives.
        NodeLabels.Meets(Need("gpu-training"), labels, taints).ShouldBeTrue();
        NodeLabels.Meets(Need("gpu-training=false"), labels, taints).ShouldBeTrue();
        // Keys are exact.
        NodeLabels.Meets(Need("GPU"), labels, taints).ShouldBeFalse();
    }

    [Fact]
    public void MissingNamesTheFirstUnmetNeedAndUntoleratedTheFirstTaintNoNeedNames()
    {
        var labels = Labels("gpu=rtx4090");
        var taints = Taints("gpu-training=true:NoSchedule", "reserved:NoSchedule");

        NodeLabels.Missing([Need("gpu"), Need("os=linux"), Need("data")], labels, taints).ShouldBe(Need("os=linux"));
        NodeLabels.Missing([Need("gpu")], labels, taints).ShouldBeNull();
        NodeLabels.Missing([], labels, taints).ShouldBeNull();

        NodeLabels.Untolerated([Need("gpu")], taints).ShouldBe(new NodeLabels.Taint("gpu-training", "true"));
        NodeLabels.Untolerated([Need("gpu-training")], taints).ShouldBe(new NodeLabels.Taint("reserved", ""));
        NodeLabels.Untolerated([Need("gpu-training"), Need("reserved")], taints).ShouldBeNull();
        NodeLabels.Untolerated([], []).ShouldBeNull();
    }

    [Fact]
    public async Task LabelNodeSetsAndRemovesLabelsInForceAtOnceAndKeptAcrossARestart()
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        var set = await Send(node, Verbs.LabelNode, false, "gpu=rtx4090", "data/star-removal=C:/temp/e2");
        set.Error.ShouldBeNull();
        set.Way.ShouldNotBeNull().ShouldContain("gpu=rtx4090");
        set.Way.ShouldContain("data/star-removal=C:/temp/e2");
        (await node.Client.GetNodeAsync(Ct)).Labels.ShouldBe(["data/star-removal=C:/temp/e2", "gpu=rtx4090"]);

        var removed = await Send(node, Verbs.LabelNode, false, "gpu-");
        removed.Error.ShouldBeNull();
        (await node.Client.GetNodeAsync(Ct)).Labels.ShouldBe(["data/star-removal=C:/temp/e2"]);

        // A restart reads the file again.
        var again = NodeSettings.Read(node.Options.SettingsFile);
        new RoleModels(again).Labels.ShouldBe(new Dictionary<string, string> { ["data/star-removal"] = "C:/temp/e2" });
    }

    [Fact]
    public async Task TaintNodeSetsAndRemovesTaintsInForceAtOnceAndKeptAcrossARestart()
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        (await Send(node, Verbs.TaintNode, false, "gpu-training=true:NoSchedule")).Error.ShouldBeNull();
        (await node.Client.GetNodeAsync(Ct)).Taints.ShouldBe(["gpu-training=true:NoSchedule"]);
        new RoleModels(NodeSettings.Read(node.Options.SettingsFile)).Taints.ShouldBe([new NodeLabels.Taint("gpu-training", "true")]);

        var removed = await Send(node, Verbs.TaintNode, false, "gpu-training-");
        removed.Error.ShouldBeNull();
        removed.Way.ShouldNotBeNull().ShouldContain("taints: none");
        (await node.Client.GetNodeAsync(Ct)).Taints.ShouldBeEmpty();
        NodeSettings.Read(node.Options.SettingsFile).Taints.ShouldBeNull();
    }

    [Fact]
    public async Task ABadLabelOrTaintOrAnotherEffectIsRefusedNamingTheTextAndNothingIsSaved()
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        var label = await Send(node, Verbs.LabelNode, false, "ok=1", "bad label=2");
        label.Error.ShouldNotBeNull().ShouldContain("'bad label=2'");
        label.Error.ShouldContain(NodeLabels.LabelForm);
        var taint = await Send(node, Verbs.TaintNode, false, "gpu=1:NoExecute");
        taint.Error.ShouldNotBeNull().ShouldContain("'gpu=1:NoExecute'");
        taint.Error.ShouldContain("NoSchedule");

        var info = await node.Client.GetNodeAsync(Ct);
        info.Labels.ShouldBeEmpty();
        info.Taints.ShouldBeEmpty();
        File.Exists(node.Options.SettingsFile).ShouldBeFalse();
    }

    [Theory]
    [InlineData(Verbs.LabelNode, "gpu=rtx4090")]
    [InlineData(Verbs.TaintNode, "gpu=1:NoSchedule")]
    public async Task AnAgentIsRefusedBecauseLabellingIsThePersons(string verb, string text)
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        // The standing check sits in front of the command's handler (as the other your-only verbs' tests read it), so the agent's press is judged there.
        var press = new CommandRequest { Verb = verb, Target = Verbs.NodeTarget, Args = [text], Who = "some-assistant", Agent = true };
        Standing.YourOnlyVerbs.ShouldContain(verb);
        Standing.YourOnly(press, node.State).ShouldBeTrue();
        File.Exists(node.Options.SettingsFile).ShouldBeFalse();
    }

    [Fact]
    public void NodeInfoAndNodeRowCarryThemAndAChangeOfThemIsARowChange()
    {
        var held = new NodeRow { Labels = ["gpu=rtx4090"], Taints = [] };

        NodeRow.Differs(held, held with { Labels = ["gpu=rtx4090"] }).ShouldBeFalse();
        NodeRow.Differs(held, held with { Labels = ["gpu=rtx3080"] }).ShouldBeTrue();
        NodeRow.Differs(held, held with { Taints = ["gpu-training=true:NoSchedule"] }).ShouldBeTrue();
        // An older node's null and none are the same thing said twice.
        NodeRow.Differs(new NodeRow(), new NodeRow { Labels = [], Taints = [] }).ShouldBeFalse();
        NodeWire.Version.ShouldBeGreaterThanOrEqualTo(NodeLabelsWire.MinWire);
    }

    [Fact]
    public async Task TheNodeRowPublishedCarriesTheLabelsAndTaintsASetMade()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        await Send(node, Verbs.LabelNode, false, "os=windows");
        await Send(node, Verbs.TaintNode, false, "gpu-training=true:NoSchedule");

        var info = await node.Client.GetNodeAsync(Ct);

        info.Labels.ShouldBe(["os=windows"]);
        info.Taints.ShouldBe(["gpu-training=true:NoSchedule"]);

        // The row the node publishes to every client is built by the node's own factory: tick it and read it.
        // (A test node runs no machine sampling, so the publisher is not hosted: it is given the node's own row factory and ticked by hand.)
        var publisher = new NodeRowPublisher(node.State, () => NodeApp.OwnRow(node.App.Services), TimeProvider.System);
        publisher.Tick();
        node.State.Node().ShouldNotBeNull().Labels.ShouldNotBeNull().ShouldContain("os=windows");
        node.State.Node().ShouldNotBeNull().Taints.ShouldNotBeNull().ShouldContain("gpu-training=true:NoSchedule");

        await Send(node, Verbs.LabelNode, false, "os-");
        await Send(node, Verbs.TaintNode, false, "gpu-training-");
        publisher.Tick();
        (node.State.Node().ShouldNotBeNull().Labels ?? []).ShouldNotContain("os=windows");
        (node.State.Node().ShouldNotBeNull().Taints ?? []).ShouldBeEmpty();
    }

    [Fact]
    public void PilotNodesPrintsALabelsLineAndATaintsLineOrNone()
    {
        NodeTargets.LabelLines(new NodeInfo { WireVersion = 46, DataFolder = "d", SocketPath = "s", Stream = "x", ProcessId = 1, StartedAt = default, Version = "1", MachineName = "m", Labels = ["gpu=rtx4090", "os=windows"], Taints = ["gpu-training=true:NoSchedule"] })
            .ShouldBe(["labels: gpu=rtx4090 os=windows", "taints: gpu-training=true:NoSchedule"]);
        NodeTargets.LabelLines(new NodeInfo { WireVersion = 46, DataFolder = "d", SocketPath = "s", Stream = "x", ProcessId = 1, StartedAt = default, Version = "1", MachineName = "m", Labels = [], Taints = [] })
            .ShouldBe(["labels: none", "taints: none"]);
        NodeTargets.LabelLines(new NodeInfo { WireVersion = 43, DataFolder = "d", SocketPath = "s", Stream = "x", ProcessId = 1, StartedAt = default, Version = "1", MachineName = "m" })
            .ShouldBe(["labels: not said (an older node)", "taints: not said (an older node)"]);
        NodeTargets.LabelLines(null).ShouldBeEmpty();
    }

    [Fact]
    public void AnOlderWireIsRefusedInWords()
    {
        NodeLabelsWire.WireProblem(new NodeInfo { WireVersion = 43, DataFolder = "d", SocketPath = "s", Stream = "x", ProcessId = 1, StartedAt = default, Version = "1", MachineName = "m" })
            .ShouldNotBeNull().ShouldContain("46");
    }
}
