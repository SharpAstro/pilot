using System.Net.WebSockets;
using System.Text.Json;
using LAN.Lib;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>
/// What the person allows a device for its session, so that they are asked once: jobs, and failed checks again. It ends with the session, after an hour, and when they take it back; and the jobs are the
/// device's own, which it may look at and end, and no other.
/// </summary>
public sealed class RemoteSessionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Tests = "dotnet test Widget.Tests -c Release --filter Name~Orion";

    /// <summary>A node with a repo called widget and a flight on it, and a device that is connected.</summary>
    private sealed class Away : IAsyncDisposable
    {
        public required RemoteWorld World { get; init; }

        public required RemoteTestDevice Device { get; init; }

        public required RemoteTestClient Client { get; set; }

        public required RemoteTime Time { get; init; }

        public required string Repo { get; init; }

        public static async Task<Away> StartAsync()
        {
            var time = new RemoteTime(DateTimeOffset.UtcNow);
            var world = await RemoteWorld.StartAsync(time: time);
            var repo = Directory.CreateDirectory(Path.Combine(world.Node.Options.DataFolder, "widget")).FullName;
            world.Node.State.PutRepos(new ReposRow { Repos = [new RepoStatus { Name = "widget", Path = repo }], ReadAt = time.GetUtcNow() });
            world.Node.State.PutFlight(new FlightRow
            {
                Code = "WID1", Repo = "widget", RepoPath = repo, Issue = 1, Branch = "flight/WID1", Worktree = repo, Base = "origin/main", State = FlightState.Flying, CreatedAt = time.GetUtcNow(), PullRequest = 63,
                Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-wid1-review", StartedAt = time.GetUtcNow() },
            });
            var device = await world.PairAsync();
            return new Away { World = world, Device = device, Client = await ConnectedAsync(device), Time = time, Repo = repo };
        }

        public static async Task<RemoteTestClient> ConnectedAsync(RemoteTestDevice device)
        {
            var client = await device.ConnectAsync();
            (await client.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);
            return client;
        }

        public CardRow[] Asked => [.. World.Node.State.Cards(openOnly: true).Where(c => c.Kind == CardKinds.RemoteAsk)];

        public CardRow TheAsk => Asked.ShouldHaveSingleItem();

        public Task<(int Status, CommandResult? Result, string? Error)> RunAsync(string line = Tests, string where = "widget") => Client.SendAsync(Verbs.Run, Verbs.NodeTarget, where, "0", line);

        /// <summary>The person presses a button of the one card that asks: null when it was done, else why not.</summary>
        public async Task<string?> SayAsync(string label)
        {
            var answer = await World.Node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(TheAsk.Id), Args = [label], Who = "ada" }, Ct);
            return answer.Success ? null : answer.Error ?? "refused";
        }

        /// <summary>A first job, which the person allowed for the session.</summary>
        public async Task AllowJobsAsync()
        {
            (await RunAsync()).Status.ShouldBe(202);
            (await SayAsync(RemoteApprovals.SessionLabel)).ShouldBeNull();
            Jobs.ShouldContain(j => j.Machine != null);
        }

        public JobRow[] Jobs => World.Node.State.Jobs();

        public ValueTask DisposeAsync()
        {
            Client.Dispose();
            return World.DisposeAsync();
        }
    }

    [Fact]
    public async Task AJobIsShownWholeAndRunsWhenItIsAllowedAndTheNextOneIsAskedAboutAgain()
    {
        await using var away = await Away.StartAsync();

        var (status, result, error) = await away.RunAsync();

        status.ShouldBe(202, error);
        result.ShouldNotBeNull().Waiting.ShouldNotBeNull().ShouldStartWith("it waits for your approval at DU1 until ");
        away.TheAsk.ShouldSatisfyAllConditions(
            a => a.Title.ShouldBe("LE1 asks remotely to run a job in widget"),
            a => a.Detail.ShouldNotBeNull().ShouldStartWith($"The job, as LE1 sent it: `{Tests}`\n\nAllow it only if you asked for it on LE1 just now."),
            a => a.Detail.ShouldNotBeNull().ShouldEndWith("LE1 may then run jobs without asking, until it disconnects and for an hour at most. A job is any command, and can do here what you can."),
            a => a.Choices.Select(c => c.Label).ShouldBe(["Allow it", "Allow for this session", "Deny it", "Block this device"]),
            // At the button too, since a narrow panel cuts the detail short.
            a => a.Choices[0].Consequence.ShouldBe($"Runs this as a job: {Tests}"),
            a => a.Choices.ShouldAllBe(c => c.Consequence != null && c.Consequence.Length > 0));
        away.Jobs.ShouldBeEmpty();

        (await away.SayAsync("Allow it")).ShouldBeNull();

        var job = away.Jobs.ShouldHaveSingleItem();
        job.Command.ShouldStartWith(Tests);
        (job.Cwd, job.Owner, job.Machine).ShouldBe((away.Repo, null, away.Device.Key.ToString()));
        await away.World.AuditSaysAsync($"LE1: Job in widget: {Tests} (allowed, approved at DU1 by ada, job {job.Id})");
        (await away.RunAsync("git status")).Status.ShouldBe(202);
        away.Jobs.Length.ShouldBe(1);
        (await away.World.PageAsync()).Devices.ShouldHaveSingleItem().May.ShouldBeEmpty();
    }

    [Fact]
    public async Task AllowedForTheSessionTheNextJobsRunAtOnceAndNothingElseDoes()
    {
        await using var away = await Away.StartAsync();
        await away.AllowJobsAsync();
        await away.World.AuditSaysAsync("(allowed, approved for this session at DU1 by ada, job ");
        away.World.Audit.ShouldContain(a => a.StartsWith("-: LE1 may run jobs for this session, until ", StringComparison.Ordinal) && a.EndsWith("(changed)", StringComparison.Ordinal));

        var (status, result, error) = await away.RunAsync("git status", where: "wid1");

        status.ShouldBe(200, error);
        var made = result.ShouldNotBeNull().Made.ShouldNotBeNull();
        away.Asked.ShouldBeEmpty();
        away.Jobs.Single(j => j.Id == made).Command.ShouldBe("git status");
        await away.World.AuditSaysAsync($"LE1: Job in wid1: git status (allowed, allowed for this session at ");
        away.World.Audit.ShouldContain(a => a.EndsWith($", job {made})", StringComparison.Ordinal));
        var may = (await away.World.PageAsync()).Devices.ShouldHaveSingleItem().May.ShouldHaveSingleItem();
        (may.What, may.Until).ShouldBe(("run jobs", away.Time.GetUtcNow() + RemoteApprovals.SessionLasts));

        // What it is not about is asked for as ever, and so is a job of another device.
        (await away.Client.SendAsync(Verbs.RerunChecks, "flight/WID1", "1234567")).Status.ShouldBe(202);
        (await away.Client.SendAsync(Verbs.Update, Verbs.NodeTarget)).Status.ShouldBe(202);
        using var other = await Away.ConnectedAsync(await away.World.PairAsync("SE1"));
        (await other.SendAsync(Verbs.Run, Verbs.NodeTarget, "widget", "0", "git status")).Status.ShouldBe(202);
        away.Asked.Select(a => a.Title).ShouldBe(["LE1 asks remotely to run the failed checks of #63 (WID1) again", "LE1 asks remotely to install the new version of pilot", "SE1 asks remotely to run a job in widget"], ignoreOrder: true);
    }

    [Fact]
    public async Task OnlyJobsAndFailedChecksAreEverAllowedForASession()
    {
        await using var away = await Away.StartAsync();
        var ringing = away.World.Node.State.RaiseCard(CardBin.Ring, "a-kind", "flight/WID1", "Which name for the release?", choices: [new CardChoice { Label = "Orion", Verb = Verbs.Dismiss, Target = "" }]);
        // Of all that can be approved, and by a card's button too.
        var offered = new List<string>();
        foreach (var (verb, target, args) in new (string, string, string[])[]
        {
            (Verbs.Merge, "flight/WID1", ["1234567"]), (Verbs.Land, "flight/WID1", []), (Verbs.RerunChecks, "flight/WID1", ["1234567"]), (Verbs.Update, Verbs.NodeTarget, []), (Verbs.RestartNode, Verbs.NodeTarget, []),
            (Verbs.Run, Verbs.NodeTarget, ["widget", "0", "git status"]), (Verbs.Answer, Verbs.CardTarget(ringing.Id), ["Orion"]), (Verbs.Dismiss, Verbs.CardTarget(ringing.Id), []),
        })
        {
            away.Time.Pass(TimeSpan.FromMinutes(30));
            (await away.Client.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);
            var (status, _, error) = await away.Client.SendAsync(verb, target, args);
            status.ShouldBe(202, $"{verb}: {error}");
            if (away.TheAsk.Choices.Any(c => c.Label == RemoteApprovals.SessionLabel))
            {
                offered.Add(verb);
            }
            else
            {
                // Said all the same, it is no button of the card.
                (await away.SayAsync(RemoteApprovals.SessionLabel)).ShouldNotBeNull();
            }
            away.World.Get<RemoteAccess>().Approvals.Withdraw(device: null, "the test goes on");
        }

        offered.ShouldBe([Verbs.RerunChecks, Verbs.Run]);
        RemoteRules.Approvable.ShouldBe([Verbs.Merge, Verbs.Land, Verbs.RerunChecks, Verbs.Update, Verbs.RestartNode], ignoreOrder: true);
    }

    [Theory]
    [InlineData("an hour", "its hour is over")]
    [InlineData("away", "it disconnected")]
    [InlineData("revoked", "taken back at this computer")]
    [InlineData("disconnected", "it was disconnected at this computer")]
    [InlineData("off", "remote connections were switched off")]
    [InlineData("blocked", "LE1 was switched off for remote connections")]
    public async Task ItEndsAndTheNextJobIsAskedAboutAgain(string how, string why)
    {
        await using var away = await Away.StartAsync();
        await away.AllowJobsAsync();

        switch (how)
        {
            case "an hour":
                away.Time.Pass(RemoteApprovals.SessionLasts);
                break;
            case "away":
                await LeaveAsync(away);
                away.Time.Pass(RemoteApprovals.AwayFor);
                break;
            case "revoked":
                (await away.World.AtNodeAsync(Verbs.Setup, RemoteKeys.Revoke, "le1")).ShouldSatisfyAllConditions(r => r.Error.ShouldBeNull(), r => r.Way.ShouldBe("le1 has to ask again; it stays connected"));
                (await away.World.AtNodeAsync(Verbs.Setup, RemoteKeys.Revoke, "LE1")).Error.ShouldBe("LE1 asks for everything already");
                break;
            case "disconnected":
                (await away.World.AtNodeAsync(Verbs.Setup, RemoteKeys.Disconnect, "LE1")).Error.ShouldBeNull();
                break;
            case "off":
                (await away.World.Get<RemoteAccess>().SwitchAsync(on: false, by: null, Ct)).ShouldBeNull();
                // Else the device is sent to one of the connections that are just going.
                await RemoteWorld.UntilAsync(() => away.World.Relay.Has == 0, () => $"{away.World.Relay.Has} still wait at the relay");
                (await away.World.Get<RemoteAccess>().SwitchAsync(on: true, by: null, Ct)).ShouldBeNull();
                break;
            default:
                (await away.World.AtNodeAsync(Verbs.Setup, RemoteKeys.Block, "LE1")).Error.ShouldBeNull();
                (await away.World.AtNodeAsync(Verbs.Setup, RemoteKeys.Allow, "LE1")).Error.ShouldBeNull();
                break;
        }
        if (how is not ("an hour" or "revoked"))
        {
            away.Client.Dispose();
            away.Client = await Away.ConnectedAsync(away.Device);
        }
        (await away.Client.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);

        (await away.RunAsync("git status")).Status.ShouldBe(202);

        away.World.Audit.ShouldContain($"-: LE1 has to ask again to run jobs: {why} (changed)");
        // Nobody did it where it was over by itself.
        away.World.Get<RemoteAudit>().Read(search: "has to ask again").Entries.ShouldHaveSingleItem().Doer.ShouldBe(how is "an hour" or "away" ? RemoteAuditDoers.Pilot : null);
        (await away.World.PageAsync()).Devices.ShouldHaveSingleItem().May.ShouldBeEmpty();
        if (how == "disconnected")
        {
            // Before its connection ends, since it may be back at once.
            away.World.Audit.Where(l => l.StartsWith("-: LE1 has to ask again", StringComparison.Ordinal) || l.StartsWith("-: LE1 disconnected", StringComparison.Ordinal) || l.StartsWith("LE1: Disconnected", StringComparison.Ordinal))
                .First().ShouldStartWith("-: LE1 has to ask again");
        }
        // Only a device that was blocked has its jobs ended: a long one goes on when its person closes the lid. One that was cancelled as it waited to begin never runs.
        var comesTo = how == "blocked" ? JobState.Cancelled : JobState.Running;
        await RemoteWorld.UntilAsync(() => away.Jobs.Single().State == comesTo, () => $"its job is {away.Jobs.Single().State}, not {comesTo}");
        away.World.Audit.Count(a => a.StartsWith("-: LE1 switched off, and its jobs were ended: j", StringComparison.Ordinal)).ShouldBe(how == "blocked" ? 1 : 0);
    }

    [Fact]
    public async Task ItEndsWithPilotAndTheLogSaysSo()
    {
        await using var away = await Away.StartAsync();
        await away.AllowJobsAsync();

        await away.World.Node.App.StopAsync(Ct);

        away.World.Audit.ShouldContain("-: LE1 has to ask again to run jobs: pilot stopped (changed)");
        away.World.Get<RemoteAudit>().Read(search: "has to ask again").Entries.ShouldHaveSingleItem().Doer.ShouldBe(RemoteAuditDoers.Pilot);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("helper")]
    public async Task WithItsPairingItsPermissionAndItsJobsEnd(string? session)
    {
        await using var away = await Away.StartAsync();
        await away.AllowJobsAsync();

        var grant = (await away.World.Node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem();
        (await away.World.Node.Client.SendAsync(new CommandRequest { Verb = Verbs.RevokeGrant, Target = Verbs.NodeTarget, Args = [grant.Id], Who = session ?? "gui", Agent = session is not null }, Ct))
            .Response.ShouldNotBeNull().Error.ShouldBeNull();

        // Both lines say who it was: a session that did it for the person, or the person.
        away.World.Get<RemoteAudit>().Read(only: RemoteAuditKinds.Change, most: 2).Entries.Reverse().Select(e => (e.What, e.By, e.Doer)).ShouldBe(
            [("LE1 has to ask again to run jobs: its pairing was taken back", session, null), ("LE1 unpaired", session, null)]);
        away.World.Get<RemoteAccess>().Approvals.MayOf(away.Device.Key).ShouldBeEmpty();
        await RemoteWorld.UntilAsync(() => away.Jobs.Single().State == JobState.Cancelled, () => $"its job is {away.Jobs.Single().State}");
    }

    private static async Task LeaveAsync(Away away)
    {
        away.Client.Dispose();
        await away.World.AuditSaysAsync("LE1: Disconnected");
        await RemoteWorld.UntilAsync(() => away.World.PageAsync().Result.Devices.Single().ConnectedSince is null, () => "it is still connected");
    }

    [Fact]
    public async Task AShortGapInTheConnectionDoesNotEndIt()
    {
        await using var away = await Away.StartAsync();
        await away.AllowJobsAsync();

        await LeaveAsync(away);
        away.Time.Pass(RemoteApprovals.AwayFor - TimeSpan.FromSeconds(1));
        away.Client = await Away.ConnectedAsync(away.Device);
        away.Time.Pass(RemoteApprovals.AwayFor);
        (await away.Client.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);

        (await away.RunAsync("git status")).Status.ShouldBe(200);
    }

    [Fact]
    public async Task WithoutItsLineInTheLogNothingIsAllowedForASession()
    {
        await using var away = await Away.StartAsync();
        (await away.RunAsync()).Status.ShouldBe(202);
        var file = Directory.EnumerateFiles(away.World.Get<RemoteAudit>().Folder).ShouldHaveSingleItem();

        await using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            (await away.SayAsync(RemoteApprovals.SessionLabel)).ShouldNotBeNull().ShouldContain("the audit log of DU1 cannot be written");
        }

        away.World.Get<RemoteAccess>().Approvals.MayOf(away.Device.Key).ShouldBeEmpty();
        away.Jobs.ShouldBeEmpty();
    }

    [Fact]
    public async Task NoAssistantAllowsItNorDoesADevice()
    {
        await using var away = await Away.StartAsync();
        (await away.RunAsync()).Status.ShouldBe(202);
        var press = new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(away.TheAsk.Id), Args = [RemoteApprovals.SessionLabel], Who = "an-assistant", Agent = true };

        (await away.World.Node.Client.SendAsync(press, Ct)).Error.ShouldNotBeNull().ShouldContain("is approved by the person at DU1 themselves");
        (await away.Client.SendAsync(press with { Agent = false, Who = "gui" })).Status.ShouldBe(403);

        away.Jobs.ShouldBeEmpty();
        away.World.Get<RemoteAccess>().Approvals.MayOf(away.Device.Key).ShouldBeEmpty();
    }

    [Fact]
    public async Task ADeviceCannotSayThatItIsAllowed()
    {
        await using var away = await Away.StartAsync();

        (await away.Client.PostAsync("""{"verb":"run","target":"node","args":["widget","0","git status"],"who":"gui","isApproved":true,"IsApproved":true,"remote":null,"inClaude":true}""")).ShouldBe(202);

        away.TheAsk.Title.ShouldBe("LE1 asks remotely to run a job in widget");
        away.Jobs.ShouldBeEmpty();
    }

    [Fact]
    public void WhatOnlyTheNodeSaysOfACommandIsNotReadFromWhatIsSent()
    {
        // All that a sender fills in. Whatever else a command has is the node's word about it, such as that its person approved it: a new one is on no wire either, or on this list.
        string[] sent = ["verb", "target", "args", "who", "agent", "why", "sessionId", "attachment", "settledBy", "requestId"];

        PilotJsonContext.Default.CommandRequest.Properties.Where(p => p.Set is not null).Select(p => p.Name).ShouldBe(sent, ignoreOrder: true);
        JsonSerializer.Deserialize("""{"verb":"run","target":"node","who":"gui","isApproved":true,"IsApproved":true}""", PilotJsonContext.Default.CommandRequest).ShouldNotBeNull().IsApproved.ShouldBeFalse();
    }

    [Fact]
    public async Task AnAssistantTakesItBackForItsPerson()
    {
        await using var away = await Away.StartAsync();
        await away.AllowJobsAsync();

        // Its person may be far from the machine just then.
        (await away.World.Node.Client.SendAsync(new CommandRequest { Verb = Verbs.Setup, Target = Verbs.NodeTarget, Args = [RemoteKeys.Revoke, "LE1"], Who = "helper", Agent = true }, Ct)).Success.ShouldBeTrue();

        away.World.Get<RemoteAccess>().Approvals.MayOf(away.Device.Key).ShouldBeEmpty();
        away.World.Get<RemoteAudit>().Read(most: 20).Entries.Single(e => e.What.StartsWith("LE1 has to ask again to run jobs", StringComparison.Ordinal)).By.ShouldBe("helper");
    }

    [Fact]
    public void WhereTheLogTakesTheApprovalAndNotThePermissionNeitherIsInForce()
    {
        var time = new RemoteTime(DateTimeOffset.UtcNow);
        var state = new NodeState(new InMemoryJournal(), time);
        var logged = new List<RemoteAuditEntry>();
        var approvals = new RemoteApprovals(state, new NodeOptions("/tmp/n.sock", Path.GetTempPath(), MachinePrefix: "DU1"), time, entry =>
        {
            logged.Add(entry);
            return entry.Kind == RemoteAuditKinds.Change ? "the disk is full" : null;
        });
        using var machine = LanDeviceKey.Create();
        var command = new CommandRequest { Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = ["/w", "0", "git status"], Who = "LE1/gui (remote)", Remote = "LE1" };
        var question = new RemoteQuestion("run a job in widget") { Line = "git status", ForSession = RemoteLeave.Jobs };
        approvals.Ask(new RemotePeer(machine.Public, "LE1", time.GetUtcNow(), time.GetUtcNow().AddHours(1)), command, no: 1, question).Waiting.ShouldNotBeNull();
        var card = state.Cards(openOnly: true).ShouldHaveSingleItem();

        approvals.Approve(card.Id, "ada", forSession: true).ShouldBe("the disk is full");

        approvals.AllowedFor(machine.Public, question).ShouldBeNull();
        approvals.JobOf(card.Id).ShouldBeNull();
        logged.Count(e => e.Kind == RemoteAuditKinds.Change).ShouldBe(1);
    }

    public static TheoryData<string, string[], string> NotPlain => new()
    {
        { Verbs.NodeTarget, ["widget", "600", "git status"], "a job is asked for with a repo or a flight" },
        { Verbs.NodeTarget, ["--on-node", "SE1", "widget", "0", "git status"], "a job is asked for with a repo or a flight" },
        { Verbs.NodeTarget, ["widget", "0", "git", "status"], "a job is asked for with a repo or a flight" },
        { "session/s1", ["widget", "0", "git status"], "a job is asked for with a repo or a flight" },
        { Verbs.NodeTarget, ["gadget", "0", "git status"], "there is no repo or flight called gadget here" },
        { Verbs.NodeTarget, ["C:\\", "0", "git status"], "there is no repo or flight called C:\\ here" },
        { Verbs.NodeTarget, ["widget", "0", ""], "its command could not be shown to you as it is" },
        { Verbs.NodeTarget, ["widget", "0", "git status\ngit push"], "its command could not be shown to you as it is" },
        { Verbs.NodeTarget, ["widget", "0", "git status`; git push"], "its command could not be shown to you as it is" },
        { Verbs.NodeTarget, ["widget", "0", "git status          ; git push"], "its command could not be shown to you as it is" },
        { Verbs.NodeTarget, ["widget", "0", "git status \u202Ehsup tig"], "its command could not be shown to you as it is" },
        // No width at all, and a blank that is none.
        { Verbs.NodeTarget, ["widget", "0", "git sta\u200Btus"], "its command could not be shown to you as it is" },
        { Verbs.NodeTarget, ["widget", "0", "git status\U000E0068\U000E0069"], "its command could not be shown to you as it is" },
        { Verbs.NodeTarget, ["widget", "0", "git\u3164status"], "its command could not be shown to you as it is" },
        { Verbs.NodeTarget, ["widget", "0", "echo " + new string('x', 300)], "its command could not be shown to you as it is" },
        { Verbs.NodeTarget, ["widget", "0", "dotnet test"], "dotnet test runs a whole test suite" },
    };

    [Theory]
    [MemberData(nameof(NotPlain))]
    public async Task AJobThatThePersonCouldNotReadIsNoQuestion(string target, string[] args, string why)
    {
        await using var away = await Away.StartAsync();

        var (status, _, error) = await away.Client.SendAsync(Verbs.Run, target, args);

        status.ShouldBe(403);
        error.ShouldNotBeNull().ShouldStartWith(why);
        (away.Asked.Length, away.Jobs.Length).ShouldBe((0, 0));
        away.World.Audit[^1].ShouldContain("(refused, ");
    }

    [Theory]
    [InlineData("git status -- \"Gr\u00FC\u00DFe.md\" && echo 100% | tee out\\log.txt")]
    [InlineData("echo \u65E5\u672C\u8A9E e\u0301 \u20AC \U0001F680")]
    public async Task WhatIsSeenIsAskedAboutInAnyLanguage(string line)
    {
        await using var away = await Away.StartAsync();

        (await away.RunAsync(line)).Status.ShouldBe(202);

        away.TheAsk.Detail.ShouldNotBeNull().ShouldContain($"`{line}`");
    }

    [Fact]
    public async Task TwoJobsWaitBesideEachOther()
    {
        await using var away = await Away.StartAsync();

        (await away.RunAsync("git status")).Status.ShouldBe(202);
        (await away.RunAsync("git log -1")).Status.ShouldBe(202);
        (await away.RunAsync("git status")).Status.ShouldBe(202);

        away.Asked.Select(a => a.Detail.ShouldNotBeNull().Split('`')[1]).ShouldBe(["git status", "git log -1"], ignoreOrder: true);
        // Each card is about its own.
        var second = away.Asked.Single(a => a.Detail.ShouldNotBeNull().Contains("git log -1"));
        (await away.World.Node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(second.Id), Args = [RemoteApprovals.AllowLabel], Who = "ada" }, Ct)).Success.ShouldBeTrue();
        away.Jobs.ShouldHaveSingleItem().Command.ShouldBe("git log -1");
        away.TheAsk.Detail.ShouldNotBeNull().ShouldContain("`git status`");
    }

    [Fact]
    public async Task ADeviceSeesAndEndsItsOwnJobsAndNoOther()
    {
        await using var away = await Away.StartAsync();
        var state = away.World.Node.State;
        state.PutJob(new JobRow { Id = "j900", Command = "echo secret", Cwd = away.Repo, State = JobState.Running, LogPath = Path.Combine(away.Repo, "j900.log"), Timeout = TimeSpan.FromHours(1), StartedAt = away.Time.GetUtcNow() });
        await away.AllowJobsAsync();
        var own = away.Jobs.Single(j => j.Machine is not null).Id;
        using var other = await Away.ConnectedAsync(await away.World.PairAsync("SE1"));

        (await away.Client.SeeAsync(NodeWire.JobRoute(own))).Status.ShouldBe(200);
        (await away.Client.SeeAsync(NodeWire.JobLogRoute(own))).Status.ShouldBe(200);
        away.World.Audit.ShouldContain("LE1: Read the output of a job of its own (allowed)");
        foreach (var (client, job) in new[] { (away.Client, "j900"), (other, own), (other, "j900") })
        {
            (await client.SeeAsync(NodeWire.JobRoute(job))).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(404), r => r.Body.ShouldContain($"There is no job {job}"));
            (await client.SeeAsync(NodeWire.JobLogRoute(job))).Status.ShouldBe(404);
            (await client.SendAsync(Verbs.CancelJob, Verbs.JobTarget(job))).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(403), r => r.Error.ShouldBe("cancel-job is not possible remotely"));
        }

        using var looks = await away.Device.ConnectAsync();
        using var view = await looks.WatchAsync();
        using var others = await other.WatchAsync();
        (await RemoteTestClient.NextAsync(view)).ShouldSatisfyAllConditions(s => s.ShouldContain($"\"id\":\"{own}\""), s => s.ShouldNotContain("secret"));
        (await RemoteTestClient.NextAsync(others)).ShouldNotContain($"\"id\":\"{own}\"");
        (await away.Client.SendAsync(Verbs.CancelJob, Verbs.JobTarget(own))).Status.ShouldBe(200);
        await RemoteWorld.UntilAsync(() => state.FindJob(own) is { State: JobState.Cancelled }, () => "it was not cancelled");
        state.PutJob(state.Jobs().Single(j => j.Id == "j900") with { Step = "a secret step" });
        state.RaiseCard(CardBin.ForYou, "a-kind", Verbs.NodeTarget, "The last one");

        (await UntilTheLastAsync(view)).ShouldSatisfyAllConditions(all => all.ShouldContain(m => m.Contains("\"kind\":\"jobChanged\"") && m.Contains(own)), all => all.ShouldNotContain(m => m.Contains("secret")));
        (await UntilTheLastAsync(others)).ShouldNotContain(m => m.Contains("jobChanged"));

        static async Task<List<string>> UntilTheLastAsync(WebSocket view)
        {
            var all = new List<string>();
            do
            {
                all.Add(await RemoteTestClient.NextAsync(view));
            }
            while (!all[^1].Contains("The last one"));
            return all;
        }
    }
}
