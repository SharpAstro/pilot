using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// pilot#2229: the title of a card about a job (subject <c>job/&lt;id&gt;</c>) is the link to that job. The Background tasks page opens with its row
/// selected and in view, on the node the card is from; a job the feed does not hold is asked from the history, and one that is not there is said once.
/// In memory against a fake node, as <see cref="FeedHistoryTests"/>.
/// </summary>
public sealed class JobCardLinkTests : IAsyncDisposable
{
    private const string Peer = "10.0.0.2:7000";
    private const int Running = 40;

    private readonly FakeNode _node = new();
    private readonly List<NodeFeed> _feeds = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var feed in _feeds)
        {
            await feed.DisposeAsync();
        }
    }

    private NodeFeed Feed(FakeNode node, string prefix = "SE1", TimeSpan retry = default)
    {
        var feed = new NodeFeed(node.Open, "node.sock", retry, nodeInfo: _ => Task.FromResult(new NodeInfo
        {
            WireVersion = NodeWire.Version, Version = "2.0.9", MachineName = "DESKTOP-7", MachinePrefix = prefix, ProcessId = 1, StartedAt = Live.At,
            DataFolder = "/d", SocketPath = "/s", Stream = "s-1",
        }), inPlay: true);
        _feeds.Add(feed);
        return feed;
    }

    private async Task<NodeFeed> Connected()
    {
        var feed = Feed(_node);
        feed.SayPage(ClientPages.Home);
        feed.Start();
        await _node.Opened(1);
        await _node.SaidPage(1);
        return feed;
    }

    private static JobRow Job(string id, JobState state) => new()
    {
        Id = id, Command = "dotnet test", Cwd = "/repo", State = state, LogPath = $"/logs/{id}.log", Timeout = TimeSpan.FromMinutes(30),
        StartedAt = Live.At.AddHours(-3), EndedAt = state is JobState.Running ? null : Live.At.AddHours(-2),
    };

    private static CardRow Card(string id, string job, string kind = "job-long") => new()
    {
        Id = id, Bin = CardBin.Ring, Kind = kind, Subject = Verbs.JobTarget(job), State = CardState.Open, At = Live.At,
        Title = "alpha1 bravo2 charlie3 delta4 echo5",
    };

    private static JobRow[] Many(params JobRow[] more) => [.. Enumerable.Range(0, Running).Select(i => Job($"r{i:00}", JobState.Running)), .. more];

    private SnapshotEvent Snapshot(JobRow[] jobs, params CardRow[] cards) =>
        Live.Snapshot(1, "s-1", Live.Row("a", "alpha", SessionState.Working)) with { Jobs = jobs, Cards = cards };

    private static FleetWatch NoOtherNode() => new(_ => throw new InvalidOperationException("no other node in this test"));

    private static HitResult.ButtonHit TitleHit(string card) => new($"card:{card}:title");

    /// <summary>A window over <c>here</c> and a <see cref="FleetWatch"/>, wired as Program wires the GUI's.</summary>
    private sealed class Window : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new(1000, 700);
        private readonly NodeFeed _here;
        private readonly FleetWatch _fleet;

        public Window(NodeFeed here, FleetWatch fleet, bool history = true)
        {
            _here = here;
            _fleet = fleet;
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath, Clock = () => Now };
            Chrome.LinkCardTranscripts(() => Pages.Sessions, () => Pages.Flights, jobs: () => Pages.Jobs);
            Chrome.OnNeedHistory = () =>
            {
                here.NeedHistory();
                fleet.NeedHistory();
            };
            if (history)
            {
                Chrome.HistoryHere = () => here.HistoryHere && fleet.HistoryHere;
            }
            Chrome.Show(PilotPage.Home);
            Chrome.Notifications.Open = true;
        }

        public DateTimeOffset Now { get; set; } = Live.At;

        public PilotChrome<RgbaImage> Chrome { get; }

        public FleetPages PagesAt(DateTimeOffset at) => _fleet.Pages("here", _here, Chrome.Nodes, at);

        public FleetPages Pages => PagesAt(Now);

        public void Draw()
        {
            for (var i = 0; i < 2; i++)
            {
                var pages = Pages;
                Chrome.Render(pages.Sessions, pages.Flights, pages.Cards, pages.Jobs, new RectF32(0, 0, 1000, 700));
            }
        }

        /// <summary>Presses the card's title where the panel painted it.</summary>
        public void PressTitle(string card)
        {
            var regions = new List<ClickableRegion>();
            Chrome.Cards.CollectPaintedRegions(regions);
            var title = regions.First(r => r.Result == TitleHit(card));
            title.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        }

        public string? SelectedJob => Chrome.Jobs.Selected is var i and >= 0 && i < Chrome.Jobs.Shown.Count ? Chrome.Jobs.Shown[i] : null;

        /// <summary>Whether the selected row is painted whole inside the list's viewport.</summary>
        public bool SelectedInView()
        {
            var regions = new List<ClickableRegion>();
            Chrome.Jobs.CollectPaintedRegions(regions);
            var view = Chrome.Jobs.ListViewport;
            return regions.Any(r => r.Result is HitResult.ListItemHit { ListId: JobsView<RgbaImage>.ListId } hit && hit.Index == Chrome.Jobs.Selected
                && r.Y >= view.Y - 1f && r.Y + r.Height <= view.Y + view.Height + 1f);
        }

        public IEnumerable<string> Toasts => Chrome.Notifications.History.Select(n => n.Title);

        public void Dispose() => _renderer.Dispose();
    }

    [Theory]
    [InlineData("job-long")]
    [InlineData("job-idle")]
    [InlineData("job-bench-busy")]
    [InlineData("job-told-unanswered")]
    [InlineData("job-untold")]
    [InlineData("job-kept-ended")]
    public async Task TheWholeTitleOfAJobCardOpensItsRowBelowTheFoldAndOutOfPlay(string kind)
    {
        await using var fleet = NoOtherNode();
        var here = await Connected();
        var card = Card("c1", "j99", kind);
        card.Link.ShouldBeNull();
        // Ended hours ago: In play leaves it out, and forty running jobs stand above it.
        await _node.SendApplied(Snapshot(Many(Job("j99", JobState.Succeeded)), card));
        using var window = new Window(here, fleet);
        window.Draw();

        var arranged = Layout.Engine.Arrange(window.Chrome.Cards.Tree(CardsScreen.From([card])), new Rect<float>(0, 0, 420, 1200),
            new PixelMeasureContext<RgbaImage>(new RgbaImageRenderer(1, 1), SessionsCapture.FontPath, 1f));
        var words = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && card.Title.Split(' ').Contains(t.Value.Trim())).ToList();
        words.Count.ShouldBe(5);
        words.ShouldAllBe(a => a.Node.Hit == TitleHit("c1"));

        window.PressTitle("c1");
        window.Draw();

        window.Chrome.Page.ShouldBe(PilotPage.Jobs);
        window.SelectedJob.ShouldBe("j99");
        window.SelectedInView().ShouldBeTrue();
        window.Chrome.Notifications.Open.ShouldBeFalse("an undocked bar would hide the page");
        window.Chrome.CanGoBack.ShouldBeTrue();
        window.Chrome.Back();
        window.Chrome.Page.ShouldBe(PilotPage.Home);
    }

    [Fact]
    public async Task OfTwoNodesWithTheSameJobIdTheCardsNodeIsSelectedEvenWhenThePickLeftItOut()
    {
        var peer = new FakeNode();
        await using var fleet = new FleetWatch(_ => Feed(peer));
        var here = await Connected();
        fleet.Know([(Peer, "DE1")]);
        await peer.Opened(1);
        await _node.SendApplied(Snapshot([Job("j7", JobState.Running)]));
        await peer.SendApplied(Live.Snapshot(1, "s-2", Live.Row("b", "beta", SessionState.Working)) with { Jobs = [Job("j7", JobState.Running)], Cards = [Card("c2", "j7")] });
        using var window = new Window(here, fleet);
        window.Draw();
        var mark = window.Chrome.Nodes.Choices.Single(c => !c.Here);

        var regions = new List<ClickableRegion>();
        window.Chrome.Cards.CollectPaintedRegions(regions);
        var title = regions.First(r => r.Result == TitleHit("c2"));
        window.Chrome.Nodes.Pick(window.Chrome.Nodes.Choices.Single(c => c.Here).Key, InputModifier.None);
        title.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        window.Draw();

        window.Chrome.Nodes.All.ShouldBeTrue("the pick of this node alone would hide the card's job");
        window.SelectedJob.ShouldBe($"{mark.Key}/j7");
        window.SelectedInView().ShouldBeTrue();
    }

    [Fact]
    public async Task ACardAboutAJobHandedToAPeerSelectsThePeersRowOfIt()
    {
        var peer = new FakeNode();
        await using var fleet = new FleetWatch(_ => Feed(peer, "DE1"));
        var here = await Connected();
        fleet.Know([(Peer, "DE1")]);
        await peer.Opened(1);
        var mirror = Job("j3", JobState.Running) with { Node = "DE1", RemoteId = "j5" };
        await _node.SendApplied(Snapshot([mirror], Card("c3", "j3")));
        await peer.SendApplied(Live.Snapshot(1, "s-2", Live.Row("b", "beta", SessionState.Working)) with { Jobs = [Job("j5", JobState.Running)] });
        using var window = new Window(here, fleet);
        window.Draw();
        var mark = window.Chrome.Nodes.Choices.Single(c => !c.Here);

        window.PressTitle("c3");
        window.Draw();

        window.SelectedJob.ShouldBe($"{mark.Key}/j5");
        window.Toasts.ShouldNotContain(t => t.Contains("is not listed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheJobAStrayCardOfAPeerNamesOpensThatPeersRow()
    {
        var peer = new FakeNode();
        await using var fleet = new FleetWatch(_ => Feed(peer, "DE1"));
        var here = await Connected();
        fleet.Know([(Peer, "DE1")]);
        await peer.Opened(1);
        await _node.SendApplied(Snapshot([Job("j7", JobState.Running)]));
        var stray = new CardRow
        {
            Id = "c4", Bin = CardBin.ForYou, Kind = "stray-process", Subject = "process:18244@1", State = CardState.Open, At = Live.At,
            Title = "Stray dotnet 18244 of job j7 is still running",
        };
        await peer.SendApplied(Live.Snapshot(1, "s-2", Live.Row("b", "beta", SessionState.Working)) with { Jobs = [Job("j7", JobState.Succeeded)], Cards = [stray] });
        using var window = new Window(here, fleet);
        window.Draw();
        var mark = window.Chrome.Nodes.Choices.Single(c => !c.Here);

        var regions = new List<ClickableRegion>();
        window.Chrome.Cards.CollectPaintedRegions(regions);
        regions.First(r => r.Result == new HitResult.ButtonHit("card:c4:job")).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        window.Draw();

        window.Chrome.Page.ShouldBe(PilotPage.Jobs);
        window.SelectedJob.ShouldBe($"{mark.Key}/j7");
    }

    [Fact]
    public async Task AnEndedJobIsSelectedWhenTheHistoryBringsIt()
    {
        await using var fleet = NoOtherNode();
        var here = await Connected();
        await _node.SendApplied(Snapshot(Many(), Card("c1", "j-old")));
        using var window = new Window(here, fleet);
        window.Draw();

        window.PressTitle("c1");
        window.Chrome.Page.ShouldBe(PilotPage.Jobs);
        await _node.Asked(1);
        window.Draw();
        window.SelectedJob.ShouldNotBe("j-old");
        window.Toasts.ShouldBeEmpty("the history is still coming");

        await _node.SendApplied(new SnapshotHistoryEvent { Seq = 2, At = Live.At, Page = 0, Last = true, Jobs = [Job("j-old", JobState.Succeeded)] });
        window.Draw();
        window.SelectedJob.ShouldBe("j-old");
        window.SelectedInView().ShouldBeTrue();
        window.Toasts.ShouldBeEmpty();
    }

    [Fact]
    public async Task AJobTheHistoryDoesNotBringIsSaidOnceAndNeverFromABuildOlderThanTheClick()
    {
        await using var fleet = NoOtherNode();
        var here = await Connected();
        await _node.SendApplied(Snapshot([Job("j-run", JobState.Running)], Card("c1", "j-gone")));
        using var window = new Window(here, fleet);
        window.Draw();
        // The history is here already, so a build made before the click says nothing is coming either.
        here.NeedHistory();
        await _node.Asked(1);
        await _node.SendApplied(new SnapshotHistoryEvent { Seq = 2, At = Live.At, Page = 0, Last = true, Jobs = [] });
        var older = window.PagesAt(Live.At).Jobs;
        older.HistoryComing.ShouldBeFalse();

        window.Now = Live.At.AddSeconds(1);
        window.PressTitle("c1");
        window.Chrome.SettleAwaitedJob(older);
        window.Toasts.ShouldBeEmpty();

        window.Draw();
        window.Draw();
        window.Toasts.Where(t => t.Contains("j-gone", StringComparison.Ordinal)).Count().ShouldBe(1);
        window.Chrome.Notifications.History.Single(n => n.Title.Contains("j-gone", StringComparison.Ordinal)).Text.ShouldContain("no longer lists job j-gone");
    }

    [Fact]
    public async Task WithNoHistoryToAskForAMissingJobIsSaidAtOnce()
    {
        await using var fleet = NoOtherNode();
        var here = await Connected();
        await _node.SendApplied(Snapshot([Job("j-run", JobState.Running)], Card("c1", "j-gone")));
        using var window = new Window(here, fleet, history: false);
        window.Draw();

        window.PressTitle("c1");

        window.Toasts.ShouldHaveSingleItem().ShouldContain("j-gone");
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task AJumpAsksForAtMostOneMoreFrameEvenWhenItsJobGoesBeforeTheScroll(bool removed, int asks)
    {
        await using var fleet = NoOtherNode();
        var here = await Connected();
        await _node.SendApplied(Snapshot([Job("j7", JobState.Running)], Card("c1", "j7")));
        using var window = new Window(here, fleet);
        window.Draw();
        var asked = 0;
        window.Chrome.Jobs.Changed = () => asked++;

        window.PressTitle("c1");
        asked = 0;
        if (removed)
        {
            await _node.SendApplied(new JobsRemovedEvent { Seq = 2, At = Live.At, Ids = ["j7"] });
        }
        for (var i = 0; i < 10; i++)
        {
            window.Draw();
        }

        asked.ShouldBe(asks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheJobACardOpenedKeepsTheSelectionWhenAnotherStartsAbove(bool everything)
    {
        await using var fleet = NoOtherNode();
        var here = await Connected();
        await _node.SendApplied(Snapshot(Many(Job("j99", JobState.Succeeded)), Card("c1", "j99")));
        using var window = new Window(here, fleet);
        if (everything)
        {
            window.Chrome.Play.ShowEverything();
        }
        window.Draw();
        window.PressTitle("c1");
        window.Draw();
        window.SelectedJob.ShouldBe("j99");

        await _node.SendApplied(new JobAddedEvent { Seq = 2, At = Live.At, Job = Job("rnew", JobState.Running) with { StartedAt = Live.At } });
        window.Draw();

        window.Chrome.Jobs.Shown[0].ShouldBe("rnew");
        window.SelectedJob.ShouldBe("j99");
    }

    [Fact]
    public async Task AJobOfAPeerThatDroppedBeforeItsHistoryCameIsSaidUnreachableNotForgotten()
    {
        var peer = new FakeNode();
        // An hour between tries: the dropped stream stays down for the rest of the test without a wait on the clock.
        NodeFeed? peerFeed = null;
        await using var fleet = new FleetWatch(_ => peerFeed = Feed(peer, "DE1", TimeSpan.FromHours(1)));
        var here = await Connected();
        fleet.Know([(Peer, "DE1")]);
        await peer.Opened(1);
        await _node.SendApplied(Snapshot([Job("j7", JobState.Running)]));
        await peer.SendApplied(Live.Snapshot(1, "s-2", Live.Row("b", "beta", SessionState.Working)) with { Jobs = [], Cards = [Card("c2", "j-old")] });
        using var window = new Window(here, fleet);
        window.Draw();
        window.PressTitle("c2");
        await peer.Asked(1);
        // This node's history is asked too: it comes, and the peer's does not.
        await _node.Asked(1);
        await _node.SendApplied(new SnapshotHistoryEvent { Seq = 2, At = Live.At, Page = 0, Last = true, Jobs = [] });

        var down = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var feed = peerFeed.ShouldNotBeNull();
        feed.Changed += () =>
        {
            if (!feed.Reach.Connected)
            {
                down.TrySetResult();
            }
        };
        peer.Refuse = new HttpRequestException("no route to host");
        peer.Close();
        await down.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        window.Draw();

        var said = window.Chrome.Notifications.History.Single(n => n.Title.Contains("j-old", StringComparison.Ordinal)).Text;
        said.ShouldContain("DE1 cannot be reached");
        said.ShouldNotContain("no longer lists");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void TheClosedRowsTitleLinkReadsAtAAOnItsFillAndLit(bool dark, bool night)
    {
        using var theme = Palette.StandardForCapture(null, dark);
        using var renderer = new RgbaImageRenderer(1, 1);
        Palette.Use(new NightSwitch { On = night }, renderer);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, OnJob = (_, _) => { } };
        var card = Card("c1", "j1") with { State = CardState.Closed };

        var arranged = Layout.Engine.Arrange(view.FullCard(card, null, closed: true), new Rect<float>(0, 0, 900, 200),
            new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

        var fill = arranged.OrderBy(a => a.Depth).First(a => a.Node.Background is not null).Node.Background.GetValueOrDefault();
        var words = arranged.Where(a => a.Node.Hit == TitleHit("c1")).Select(a => a.Node).OfType<Layout.Node.Leaf>().ToList();
        words.ShouldNotBeEmpty();
        foreach (var word in words)
        {
            var ink = word.Content.ShouldBeOfType<Layout.Content.Text>().Color;
            Contrast.Ratio(ink, fill).ShouldBeGreaterThanOrEqualTo(Contrast.AA);
            Contrast.Ratio(ink, word.HoverBackground ?? word.HitHoverBackground ?? fill).ShouldBeGreaterThanOrEqualTo(Contrast.AA);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InTheTerminalThePressOpensSettlesAndScrollsWithoutRender(bool brought)
    {
        const int columns = 160;
        const int rows = 44;
        await using var fleet = NoOtherNode();
        var here = await Connected();
        var card = Card("c1", "j99");
        await _node.SendApplied(Snapshot(Many(), card));
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel));
        var now = Live.At;
        chrome.Clock = () => now;
        FleetPages Pages() => fleet.Pages("here", here, chrome.Nodes, now);
        chrome.LinkCardTranscripts(() => Pages().Sessions, () => Pages().Flights, jobs: () => Pages().Jobs);
        chrome.OnNeedHistory = here.NeedHistory;
        chrome.HistoryHere = () => here.HistoryHere;
        chrome.ForTerminal();
        chrome.WithoutScrollBars();

        var cards = CardsScreen.From([card]);
        var tree = TerminalFrame.Build(TerminalRail.Tree(PilotPage.Home, GlyphMode.Emoji, null, null, now, _ => { }, null, columns),
            Layout.Builder.Spacer(), chrome.Cards.Tree(cards), columns, rows, CellMeasureContext.PixelAuthored);
        tree.First(a => a.Node.Hit == TitleHit("c1")).Node.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        await _node.Asked(1);

        System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<int>> Frame()
        {
            var pages = Pages();
            chrome.SettleAwaitedJob(pages.Jobs);
            chrome.ObserveEvents(pages.Jobs, pages.Flights, null, now);
            return TerminalFrame.Build(TerminalRail.Tree(PilotPage.Jobs, GlyphMode.Emoji, null, null, now, _ => { }, null, columns),
                chrome.Jobs.Tree(pages.Jobs, columns * 8f), Layout.Builder.Spacer(), columns, rows, CellMeasureContext.PixelAuthored);
        }

        Frame();
        chrome.Notifications.History.ShouldBeEmpty("the history is still coming");
        await _node.SendApplied(new SnapshotHistoryEvent { Seq = 2, At = Live.At, Page = 0, Last = true, Jobs = brought ? [Job("j99", JobState.Succeeded)] : [] });
        now = Live.At.AddSeconds(1);
        Frame();
        var shown = Frame();

        if (!brought)
        {
            chrome.Notifications.History.Select(n => n.Title).ShouldHaveSingleItem().ShouldContain("j99");
            return;
        }
        chrome.Jobs.Shown[chrome.Jobs.Selected].ShouldBe("j99");
        var view = chrome.Jobs.ListViewport;
        shown.ShouldContain(a => a.Node.Hit == new HitResult.ListItemHit(JobsView<RgbaImage>.ListId, chrome.Jobs.Selected)
            && a.Bounds.Y >= view.Y && a.Bounds.Y + a.Bounds.Height <= view.Y + view.Height);
        chrome.Notifications.History.ShouldBeEmpty();
    }
}
