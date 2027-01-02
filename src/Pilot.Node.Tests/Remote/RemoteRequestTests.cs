using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>What a device may look at over a remote connection, and what it is not told: a short list, with every request in the audit log.</summary>
public sealed class RemoteRequestTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Category", "Invariant")]
    public async Task OnlyTheseRoutesAreOpenRemotely()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var routes = node.App.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToArray();
        routes.Length.ShouldBeGreaterThan(30);

        var open = routes.Where(r => RemoteGate.AccessOf(r) != global::Node.Lib.Hosting.NodeRouteAccess.ThisMachineOnly).Select(r => r.RoutePattern.RawText).Order(StringComparer.Ordinal);

        // Whoever adds one here has decided that a stolen device may ask for it.
        open.ShouldBe([NodeWire.ChatRoute, NodeWire.CommandsRoute, NodeWire.DecisionsRoute, NodeWire.EventsRoute, NodeWire.JobPattern, NodeWire.JobLogPattern, NodeWire.NodeRoute, NodeWire.SessionsRoute]);
        // None of those is this machine's alone, and none that is not open says what it is called.
        routes.Where(r => RemoteGate.WhatOf(r) is not null).Select(r => r.RoutePattern.RawText).Order(StringComparer.Ordinal).ShouldBe(open);
    }

    [Theory]
    [InlineData(NodeWire.SettingsRoute)]
    [InlineData(NodeWire.SettingsChecksRoute)]
    [InlineData(NodeWire.ReposRoute)]
    [InlineData(NodeWire.RemoteRoute)]
    [InlineData(NodeWire.RemoteAuditRoute)]
    [InlineData(NodeWire.SpendRoute)]
    [InlineData(NodeWire.SessionsRoute + "/s1/transcript")]
    [InlineData("/api/v1/there-is-no-such-route")]
    [InlineData("/")]
    public async Task WhatIsNotOpenIsRefusedAndNoted(string route)
    {
        await using var world = await RemoteWorld.StartAsync();
        using var client = await (await world.PairAsync("LE1")).ConnectAsync();

        var (status, body) = await client.SeeAsync(route);

        status.ShouldBe(403);
        body.ShouldContain("this is not possible remotely");
        world.Audit[^1].ShouldBe($"LE1: GET {route} (refused, this is not possible remotely)");
        // The connection goes on.
        (await client.SeeAsync(NodeWire.SessionsRoute)).Status.ShouldBe(200);
    }

    [Theory]
    [InlineData("/API/V1/Settings")]
    [InlineData("/api/v1/settings/")]
    [InlineData("/api/v1/sessions/../settings")]
    [InlineData("/api/v1/%73ettings")]
    [InlineData("//api/v1/settings")]
    public async Task ItIsRefusedHoweverItIsWritten(string route)
    {
        await using var world = await RemoteWorld.StartAsync();
        using var client = await (await world.PairAsync()).ConnectAsync();

        (await client.SeeAsync(route)).Status.ShouldBe(403);
    }

    [Fact]
    public async Task APageThatIsOpenHasOneLineAndAnotherEveryTenMinutes()
    {
        var time = new RemoteTime(DateTimeOffset.UtcNow);
        await using var world = await RemoteWorld.StartAsync(time: time);
        var device = await world.PairAsync("LE1");
        using (var page = await device.ConnectAsync())
        {
            // The chat asks for what came after, every two seconds.
            for (var i = 0; i <= 300; i++)
            {
                (await page.SeeAsync($"{NodeWire.ChatRoute}?after={i}")).Status.ShouldBe(200);
                time.Pass(TimeSpan.FromSeconds(2));
            }
            // What else is read has a line too.
            (await page.SeeAsync(NodeWire.SessionsRoute)).Status.ShouldBe(200);
        }
        // How much was asked for is in the line of the end.
        await world.AuditSaysAsync("302 requests");

        // The same over another connection has its own.
        using var next = await device.ConnectAsync();
        (await next.SeeAsync(NodeWire.ChatRoute)).Status.ShouldBe(200);

        string[] Reads() => [.. world.Audit.Where(line => !line.Contains("onnected", StringComparison.Ordinal) && !line.StartsWith('-'))];
        const string Chat = "LE1: Read the chat with the watchtower (allowed)";
        Reads().ShouldBe([Chat, Chat, "LE1: Viewed the sessions (allowed)", Chat]);
    }

    [Fact]
    public async Task AReadThatAsksForSomethingElseHasALineOfItsOwn()
    {
        await using var world = await RemoteWorld.StartAsync();
        using var client = await (await world.PairAsync("LE1")).ConnectAsync();

        foreach (var asked in new[] { "", "?flight=PIL1", "?flight=PIL2", "?kind=merge", "?flight=PIL1" })
        {
            (await client.SeeAsync(NodeWire.DecisionsRoute + asked)).Status.ShouldBe(200);
        }

        // The last one was read before, so its line stands for it.
        world.Audit.Count(line => line.StartsWith("LE1:", StringComparison.Ordinal) && !line.Contains("onnected", StringComparison.Ordinal)).ShouldBe(4, string.Join('\n', world.Audit));
    }

    [Fact]
    public async Task WhatIsReadInVainHasALineEachTime()
    {
        await using var world = await RemoteWorld.StartAsync();
        using var client = await (await world.PairAsync("LE1")).ConnectAsync();

        for (var i = 0; i < 3; i++)
        {
            (await client.SeeAsync(NodeWire.JobsRoute + "/none")).Status.ShouldBe(404);
        }

        world.Audit.Count(line => line.StartsWith("LE1: Viewed a job of its own (refused, answered with 404", StringComparison.Ordinal)).ShouldBe(3, string.Join('\n', world.Audit));
    }

    [Fact]
    public async Task TheNodeSaysWhichItIsAndNothingOfThisMachine()
    {
        await using var world = await RemoteWorld.StartAsync();
        using var client = await (await world.PairAsync()).ConnectAsync();

        var (_, body) = await client.SeeAsync(NodeWire.NodeRoute);

        var node = JsonSerializer.Deserialize(body, PilotJsonContext.Default.ResponseEnvelopeNodeInfo).ShouldNotBeNull().Response.ShouldNotBeNull();
        node.ShouldSatisfyAllConditions(n => n.MachinePrefix.ShouldBe("DU1"), n => n.WireVersion.ShouldBe(NodeWire.Version), n => n.Stream.ShouldNotBeEmpty(), n => n.Version.ShouldNotBeEmpty());
        // Nobody pairs with it this way.
        node.ShouldSatisfyAllConditions(n => (n.CanPair ?? false).ShouldBeFalse(), n => n.LanPort.ShouldBeNull());
        body.ShouldNotContain(JsonEncodedText.Encode(world.Node.Options.DataFolder).ToString());
        node.ShouldSatisfyAllConditions(n => n.DataFolder.ShouldBeEmpty(), n => n.SocketPath.ShouldBeEmpty(), n => n.ProcessId.ShouldBe(0), n => n.Account.ShouldBeNull());
    }

    [Fact]
    public async Task TheLiveViewHasWhatIsInPlayAndNoJobsNorRepos()
    {
        await using var world = await RemoteWorld.StartAsync();
        world.Node.State.RaiseCard(CardBin.ForYou, "a-kind", Verbs.NodeTarget, "Which name for the release?");
        await NoteAsync(world);
        using var client = await (await world.PairAsync("LE1")).ConnectAsync();
        // Whatever it asks for, it gets what is in play.
        using var view = await client.WatchAsync("?scope=all");

        var first = await RemoteTestClient.NextAsync(view);
        first.ShouldNotContain("secret");
        using var snapshot = JsonDocument.Parse(first);
        var root = snapshot.RootElement;
        root.GetProperty("kind").GetString().ShouldBe("snapshot");
        root.GetProperty("cards").EnumerateArray().Select(c => c.GetProperty("title").GetString()).ShouldContain("Which name for the release?");
        foreach (var kept in new[] { "jobs", "notes", "ideas", "issues", "milestones", "summaries" })
        {
            (root.TryGetProperty(kept, out var rows) && rows.GetArrayLength() > 0).ShouldBeFalse(kept);
        }
        foreach (var kept in new[] { "usage", "machine", "admission", "repos", "pullRequests", "spend" })
        {
            (root.TryGetProperty(kept, out var row) && row.ValueKind == JsonValueKind.Object).ShouldBeFalse(kept);
        }

        // What follows has every number, and says of what it is not told nothing but that something was there.
        await NoteAsync(world, "flight/TIA1");
        world.Node.State.RaiseCard(CardBin.ForYou, "a-kind", "flight/TIA1", "And the next one?");
        await UntilTheCardAsync(view, root.GetProperty("seq").GetInt64(), "And the next one?");
        world.Audit.ShouldContain("LE1: Opened the live view of flights, cards and sessions (allowed)");
    }

    // Reads on until a card is told: every number is there, and nothing of the note.
    private static async Task UntilTheCardAsync(WebSocket view, long seen, string title)
    {
        for (var (message, empty) = ("", 0); ; seen++)
        {
            message = await RemoteTestClient.NextAsync(view);
            message.ShouldNotContain("secret");
            using var parsed = JsonDocument.Parse(message);
            parsed.RootElement.GetProperty("seq").GetInt64().ShouldBe(seen + 1);
            empty += message.Contains("\"ids\":[]", StringComparison.Ordinal) ? 1 : 0;
            if (message.Contains(title, StringComparison.Ordinal))
            {
                empty.ShouldBeGreaterThan(0);
                return;
            }
        }
    }

    // What no remote device is told: a note, and a card that is for the person at this computer only.
    private static async Task NoteAsync(RemoteWorld world, string about = Verbs.NodeTarget)
    {
        (await world.Node.Client.SendAsync(new CommandRequest { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = ["a note with a secret in it"], Who = "ada" }, Ct)).Success.ShouldBeTrue();
        world.Node.State.RaiseCard(CardBin.Ring, "a-secret-kind", about, "A secret between ada and this computer", thisMachineOnly: true).State.ShouldBe(CardState.Open);
    }

    [Fact]
    public async Task ADeviceThatComesBackIsToldWhatItMissedInTheSameWay()
    {
        await using var world = await RemoteWorld.StartAsync();
        var device = await world.PairAsync();
        string stream;
        long seen;
        using (var client = await device.ConnectAsync())
        using (var view = await client.WatchAsync())
        {
            using var snapshot = JsonDocument.Parse(await RemoteTestClient.NextAsync(view));
            (stream, seen) = (snapshot.RootElement.GetProperty("stream").GetString().ShouldNotBeNull(), snapshot.RootElement.GetProperty("seq").GetInt64());
        }
        await NoteAsync(world);
        world.Node.State.RaiseCard(CardBin.ForYou, "a-kind", Verbs.NodeTarget, "Which name for the release?");

        using var again = await device.ConnectAsync();
        using var second = await again.WatchAsync($"?since={seen}&stream={stream}");

        await UntilTheCardAsync(second, seen, "Which name for the release?");
    }

    [Fact]
    public async Task WhatWasDecidedOnACardOfThisComputerOnlyIsToldToNoDevice()
    {
        await using var world = await RemoteWorld.StartAsync();
        var state = world.Node.State;
        CardChoice[] choices = [new CardChoice { Label = "Orion", Verb = Verbs.Dismiss, Target = "" }];
        var (all, ours) = (state.RaiseCard(CardBin.Ring, "a-kind", "flight/TIA1", "Which name for the release?", choices: choices), state.RaiseCard(CardBin.Ring, "a-secret-kind", "flight/TIA2", "A secret one", choices: choices, thisMachineOnly: true));
        foreach (var card in new[] { all, ours })
        {
            (await world.Node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = ["1"], Who = "ada" }, Ct)).Response.ShouldNotBeNull().Error.ShouldBeNull();
        }
        using var client = await (await world.PairAsync()).ConnectAsync();

        var told = (await client.SeeAsync(NodeWire.DecisionsRoute)).Body;

        told.ShouldContain("Which name for the release?");
        told.ShouldNotContain("secret");
        told.ShouldNotContain("wants to pair");
        state.Decisions().Select(d => d.Question).ShouldBe(["Which name for the release?", "A secret one", "LE1 wants to pair with this machine"], ignoreOrder: true);
    }

    [Fact]
    public async Task WhoseAccountItIsAndItsSshConnectionsAreToldToNoDevice()
    {
        const string Login = "secret@example.org";
        await using var world = await RemoteWorld.StartAsync();
        var state = world.Node.State;
        // The node puts its own row again every two seconds, with the account of its figures.
        state.PutUsage(new UsageRow { Account = new AccountRow { Email = Login }, ReadAt = DateTimeOffset.UtcNow });
        void Put(bool autopilot, string id, string name)
        {
            state.PutNode(new NodeRow
            {
                Autopilot = autopilot, Account = new AccountRow { Email = Login }, Tunnels = [new TunnelRow("SE1", "secret@se1", "127.0.0.1:50001", TunnelStates.Down, DateTimeOffset.UtcNow, "secret@se1: refused")],
            });
            state.PutSession(new SessionRow
            {
                Id = id, SessionId = $"{id}-1111-4222-8333-444455556666", Name = name, Kind = SessionKind.Background, Cwd = "/r/w", Role = SessionRole.Worker, State = SessionState.Working,
                ContextTokens = 1, ContextWindow = 200_000, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow, Account = Login,
            });
        }
        // The card about a week that is nearly spent comes once for each account and window, which is what the node knows it by.
        void WeekIs(double spent, int endsInDays)
        {
            state.PutUsage(new UsageRow
            {
                Account = new AccountRow { Email = Login }, ReadAt = DateTimeOffset.UtcNow, SevenDay = new UsageWindow { UsedPercent = spent, ResetsAt = UsageWindow.ToMinute(DateTimeOffset.UtcNow.AddDays(endsInDays)) },
            });
            world.Get<StartGate>().RingWeek(80);
        }
        string? WhatItIsKnownBy() => state.Cards(openOnly: true).Single(c => c.Kind == StartGate.WeekKind).Cause;
        async Task<string> UntilAsync(WebSocket view, string last)
        {
            var said = new StringBuilder();
            while (!said.ToString().Contains(last, StringComparison.Ordinal))
            {
                said.AppendLine(await RemoteTestClient.NextAsync(view));
            }
            return said.ToString();
        }
        Put(autopilot: false, "a1b2c3d4", "the first");
        WeekIs(spent: 93, endsInDays: 1);
        WhatItIsKnownBy().ShouldNotBeNull().ShouldStartWith(Login);
        var device = await world.PairAsync();
        using var client = await device.ConnectAsync();
        using var view = await client.WatchAsync();

        // What is there, what changes, and what it missed: each says the rest of the row.
        var snapshot = await RemoteTestClient.NextAsync(view);
        Put(autopilot: true, "a1b2c3d4", "its new name");
        WeekIs(spent: 10, endsInDays: 6);
        WeekIs(spent: 94, endsInDays: 6);
        WhatItIsKnownBy().ShouldNotBeNull().ShouldStartWith(Login);
        Put(autopilot: false, "b2c3d4e5", "the second");
        var changes = await UntilAsync(view, "the second");
        view.Abort();
        var root = JsonDocument.Parse(snapshot).RootElement;
        using var again = await device.ConnectAsync();
        using var second = await again.WatchAsync($"?since={root.GetProperty("seq").GetInt64()}&stream={root.GetProperty("stream").GetString()}");
        var missed = await UntilAsync(second, "the second");
        second.Abort();
        using var asks = await device.ConnectAsync();
        var sessions = (await asks.SeeAsync(NodeWire.SessionsRoute)).Body;

        snapshot.ShouldSatisfyAllConditions(s => s.ShouldContain("the first"), s => s.ShouldContain("The 7-day window is 93 % spent"));
        root.GetProperty("node").GetProperty("autopilot").GetBoolean().ShouldBeFalse();
        foreach (var said in new[] { changes, missed })
        {
            said.ShouldSatisfyAllConditions(s => s.ShouldContain("its new name"), s => s.ShouldContain("\"autopilot\":true"), s => s.ShouldContain("nodeChanged"),
                // The first week's card closed, and the second's came.
                s => s.ShouldContain("cardChanged"), s => s.ShouldContain("The 7-day window is 94 % spent"));
        }
        sessions.ShouldContain("the second");
        new[] { snapshot, changes, missed, sessions, (await asks.SeeAsync(NodeWire.NodeRoute)).Body }.ShouldAllBe(said => !said.Contains("secret", StringComparison.Ordinal));
        // At this machine it is there.
        state.Sessions().Single(s => s.Id == "b2c3d4e5").Account.ShouldBe(Login);
    }

    [Fact]
    public async Task WhatADeviceSaysOnTheLiveViewIsNotHeeded()
    {
        await using var world = await RemoteWorld.StartAsync();
        using var client = await (await world.PairAsync()).ConnectAsync();
        using var view = await client.WatchAsync();
        (await RemoteTestClient.NextAsync(view)).ShouldContain("snapshot");

        // Its history: on the LAN that brings everything there was.
        await view.SendAsync(Encoding.UTF8.GetBytes("""{"history":true}"""), WebSocketMessageType.Text, endOfMessage: true, Ct);
        world.Node.State.RaiseCard(CardBin.ForYou, "a-kind", Verbs.NodeTarget, "The next message");

        (await RemoteTestClient.NextAsync(view)).ShouldContain("The next message");
    }

    [Fact]
    [Trait("Category", "Invariant")]
    public void EveryKindOfChangeIsSentRemotelyOrIsNotOnPurpose()
    {
        var kinds = typeof(NodeEvent).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(NodeEvent)) && !t.IsAbstract).ToArray();
        var sent = kinds.Where(t => NodeState.IsSentRemotely((NodeEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(t))).Select(t => t.Name).Order(StringComparer.Ordinal).ToArray();

        // A new kind is not sent until somebody puts it here and there: it may say what only this machine is to know.
        sent.ShouldBe(
        [
            nameof(CardAddedEvent), nameof(CardChangedEvent), nameof(CardsRemovedEvent), nameof(ChatChangedEvent), nameof(DecisionEvent), nameof(FlightAddedEvent), nameof(FlightArchivedEvent),
            nameof(FlightChangedEvent), nameof(FlightWithdrawnEvent), nameof(LegAddedEvent), nameof(LegChangedEvent), nameof(LegRemovedEvent), nameof(MergeAddedEvent), nameof(MergeChangedEvent),
            nameof(MergeRemovedEvent), nameof(NodeChangedEvent), nameof(PrReviewAddedEvent), nameof(PrReviewChangedEvent), nameof(SessionAddedEvent), nameof(SessionChangedEvent), nameof(SessionRemovedEvent),
        ]);
    }

    [Fact]
    public async Task ACardOfThisMachineAloneIsNotTold()
    {
        await using var world = await RemoteWorld.StartAsync();
        world.Node.State.RaiseCard(CardBin.ForYou, "a-kind", Verbs.NodeTarget, "Only for whoever sits here", thisMachineOnly: true);
        using var client = await (await world.PairAsync()).ConnectAsync();
        using var view = await client.WatchAsync();

        (await RemoteTestClient.NextAsync(view)).ShouldNotContain("Only for whoever sits here");
    }

    [Fact]
    public async Task WhoeverAsksTooMuchIsCutOff()
    {
        await using var world = await RemoteWorld.StartAsync(time: new RemoteTime(DateTimeOffset.UtcNow));
        var device = await world.PairAsync("LE1");
        using var client = await device.ConnectAsync();
        for (var i = 0; i < 120; i++)
        {
            (await client.SeeAsync(NodeWire.DecisionsRoute)).Status.ShouldBe(200);
        }

        var (status, body) = await client.SeeAsync(NodeWire.DecisionsRoute);

        status.ShouldBe(429);
        body.ShouldContain("it asks too much: wait a minute");
        (await client.IsOverAsync()).ShouldBeTrue();
        await world.AuditSaysAsync("121 requests");
        world.Audit.ShouldContain("LE1: Viewed the decisions (refused, it asks too much: wait a minute)");
        // Not over another connection either.
        using var second = await device.ConnectAsync();
        (await second.SeeAsync(NodeWire.DecisionsRoute)).Status.ShouldBe(429);
    }

    [Fact]
    public async Task ARequestThatFailsFurtherOnSaysSoInTheLog()
    {
        await using var world = await RemoteWorld.StartAsync();
        using var client = await (await world.PairAsync("LE1")).ConnectAsync();

        (await client.SeeAsync($"{NodeWire.DecisionsRoute}?since=yesterday")).Status.ShouldBe(400);

        world.Audit[^1].ShouldBe("LE1: Viewed the decisions (refused, answered with 400)");
    }
}
