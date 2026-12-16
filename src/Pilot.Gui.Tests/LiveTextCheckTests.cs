using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The running GUI's text check (<see cref="LiveTextCheck"/>): a page reports its arranged nodes through its widget, the check
/// runs once for each page, size and DPI, and a fault raises one for-you card through the command sink, once for a page.
/// </summary>
public sealed class LiveTextCheckTests
{
    // A page whose two texts share the window's top-left corner: the overlap the check must see.
    private sealed class OverlappingPage(Renderer<RgbaImage> renderer) : PilotWidgetBase<RgbaImage>(renderer)
    {
        public bool Overlap { get; set; } = true;

        public void Render(RectF32 bounds)
        {
            BeginFrame();
            var top = Overlap
                ? Layout.Builder.Text("Flying: PIL380 live-report", 16f).RowH(28f)
                : Layout.Builder.Spacer().RowH(28f);
            RenderLayout(Layout.Builder.Overlay(Layout.Builder.Text("Waiting on you: three cards", 16f).RowH(28f), top).Stretch(), bounds);
        }
    }

    // A clock the test moves: the check's re-look interval reads it.
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private static (OverlappingPage Page, LiveTextCheck Check, List<CommandRequest> Sent, List<string> Logged, RgbaImageRenderer Renderer) Setup(string name = "overlapping")
    {
        var renderer = new RgbaImageRenderer(900, 600);
        var page = new OverlappingPage(renderer) { FontPath = SessionsCapture.FontPath };
        var sent = new List<CommandRequest>();
        var logged = new List<string>();
        var check = new LiveTextCheck { Send = (request, _) => sent.Add(request), Log = logged.Add, Time = new Clock() };
        page.Arranged = nodes => check.Observe(name, nodes, page.DpiScale);
        return (page, check, sent, logged, renderer);
    }

    [Fact]
    public void APageThatDrawsTextOverTextRaisesOneCardWithTheFaultLine()
    {
        var (page, check, sent, logged, renderer) = Setup();
        using var r = renderer;
        page.Render(new RectF32(0, 0, 900, 600));

        var raise = sent.ShouldHaveSingleItem();
        raise.Verb.ShouldBe(Verbs.Raise);
        raise.Target.ShouldBe(Verbs.NodeTarget);
        raise.Who.ShouldBe("gui");
        raise.Args.ShouldNotBeNull().Length.ShouldBe(3);
        raise.Args[0].ShouldBe("for-you");
        raise.Args[1].ShouldBe("GUI drew text over text on overlapping");
        raise.Args[2].ShouldContain("overlap: 'Waiting on you: three cards'");
        raise.Args[2].ShouldContain("is drawn over 'Flying: PIL380 live-report'");
        raise.Args[2].ShouldContain("page 900x600 at DPI 1");
        logged.ShouldHaveSingleItem();
        check.Checks.ShouldBe(1);
    }

    [Fact]
    public void ARenderAtTheSameSizeAndDpiChecksAndRaisesNothingMore()
    {
        var (page, check, sent, _, renderer) = Setup();
        using var r = renderer;
        for (var i = 0; i < 5; i++)
        {
            page.Render(new RectF32(0, 0, 900, 600));
        }

        sent.Count.ShouldBe(1);
        check.Checks.ShouldBe(1);
    }

    [Fact]
    public void ANewSizeOrDpiChecksAgainButAPageRaisesAtMostOneCardPerRun()
    {
        var (page, check, sent, logged, renderer) = Setup();
        using var r = renderer;
        page.Render(new RectF32(0, 0, 900, 600));
        page.Render(new RectF32(0, 0, 700, 600));
        page.DpiScale = 1.5f;
        page.Render(new RectF32(0, 0, 700, 600));

        check.Checks.ShouldBe(3);
        logged.Count.ShouldBe(3);
        sent.Count.ShouldBe(1);
    }

    [Fact]
    public void AnOverlapThatArrivesAfterACleanFirstFrameAtTheSameSizeAndDpiRaisesExactlyOneCard()
    {
        var (page, check, sent, logged, renderer) = Setup();
        using var r = renderer;
        // The page's first frame is empty (a loading page); its rows arrive later at the same size and DPI.
        page.Overlap = false;
        page.Render(new RectF32(0, 0, 900, 600));
        sent.ShouldBeEmpty();
        page.Overlap = true;
        // Looked at again only after the interval, never in the frames just after.
        page.Render(new RectF32(0, 0, 900, 600));
        check.Checks.ShouldBe(1);
        ((Clock)check.Time).Advance(LiveTextCheck.MinRecheck);
        for (var i = 0; i < 3; i++)
        {
            page.Render(new RectF32(0, 0, 900, 600));
        }

        sent.ShouldHaveSingleItem().Args.ShouldNotBeNull()[1].ShouldBe("GUI drew text over text on overlapping");
        logged.ShouldHaveSingleItem();
        check.Checks.ShouldBe(2);
    }

    [Fact]
    public async Task ATickingTimeOnAPageIsNotAChangeOfItsWordsAndIsCheckedOnce()
    {
        using var renderer = new RgbaImageRenderer(900, 900);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = 1f };
        var clock = new Clock();
        chrome.TextCheck.Time = clock;
        // The page's read liveness is stamped on the wall clock whatever `now` is passed, so a pinned `now` would not silence the read; the real time is only a habit here.
        var now = DateTimeOffset.UtcNow;
        chrome.Settings.Load = _ => Task.FromResult(new SettingsPage { File = "settings.json", Settings = [] });
        chrome.Settings.LoadChecks = (_, _) => Task.FromResult(new SetupChecks
        {
            CheckedAt = now,
            Checks = [new SetupCheck { Key = "autostart", Title = "Start with Windows", Ok = true, Line = "a Run entry starts the node" }],
        });
        chrome.Show(PilotPage.Settings);
        var bounds = new RectF32(0, 0, 900, 900);
        // The page and its checks arrive after the first frame, as they do from the node.
        for (var i = 0; i < 200 && (chrome.Settings.Page is null || chrome.Settings.Checks is null); i++)
        {
            chrome.Settings.Render(now, bounds);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        chrome.Settings.Checks.ShouldNotBeNull();
        chrome.Settings.Render(now, bounds);
        var checks = chrome.TextCheck.Checks;

        // The Settings page says "checked Ns ago": its now moves a second a frame, as the chrome's does.
        for (var i = 1; i <= 30; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            chrome.Settings.Render(now.AddSeconds(i), bounds);
        }

        chrome.TextCheck.Checks.ShouldBe(checks);
    }

    [Fact]
    public void TheCardNamesTheWindowAndThePageAreaWhereTheHostGivesTheWindow()
    {
        var (page, check, sent, _, renderer) = Setup();
        using var r = renderer;
        check.Window = (1300, 900);
        page.Render(new RectF32(0, 0, 900, 600));

        sent.ShouldHaveSingleItem().Args.ShouldNotBeNull()[2].ShouldContain("window 1300x900, page 900x600 at DPI 1");
    }

    [Fact]
    public void AnOverlapPastTheFourHundredthLeafRaisesTheOneCard()
    {
        // A long transcript: a Markdown word is a leaf, so the lower rows are far past 400 leaves. The check reads them all.
        var opaque = new RGBAColor32(10, 10, 10, 255);
        var nodes = new List<Layout.ArrangedNode<float>> { new(Layout.Builder.Spacer(), new Rect<float>(0, 0, 900, 20000)) { Depth = 0 } };
        for (var i = 0; i < 1000; i++)
        {
            nodes.Add(new(Layout.Builder.Text($"word{i}", 12f, opaque), new Rect<float>(0, i * 16f, 80, 14)) { Depth = 1 });
        }
        nodes.Add(new(Layout.Builder.Text("late", 12f, opaque), new Rect<float>(0, 900 * 16f + 4, 80, 14)) { Depth = 1 });
        var sent = new List<CommandRequest>();
        var check = new LiveTextCheck { Send = (request, _) => sent.Add(request), Time = new Clock() };

        check.Observe("long", [.. nodes], 1.5f);
        check.Observe("long", [.. nodes], 1.5f);

        var raise = sent.ShouldHaveSingleItem();
        raise.Args.ShouldNotBeNull()[2].ShouldContain("'late'");
        raise.Args[2].ShouldContain("word900");
        check.Checks.ShouldBe(1, "the same size is checked once");
    }

    [Fact]
    public void ACleanPageRaisesNothing()
    {
        var (page, check, sent, logged, renderer) = Setup();
        using var r = renderer;
        page.Overlap = false;
        page.Render(new RectF32(0, 0, 900, 600));

        check.Checks.ShouldBe(1);
        sent.ShouldBeEmpty();
        logged.ShouldBeEmpty();
    }

    [Fact]
    public void TheCardCarriesThePageAsDrawnCutToThePagesRect()
    {
        // #423: the card's attachment is the faulty page drawn again from the same arranged nodes, the page's rect cut out of the frame.
        var renderer = new RgbaImageRenderer(900, 600);
        using var r = renderer;
        var page = new OverlappingPage(renderer) { FontPath = SessionsCapture.FontPath };
        var images = new List<PageImage?>();
        var ground = new RGBAColor32(0x10, 0x20, 0x30, 0xff);
        var check = new LiveTextCheck
        {
            Send = (_, image) => images.Add(image),
            Capture = (nodes, dpi) => PageCapture.Of(nodes, SessionsCapture.FontPath, dpi, ground),
            Time = new Clock(),
        };
        page.Arranged = nodes => check.Observe("overlapping", nodes, page.DpiScale);
        page.Render(new RectF32(100, 50, 700, 500));

        var image = images.ShouldHaveSingleItem().ShouldNotBeNull();
        (image.Width, image.Height).ShouldBe((700, 500), "the page's own rect, not the window's frame");
        image.Rgba.Length.ShouldBe(700 * 500 * 4);
        // The corners are the ground; the texts (drawn one over the other at the page's middle row) are ink on it.
        image.Rgba.AsSpan(0, 4).ToArray().ShouldBe(new byte[] { 0x10, 0x20, 0x30, 0xff });
        image.Rgba.AsSpan(((499 * 700) + 699) * 4, 4).ToArray().ShouldBe(new byte[] { 0x10, 0x20, 0x30, 0xff });
        var inked = 0;
        for (var at = 0; at < image.Rgba.Length; at += 4)
        {
            inked += image.Rgba[at] != 0x10 || image.Rgba[at + 1] != 0x20 || image.Rgba[at + 2] != 0x30 ? 1 : 0;
        }
        inked.ShouldBeGreaterThan(50, "the overlapping texts are in the picture");
    }

    [Fact]
    public void ACaptureThatThrowsStillRaisesTheCardWithNoPicture()
    {
        var renderer = new RgbaImageRenderer(900, 600);
        using var r = renderer;
        var page = new OverlappingPage(renderer) { FontPath = SessionsCapture.FontPath };
        var sent = new List<(CommandRequest Request, PageImage? Image)>();
        var logged = new List<string>();
        var check = new LiveTextCheck
        {
            Send = (request, image) => sent.Add((request, image)),
            Capture = (_, _) => throw new InvalidOperationException("no surface"),
            Log = logged.Add,
            Time = new Clock(),
        };
        page.Arranged = nodes => check.Observe("overlapping", nodes, page.DpiScale);
        page.Render(new RectF32(0, 0, 900, 600));

        sent.ShouldHaveSingleItem().Image.ShouldBeNull();
        logged.ShouldContain(l => l.Contains("could not capture the overlapping page") && l.Contains("no surface"));
    }

    [Fact]
    public void WithNoNodeToSendThroughAFaultIsOnlyLogged()
    {
        var (page, check, _, logged, renderer) = Setup();
        using var r = renderer;
        check.Send = null;
        page.Render(new RectF32(0, 0, 900, 600));

        logged.ShouldHaveSingleItem().ShouldContain("overlap:");
    }

    [Fact]
    public void ACleanHomeInTheChromeRaisesNoCard()
    {
        using var renderer = new RgbaImageRenderer(1300, 900);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = 1f };
        var sent = new List<CommandRequest>();
        chrome.TextCheck.Send = (request, _) => sent.Add(request);
        var data = PageData.For("sample");
        chrome.Show(PilotPage.Home);
        for (var i = 0; i < 3; i++)
        {
            chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, new RectF32(0, 0, 1300, 900), data.Machines);
        }

        sent.ShouldBeEmpty();
        // Home and the toast layer were each checked, once or twice while the window settles: the steady window is not checked each frame.
        chrome.TextCheck.Checks.ShouldBeGreaterThan(0);
        chrome.TextCheck.Checks.ShouldBeLessThanOrEqualTo(3);
    }
}
