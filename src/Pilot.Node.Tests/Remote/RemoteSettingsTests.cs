using Pilot.Contracts;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>The switch and the steps beside it: only this machine's person lets anybody in, and whoever keeps somebody out may.</summary>
public sealed class RemoteSettingsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NodeSettings Saved(RemoteWorld world) => NodeSettings.Read(world.Node.Options.SettingsFile);

    private static async Task<string?> AsAsync(RemoteWorld world, string who, bool agent, string verb, params string[] args)
    {
        var said = await world.Node.Client.SendAsync(new CommandRequest { Verb = verb, Target = Verbs.NodeTarget, Args = args, Who = who, Agent = agent }, Ct);
        return said.Success ? null : said.Error ?? "refused";
    }

    [Fact]
    public async Task ItIsAllowedOnceItsStepsAreDone()
    {
        await using var world = await RemoteWorld.StartAsync(on: false, signedIn: false);
        (await world.AtNodeAsync(Verbs.Set, NodeSettings.RemoteConnectionsKey, "on")).Error.ShouldNotBeNull().ShouldStartWith("DU1 is not signed in with GitHub yet");
        (world.Get<RemoteAccess>().On, Saved(world).RemoteConnections ?? false).ShouldBe((false, false));
    }

    [Fact]
    public async Task RegisteredWithTheRelayItIsSwitchedOnAndOffAndKept()
    {
        await using var world = await RemoteWorld.StartAsync(on: false);
        var pass = world.Get<RelayPass>();
        (await world.AtNodeAsync(Verbs.Set, NodeSettings.RemoteConnectionsKey, "on")).Error.ShouldNotBeNull().ShouldStartWith("DU1 is not registered with the relay yet");
        (await world.PageAsync()).Steps[1].ShouldSatisfyAllConditions(s => s.Ok.ShouldBeFalse(), s => s.Fix.ShouldBe("Request access"));

        (await world.AtNodeAsync(Verbs.Setup, RemoteKeys.Access)).Ok.ShouldBeTrue();
        (await world.PageAsync()).Steps[1].ShouldSatisfyAllConditions(s => s.Ok.ShouldBeFalse(), s => s.Fix.ShouldBeNull(), s => s.ByHand.ShouldHaveSingleItem().ShouldStartWith("pwsh pilot/relay.ps1 -AddDevice DU1 "));
        RelaySigner.Sign(pass, DateTimeOffset.UtcNow.AddDays(730));
        (await world.PageAsync()).Steps[1].Ok.ShouldBeTrue();

        var on = await world.AtNodeAsync(Verbs.Set, NodeSettings.RemoteConnectionsKey, "on");
        on.Ok.ShouldBeTrue(on.Error);
        on.Setting.ShouldNotBeNull().ShouldSatisfyAllConditions(s => s.Chosen.ShouldBe("on"), s => s.Pending.ShouldBeFalse(), s => s.Differs.ShouldBe(true));
        (world.Get<RemoteAccess>().On, Saved(world).RemoteConnections).ShouldBe((true, true));
        using var client = await (await world.PairAsync()).ConnectAsync();

        var off = await world.AtNodeAsync(Verbs.Set, NodeSettings.RemoteConnectionsKey, "default");
        off.Ok.ShouldBeTrue(off.Error);
        off.Setting.ShouldNotBeNull().Chosen.ShouldBe("off");
        (await client.IsOverAsync()).ShouldBeTrue();
        (world.Get<RemoteAccess>().On, Saved(world).RemoteConnections ?? false).ShouldBe((false, false));

        world.Audit.Where(e => e.Contains("(changed", StringComparison.Ordinal)).ShouldBe(["-: Access to the relay requested (changed)", "-: Remote connections switched on (changed, no device may connect yet; signed in with GitHub as ada)",
            "-: LE1 paired, so it may connect (changed)", "-: Remote connections switched off (changed)"]);
    }

    [Fact]
    public async Task AnAssistantMayKeepOutButNotLetIn()
    {
        await using var world = await RemoteWorld.StartAsync();
        var device = await world.PairAsync("LE1");
        using var client = await device.ConnectAsync();
        const string Theirs = "who may connect remotely is the person's to allow";

        (await AsAsync(world, "helper", agent: true, Verbs.Setup, RemoteKeys.Block, "LE1")).ShouldBeNull();
        (await client.IsOverAsync()).ShouldBeTrue();
        (await AsAsync(world, "helper", agent: true, Verbs.Setup, RemoteKeys.Allow, "LE1")).ShouldNotBeNull().ShouldContain(Theirs);
        (await AsAsync(world, "helper", agent: true, Verbs.Setup, RemoteKeys.Access)).ShouldNotBeNull().ShouldContain(Theirs);
        (await device.RefusedAsync()).ShouldNotBeNull();

        (await AsAsync(world, "helper", agent: true, Verbs.Set, NodeSettings.RemoteConnectionsKey, "off")).ShouldBeNull();
        world.Get<RemoteAccess>().On.ShouldBeFalse();
        (await AsAsync(world, "helper", agent: true, Verbs.Set, NodeSettings.RemoteConnectionsKey, "on")).ShouldNotBeNull().ShouldContain(Theirs);

        // The log says who it was.
        world.Get<RemoteAudit>().Read().Entries.Where(e => e.Kind == RemoteAuditKinds.Change && e.By is not null).Select(e => (e.By, e.What)).ShouldBe([("helper", "Remote connections switched off"), ("helper", "LE1 switched off")]);
    }

    [Fact]
    public async Task ADeviceThatWasBlockedComesBackAtThePersonsWord()
    {
        await using var world = await RemoteWorld.StartAsync();
        var device = await world.PairAsync("LE1");
        (await world.AtNodeAsync(Verbs.Setup, RemoteKeys.Block, "LE1")).Ok.ShouldBeTrue();
        (await device.RefusedAsync()).ShouldNotBeNull();
        (await world.PageAsync()).Devices.ShouldHaveSingleItem().Allowed.ShouldBeFalse();

        (await world.AtNodeAsync(Verbs.Setup, RemoteKeys.Allow, "LE1")).Ok.ShouldBeTrue();

        (await device.RefusedAsync()).ShouldBeNull();
        (await world.AtNodeAsync(Verbs.Setup, RemoteKeys.Allow, "SE9")).Error.ShouldBe("no device called SE9 is paired with DU1");
    }

    [Fact]
    public async Task WithoutTheLogItIsNotSwitchedOnButItIsSwitchedOff()
    {
        await using var world = await RemoteWorld.StartAsync();
        world.Get<RelayPass>().Ask().ShouldBeNull();
        RelaySigner.Sign(world.Get<RelayPass>(), DateTimeOffset.UtcNow.AddDays(730));
        var file = Directory.EnumerateFiles(world.Get<RemoteAudit>().Folder).ShouldHaveSingleItem();

        await using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            (await world.AtNodeAsync(Verbs.Set, NodeSettings.RemoteConnectionsKey, "off")).Ok.ShouldBeTrue();
            world.Get<RemoteAccess>().On.ShouldBeFalse();
            (await world.AtNodeAsync(Verbs.Set, NodeSettings.RemoteConnectionsKey, "on")).Error.ShouldNotBeNull().ShouldEndWith("so remote connections stay off");
            world.Get<RemoteAccess>().On.ShouldBeFalse();
        }
        (Saved(world).RemoteConnections ?? false).ShouldBeFalse();
    }
}
