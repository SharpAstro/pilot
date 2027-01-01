using System.Net.WebSockets;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Remote;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>The audit log leaves nothing out: every try to connect has a line and every connection its end, however either came to it, and so has everything that changes who may connect.</summary>
public sealed partial class RemoteAuditOfConnectionsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [GeneratedRegex(@"(\d+) more tr(?:y was|ies were) only counted")]
    private static partial Regex OnlyCounted { get; }

    /// <summary>How many tries the log says were only counted, in however many lines.</summary>
    private static int CountedIn(RemoteWorld world) => world.Audit.Sum(l => OnlyCounted.Match(l) is { Success: true } count ? int.Parse(count.Groups[1].Value) : 0);

    // The time passes where a test says so, and nowhere else: how long a connection lasted is in its line.
    private static RemoteTime Still() => new(DateTimeOffset.UtcNow);

    /// <summary>The next pilot, on what this one has on the disk at this moment: it ends without a word now, as in a crash or a power cut.</summary>
    private sealed class NextPilot : IDisposable
    {
        public NextPilot(RemoteWorld world)
        {
            var (before, folder) = (world.Node.Options.DataFolder, Path.Combine(world.Node.Options.DataFolder, "next"));
            var log = Directory.CreateDirectory(Path.Combine(folder, "audit")).FullName;
            foreach (var file in Directory.EnumerateFiles(world.Get<RemoteAudit>().Folder))
            {
                File.Copy(file, Path.Combine(log, Path.GetFileName(file)));
            }
            File.Copy(Path.Combine(before, "remote-devices.json"), Path.Combine(folder, "remote-devices.json"));
            (Log, Devices) = (new RemoteAudit(folder, world.Time), new RemoteDevices(folder));
            Access = new RemoteAccess(world.Node.Options, world.Node.State, world.Get<NodeLan>(), world.Get<GitHubSignIn>(), Log, Devices, world.Get<LoginCheck>(), new RemoteListener(), world.Time);
        }

        public RemoteAccess Access { get; }

        public RemoteAudit Log { get; }

        public RemoteDevices Devices { get; }

        public void Dispose() => Access.Dispose();
    }

    // The last moment of a month: the log has a file for each.
    private static RemoteTime MonthsEnd() => new(new DateTimeOffset(2026, 12, 31, 23, 59, 0, TimeSpan.Zero));

    /// <summary>What keeps the log from being written once it is <see cref="MonthsEnd"/>, and lets it be read: the file of the next month cannot be made.</summary>
    private static DirectoryInfo InTheWayOf(RemoteAudit log, RemoteTime time)
    {
        var inTheWay = Directory.CreateDirectory(Path.Combine(log.Folder, "remote-2027-01.jsonl"));
        time.Pass(TimeSpan.FromMinutes(2));
        return inTheWay;
    }

    /// <summary>Somebody who is gone before it says who it is.</summary>
    private static async Task NobodyAsync(RemoteAccess access)
    {
        var (device, node) = RemoteWay.Make();
        device.Dispose();
        await access.ServeAsync(node, Ct);
    }

    [Theory]
    [InlineData(false, nameof(IOException), "the connection broke off")]
    [InlineData(false, nameof(WebSocketException), "the connection broke off")]
    [InlineData(true, nameof(WebSocketException), "the connection broke off")]
    [InlineData(true, nameof(InvalidOperationException), "an error here ended it")]
    public async Task ATryThatBreaksOffHasItsLine(bool isKnown, string error, string what)
    {
        await using var world = await RemoteWorld.StartAsync();
        var laptop = await world.PairAsync("LE1");
        var (device, node) = RemoteWay.Make();
        var serving = world.Get<RemoteAccess>().ServeAsync(node, Ct);
        if (isKnown)
        {
            await laptop.ProveAsync(device);
        }

        device.Break(error switch { nameof(IOException) => new IOException("gone"), nameof(WebSocketException) => new WebSocketException("gone"), _ => new InvalidOperationException("a mistake") });

        // A mistake of pilot's own is the node's log to say, with where it was made.
        await (error == nameof(InvalidOperationException) ? Should.ThrowAsync<InvalidOperationException>(serving) : serving);
        world.Audit[^1].ShouldBe(isKnown ? $"LE1: Tried to connect (failed, {what} before it was let in)" : $"-: Tried to connect (failed, {what} before it said who it is)");
        world.Audit.Count(l => l.Contains("Tried to connect", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Theory]
    [InlineData(true, "it took too long and was cut off")]
    [InlineData(false, "pilot stopped")]
    public async Task WhoeverSaysNothingHasALineOnceThatIsOver(bool waits, string what)
    {
        await using var world = await RemoteWorld.StartAsync();
        var access = world.Get<RemoteAccess>();
        access.StartLimit = waits ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromHours(1);
        using var stops = new CancellationTokenSource();
        var serving = access.ServeAsync(RemoteWay.Make().Node, stops.Token);
        if (!waits)
        {
            await stops.CancelAsync();
        }

        await serving;

        world.Audit[^1].ShouldBe($"-: Tried to connect (failed, {what} before it said who it is)");
    }

    [Fact]
    public async Task ADeviceThatIsGoneAsItIsLetInHasTheEndOfItsConnectionToo()
    {
        await using var world = await RemoteWorld.StartAsync(time: Still());
        var laptop = await world.PairAsync("LE1");
        var (device, node) = RemoteWay.Make();
        var serving = world.Get<RemoteAccess>().ServeAsync(node, Ct);
        var connection = await laptop.ProveAsync(device);
        node.WriteFails = new IOException("gone");

        await Should.ThrowAsync<IOException>(laptop.GreetAsync(connection));
        await serving;

        world.Audit[^2..].ShouldBe(["LE1: Connected (allowed)", "LE1: Disconnected (allowed, after 0 s, 0 requests; the connection broke off before it was let in)"]);
        (await world.PageAsync()).Devices.ShouldHaveSingleItem().ConnectedSince.ShouldBeNull();
    }

    [Fact]
    public async Task ADeviceThatIsGoneBeforeItHearsThatItIsRefusedHasThatOneLine()
    {
        await using var world = await RemoteWorld.StartAsync();
        var stranger = await world.StrangerAsync();
        var (device, node) = RemoteWay.Make();
        var serving = world.Get<RemoteAccess>().ServeAsync(node, Ct);
        var connection = await stranger.ProveAsync(device);
        node.WriteFails = new IOException("gone");

        await Should.ThrowAsync<IOException>(stranger.GreetAsync(connection));
        await serving;

        world.Audit.Where(l => l.Contains("Tried to connect", StringComparison.Ordinal)).ShouldBe(["?: Tried to connect (refused, it is not paired with DU1: pair the two in person first)"]);
    }

    [Theory]
    [InlineData(false, "the connection broke off")]
    [InlineData(true, "what arrived was not what the device had sent, so it was cut off")]
    public async Task TheEndSaysWhatBrokeIt(bool isAltered, string why)
    {
        await using var world = await RemoteWorld.StartAsync(time: Still());
        var laptop = await world.PairAsync("LE1");
        var (device, node) = RemoteWay.Make();
        var serving = world.Get<RemoteAccess>().ServeAsync(node, Ct);
        var (connection, answer) = await laptop.GreetAsync(await laptop.ProveAsync(device));
        using var client = new RemoteTestClient(connection, answer);
        (await client.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);

        if (isAltered)
        {
            // Somebody on the way adds a message of their own: a length, and as many bytes that no key has sealed.
            await device.WriteAsync((byte[])[0, 0, 0, 40, .. new byte[40]], Ct);
        }
        else
        {
            device.Break(new WebSocketException("gone"));
        }
        await serving;

        world.Audit[^1].ShouldBe($"LE1: Disconnected (allowed, after 0 s, 1 request; {why})");
    }

    [Fact]
    public async Task ADeviceThatGoesWhilePilotTellsItSomethingHasOnlyLeft()
    {
        await using var world = await RemoteWorld.StartAsync(time: Still());
        var laptop = await world.PairAsync("LE1");
        using (var client = await laptop.ConnectAsync())
        {
            using var view = await client.WatchAsync();
            await RemoteTestClient.NextAsync(view);
        }
        await RemoteWorld.UntilAsync(() =>
        {
            world.Node.State.RaiseCard(CardBin.Handled, "told", Verbs.NodeTarget, "Something happened");
            return world.Audit[^1].StartsWith("LE1: Disconnected", StringComparison.Ordinal);
        }, () => string.Join('\n', world.Audit));

        world.Audit[^1].ShouldBe("LE1: Disconnected (allowed, after 0 s, 1 request)");
    }

    [Fact]
    public async Task ADeviceOfWhichNothingCanBeKeptIsCutOffAndItsEndSaysWhy()
    {
        await using var world = await RemoteWorld.StartAsync(time: Still());
        var laptop = await world.PairAsync("LE1");
        // Where the list of devices is written first.
        Directory.CreateDirectory(Path.Combine(world.Node.Options.DataFolder, "remote-devices.json.tmp"));
        var (device, node) = RemoteWay.Make();

        var serving = world.Get<RemoteAccess>().ServeAsync(node, Ct);
        (await laptop.GreetAsync(await laptop.ProveAsync(device))).Answer.Refused.ShouldBeNull();
        await serving;

        world.Audit[^1].ShouldStartWith("LE1: Disconnected (allowed, after 0 s, 0 requests; ");
        world.Audit[^1].ShouldContain("remote-devices.json could not be written");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachConnectionThatWasOpenWhenPilotEndedWithoutAWordHasItsEndAtTheNextStart(bool isDiskFull)
    {
        var time = MonthsEnd();
        await using var world = await RemoteWorld.StartAsync(time: time);
        var laptop = await world.PairAsync("LE1");
        (await laptop.RefusedAsync()).ShouldBeNull();
        await world.AuditSaysAsync("Disconnected");
        // A window opens a few at once. What is kept of the device is on the disk before the first request of each is answered.
        using var one = await laptop.ConnectAsync();
        (await one.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);
        using var two = await laptop.ConnectAsync();
        (await two.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);
        using var next = new NextPilot(world);
        var last = next.Log.Read(most: 1).Entries[0].At;
        var open = next.Log.WithoutEnd.Select(e => e.No).ToArray();
        open.Length.ShouldBe(2);
        var inTheWay = isDiskFull ? InTheWayOf(next.Log, time) : null;

        await next.Access.SayStartedAsync(Ct);

        if (inTheWay is not null)
        {
            next.Log.WithoutEnd.Length.ShouldBe(2);
            inTheWay.Delete();
            next.Access.IsOpen.ShouldBeTrue();
        }
        var ends = next.Log.Read(search: "Disconnected", most: 2).Entries;
        ends.Select(e => (e.Device, e.Why)).ShouldBe([("LE1", "its end could not be written at the time"), ("LE1", "its end could not be written at the time")]);
        ends.Select(e => e.Of).ShouldBe(open.Reverse().Select(no => (long?)no));
        // It was there until then at least, and the page has no better time either.
        next.Devices.Of(laptop.Key).Ended.ShouldBe(last);
        // Nothing is left for the start after that.
        await next.Access.SayStartedAsync(Ct);
        next.Log.Read(most: 1).Entries[0].ShouldSatisfyAllConditions(
            e => e.What.ShouldBe("pilot started, with remote connections on"), e => e.Doer.ShouldBe(RemoteAuditDoers.Pilot), e => e.No.ShouldBe(ends[0].No + (isDiskFull ? 1 : 2)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TriesThatAreOnlyCountedAreToldOfWithoutAnotherOne(bool asTimePasses)
    {
        // The time stands still, so no more lines are let in than those at once.
        await using var world = await RemoteWorld.StartAsync(time: Still());
        var access = world.Get<RemoteAccess>();
        access.TellRestAfter = asTimePasses ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromHours(1);
        const int Lines = 30;

        for (var i = 0; i < Lines + 5; i++)
        {
            await NobodyAsync(access);
        }
        if (!asTimePasses)
        {
            CountedIn(world).ShouldBe(0);
            await world.Node.App.StopAsync(Ct);
        }

        await RemoteWorld.UntilAsync(() => CountedIn(world) == 5, () => string.Join('\n', world.Audit[Lines..]));
        world.Audit.Count(l => l.Contains("did not say who it is", StringComparison.Ordinal)).ShouldBe(Lines);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEndThatCouldNotBeWrittenIsWrittenOnceItCanBe(bool atTheNextStart)
    {
        var time = MonthsEnd();
        await using var world = await RemoteWorld.StartAsync(time: time);
        var laptop = await world.PairAsync("LE1");
        var access = world.Get<RemoteAccess>();
        var (device, node) = RemoteWay.Make();
        var serving = access.ServeAsync(node, Ct);
        (await laptop.GreetAsync(await laptop.ProveAsync(device))).Answer.Refused.ShouldBeNull();
        var lines = world.Audit.Length;
        var inTheWay = InTheWayOf(world.Get<RemoteAudit>(), time);

        device.Dispose();
        await serving;
        await world.PairAsync("SE1");
        world.Audit.Length.ShouldBe(lines);
        // Nothing is in the way of the next pilot, and this one still cannot write.
        using var next = atTheNextStart ? new NextPilot(world) : null;
        inTheWay.Delete();
        time.Pass(TimeSpan.FromSeconds(31));
        await (next?.Access.SayStartedAsync(Ct) ?? world.PageAsync());

        (next?.Log ?? world.Get<RemoteAudit>()).Read(most: 2).Entries.Reverse().Select(e => (e.What, e.Why)).ShouldBe(atTheNextStart
            ? [("Disconnected", "its end could not be written at the time"), ("pilot started, with remote connections on", "LE1, SE1 may connect; signed in with GitHub as ada")]
            : [("The audit log can be written again", "every remote connection was ended when it could not be; LE1, SE1 may connect; signed in with GitHub as ada"), ("Disconnected", "after 2 min, 0 requests")]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEndThatWaitsIsWrittenWithRemoteConnectionsOffToo(bool asTimePasses)
    {
        var time = MonthsEnd();
        await using var world = await RemoteWorld.StartAsync(time: time);
        var laptop = await world.PairAsync("LE1");
        var (access, log) = (world.Get<RemoteAccess>(), world.Get<RemoteAudit>());
        access.TellRestAfter = asTimePasses ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromHours(1);
        var (device, node) = RemoteWay.Make();
        var serving = access.ServeAsync(node, Ct);
        (await laptop.GreetAsync(await laptop.ProveAsync(device))).Answer.Refused.ShouldBeNull();
        var inTheWay = InTheWayOf(log, time);
        device.Dispose();
        await serving;

        // From here on nobody looks at the log, and no other line comes.
        (await access.SwitchAsync(on: false, by: null, Ct)).ShouldBeNull();
        log.WithoutEnd.Length.ShouldBe(1);
        inTheWay.Delete();
        if (!asTimePasses)
        {
            await world.Node.App.StopAsync(Ct);
        }

        await RemoteWorld.UntilAsync(() => log.WithoutEnd.Length == 0, () => string.Join('\n', world.Audit));
        world.Audit[^1].ShouldBe("LE1: Disconnected (allowed, after 2 min, 0 requests)");
    }

    [Theory]
    [InlineData(RemoteKeys.Allow, "PX9")]
    [InlineData(RemoteKeys.Block, "PX9")]
    [InlineData(RemoteKeys.Access)]
    public async Task WhicheverLineCannotBeWrittenNobodyStaysConnected(params string[] step)
    {
        var time = MonthsEnd();
        await using var world = await RemoteWorld.StartAsync(time: time);
        var laptop = await world.PairAsync("LE1");
        await world.PairAsync("PX9");
        // Once it was answered it is among those that are open. From then on it asks for nothing, so nothing of its own fails.
        using var client = await laptop.ConnectAsync();
        (await client.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);
        var inTheWay = InTheWayOf(world.Get<RemoteAudit>(), time);

        (await world.AtNodeAsync(Verbs.Setup, step)).Error.ShouldNotBeNull().ShouldStartWith("The audit log cannot be written: ");

        (await client.IsOverAsync()).ShouldBeTrue();
        await RemoteWorld.UntilAsync(() => world.Get<RemoteDevices>().Of(laptop.Key).Ended is not null, () => "it is still connected");
        inTheWay.Delete();
        time.Pass(TimeSpan.FromSeconds(31));
        await world.PageAsync();
        world.Get<RemoteAudit>().Read(most: 2).Entries.Reverse().Select(e => (e.What, e.Why, e.Doer)).ShouldBe(
        [
            ("The audit log can be written again", $"every remote connection was ended when it could not be; {(step[0] == RemoteKeys.Block ? "LE1" : "LE1, PX9")} may connect; signed in with GitHub as ada", RemoteAuditDoers.Pilot),
            ("Disconnected", "after 2 min, 1 request; the audit log cannot be written", null),
        ]);
    }

    [Fact]
    public async Task ASwitchThatCouldNotBeWrittenShowsAsAGap()
    {
        var time = MonthsEnd();
        await using var world = await RemoteWorld.StartAsync(time: time);
        var access = world.Get<RemoteAccess>();
        var lines = world.Audit.Length;
        var inTheWay = InTheWayOf(world.Get<RemoteAudit>(), time);

        // Off holds all the same, and on does not.
        (await access.SwitchAsync(on: false, by: null, Ct)).ShouldBeNull();
        access.On.ShouldBeFalse();
        (await access.SwitchAsync(on: true, by: null, Ct)).ShouldNotBeNull().ShouldStartWith("The audit log cannot be written: ");
        access.On.ShouldBeFalse();
        inTheWay.Delete();
        (await access.SwitchAsync(on: true, by: null, Ct)).ShouldBeNull();
        await world.AuditSaysAsync("can be written again");

        world.Audit[lines..].ShouldBe(
        [
            "-: Remote connections switched on (changed, no device may connect yet; signed in with GitHub as ada)",
            "-: The audit log can be written again (changed, every remote connection was ended when it could not be; no device may connect yet; signed in with GitHub as ada)",
        ]);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 3)]
    public async Task TriesThatCameWhileTheLogCouldNotBeWrittenAreToldOfByThemselves(bool isPaired, int tries)
    {
        var time = MonthsEnd();
        await using var world = await RemoteWorld.StartAsync(time: time);
        var laptop = await world.PairAsync("LE1");
        var access = world.Get<RemoteAccess>();
        access.TellRestAfter = TimeSpan.FromMilliseconds(50);
        var lines = world.Audit.Length;
        var inTheWay = InTheWayOf(world.Get<RemoteAudit>(), time);

        for (var i = 0; i < tries; i++)
        {
            if (isPaired)
            {
                // It would be let in, and that cannot be written.
                (await laptop.RefusedAsync()).ShouldBe("the audit log of DU1 cannot be written, so there are no remote connections");
            }
            else
            {
                await NobodyAsync(access);
            }
        }
        world.Audit.Length.ShouldBe(lines);
        inTheWay.Delete();

        await RemoteWorld.UntilAsync(() => CountedIn(world) == tries, () => string.Join('\n', world.Audit[lines..]));
        world.Audit.ShouldNotContain(l => l.Contains("did not say who it is", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ATryHasTheCountOfThoseThatCouldNotBeWritten()
    {
        var time = MonthsEnd();
        await using var world = await RemoteWorld.StartAsync(time: time);
        var access = world.Get<RemoteAccess>();
        var inTheWay = InTheWayOf(world.Get<RemoteAudit>(), time);
        await NobodyAsync(access);
        await NobodyAsync(access);
        inTheWay.Delete();

        await NobodyAsync(access);

        // Beside it there may be a line already that the log can be written again: whoever waits at the relay looks too.
        world.Audit.ShouldContain("-: Tried to connect (refused, it asked for another computer, or did not say who it is; 2 more tries were only counted since the line before)");
    }

    [Fact]
    public async Task WhoMayConnectIsInTheLogAtEveryPoint()
    {
        await using var world = await RemoteWorld.StartAsync(on: false);
        var phone = await world.PairAsync("PX9");
        await world.PairAsync("LE1");
        (await world.AtNodeAsync(Verbs.Setup, RemoteKeys.Block, "PX9")).Error.ShouldBeNull();
        var access = world.Get<RemoteAccess>();
        // While they are off nobody may, whoever is paired.
        world.Audit.ShouldBe(["-: PX9 switched off (changed)"]);

        (await access.SwitchAsync(on: true, by: null, Ct)).ShouldBeNull();
        await world.PairAsync("SE1");
        await world.UnpairAsync("PX9");
        await world.PairAsync("PX9", phone);
        await world.UnpairAsync("LE1");
        (await access.SwitchAsync(on: false, by: null, Ct)).ShouldBeNull();
        await world.UnpairAsync("SE1");
        access.AskInClaude(on: true, by: null).ShouldBeNull();
        (await access.SwitchAsync(on: true, by: null, Ct)).ShouldBeNull();
        // A start that comes to its line only now has nothing to add: they were off as pilot started.
        await access.SayStartedAsync(Ct);

        world.Audit[1..].ShouldBe(
        [
            "-: Remote connections switched on (changed, LE1 may connect; signed in with GitHub as ada)",
            "-: SE1 paired, so it may connect (changed)",
            "-: PX9 unpaired (changed)",
            "-: PX9 paired; it stays switched off (changed)",
            "-: LE1 unpaired (changed)",
            "-: Remote connections switched off (changed)",
            "-: Approval in the Claude app switched on (changed)",
            "-: Remote connections switched on (changed, no device may connect yet; signed in with GitHub as ada; approval in the Claude app is on)",
        ]);
        world.Get<RemoteAudit>().Read(search: "SE1 paired").Entries.ShouldHaveSingleItem().ShouldSatisfyAllConditions(e => e.By.ShouldBeNull(), e => e.Key.ShouldNotBeNull());
    }

    [Fact]
    public async Task WhoseLoginCountsIsInTheLogAtEveryPointToo()
    {
        var clock = new TimerTime(DateTimeOffset.UtcNow);
        await using var world = await RemoteWorld.StartAsync(on: false, signInTime: clock);
        var access = world.Get<RemoteAccess>();
        // The relay asks for the login as soon as they are allowed, and learns that it is over.
        world.Servers.GoogleRefuses = "USER_DISABLED";
        (await access.SwitchAsync(on: true, by: null, Ct)).ShouldBeNull();
        await world.AuditSaysAsync("Signed out");

        (world.Servers.GoogleRefuses, world.Servers.Person) = (null, "yes");
        foreach (var (signsIn, signsOut) in new (string?, string?)[] { ("helper", null), (null, "helper") })
        {
            await SignAsync(SignInKeys.Check, signsIn);
            await clock.WhenWaiting(1).WaitAsync(Ct);
            clock.Advance(TimeSpan.FromSeconds(5));
            await RemoteWorld.UntilAsync(() => world.Audit[^1].Contains("Signed in", StringComparison.Ordinal), () => string.Join('\n', world.Audit));
            await SignAsync(SignInKeys.End, signsOut);
        }
        (await access.SwitchAsync(on: false, by: null, Ct)).ShouldBeNull();
        (await access.SwitchAsync(on: true, by: null, Ct)).ShouldBeNull();

        world.Get<RemoteAudit>().Read(only: RemoteAuditKinds.Change).Entries.Reverse().Select(e => (e.What, e.Why, e.By, e.Doer)).ShouldBe(
        [
            ("Remote connections switched on", "no device may connect yet; signed in with GitHub as ada", null, null),
            ("Signed out of GitHub (ada)", "Google ended the login: USER_DISABLED", null, RemoteAuditDoers.Pilot),
            ("Signed in with GitHub as ada", null, "helper", null),
            ("Signed out of GitHub (ada)", null, null, null),
            ("Signed in with GitHub as ada", null, null, null),
            ("Signed out of GitHub (ada)", null, "helper", null),
            ("Remote connections switched off", null, null, null),
            ("Remote connections switched on", "no device may connect yet; not signed in with GitHub, so nobody gets in", null, null),
        ]);

        async Task SignAsync(string what, string? session) =>
            (await world.Node.Client.SendAsync(new CommandRequest { Verb = Verbs.Setup, Target = Verbs.NodeTarget, Args = [what], Who = session ?? "gui", Agent = session is not null }, Ct))
                .Response.ShouldNotBeNull().Error.ShouldBeNull();
    }

    [Fact]
    public async Task AStartThatCannotReadWhoIsPairedSaysThatAndWhoseLoginCounts()
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2t", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(folder, "data"));
        await File.WriteAllTextAsync(Path.Combine(folder, "data", "grants.json"), "half a fi", Ct);

        await using var world = await RemoteWorld.StartAsync(folder: folder);

        var line = world.Audit.ShouldHaveSingleItem();
        line.ShouldStartWith("-: pilot started, with remote connections on (changed, which machines are paired with DU1 cannot be read (");
        line.ShouldEndWith("; signed in with GitHub as ada)");
    }

    [Fact]
    public async Task ASignInWhileTheyAreOffHasNoLineAsNobodyGetsInThen()
    {
        await using var world = await RemoteWorld.StartAsync(on: false);

        (await world.AtNodeAsync(Verbs.Setup, SignInKeys.End)).Error.ShouldBeNull();

        world.Get<GitHubSignIn>().AccountName.ShouldBeNull();
        world.Audit.ShouldBeEmpty();
    }
}
