using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// lan-loopback: a node reached over SSH listens on its own loopback only and announces nothing. Everything here is in
/// memory or on loopback; no real process is started.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class LanLoopbackTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Theory]
    [InlineData("on", true)]
    [InlineData("true", true)]
    [InlineData("off", false)]
    [InlineData("no", false)]
    public void TheSettingParsesOnAndOff(string text, bool expected)
    {
        var (settings, error) = NodeSettings.With(new NodeSettings(), NodeSettings.LanLoopbackKey, [text]);

        error.ShouldBeNull();
        settings.ShouldNotBeNull().LanLoopback.ShouldBe(expected);
        settings.Get(NodeSettings.LanLoopbackKey).ShouldBe([expected ? "on" : "off"]);
    }

    [Fact]
    public void ANonsenseValueIsRefusedAndDefaultClearsIt()
    {
        NodeSettings.With(new NodeSettings(), NodeSettings.LanLoopbackKey, ["maybe"]).Error.ShouldBe("lan-loopback takes on or off");
        var (cleared, _) = NodeSettings.With(new NodeSettings { LanLoopback = true }, NodeSettings.LanLoopbackKey, ["default"]);
        cleared.ShouldNotBeNull().LanLoopback.ShouldBeNull();
    }

    [Fact]
    public void AnOldSettingsFileReadsItAsNull()
    {
        // A file with no lan-loopback member (every file an older release wrote) reads as null, and null is off.
        var old = NodeSettings.Read(Path.Combine(Path.GetTempPath(), "pilot-no-such-settings-" + Guid.NewGuid().ToString("N") + ".json"));

        old.LanLoopback.ShouldBeNull();
        old.Get(NodeSettings.LanLoopbackKey).ShouldBeNull();
    }

    [Fact]
    public void OptionsBuiltFromSavedSettingsSetLoopbackOnly()
    {
        var given = new HashSet<string>(StringComparer.Ordinal);
        var on = new NodeSettings { Lan = true, LanLoopback = true }.Over(new NodeOptions("/s", "/d"), given);
        on.Lan.ShouldBeTrue();
        on.LanLoopbackOnly.ShouldBeTrue();

        new NodeSettings { Lan = true }.Over(new NodeOptions("/s", "/d"), given).LanLoopbackOnly.ShouldBeFalse();
        // A start that said --lan-loopback keeps it over the file.
        new NodeSettings { LanLoopback = false }.Over(new NodeOptions("/s", "/d", LanLoopbackOnly: true), new HashSet<string> { NodeSettings.LanLoopbackKey })
            .LanLoopbackOnly.ShouldBeTrue();
    }

    [Fact]
    public async Task ANodeSoStartedListensOnLoopbackOnlyAndAnswersOnIt()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port);

        node.Options.LanLoopbackOnly.ShouldBeTrue();
        var listening = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(e => e.Port == port).ToList();
        listening.ShouldNotBeEmpty();
        listening.ShouldAllBe(e => IPAddress.IsLoopback(e.Address));
        using var remote = NodeClient.Remote($"127.0.0.1:{port}");
        (await remote.GetNodeAsync(Ct)).MachinePrefix.ShouldBe(node.Options.Machine);
    }

    [Fact]
    public async Task NoLanDiscoveryIsRegistered()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: FreePort(), lanAnnounce: true);

        // Asked to announce, a loopback-only node still starts no discovery (it would also fail NetworkBinds.Check in a test process).
        node.App.Services.GetService<LAN.Lib.LanDiscovery>().ShouldBeNull();
    }

    [Fact]
    public void TheFirewallCheckSaysNoRuleIsNeeded()
    {
        var setup = new NodeSetup(new NodeOptions("/s", "/d", Lan: true, LanLoopbackOnly: true), "/opt/pilot-node", "/c");

        setup.FirewallWhyNone().ShouldNotBeNull().ShouldContain("loopback only");

        new NodeSetup(new NodeOptions("/s", "/d", Lan: true), "/opt/pilot-node", "/c").FirewallWhyNone().ShouldBeNull();
        new NodeSetup(new NodeOptions("/s", "/d", Lan: true, Saved: new NodeSettings { Lan = true, LanLoopback = true }), "/opt/pilot-node", "/c")
            .FirewallWhyNone().ShouldNotBeNull().ShouldContain("loopback only");
    }

    [Fact]
    public void TheSetupChecklistSaysLoopbackOnlyForSsh()
    {
        var loopback = new NodeSetup(new NodeOptions("/s", "/d", Lan: true, LanPort: 7777, LanLoopbackOnly: true), "/opt/pilot-node", "/c").LanCheck();
        loopback.Ok.ShouldBeTrue();
        loopback.Line.ShouldContain("loopback only, for SSH, announcing nothing");
        loopback.Line.ShouldContain("7777");

        var plain = new NodeSetup(new NodeOptions("/s", "/d", Lan: true, LanPort: 7777, MachinePrefix: "ab1"), "/opt/pilot-node", "/c").LanCheck();
        plain.Ok.ShouldBeTrue();
        plain.Line.ShouldContain("announcing itself as");
        plain.Line.ShouldNotContain("loopback");
    }
}
