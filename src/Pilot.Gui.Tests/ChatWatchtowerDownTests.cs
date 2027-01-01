using System.Collections.Immutable;
using DIR.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// How the chat and the Tasks panel show a watchtower that does not run (#2301): the node's words, a button that starts it now, and no
/// New watchtower while there is nothing to stop.
/// </summary>
public sealed class ChatWatchtowerDownTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 25, 9, 40, 12, TimeSpan.Zero);

    private static WatchtowerDown Down() => new()
    {
        Since = At.AddMinutes(-40), EndedBecause = "stopped with the node", StartsAt = At.AddHours(2), MessageStarts = true,
    };

    private static ChatPage Page(WatchtowerDown? down) => new()
    {
        Entries =
        [
            new() { Index = 0, Kind = TranscriptKind.User, Text = "let's launch a flight for issue 12", At = At.AddMinutes(-60) },
            new() { Index = 1, Kind = TranscriptKind.Assistant, Text = "Started **PIL12** for issue 12. Its planner is working.", At = At.AddMinutes(-59) },
        ],
        Total = 2,
        WatchtowerDown = down,
    };

    private static ChatView<RgbaImage> NewChat(RgbaImageRenderer renderer, ChatPage page)
    {
        var chat = new ChatView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        chat.Load = (_, _) => Task.FromResult(page);
        chat.OnSend = _ => Task.FromResult<string?>(null);
        chat.OnRestart = () => Task.FromResult<string?>(null);
        chat.OnStart = () => Task.FromResult<string?>(null);
        chat.Time = new FixedTime();
        // A made-up name: the header names whose watchtower it is, and a capture must not name this machine.
        chat.Nodes = new NodeFilter { Choices = [new NodeMark("node.sock", "node.sock", "DE1", Here: true)] };
        chat.Hold(page);
        return chat;
    }

    private static CardRow Card() => new()
    {
        Id = "c1", Bin = CardBin.ForYou, Kind = "landed", Subject = "flight/X", Title = "PIL20 landed", At = At, State = CardState.Open,
    };

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => At;
    }

    // What is said of Down() at the tests' moment, in the zone the pages show times in, without its spaces: prose is a leaf a word.
    private static string Said(WatchtowerDown down) => Squeezed(WatchtowerWords.Sentence(down, At, PageTime.Zone));

    private static string Squeezed(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    private static ImmutableArray<Layout.ArrangedNode<float>> Arranged(Layout.Node tree, RgbaImageRenderer renderer, float width, float height) =>
        Layout.Engine.Arrange(tree, new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

    private static string Text(ImmutableArray<Layout.ArrangedNode<float>> arranged) =>
        Squeezed(string.Concat(arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)));

    private static bool Has(ImmutableArray<Layout.ArrangedNode<float>> arranged, string action) =>
        arranged.Any(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == action);

    private static int Times(string text, string part) => (text.Length - text.Replace(part, "", StringComparison.Ordinal).Length) / part.Length;

    // Every place the sentence is drawn: its words whole (none wider than the box it got, so none is cut), inside the page, and 4.5:1 on the
    // fill they are drawn on. Returns how many places.
    private static int AssertWholeAndReadable(ImmutableArray<Layout.ArrangedNode<float>> arranged, RgbaImageRenderer renderer, string said, float width, float height)
    {
        var leaves = arranged.Select((a, i) => (a, i))
            .Where(x => x.a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.Trim().Length > 0)
            .Select(x => (Node: x.a, Index: x.i, Text: (Layout.Content.Text)((Layout.Node.Leaf)x.a.Node).Content))
            .ToList();
        var found = 0;
        for (var from = 0; from < leaves.Count; from++)
        {
            var run = "";
            var to = from;
            while (to < leaves.Count && run.Length < said.Length && said.StartsWith(run + Squeezed(leaves[to].Text.Value), StringComparison.Ordinal))
            {
                run += Squeezed(leaves[to++].Text.Value);
            }
            if (run != said)
            {
                continue;
            }
            found++;
            foreach (var leaf in leaves.Skip(from).Take(to - from))
            {
                var b = leaf.Node.Bounds;
                renderer.MeasureText(leaf.Text.Value.TrimEnd(), SessionsCapture.FontPath, leaf.Text.FontSize).Width.ShouldBeLessThanOrEqualTo(b.Width + 0.5f, $"'{leaf.Text.Value}' is cut");
                b.X.ShouldBeGreaterThanOrEqualTo(0f, leaf.Text.Value);
                (b.X + b.Width).ShouldBeLessThanOrEqualTo(width + 0.5f, leaf.Text.Value);
                b.Y.ShouldBeGreaterThanOrEqualTo(0f, leaf.Text.Value);
                (b.Y + b.Height).ShouldBeLessThanOrEqualTo(height + 0.5f, leaf.Text.Value);
                Contrast.Ratio(leaf.Text.Color, FillUnder(arranged, leaf.Index)).ShouldBeGreaterThanOrEqualTo(4.5, leaf.Text.Value);
            }
        }
        return found;
    }

    // The fill painted under a leaf: the last node up to it whose background is set and whose rect holds the leaf's.
    private static RGBAColor32 FillUnder(ImmutableArray<Layout.ArrangedNode<float>> arranged, int index)
    {
        var leaf = arranged[index].Bounds;
        for (var i = index; i >= 0; i--)
        {
            var b = arranged[i].Bounds;
            if (arranged[i].Node.Background is { } bg && b.X <= leaf.X + 0.5f && b.Y <= leaf.Y + 0.5f && b.X + b.Width >= leaf.X + leaf.Width - 0.5f && b.Y + b.Height >= leaf.Y + leaf.Height - 0.5f)
            {
                return bg;
            }
        }
        return Palette.Current.MenuBg;
    }

    private static void Click(ChatView<RgbaImage> chat, string action, int width = 1280)
    {
        chat.Render(new RectF32(0, 0, width, 800));
        var regions = new List<ClickableRegion>();
        chat.CollectPaintedRegions(regions);
        regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
    }

    [Theory]
    [InlineData(360, true)]
    [InlineData(360, false)]
    [InlineData(1280, true)]
    [InlineData(1280, false)]
    public void TheChatSaysSinceWhenWhyAndWhenItStartsWholeWithOnePressStartingIt(int width, bool dark)
    {
        using var standard = Palette.StandardForCapture(null, dark);
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var chat = NewChat(renderer, Page(Down()));
        var starts = 0;
        chat.OnStart = () =>
        {
            starts++;
            return Task.FromResult<string?>(null);
        };

        var arranged = Arranged(chat.Tree(), renderer, width, 800);

        var said = Said(Down());
        said.ShouldContain("since");
        said.ShouldContain("(pilotwasupdatedorrestarted)");
        said.ShouldContain("thenodestartsitat");
        AssertWholeAndReadable(arranged, renderer, said, width, 800).ShouldBe(1);
        Has(arranged, "chat:start").ShouldBeTrue();
        Has(arranged, "chat:restart").ShouldBeFalse("there is nothing to stop");
        var button = arranged.Single(a => a.Node.Hit is HitResult.ButtonHit { Action: "chat:start" }).Bounds;
        button.Width.ShouldBe(ChatView<RgbaImage>.StartSlotWidth, 0.5f);
        (button.X + button.Width).ShouldBeLessThanOrEqualTo(width);

        Click(chat, "chat:start", width);

        starts.ShouldBe(1);
        Text(Arranged(chat.Tree(), renderer, width, 800)).ShouldNotContain("Stopitandstartfresh");
    }

    [Fact]
    public void InATerminalTheRowHasItsWordsAndItsButtonToo()
    {
        using var renderer = new RgbaImageRenderer(800, 600);
        var chat = NewChat(renderer, Page(Down()));
        chat.Cells = true;
        chat.CellColumns = 100;

        var arranged = Layout.Engine.Arrange(chat.Tree(), new Rect<int>(0, 0, 100, 40), Console.Lib.CellMeasureContext.PixelAuthored);

        Squeezed(string.Concat(arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)))
            .ShouldContain(Said(Down()));
        var button = arranged.Single(a => a.Node.Hit is HitResult.ButtonHit { Action: "chat:start" }).Bounds;
        (button.X + button.Width).ShouldBeLessThanOrEqualTo(100);
        button.Height.ShouldBeGreaterThan(0);
    }

    [Fact]
    public void StartItNowReadsStartingWhileTheNodeHasItAndARefusalIsSaidUnderIt()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = NewChat(renderer, Page(Down()));
        var node = new TaskCompletionSource<string?>();
        var starts = 0;
        chat.OnStart = () =>
        {
            starts++;
            return node.Task;
        };

        Click(chat, "chat:start");
        var pending = Arranged(chat.Tree(), renderer, 1280, 800);

        Text(pending).ShouldContain("Starting…");
        Has(pending, "chat:start").ShouldBeFalse("no second press while the node has it");

        node.SetResult("a reboot was asked for");
        var refused = Arranged(chat.Tree(), renderer, 1280, 800);

        Text(refused).ShouldContain(Squeezed("a reboot was asked for"));
        starts.ShouldBe(1);
    }

    [Theory]
    [InlineData(360)]
    [InlineData(1280)]
    public void WhileAStartIsUnderWayItSaysSoAndOffersNoSecondStart(int width)
    {
        var starting = Down() with { Starting = true, StartsAt = null, MessageStarts = null };
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var chat = NewChat(renderer, Page(starting));

        var arranged = Arranged(chat.Tree(), renderer, width, 800);

        Said(starting).ShouldStartWith("Thewatchtowerisstarting");
        AssertWholeAndReadable(arranged, renderer, Said(starting), width, 800).ShouldBe(1);
        Has(arranged, "chat:start").ShouldBeFalse();
        Has(arranged, "chat:restart").ShouldBeFalse();
    }

    // A reboot asked for, or a node that keeps none: a start could only be refused, so there is none to press.
    [Fact]
    public void WhereNoStartCanBeHadTheWordsStandWithoutTheButton()
    {
        var held = Down() with { StartsAt = null, MessageStarts = null, WaitsFor = "a reboot was asked for, and the node starts it once that is done or cancelled" };
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = NewChat(renderer, Page(held));

        var arranged = Arranged(chat.Tree(), renderer, 1280, 800);

        AssertWholeAndReadable(arranged, renderer, Said(held), 1280, 800).ShouldBe(1);
        Has(arranged, "chat:start").ShouldBeFalse();
        Has(arranged, "chat:restart").ShouldBeFalse();
    }

    [Fact]
    public void WhileOneRunsTheHeaderHasNewWatchtowerWithItsConfirmAndThereIsNoRow()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = NewChat(renderer, Page(null));

        var arranged = Arranged(chat.Tree(), renderer, 1280, 800);

        Has(arranged, "chat:start").ShouldBeFalse();
        Text(arranged).ShouldNotContain("notrunning");
        Click(chat, "chat:restart");
        Has(Arranged(chat.Tree(), renderer, 1280, 800), "chat:restart-yes").ShouldBeTrue();

        // It ends while the ask is open: nothing is left to stop, and the ask does not come back with the next one.
        chat.Hold(Page(Down()));
        var down = Arranged(chat.Tree(), renderer, 1280, 800);
        Has(down, "chat:restart-yes").ShouldBeFalse();
        Has(down, "chat:restart").ShouldBeFalse();
        Has(down, "chat:start").ShouldBeTrue();

        // It runs again: the row goes by itself.
        chat.Hold(Page(null));
        var back = Arranged(chat.Tree(), renderer, 1280, 800);
        Has(back, "chat:start").ShouldBeFalse();
        Has(back, "chat:restart").ShouldBeTrue();
        Has(back, "chat:restart-yes").ShouldBeFalse();
    }

    [Fact]
    public async Task AnotherNodesChatShowsTheWordsWithoutTheButton()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = NewChat(renderer, Page(null));
        var other = new NodeMark("10.0.0.9:47731", "10.0.0.9:47731", "DE1", Here: false);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.LoadOn = (_, _, _) => Task.FromResult(Page(Down()));
        chat.OnSendOn = (_, _) => Task.FromResult<string?>(null);
        chat.SwitchTo(other);
        chat.Fed = (_, _) => read.TrySetResult();
        chat.Open();
        await read.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        chat.Close();

        var arranged = Arranged(chat.Tree(), renderer, 1280, 800);

        AssertWholeAndReadable(arranged, renderer, Said(Down()), 1280, 800).ShouldBe(1);
        Has(arranged, "chat:start").ShouldBeFalse("a message there starts it");
    }

    private static SessionRow EndedTower() => new()
    {
        Id = "bbbb0002", SessionId = "bbbb0002-0000-4000-8000-000000000000", Name = "se1-watchtower", Kind = SessionKind.Background, Cwd = "/w",
        Role = SessionRole.Watchtower, State = SessionState.Ended, ContextTokens = 50_000, ContextWindow = 200_000, SpendWeighted = 0, StartedAt = At.AddHours(-3),
    };

    private static CardsView<RgbaImage> NewPanel(RgbaImageRenderer renderer) =>
        new(renderer) { FontPath = SessionsCapture.FontPath, CanTell = true, Clock = () => At };

    [Theory]
    [InlineData(260, true, false)]
    [InlineData(260, false, true)]
    [InlineData(400, true, true)]
    [InlineData(400, false, false)]
    public void TheHeadAndTheFootOfTheTasksPanelSayTheChatsWords(int width, bool dark, bool endedRow)
    {
        using var standard = Palette.StandardForCapture(null, dark);
        using var renderer = new RgbaImageRenderer((uint)width, 900);
        var screen = CardsScreen.From([Card()], endedRow ? [EndedTower()] : []) with { Down = Down() };

        var arranged = Arranged(NewPanel(renderer).Tree(screen), renderer, width, 900);

        AssertWholeAndReadable(arranged, renderer, Said(Down()), width, 900).ShouldBe(2);
        var text = Text(arranged);
        Times(text, Said(Down())).ShouldBe(2);
        text.ShouldNotContain("resting");
        text.ShouldNotContain("amessagestartsone");
        text.ShouldContain("Watchtower");
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }

    [Fact]
    public void ANodeThatSaysNothingOfItShowsThePagesAsToday()
    {
        using var renderer = new RgbaImageRenderer(400, 900);
        var panel = Text(Arranged(NewPanel(renderer).Tree(CardsScreen.From([Card()])), renderer, 400, 900));
        var chat = Arranged(NewChat(renderer, Page(null)).Tree(), renderer, 400, 900);

        panel.ShouldContain("notrunning");
        panel.ShouldContain(Squeezed("no watchtower is running; a message starts one"));
        Has(chat, "chat:restart").ShouldBeTrue();
        Has(chat, "chat:start").ShouldBeFalse();
    }

    [Fact]
    public async Task TheNodeRowsWordsReachTheTasksPanel()
    {
        var node = new FakeNode();
        var info = new NodeInfo
        {
            WireVersion = NodeWire.Version, Version = "2.0.9", MachineName = "DESKTOP-7", MachinePrefix = "SE1", ProcessId = 1, StartedAt = At,
            DataFolder = "/d", SocketPath = "/s", Stream = "s-1",
        };
        await using var feed = new NodeFeed(node.Open, "node.sock", TimeSpan.Zero, nodeInfo: _ => Task.FromResult(info));
        var known = FakeNode.Known(feed);
        feed.Start();
        await known;
        await node.Opened(1);
        await node.SendApplied(Live.Snapshot(1, "s-1"));
        feed.Cards().Down.ShouldBeNull();

        await node.SendApplied(new NodeChangedEvent { Seq = 2, At = At, Row = new NodeRow { Watchtower = new WatchtowerHealth { Down = Down() } } });

        feed.Cards().Down.ShouldBe(Down());
        var merged = FleetPages.Merge([(new NodeMark("node.sock", "node.sock", "SE1", Here: true), feed)], new NodeFilter(), At).Cards;
        merged.Down.ShouldBe(Down());
        merged.Without(new HashSet<(string?, string)>()).Down.ShouldBe(Down());
        // A panel held under the pointer keeps the words it showed, so the cards under them do not move.
        merged.HeldTo(merged with { Down = null }).Screen.Down.ShouldBeNull();
    }

    // Where a person asks for pictures: PILOT_TEST_CAPTURE as ChatTests takes it, else a job's artifacts folder.
    private static string? CaptureFolder() =>
        Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } file ? Path.GetDirectoryName(file) ?? "."
        : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } job ? job : null;

    [Fact]
    public void CapturesOfTheChatAndTheTasksPanelWithNoWatchtower()
    {
        if (CaptureFolder() is not { } folder)
        {
            return;
        }
        Directory.CreateDirectory(folder);
        foreach (var (mode, dark) in new[] { ("dark", true), ("light", false) })
        {
            using var standard = Palette.StandardForCapture(null, dark);
            foreach (var (width, height) in new[] { (360, 640), (1280, 720) })
            {
                using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                var chat = NewChat(renderer, Page(Down()));
                chat.Render(new RectF32(0, 0, width, height));
                File.WriteAllBytes(Path.Combine(folder, $"chat-down-{mode}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
            }
            foreach (var width in new[] { 260, 400 })
            {
                const int height = 420;
                using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                var view = NewPanel(renderer);
                view.Render(CardsScreen.From([Card()]) with { Down = Down() }, new RectF32(0, 0, width, height));
                File.WriteAllBytes(Path.Combine(folder, $"tasks-down-{mode}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
            }
        }
    }
}
