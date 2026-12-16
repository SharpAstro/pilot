using System.Numerics;
using System.Text;
using Console.Lib;
using DIR.Lib;
using DIR.Lib.Notifications;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// The toasts of the collapsed For you bar (PIL1184), on DIR.Lib's notifications component and a stepped clock (every render is given its
/// time, nothing waits): a ringing card is a staying toast until pressed or dismissed; a job that ended is a fading toast of 5 s that
/// pauses under the pointer and is kept in the history afterwards; the toast sits at the bottom right whether or not the pointer is on it (a surface takes the pointer instead of dodging); at most three; none while
/// the bar is open. The captures (a staying toast, a fading toast, the toasts at the bottom right) at 1920 and 2880 wide in pilot-gui and
/// 160x44 in pilot-tui go to PILOT_JOB_ARTIFACTS.
/// </summary>
public sealed class ToastTests
{
    private static readonly DateTimeOffset T0 = PageData.Now;

    private sealed class BufferedViewport(CellBuffer buffer, int width, int height) : ITerminalViewport
    {
        public (int Column, int Row) Offset => (0, 0);
        public (int Width, int Height) Size => (width, height);
        public TermCell CellSize => new(10, 20);
        public ColorMode ColorMode => ColorMode.TrueColor;
        public void SetCaret(int column, int row, CaretStyle style) { }
        public void SetCursorPosition(int left, int top) => buffer.MoveTo(left, top);
        public void Write(string text) => buffer.Write(text);
        public void WriteLine(string? text = null) { }
        public void Flush() { }
        public Stream OutputStream => Stream.Null;
    }

    private static CardRow Card(string id, CardBin bin, string title, DateTimeOffset? at = null) => new()
    {
        Id = id, Bin = bin, Kind = "pr-ready", Subject = "flight/ORB" + id, Title = title, Summary = "A short line on what happened.", At = at ?? T0.AddMilliseconds(500), State = CardState.Open,
        Choices = [new CardChoice { Label = "Start web-header", Verb = Verbs.StartLeg, Target = "flight/TIA1818/web-header" }],
    };

    // Raised just after the window's first look (T0) unless given an earlier time: what a node raises while the window looks.
    private static CardsScreen Ringing(DateTimeOffset? at = null) => CardsScreen.From([Card("c1", CardBin.Ring, "TIA1818's PR #63 is ready to merge", at), Card("c2", CardBin.ForYou, "PIL795: 5 legs planned", at)]);

    private static string ArtifactDir()
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } given ? given : Path.Combine(AppContext.BaseDirectory, "captures");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>The sample's jobs, the first one in <paramref name="state"/> (and named by it).</summary>
    private static JobsScreen JobsWith(PageData data, JobState state) => data.Jobs with
    {
        Lines = [.. data.Jobs.Lines.Select((l, i) => i == 0 ? l with { Row = l.Row with { State = state }, State = state.ToString().ToLowerInvariant() } : l)],
    };

    private sealed class Window : IDisposable
    {
        private readonly int _width, _height;
        private readonly PageData _data = PageData.For("sample");
        public RgbaImageRenderer Renderer { get; }
        public PilotChrome<RgbaImage> Chrome { get; }

        public Window(int width, int height, float dpi = 1f)
        {
            _width = width;
            _height = height;
            Renderer = new RgbaImageRenderer((uint)width, (uint)height);
            Chrome = new PilotChrome<RgbaImage>(Renderer, new SessionsView<RgbaImage>(Renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = dpi };
            Chrome.Notifications.Open = false;
            Chrome.Show(PilotPage.Jobs);
        }

        public PageData Data => _data;

        public NotificationFeed Feed => Chrome.Notifications.Feed;

        /// <summary>What stands over the page: the ringing cards opened since the first look, and the events.</summary>
        public NotificationFeed Toasts => Chrome.Notifications.Toasts;

        /// <summary>One frame at <paramref name="at"/>.</summary>
        public void Frame(DateTimeOffset at, CardsScreen? cards = null, JobState job = JobState.Running, (float X, float Y)? pointer = null)
        {
            Chrome.Pointer = pointer;
            if (pointer is null)
            {
                Chrome.Notifications.Pointer = null;
            }
            Chrome.Render(_data.Sessions with { AsOf = at }, _data.Flights, cards ?? CardsScreen.Empty, JobsWith(_data, job), _data.Fleet, _data.Repos, new RectF32(0, 0, _width, _height), _data.Machines);
        }

        public void Save(string name) => File.WriteAllBytes(Path.Combine(ArtifactDir(), name + ".png"), PngWriter.Encode(Renderer.Surface.Pixels, _width, _height));

        public void Dispose() => Renderer.Dispose();
    }

    private static bool IsToast(ClickableRegion region) => region.Result is NotificationHit { Part: NotificationPart.Toast };

    private static List<Notification> Fading(Window w) => [.. w.Toasts.Toasts.Where(t => t.Notification.Kind == NotificationKind.Fading).Select(t => t.Notification)];

    [Fact]
    public void ARingingCardWhileCollapsedIsAStayingToastUntilItIsGoneOrDismissed()
    {
        using var w = new Window(1920, 1080);
        w.Frame(T0, CardsScreen.Empty);
        w.Frame(T0.AddSeconds(1), Ringing());

        // Only the ring toasts; the For you card waits on the bar, in the list and the bell's count.
        var staying = w.Toasts.Toasts.Where(t => t.Notification.Kind == NotificationKind.Staying).ToList();
        staying.Count.ShouldBe(1);
        staying.ShouldAllBe(t => t.RemainingFraction == 1.0);
        staying.Single().Notification.Severity.ShouldBe(NotificationSeverity.Warn, "the ringing card is a warning");
        staying.ShouldAllBe(t => t.Notification.Row != null, "the card's own choice is a button on its toast");
        w.Feed.NeedsYou.Count.ShouldBe(2, "both cards are in the list");

        // An hour on, with no one at the window: still there.
        w.Frame(T0.AddHours(1), Ringing());
        w.Toasts.Toasts.Count(t => t.Notification.Kind == NotificationKind.Staying).ShouldBe(1);

        // Dismissed by the person: the toast goes, and the card stays in the list until it is answered.
        var ringing = w.Toasts.Toasts.Single().Notification;
        w.Toasts.Dismiss(ringing.Id);
        w.Toasts.Toasts.ShouldBeEmpty();
        w.Feed.NeedsYou.Count.ShouldBe(2, "dismissing a toast leaves the card");
        w.Frame(T0.AddHours(1).AddSeconds(1), Ringing());
        w.Toasts.Toasts.ShouldBeEmpty("a dismissed toast does not come back while its card is open");

        // Both are answered: the cards leave the list into its history.
        w.Frame(T0.AddHours(1).AddSeconds(2), CardsScreen.Empty);
        w.Toasts.Toasts.ShouldBeEmpty();
        w.Feed.History.Count.ShouldBe(2);
    }

    /// <summary>
    /// A node whose cards arrive after the window's empty first frame (a remote node, a slow start) toasts none of the rings it already had; a ring it
    /// raises later toasts once, and a node that drops out and comes back toasts it not again (#1254 N1.1).
    /// </summary>
    [Fact]
    public void ALateNodesOldRingsAndAReconnectToastNothingAndANewRingToastsOnce()
    {
        using var w = new Window(1920, 1080);
        w.Frame(T0, CardsScreen.Empty);

        w.Frame(T0.AddSeconds(5), Ringing(Live.At));
        w.Toasts.Toasts.ShouldBeEmpty("rings raised before the window looked are not news, however late their node answers");

        var fresh = Card("c9", CardBin.Ring, "PIL1252 is stuck", T0.AddSeconds(6));
        w.Frame(T0.AddSeconds(7), CardsScreen.From([.. Ringing(Live.At).Open, fresh]));
        w.Toasts.Toasts.ShouldHaveSingleItem().Notification.Title.ShouldBe("PIL1252 is stuck");
        w.Toasts.Dismiss(w.Toasts.Toasts.Single().Notification.Id);

        // The node drops out and comes back with the same cards: nothing toasts again.
        w.Frame(T0.AddSeconds(8), CardsScreen.Empty);
        w.Frame(T0.AddSeconds(9), CardsScreen.From([.. Ringing(Live.At).Open, fresh]));
        w.Toasts.Toasts.ShouldBeEmpty("a ring that toasted once does not toast again on a reconnect");
    }

    /// <summary>A ring raised while the bar is open is shown by the bar, and does not toast once the bar is collapsed (#1254 N1.2).</summary>
    [Fact]
    public void ARingRaisedWhileTheBarIsOpenDoesNotToastWhenItIsCollapsed()
    {
        using var w = new Window(1920, 1080);
        w.Frame(T0, CardsScreen.Empty);
        w.Chrome.Notifications.Open = true;
        w.Frame(T0.AddSeconds(1), Ringing());
        w.Chrome.Notifications.Open = false;

        w.Frame(T0.AddSeconds(2), Ringing());

        w.Toasts.Toasts.ShouldBeEmpty();
        w.Feed.NeedsYou.Count.ShouldBe(2, "the cards are on the bar and in the list");
    }

    /// <summary>An event is in the history at once, whatever open cards came after it (#1254 N1.3), and its toast stands over the page.</summary>
    [Fact]
    public void AnEventIsInTheHistoryAtOnceThoughCardsOpenAfterIt()
    {
        using var w = new Window(1920, 1080);
        w.Frame(T0, CardsScreen.Empty);
        w.Chrome.Notifications.PostEvent(new PilotEvent(PilotEventKind.JobEnded, "j1", "j1 finished", "took 4 min", NotificationSeverity.Success, "DE1"), null, T0.AddSeconds(1));
        w.Frame(T0.AddSeconds(2), CardsScreen.From([Card("c5", CardBin.ForYou, "one"), Card("c6", CardBin.ForYou, "two"), Card("c7", CardBin.ForYou, "three")]));

        w.Chrome.Notifications.History.ShouldContain(n => n.Title == "j1 finished");
        Fading(w).ShouldHaveSingleItem().Title.ShouldBe("j1 finished");
    }

    [Fact]
    public void WhatIsOpenAtTheWindowsFirstLookAndEveryForYouCardToastNothing()
    {
        // The owner, 2026-11-21: a window that started on 37 open cards toasted every one, three at a time, the next as each was dismissed.
        using var w = new Window(1920, 1080);
        w.Frame(T0, Ringing(Live.At));
        w.Toasts.Toasts.ShouldBeEmpty("what was open before the window looked is not news, a ring included");
        w.Feed.NeedsYou.Count.ShouldBe(2, "the list and the bell still have them");

        var more = CardsScreen.From([.. Ringing(Live.At).Open, Card("c3", CardBin.ForYou, "Follow-up issue SharpAstro/pilot#956 has had no flight for over a day")]);
        w.Frame(T0.AddSeconds(1), more);
        w.Toasts.Toasts.ShouldBeEmpty("a For you card that opens later waits on the bar too");
        w.Feed.NeedsYou.Count.ShouldBe(3);
        w.Chrome.Notifications.HandleTint.ShouldBe(HandleTints.NeedsYou, "the strip still says something needs the person");

        w.Frame(T0.AddSeconds(2), CardsScreen.From([.. more.Open, Card("c4", CardBin.Ring, "PIL1252 is stuck")]));
        w.Toasts.Toasts.ShouldHaveSingleItem().Notification.Title.ShouldBe("PIL1252 is stuck", "a ring that opens later toasts");
    }

    [Fact]
    public void AJobThatEndedIsAFadingToastOfFiveSecondsAndTheHistoryKeepsIt()
    {
        using var w = new Window(1920, 1080);
        w.Frame(T0, job: JobState.Running);
        Fading(w).ShouldBeEmpty("what is already there is not news");

        w.Frame(T0.AddSeconds(10), job: JobState.Succeeded);
        var toast = Fading(w).ShouldHaveSingleItem();
        toast.Severity.ShouldBe(NotificationSeverity.Success);
        w.Toasts.Toasts.Single().RemainingFraction.ShouldBe(1.0, 0.01);

        w.Frame(T0.AddSeconds(14.9), job: JobState.Succeeded);
        Fading(w).Count.ShouldBe(1, "still there just short of 5 s");
        w.Toasts.Toasts.Single().RemainingFraction.ShouldBeLessThan(0.1);

        w.Frame(T0.AddSeconds(15.1), job: JobState.Succeeded);
        Fading(w).ShouldBeEmpty("gone after 5 s");
        w.Feed.History.ShouldContain(n => n.Id == toast.Id, "kept for the list afterwards");
        w.Feed.History.Single(n => n.Id == toast.Id).Posted.ShouldBe(T0.AddSeconds(10));

        // Kept for 24 h, then pruned by the keep time passed in.
        w.Frame(T0.AddHours(25), job: JobState.Succeeded);
        w.Feed.History.ShouldBeEmpty();
    }

    [Fact]
    public void AFailedJobIsAnErrorToastAndAnEventWhileTheBarIsOpenGoesStraightToTheHistory()
    {
        using var w = new Window(1920, 1080);
        w.Frame(T0, job: JobState.Running);
        w.Frame(T0.AddSeconds(1), job: JobState.Failed);
        Fading(w).ShouldHaveSingleItem().Severity.ShouldBe(NotificationSeverity.Error);

        using var open = new Window(1920, 1080);
        open.Chrome.Notifications.Open = true;
        open.Frame(T0, job: JobState.Running);
        open.Frame(T0.AddSeconds(1), job: JobState.Succeeded);
        Fading(open).ShouldBeEmpty("no toast while the bar is open");
        open.Feed.History.Count.ShouldBe(1, "the list still has it");
    }

    [Fact]
    public void AFadingToastPausesWhileThePointerIsOverIt()
    {
        const float dpi = 1.5f;
        using var w = new Window(2880, 1620, dpi);
        w.Frame(T0, job: JobState.Running);
        w.Frame(T0.AddSeconds(1), job: JobState.Succeeded);

        // A point in the toast at the bottom right, scanned upward from the page's bottom (the card's height is not assumed).
        var page = w.Chrome.PageBounds.ShouldNotBeNull().Value;
        var x = page.Right - NotificationsHost.Style.Margin * dpi - NotificationsHost.Style.ToastWidth * dpi / 2;
        (float X, float Y)? over = null;
        for (var y = page.Bottom - 2f; y > page.Bottom - 400f && over is null; y -= 4f)
        {
            if (NotificationsLayout.ToastIdOf(w.Chrome.NotificationsLayer.HitTest(x, y)) is not null)
            {
                over = (x, y);
            }
        }
        over.ShouldNotBeNull("the fading toast sits at the bottom right");

        w.Frame(T0.AddSeconds(1.5), job: JobState.Succeeded, pointer: over);
        var before = w.Toasts.Toasts.Single().RemainingFraction;
        w.Frame(T0.AddSeconds(4), job: JobState.Succeeded, pointer: over);
        w.Frame(T0.AddSeconds(9), job: JobState.Succeeded, pointer: over);
        w.Toasts.Toasts.Single().RemainingFraction.ShouldBe(before, 0.001, "the countdown stops under the pointer");

        w.Frame(T0.AddSeconds(9.1), job: JobState.Succeeded);
        w.Frame(T0.AddSeconds(15), job: JobState.Succeeded);
        Fading(w).ShouldBeEmpty("it fades once the pointer leaves");
    }

    [Theory]
    [InlineData(1920, 1080, 1f)]
    [InlineData(2880, 1620, 1.5f)]
    public void TheToastSitsAtTheBottomRightWhereverThePointerIsAndNoMoreThanThreeShow(int width, int height, float dpi)
    {
        using var w = new Window(width, height, dpi);
        w.Frame(T0, job: JobState.Running);
        w.Frame(T0.AddSeconds(1), job: JobState.Succeeded);
        var page = w.Chrome.PageBounds.ShouldNotBeNull().Value;
        var column = page.Right - NotificationsHost.Style.Margin * dpi - NotificationsHost.Style.ToastWidth * dpi / 2f;
        var top = page.Y + (NotificationsHost.Style.Margin + 10f) * dpi; // scaled as the column is (the review of #1227)

        // The pointer at the top right, where the toast used to dodge to the bottom from: it stays at the bottom right.
        w.Frame(T0.AddSeconds(1.1), job: JobState.Succeeded, pointer: (column, top));
        NotificationsLayout.ToastIdOf(w.Chrome.NotificationsLayer.HitTest(column, top)).ShouldBeNull("nothing at the top right");
        float? toastY = null;
        for (var y = page.Bottom - 2f; y > page.Y + page.Height / 2f && toastY is null; y -= 4f)
        {
            if (NotificationsLayout.ToastIdOf(w.Chrome.NotificationsLayer.HitTest(column, y)) is not null)
            {
                toastY = y;
            }
        }
        toastY.ShouldNotBeNull("it is at the bottom right");

        // And with the pointer on it, it does not move away: a surface takes the pointer instead of dodging.
        w.Frame(T0.AddSeconds(1.2), job: JobState.Succeeded, pointer: (column, toastY.Value));
        NotificationsLayout.ToastIdOf(w.Chrome.NotificationsLayer.HitTest(column, toastY.Value)).ShouldNotBeNull("the toast stays under the pointer");
        w.Save($"toasts-bottom-right-{width}");

        // Five at once: three show.
        var more = w.Toasts;
        for (var i = 0; i < 5; i++)
        {
            more.Post(new Notification { Title = "Event " + i, Text = "something ended", Kind = NotificationKind.Fading }, T0.AddSeconds(2));
        }
        more.Toasts.Count.ShouldBe(3);
        w.Frame(T0.AddSeconds(2.1), job: JobState.Succeeded);
        more.Toasts.Count.ShouldBeLessThanOrEqualTo(3);
        more.Toasts[0].Notification.Title.ShouldBe("Event 4", "newest first in the feed");
    }

    [Fact]
    public void PilotsEventsAreTheOnesThatChangedNotTheOnesThatWereThere()
    {
        var watch = new PilotEventWatch();
        var data = PageData.For("sample");
        watch.Observe(JobsWith(data, JobState.Succeeded), data.Flights, null).ShouldBeEmpty("the first look only learns");
        watch.Observe(JobsWith(data, JobState.Succeeded), data.Flights, null).ShouldBeEmpty("a job that was done is not news");

        var running = new PilotEventWatch();
        running.Observe(JobsWith(data, JobState.Running), null, null);
        var ended = running.Observe(JobsWith(data, JobState.Succeeded), null, null);
        ended.ShouldHaveSingleItem().Kind.ShouldBe(PilotEventKind.JobEnded);
        running.Observe(JobsWith(data, JobState.Succeeded), null, null).ShouldBeEmpty("told once");
    }

    [Fact]
    public void AFadingToastLeavesOnTheWallClockWhenThePagesTimeStandsStill()
    {
        // Home builds no new pages while nothing changed, so the snapshot's AsOf stops: the window's Clock carries the countdown.
        using var w = new Window(1920, 1080);
        var now = T0;
        w.Chrome.Clock = () => now;
        w.Frame(T0, job: JobState.Running);
        now = T0.AddSeconds(1);
        w.Frame(T0, job: JobState.Succeeded);
        Fading(w).ShouldHaveSingleItem();
        now = T0.AddSeconds(4);
        w.Frame(T0, job: JobState.Succeeded);
        w.Toasts.Toasts.Single().RemainingFraction.ShouldBeLessThan(0.6, "the countdown moved with the clock, the snapshot's time unchanged");
        now = T0.AddSeconds(7);
        w.Frame(T0, job: JobState.Succeeded);
        Fading(w).ShouldBeEmpty();
    }

    [Fact]
    public void APressOnAToastOpensWhatItIsAboutForEachKindOfEvent()
    {
        var data = PageData.For("sample");
        using var w = new Window(1920, 1080);
        var line = data.Flights.Lines[0];
        FlightsScreen FlightIn(FlightState state) => data.Flights with { Lines = [line with { Row = line.Row with { State = state } }] };
        DesignsScreen DesignAt(int versions) => new([new DesignRow { Id = "DSN-1", Title = "A design", Versions = versions }], "sample", T0);

        w.Chrome.ObserveEvents(null, FlightIn(FlightState.Flying), DesignAt(1), T0);
        w.Chrome.ObserveEvents(null, FlightIn(FlightState.Landed), DesignAt(2), T0.AddSeconds(1));
        var toasts = Fading(w);
        toasts.Count.ShouldBe(2);

        // Each toast, pressed as the layer's hit would be, opens its page and goes into the history as handled.
        var landed = toasts.Single(t => t.Title.Contains("landed"));
        w.Chrome.Show(PilotPage.Home);
        w.Chrome.PressNotification(new NotificationHit(NotificationPart.Toast, landed.Id)).ShouldBeTrue();
        w.Chrome.Page.ShouldBe(PilotPage.Flights);
        w.Chrome.Flights.OpenCode.ShouldBe(line.Code);

        var design = toasts.Single(t => t.Title.Contains("published"));
        w.Chrome.Show(PilotPage.Home);
        w.Chrome.PressNotification(new NotificationHit(NotificationPart.Toast, design.Id)).ShouldBeTrue();
        w.Chrome.Page.ShouldBe(PilotPage.Designs);
        w.Chrome.Designs.OpenId.ShouldBe("DSN-1");
        Fading(w).ShouldBeEmpty("handled toasts leave");

        w.Frame(T0.AddSeconds(2), job: JobState.Running);
        w.Frame(T0.AddSeconds(3), job: JobState.Succeeded);
        var job = Fading(w).ShouldHaveSingleItem();
        w.Chrome.Show(PilotPage.Home);
        w.Chrome.PressNotification(new NotificationHit(NotificationPart.Toast, job.Id)).ShouldBeTrue();
        w.Chrome.Page.ShouldBe(PilotPage.Jobs);
    }

    [Fact]
    public void NoToastStandsOverTheNotificationsPage()
    {
        using var w = new Window(1920, 1080);
        var ringing = CardsScreen.From([new CardRow { Id = "c1", Bin = CardBin.Ring, Kind = "pr-ready", Subject = "flight/X", Title = "A ringing card", Summary = "s", At = T0.AddMilliseconds(500), State = CardState.Open }]);
        w.Frame(T0, ringing, job: JobState.Running);
        // A job that ended is a fading toast, the kind that declares a toast region (a staying one is chrome around its buttons).
        w.Frame(T0.AddSeconds(1), ringing, job: JobState.Succeeded);
        w.Toasts.Toasts.ShouldNotBeEmpty("the card and the event toast on another page while collapsed");
        var before = new List<ClickableRegion>();
        w.Chrome.NotificationsLayer.CollectPaintedRegions(before);
        before.Any(IsToast).ShouldBeTrue("the fading toast is painted on the Jobs page");
        w.Chrome.Show(PilotPage.Notifications);
        w.Frame(T0.AddSeconds(2), ringing, job: JobState.Succeeded);
        w.Toasts.Toasts.ShouldNotBeEmpty("the toasts are still live in the feed; the page only draws none");
        w.Chrome.Notifications.ToastsOnPage.ShouldBeFalse();
        w.Chrome.Notifications.Animating.ShouldBeFalse();
        // What the layer paints, not only the flags: no toast region on the page.
        var regions = new List<ClickableRegion>();
        w.Chrome.NotificationsLayer.CollectPaintedRegions(regions);
        regions.Any(IsToast).ShouldBeFalse("a toast is painted over the Notifications page");
    }

    [Fact]
    public void CapturesOfAStayingAndAFadingToastAtBothWidths()
    {
        foreach (var (width, height, dpi) in new[] { (1920, 1080, 1f), (2880, 1620, 1.5f) })
        {
            using var staying = new Window(width, height, dpi);
            staying.Frame(T0, CardsScreen.Empty);
            staying.Frame(T0.AddSeconds(1), Ringing());
            staying.Save($"toast-staying-{width}");

            using var fading = new Window(width, height, dpi);
            fading.Frame(T0, job: JobState.Running);
            fading.Frame(T0.AddSeconds(1), job: JobState.Succeeded);
            fading.Frame(T0.AddSeconds(3), job: JobState.Succeeded);
            fading.Save($"toast-fading-{width}");
        }
    }

    [Fact]
    public void TheTerminalShowsTheToastsAndCapturesThem()
    {
        const int columns = 160, rows = 44;
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel));
        chrome.Notifications.Open = false;
        var data = PageData.For("sample");
        chrome.Notifications.Sync(CardsScreen.Empty.Open, _ => null, T0);
        chrome.ObserveEvents(JobsWith(data, JobState.Running), null, null, T0);
        var cards = Ringing();
        chrome.Notifications.Sync(cards.Open, _ => null, T0.AddSeconds(1));
        chrome.ObserveEvents(JobsWith(data, JobState.Succeeded), null, null, T0.AddSeconds(1));
        // The list's feed holds the two cards; the event is in the history at once and stands over the page in the toast stack (#1254 N1.3).
        chrome.Notifications.Feed.Toasts.Count.ShouldBe(2, "the two cards");
        chrome.Notifications.History.ShouldContain(n => n.Kind == DIR.Lib.Notifications.NotificationKind.Fading, "the event is in the history at once");
        chrome.Notifications.Toasts.Toasts.ShouldContain(t => t.Notification.Kind == DIR.Lib.Notifications.NotificationKind.Fading, "and toasts over the page");

        var snapshot = SessionsCapture.LoadSnapshot(SessionsCapture.SamplePath);
        var sessions = SessionsCapture.ScreenFor(snapshot, "sample");
        var jobs = new JobsScreen(JobLine.Build(snapshot.Jobs, snapshot.At), sessions.Source, snapshot.At);
        var page = chrome.Home.Tree(new HomeScreen(new FlightsScreen([], "sample", Live.At), sessions, jobs, cards, []));
        var rail = TerminalRail.Tree(PilotPage.Home, GlyphMode.Emoji, null, null, Live.At, _ => { }, null, columns);
        var arranged = TerminalFrame.Build(rail, page, null, columns, rows, CellMeasureContext.PixelAuthored, null, (chrome.Notifications, PilotPage.Home));
        var buffer = new CellBuffer { ColorMode = ColorMode.TrueColor };
        buffer.Resize(columns, rows);
        CellLayout.Paint(new BufferedViewport(buffer, columns, rows), arranged);

        var text = new StringBuilder();
        for (var y = 0; y < rows; y++)
        {
            text.AppendLine(string.Concat(Enumerable.Range(0, columns).Select(x => buffer.BackAt(x, y).Glyph)).TrimEnd());
        }
        File.WriteAllText(Path.Combine(ArtifactDir(), $"toasts-tui-{columns}x{rows}.txt"), text.ToString());
        text.ToString().ShouldContain("PR #63 is ready to", Case.Sensitive, "a staying toast is in the terminal frame");
    }
}
