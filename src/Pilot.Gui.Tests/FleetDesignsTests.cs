using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1164: the window's read of the designs covers every node of the fleet. Two fake nodes answer through the <see cref="DesignReads.Send"/> and
/// <see cref="DesignReads.SenderFor"/> seams (no socket), on a fake clock: one merged list with each row's node, what could not be read and why, one row for a
/// design two nodes list, and every request of an open design going to the node that owns it.
/// </summary>
public sealed class FleetDesignsTests
{
    private static readonly NodeMark Se1 = new("node.sock", "node.sock", "SE1", true);
    private static readonly NodeMark De1 = new("10.0.0.9:47731", "10.0.0.9:47731", "DE1", Here: false);
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = T0;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Fleet
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<CommandRequest> Here = [];
        public readonly System.Collections.Concurrent.ConcurrentQueue<CommandRequest> Far = [];
        public readonly Clock Clock = new();
        public readonly NodeFilter Filter = new() { Choices = [Se1, De1] };
        public readonly SemaphoreSlim Redrawn = new(0);
        public DesignRow[] HereRows = [new() { Id = "DSN-1", Title = "Mine", At = T0.AddHours(-2) }];
        public DesignRow[] FarRows = [new() { Id = "DSN-1", Title = "Theirs", At = T0.AddHours(-1) }];
        public Func<CommandRequest, ResponseEnvelope<CommandResult>>? FarAnswer;
        public bool Grant = true;

        public static CommandResult Result(CommandRequest c) => new() { Seq = 1, Verb = c.Verb, Target = c.Target, Who = c.Who ?? "", Ok = true };

        public DesignReads Reads() => new(null, "gui", () => Redrawn.Release())
        {
            Filter = Filter,
            Time = Clock,
            Send = (c, _) =>
            {
                Here.Enqueue(c);
                return Task.FromResult(ResponseEnvelope<CommandResult>.Ok(Result(c) with { Designs = new DesignList { Rows = HereRows } }));
            },
            SenderFor = node => !Grant ? null : (c, _) =>
            {
                node.ShouldBe(De1);
                Far.Enqueue(c);
                return Task.FromResult(FarAnswer?.Invoke(c) ?? ResponseEnvelope<CommandResult>.Ok(Result(c) with { Designs = new DesignList { Rows = FarRows } }));
            },
        };

        // Asks every node and waits for both answers (each redraws once), with no wall-clock wait but a guard.
        public async Task ReadAsync(DesignReads reads, bool force = true)
        {
            reads.AskList(force);
            (await Redrawn.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBeTrue("the node's read answered");
            (await Redrawn.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBeTrue("the node's read answered");
        }
    }

    [Fact]
    public async Task BothNodesDesignsAreOneListEachWithItsNode()
    {
        var fleet = new Fleet();
        var reads = fleet.Reads();
        await fleet.ReadAsync(reads);

        var screen = reads.Screen("live", T0, null).ShouldNotBeNull();
        screen.Lines.Select(l => (l.Row.Title, l.Node?.Name)).ShouldBe([("Theirs", "DE1"), ("Mine", "SE1")], "newest first, each marked with its node");
        screen.Lines.Select(l => l.Key).Distinct().Count().ShouldBe(2, "DSN-1 of DE1 is not DSN-1 of SE1");
        screen.Lines.Single(l => l.Node is { Here: true }).Key.ShouldBe("DSN-1", "this window's own design keeps the bare id");
        screen.Rows.ShouldBe(fleet.HereRows, "the page still draws this node's plain rows");
        screen.Notes.ShouldBeEmpty();
    }

    [Fact]
    public async Task ANodeThatIsTheOnlyOneIsNotMarked()
    {
        var fleet = new Fleet();
        fleet.Filter.Choices = [Se1];
        var reads = fleet.Reads();
        reads.AskList(force: true);
        (await fleet.Redrawn.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBeTrue("the node's read answered");
        reads.Screen("live", T0, null).ShouldNotBeNull().Lines.ShouldAllBe(l => l.Node == null);
        fleet.Far.ShouldBeEmpty();
    }

    [Fact]
    public async Task EachNodeKeepsItsOwnPaceOnTheFakeClock()
    {
        var fleet = new Fleet();
        var reads = fleet.Reads();
        await fleet.ReadAsync(reads);
        reads.AskList();
        fleet.Far.Count.ShouldBe(1, "not asked again before 15 seconds");
        fleet.Clock.Now = T0.AddSeconds(16);
        reads.AskList();
        (await fleet.Redrawn.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBeTrue("the node's read answered");
        (await fleet.Redrawn.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBeTrue("the node's read answered");
        fleet.Far.Count.ShouldBe(2);
    }

    [Fact]
    public async Task TheScreenIsTheSameReferenceWhileNothingChanged()
    {
        var fleet = new Fleet();
        var reads = fleet.Reads();
        await fleet.ReadAsync(reads);
        var first = reads.Screen("live", T0, null);
        reads.Screen("live", T0, null).ShouldBeSameAs(first);
        fleet.Filter.Choices = [Se1, De1];
        reads.Screen("live", T0, null).ShouldBeSameAs(first, "the same nodes in a new list are the same nodes");
    }

    [Fact]
    public async Task ANodeNotAnsweringKeepsItsRowsMarkedAwaySinceItWentQuiet()
    {
        var fleet = new Fleet();
        var reads = fleet.Reads();
        await fleet.ReadAsync(reads);
        var since = T0.AddMinutes(3);
        fleet.Filter.Down = new Dictionary<string, DateTimeOffset?> { [De1.Key] = since };

        var screen = reads.Screen("live", T0, null).ShouldNotBeNull();
        var far = screen.Lines.Single(l => l.Node?.Name == "DE1");
        far.Away.ShouldBeTrue();
        far.AwaySince.ShouldBe(since);
        far.Row.Title.ShouldBe("Theirs", "its last rows stay");
        screen.Notes.ShouldHaveSingleItem().Why.ShouldContain("not answering");
    }

    [Fact]
    public async Task ANodeFailingToAnswerIsMarkedAwayFromItsFirstFailure()
    {
        var fleet = new Fleet();
        var reads = fleet.Reads();
        await fleet.ReadAsync(reads);
        fleet.FarAnswer = _ => throw new IOException("connection refused");
        fleet.Clock.Now = T0.AddSeconds(20);
        await fleet.ReadAsync(reads);
        fleet.Clock.Now = T0.AddSeconds(60);
        await fleet.ReadAsync(reads);

        var far = reads.Screen("live", T0, null).ShouldNotBeNull().Lines.Single(l => l.Node?.Name == "DE1");
        far.Away.ShouldBeTrue();
        far.AwaySince.ShouldBe(T0.AddSeconds(20), "since the first failed try, not the last");
        far.Row.Title.ShouldBe("Theirs");
    }

    // PIL1998 R1.2: a read is over before its redraw runs, so a forced ask made from inside the redraw is never skipped as busy.
    [Fact]
    public async Task AForcedAskFromInsideARedrawIsNotSkippedAsBusy()
    {
        var fleet = new Fleet();
        var sent = new SemaphoreSlim(0);
        DesignReads? reads = null;
        var asked = 0;
        reads = new DesignReads(null, "gui", () =>
        {
            if (Interlocked.Increment(ref asked) == 1)
            {
                reads?.AskList(force: true);
            }
        })
        {
            Filter = new NodeFilter { Choices = [Se1] },
            Time = fleet.Clock,
            Send = (c, _) =>
            {
                sent.Release();
                return Task.FromResult(ResponseEnvelope<CommandResult>.Ok(Fleet.Result(c) with { Designs = new DesignList { Rows = fleet.HereRows } }));
            },
        };

        reads.AskList(force: true);
        (await sent.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBeTrue("the first read was sent");
        (await sent.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBeTrue("the forced ask from inside the redraw was sent, not skipped as busy");
    }

    [Fact]
    public async Task ANodeNeverReadSaysSo()
    {
        var fleet = new Fleet();
        var never = new TaskCompletionSource<ResponseEnvelope<CommandResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = new DesignReads(null, "gui", () => fleet.Redrawn.Release())
        {
            Filter = fleet.Filter,
            Time = fleet.Clock,
            Send = (c, _) => Task.FromResult(ResponseEnvelope<CommandResult>.Ok(Fleet.Result(c) with { Designs = new DesignList { Rows = fleet.HereRows } })),
            SenderFor = _ => (_, _) => never.Task,
        };
        reads.AskList(force: true);
        (await fleet.Redrawn.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBeTrue("the node's read answered");

        reads.Screen("live", T0, null).ShouldNotBeNull().Notes.ShouldHaveSingleItem().Why.ShouldContain("not been read");
        never.TrySetCanceled(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task NoGrantARefusedGrantAndANodeTooOldEachSayWhy()
    {
        var fleet = new Fleet { Grant = false };
        var reads = fleet.Reads();
        reads.AskList(force: true);
        (await fleet.Redrawn.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBeTrue("the node's read answered");
        (await fleet.Redrawn.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBeTrue("the node's read answered");
        reads.Screen("live", T0, null).ShouldNotBeNull().Notes.ShouldHaveSingleItem().Why.ShouldContain("pair with DE1");

        fleet = new Fleet { FarAnswer = _ => ResponseEnvelope<CommandResult>.Fail("not authorised", 401) };
        reads = fleet.Reads();
        await fleet.ReadAsync(reads);
        reads.Screen("live", T0, null).ShouldNotBeNull().Notes.ShouldHaveSingleItem().Why.ShouldBe("DE1 no longer lets this machine in: pair with DE1 again to read its designs");

        fleet = new Fleet { FarAnswer = _ => ResponseEnvelope<CommandResult>.Fail("Unknown verb designs", 400) };
        reads = fleet.Reads();
        await fleet.ReadAsync(reads);
        reads.Screen("live", T0, null).ShouldNotBeNull().Notes.ShouldHaveSingleItem().Why.ShouldContain("has to be updated");
    }

    [Fact]
    public async Task ANodePickLeavesOutTheNodesNotShown()
    {
        var fleet = new Fleet();
        var reads = fleet.Reads();
        await fleet.ReadAsync(reads);
        fleet.Filter.Pick(De1.Key, DIR.Lib.InputModifier.None);
        reads.Screen("live", T0, null).ShouldNotBeNull().Lines.Select(l => l.Node?.Name).ShouldBe(["DE1"]);
    }

    private static DesignRow Mirror(string title, string? madeOn, DateTimeOffset at) =>
        new() { Id = "DSN-9", Title = title, IssueRepo = "SharpAstro/tianwen", IssueNumber = 2550, MadeOn = madeOn, At = at };

    private static NodeDesigns Said(DesignRow row, bool answers = true, DateTimeOffset? since = null) => new([row], answers ? null : "away", since);

    [Fact]
    public void ADesignSeenTwiceIsOneRowTheMakersWhileItsNodeAnswers()
    {
        var made = Mirror("made", null, T0);
        var mirrored = Mirror("mirrored", "DE1", T0);
        var lines = DesignFleet.Merge([(Se1, Se1, Said(mirrored)), (De1, De1, Said(made))]);
        lines.ShouldHaveSingleItem().Row.Title.ShouldBe("made");
        lines[0].Node.ShouldBe(De1);
    }

    [Fact]
    public void WithTheMakerAwayAMirrorFromAnAnsweringNodeStandsThisWindowsFirst()
    {
        var made = Mirror("made", null, T0);
        var lines = DesignFleet.Merge([(Se1, Se1, Said(Mirror("here", "DE1", T0))), (De1, De1, Said(made, answers: false, since: T0))]);
        lines.ShouldHaveSingleItem().Row.Title.ShouldBe("here");
        lines[0].Away.ShouldBeFalse();

        var third = new NodeMark("10.0.0.7:47731", "10.0.0.7:47731", "LE1", false);
        DesignFleet.Merge([(De1, De1, Said(made, answers: false, since: T0)), (third, third, Said(Mirror("third", "DE1", T0))), (Se1, Se1, Said(Mirror("here", "DE1", T0)))])
            .ShouldHaveSingleItem().Row.Title.ShouldBe("here");
    }

    [Fact]
    public void WithNoNodeAnsweringTheMakersRowAsLastReadStands()
    {
        var lines = DesignFleet.Merge([(Se1, Se1, Said(Mirror("mirror", "DE1", T0), answers: false, since: T0)), (De1, De1, Said(Mirror("made", null, T0), answers: false, since: T0))]);
        lines.ShouldHaveSingleItem().Row.Title.ShouldBe("made");
        lines[0].Away.ShouldBeTrue();
    }

    [Fact]
    public void DesignsOfNoIssueAreNeverMerged()
    {
        DesignFleet.Merge([(Se1, Se1, new NodeDesigns([new DesignRow { Id = "DSN-1" }], null, null)), (De1, De1, new NodeDesigns([new DesignRow { Id = "DSN-1" }], null, null))]).Count.ShouldBe(2);
    }

    [Fact]
    public async Task EveryRequestOfAnOpenDesignGoesToItsNode()
    {
        var fleet = new Fleet();
        var reads = fleet.Reads();
        await fleet.ReadAsync(reads);
        var key = reads.Screen("live", T0, null).ShouldNotBeNull().Lines.Single(l => l.Node?.Name == "DE1").Key;
        fleet.Here.Clear();
        fleet.Far.Clear();

        try
        {
            await reads.ChatAsync(key, -1, TestContext.Current.CancellationToken);
        }
        catch (InvalidOperationException)
        {
            // The fake node has no chat to send back; the request is what is looked at.
        }
        await reads.SayAsync(key, "hi", null, TestContext.Current.CancellationToken);
        await reads.SayAsync(key, "hi", ("a.png", [1]), TestContext.Current.CancellationToken);
        await reads.TypeAsync(Verbs.DesignEdit, key, ["0", "0", "x"], TestContext.Current.CancellationToken);
        await reads.TypeAsync(Verbs.DesignPublish, key, ["why", "owner"], TestContext.Current.CancellationToken);
        await reads.TypeAsync(Verbs.DesignDiscard, key, [], TestContext.Current.CancellationToken);
        await reads.TypeAsync(Verbs.DesignSetTitle, key, ["t"], TestContext.Current.CancellationToken);
        await reads.TypeAsync(Verbs.DesignLink, key, ["I1"], TestContext.Current.CancellationToken);
        await reads.TypeAsync(Verbs.DesignIssue, key, ["a/b#1"], TestContext.Current.CancellationToken);
        await reads.TypeAsync(Verbs.DesignGitHub, key, ["apply", "k"], TestContext.Current.CancellationToken);
        await reads.BuildAsync(key, 1, null, null, TestContext.Current.CancellationToken);

        // design-show is left out of the Here and Far checks: TypeAsync re-reads the page on the pool, and a re-read may land after the test's last request.
        fleet.Here.Where(c => c.Verb is not (Verbs.Designs or Verbs.DesignShow)).ToArray().ShouldBeEmpty("nothing of DE1's design is sent to this node");
        fleet.Far.Select(c => c.Verb).Where(v => v != Verbs.DesignShow).Distinct().ShouldBe(
            [Verbs.DesignChat, Verbs.DesignSay, Verbs.DesignEdit, Verbs.DesignPublish, Verbs.DesignDiscard, Verbs.DesignSetTitle, Verbs.DesignLink, Verbs.DesignIssue, Verbs.DesignGitHub, Verbs.DesignBuild], ignoreOrder: true);
        fleet.Far.ShouldAllBe(c => c.Target == Verbs.DesignTarget("DSN-1"), "the node is asked for its own id, not the window's key");
    }

    [Fact]
    public async Task StartingADesignStaysOnThisWindowsNode()
    {
        var fleet = new Fleet();
        var reads = fleet.Reads();
        await fleet.ReadAsync(reads);
        fleet.Here.Clear();
        fleet.Far.Clear();

        await reads.StartAsync("a brief", TestContext.Current.CancellationToken);
        fleet.Far.Where(c => c.Verb != Verbs.Designs).ShouldBeEmpty("starting a design is this window's node's");
        fleet.Here.ShouldContain(c => c.Verb == Verbs.DesignNew);
    }

    [Fact]
    public async Task ADesignOfANodeWithNoGrantSaysWhichNodeInsteadOfGoingElsewhere()
    {
        var fleet = new Fleet { Grant = false };
        var reads = fleet.Reads();
        (await reads.SayAsync($"{De1.Key}/DSN-1", "hi", null, TestContext.Current.CancellationToken)).ShouldNotBeNull().ShouldContain("DE1");
        fleet.Here.ShouldBeEmpty();
    }
}
