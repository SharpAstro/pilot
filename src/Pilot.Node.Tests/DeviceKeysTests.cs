using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using SharpAstro.AppShell;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>This machine's own key: made once, kept, and never replaced without a word, as every machine it was paired with knows it by this key alone.</summary>
public sealed class DeviceKeysTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "p2t", "dk-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose() => TestDirs.DeleteTree(_folder);

    /// <summary>A credential store that keeps, loses or refuses as the test says.</summary>
    private sealed class Store : ICredentialStore
    {
        public string? Kept { get; set; }

        public Exception? Refuses { get; init; }

        public bool Forgets { get; init; }

        public string? Get(string key) => Kept;

        public void Set(string key, string? value)
        {
            if (Refuses is { } refusal)
            {
                throw refusal;
            }
            Kept = Forgets ? null : value;
        }
    }

    private DeviceKeys Over(Store store) => new(_folder, store, "the test's store");

    private string Note => Path.Combine(_folder, "device-key.json");

    [Fact]
    public async Task AKeyIsMadeForTheFirstPairingAndIsTheSameFromThenOn()
    {
        var store = new Store();
        Over(store).Read().ShouldBeNull("a machine that was never paired has none");

        var made = await Over(store).ReadOrMakeAsync(Ct);

        Over(store).Read().ShouldNotBeNull().Public.ShouldBe(made.Public);
        (await Over(store).ReadOrMakeAsync(Ct)).Public.ShouldBe(made.Public);
        var note = File.ReadAllText(Note);
        note.ShouldContain(made.Public.ToString());
        note.ShouldNotContain(store.Kept.ShouldNotBeNull(), Case.Insensitive, "the note is not a second copy of the secret");
        File.Exists(Path.Combine(_folder, "device-key.lock")).ShouldBeFalse();
    }

    [Fact]
    public async Task TwoProgramsThatPairForTheFirstTimeAtOnceHaveOneKey()
    {
        var store = new Store();

        var keys = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Over(store).ReadOrMakeAsync(Ct), Ct)));

        keys.Select(k => k.Public).Distinct().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AKeyThatIsGoneIsNotReplacedByItselfAndThePersonIsToldWhatToDo()
    {
        var store = new Store();
        await Over(store).ReadOrMakeAsync(Ct);
        store.Kept = null;

        var gone = Should.Throw<DeviceKeyException>(() => Over(store).Read());
        await Should.ThrowAsync<DeviceKeyException>(() => Over(store).ReadOrMakeAsync(Ct));

        gone.Message.ShouldContain("not in the test's store any more");
        gone.Message.ShouldContain($"delete {Note}");
        store.Kept.ShouldBeNull();
        // The person did so: a new one is made.
        File.Delete(Note);
        (await Over(store).ReadOrMakeAsync(Ct)).ShouldNotBeNull();
    }

    /// <summary>What a command to a paired node then says: that the key is gone, and not that no node answers, which has the person start a node that runs. Nothing is connected to.</summary>
    [Fact]
    public async Task ACommandToAPairedNodeSaysThatTheKeyIsGoneAndNotThatNoNodeAnswers()
    {
        var store = new Store();
        await Over(store).ReadOrMakeAsync(Ct);
        store.Kept = null;
        using var node = LanDeviceKey.Create();
        var held = PairedNode.Held(node.Public, DateTimeOffset.UnixEpoch);

        using var gone = NodeClient.Remote("127.0.0.1:9", held, "SE1", Over(store));
        SealedRefusedException.In(await Should.ThrowAsync<HttpRequestException>(() => gone.GetNodeAsync(Ct))).ShouldNotBeNull().Message.ShouldContain("not in the test's store any more");
        // The event stream wraps it once more, and is how a window hears of it.
        SealedRefusedException.In(await Should.ThrowAsync<System.Net.WebSockets.WebSocketException>(() => gone.OpenEventsAsync(null, null, Ct))).ShouldNotBeNull().Message.ShouldContain("not in the test's store any more");

        File.Delete(Note);
        using var never = NodeClient.Remote("127.0.0.1:9", held, "SE1", Over(store));
        SealedRefusedException.In(await Should.ThrowAsync<HttpRequestException>(() => never.GetNodeAsync(Ct))).ShouldNotBeNull().Message.ShouldStartWith("This machine has no key, so SE1 would not know it");
    }

    [Fact]
    public async Task WhatIsNoKeyIsNotReplacedByItselfEither()
    {
        var store = new Store { Kept = "not a key" };

        (await Should.ThrowAsync<DeviceKeyException>(() => Over(store).ReadOrMakeAsync(Ct))).Message.ShouldContain("none that this pilot can read");

        store.Kept.ShouldBe("not a key");
    }

    [Fact]
    public async Task AKeyThatCannotBeKeptIsNoKey()
    {
        (await Should.ThrowAsync<DeviceKeyException>(() => Over(new Store { Forgets = true }).ReadOrMakeAsync(Ct))).Message.ShouldContain("did not keep");
        (await Should.ThrowAsync<DeviceKeyException>(() => Over(new Store { Refuses = new UnauthorizedAccessException("no") }).ReadOrMakeAsync(Ct))).Message.ShouldContain("cannot be kept");

        File.Exists(Note).ShouldBeFalse();
    }

    [Fact]
    public async Task AFolderOfItsOwnHasAKeyOfItsOwnInAFileThere()
    {
        var keys = DeviceKeys.For(_folder);

        var made = await keys.ReadOrMakeAsync(Ct);

        DeviceKeys.Beside(Path.Combine(_folder, "client-grants.json")).ShouldBeSameAs(keys);
        LanDeviceKey.TryImport(File.ReadAllText(Path.Combine(_folder, "device-key.cred")).Trim(), out var kept).ShouldBeTrue();
        kept.ShouldNotBeNull().Public.ShouldBe(made.Public);
    }

    [Fact]
    public void ATestNeverTouchesThisUsersOwnKey() =>
        Should.Throw<Exception>(() => DeviceKeys.For(NodeSocket.DefaultDataFolder)).ShouldNotBeOfType<DeviceKeyException>();

    [Fact]
    public void WhatIsHeldForAPairedNodeSaysWhoItIsAndIsNeverTakenForAToken()
    {
        using var key = LanDeviceKey.Create();
        var held = PairedNode.Held(key.Public, DateTimeOffset.FromUnixTimeSeconds(1798016400));

        PairedNode.Is(held).ShouldBeTrue();
        PairedNode.TryRead(held, out var peer).ShouldBeTrue();
        peer.ShouldBe(key.Public);
        held.ShouldStartWith("paired.1798016400.p384.");
        // One that a newer pilot wrote is still a paired node's: not a token to send in the clear.
        PairedNode.Is("paired.1798016400.p999.abc").ShouldBeTrue();
        PairedNode.TryRead("paired.1798016400.p999.abc", out _).ShouldBeFalse();
        foreach (var token in new[] { null, "", "abc", "pairedabc" })
        {
            PairedNode.Is(token).ShouldBeFalse();
            PairedNode.TryRead(token, out _).ShouldBeFalse();
        }
    }

    [Fact]
    public void AnAddressThatAnotherMachineHasNowIsForgottenForTheOneBefore()
    {
        var held = new HeldGrants(Path.Combine(_folder, "client-grants.json"));
        held.SaveNamed("DE1", "127.0.0.1:50123", "de1-token");

        held.SavePaired("SE1", "127.0.0.1:50123", "paired.1.p384.x").ShouldBeNull("what DE1 had is not SE1's");

        held.At("127.0.0.1:50123").ShouldNotBeNull().Name.ShouldBe("SE1");
        held.ByName("DE1").ShouldBe(new HeldGrant("DE1", "", "de1-token") { Forwarded = true });
        held.SavePaired("DE1", "192.168.0.71:47731", "paired.2.p384.y").ShouldBe("de1-token");
        held.SavePaired("DE1", "192.168.0.71:47731", "paired.3.p384.y").ShouldBeNull("it was paired: there is no token to end");
    }
}
