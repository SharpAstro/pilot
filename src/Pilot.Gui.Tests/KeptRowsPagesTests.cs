using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;
using static Pilot.Gui.Tests.NotificationsToastPageTests;

namespace Pilot.Gui.Tests;

/// <summary>
/// The long lists keep their rows with DIR.Lib's KeptRows (PIL1443): the Sessions table, the cards panel's cards, the Notifications page's rows and the Ideas tree's rows.
/// A repeat frame of an unchanged screen builds no row, one changed session, card, notification or idea builds that row alone, a long Sessions list arranges only the rows
/// in or near view, and a kept frame's CPU render is pixel-equal to a fresh one. Proved by the keeps' build counts, never the clock. In memory, no display.
/// </summary>
public sealed class KeptRowsPagesTests
{
    // ----- Sessions -----

    private sealed class SessionsPage : IDisposable
    {
        private readonly RgbaImageRenderer _renderer;
        private readonly RectF32 _area;

        public SessionsPage(int width = 1400, int height = 900)
        {
            _renderer = new RgbaImageRenderer((uint)width, (uint)height);
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = 1f };
            Chrome.Play.ShowEverything();
            Chrome.Show(PilotPage.Sessions);
            _area = new RectF32(0, 0, width, height);
        }

        public PilotChrome<RgbaImage> Chrome { get; }

        public int Frame(SessionsScreen screen)
        {
            var before = Chrome.Sessions.RowBuilds;
            Chrome.Render(screen, _area);
            return Chrome.Sessions.RowBuilds - before;
        }

        public string Painted() => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(_renderer.Surface.Pixels));

        /// <summary>The texts of the nodes the page's tree arranges: a scrolled stack arranges the rows in or near view only.</summary>
        public List<string> Arranged(SessionsScreen screen)
        {
            var bounds = Chrome.PageBounds.ShouldNotBeNull();
            var ctx = new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, 1f);
            var arranged = Layout.Engine.Arrange(Chrome.Sessions.Tree(screen), new Rect<float>(bounds.X, bounds.Y, bounds.Width, bounds.Height), ctx);
            return [.. arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)];
        }

        public void Dispose() => _renderer.Dispose();
    }

    private static SessionsScreen Sessions(int count) =>
        new([.. Enumerable.Range(0, count).Select(i => SessionLine.From(Live.Row($"e{i}", $"finished session {i} with a name of some length", SessionState.Ended), Live.At))], "live from the node", Live.At);

    [Fact]
    public void ASessionsRepeatFrameBuildsNoRowAndOneChangedSessionBuildsItsRowAlone()
    {
        using var page = new SessionsPage();
        var screen = Sessions(2000);
        page.Frame(screen).ShouldBe(2000, "the first frame builds every row");
        page.Frame(screen).ShouldBe(0, "a repeat frame builds none");
        page.Frame(Sessions(2000)).ShouldBe(0, "the same sessions read afresh are the same rows");

        var changed = screen with { Lines = [.. screen.Lines.Select((l, i) => i == 7 ? SessionLine.From(Live.Row("e7", "renamed so the row reads differently", SessionState.Ended), Live.At) : l)] };
        page.Frame(changed).ShouldBe(1, "one changed session builds its row alone");
        page.Frame(changed).ShouldBe(0);
    }

    [Fact]
    public void ALongSessionsScreenArrangesOnlyTheRowsInOrNearView()
    {
        using var page = new SessionsPage();
        var screen = Sessions(2000);
        page.Frame(screen);
        page.Frame(screen);
        var rows = page.Arranged(screen).Count(t => t.Contains("finished session", StringComparison.Ordinal));
        rows.ShouldBeGreaterThan(0);
        rows.ShouldBeLessThan(150, "of 2,000 rows only those in or near view are arranged");
    }

    [Fact]
    public void AKeptSessionsFrameIsPixelEqualToOneBuiltAfresh()
    {
        var screen = Sessions(200);
        using var page = new SessionsPage();
        page.Frame(screen);
        page.Frame(screen);
        var kept = page.Painted();
        // A night switch and back builds every row afresh; the next frame is kept again.
        page.Chrome.Night.On = true;
        page.Frame(screen).ShouldBe(200);
        page.Chrome.Night.On = false;
        page.Frame(screen).ShouldBe(200);
        page.Frame(screen).ShouldBe(0);
        page.Painted().ShouldBe(kept);
    }

    // ----- The cards panel -----

    private sealed class PanelWindow : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new(1400, 900);
        private readonly PageData _data = PageData.For("sample");

        public PanelWindow()
        {
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = 1f, Clock = () => PageData.Now };
            Chrome.Play.ShowEverything();
            Chrome.Cards.CanTell = true;
            Chrome.Notifications.State = BarStates.Docked;
            Chrome.Show(PilotPage.Home);
            Cards = _data.Cards;
        }

        public PilotChrome<RgbaImage> Chrome { get; }

        public CardsScreen Cards { get; set; }

        public int Frame()
        {
            var before = Chrome.Cards.PanelCardBuilds;
            Chrome.Render(_data.Sessions, _data.Flights, Cards, _data.Jobs, _data.Fleet, _data.Repos, _data.PullRequests, new RectF32(0, 0, 1400, 900), _data.Machines, null, _data.Spend, _data.Designs);
            return Chrome.Cards.PanelCardBuilds - before;
        }

        /// <summary>Parks the pointer on the panel, which then builds each frame: the cards are what is kept.</summary>
        public void Hover()
        {
            var panel = Chrome.CardsBounds.ShouldNotBeNull();
            Chrome.Pointer = Chrome.Cards.Pointer = (panel.X + 40, panel.Y + 60);
        }

        public string Painted() => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(_renderer.Surface.Pixels));

        public void Dispose() => _renderer.Dispose();
    }

    [Fact]
    public void APanelBuiltEachFrameUnderThePointerBuildsNoCardOnARepeatAndOneChangedCardBuildsItsOwn()
    {
        using var window = new PanelWindow();
        window.Frame().ShouldBeGreaterThan(0, "the first frame builds the cards");
        window.Hover();
        // The pointer's own hover settles in a frame or two; from then on the panel is built each frame and its cards are kept.
        window.Frame();
        window.Frame();
        var panel = window.Chrome.Cards.Builds;
        window.Frame().ShouldBe(0, "a repeat frame builds no card");
        window.Frame().ShouldBe(0);
        window.Chrome.Cards.Builds.ShouldBeGreaterThan(panel, "while the panel itself is built");

        window.Chrome.Pointer = window.Chrome.Cards.Pointer = (400, 300);
        window.Frame();
        window.Frame();
        window.Cards = window.Cards with { Open = [.. window.Cards.Open.Select((c, i) => i == 1 ? c with { Title = "A card that reads differently now" } : c)] };
        window.Frame().ShouldBe(1, "one changed card builds its card alone");
        window.Frame().ShouldBe(0);
    }

    [Fact]
    public void AKeptPanelFrameIsPixelEqualToAFreshOne()
    {
        using var kept = new PanelWindow();
        kept.Frame();
        kept.Hover();
        for (var i = 0; i < 4; i++)
        {
            kept.Frame();
        }
        using var fresh = new PanelWindow();
        fresh.Frame();
        fresh.Hover();
        fresh.Frame();
        kept.Painted().ShouldBe(fresh.Painted());
    }

    // ----- The Notifications page -----

    private static int PageFrame(Window w, DateTimeOffset at, CardsScreen cards)
    {
        var before = w.Chrome.Cards.PageCardBuilds;
        w.Frame(at, cards);
        return w.Chrome.Cards.PageCardBuilds - before;
    }

    [Fact]
    public void ANotificationsRepeatFrameBuildsNoRowAndOneChangedCardBuildsItsRowAlone()
    {
        using var w = new Window(1600, 1500, NotificationsViewMode.Grid);
        w.Fill();
        // Fill's last frame is at T0+5 min with its own cards: the same cards again are the same rows (a card's choices are an array, compared by reference, as a session's are).
        var cards = Cards();
        PageFrame(w, PageData.Now.AddMinutes(5), cards);
        PageFrame(w, PageData.Now.AddMinutes(5), cards).ShouldBe(0, "a repeat frame builds none");
        PageFrame(w, PageData.Now.AddMinutes(5), cards).ShouldBe(0);

        var changed = cards;
        changed = changed with { Open = [.. changed.Open.Select((c, i) => i == 1 ? c with { Title = "PIL795: now reads differently" } : c)] };
        PageFrame(w, PageData.Now.AddMinutes(5), changed).ShouldBe(1, "one changed card builds its row alone");
        w.Arranged.Select(TextOf).ShouldContain(t => t.Contains("differently", StringComparison.Ordinal));
        PageFrame(w, PageData.Now.AddMinutes(5), changed).ShouldBe(0);
    }

    [Fact]
    public void AnEventPostedBuildsItsRowAloneAndALongHistoryIsKept()
    {
        using var w = new Window(1600, 1500, NotificationsViewMode.List);
        w.Fill();
        w.Chrome.Notifications.Open = true;
        for (var i = 0; i < 300; i++)
        {
            w.Chrome.Notifications.PostEvent(Event($"h{i}", $"History job {i} finished", $"dotnet test: exit {i}", DIR.Lib.Notifications.NotificationSeverity.Success), null, PageData.Now.AddMinutes(10 + i));
        }
        w.Chrome.Notifications.Open = false;
        var at = PageData.Now.AddHours(8);
        var cards = Cards();
        PageFrame(w, at, cards).ShouldBeGreaterThan(300, "the first frame builds every row");
        PageFrame(w, at, cards).ShouldBe(0, "a repeat frame of a 300-row history builds none");

        w.Chrome.Notifications.Open = true;
        w.Chrome.Notifications.PostEvent(Event("late", "One more job finished", "dotnet build: exit 0", DIR.Lib.Notifications.NotificationSeverity.Success), null, at.AddMinutes(1));
        w.Chrome.Notifications.Open = false;
        PageFrame(w, at, cards).ShouldBe(1, "one new notification builds its row alone");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AKeptNotificationsFrameIsPixelEqualToAFreshOne(bool grid)
    {
        var mode = grid ? NotificationsViewMode.Grid : NotificationsViewMode.List;
        using var kept = new Window(1600, 1500, mode);
        kept.Fill();
        PageFrame(kept, PageData.Now.AddMinutes(5), Cards());
        PageFrame(kept, PageData.Now.AddMinutes(5), Cards());
        using var fresh = new Window(1600, 1500, mode);
        fresh.Fill();
        kept.Renderer.Surface.Pixels.ToArray().ShouldBe(fresh.Renderer.Surface.Pixels.ToArray());
    }

    // ----- The Ideas tree -----

    private sealed class IdeasPage : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new(1400, 900);
        private readonly RectF32 _area = new(0, 0, 1400, 900);
        private readonly SessionsScreen _sessions = new([], "test", PageData.Now);

        public IdeasPage()
        {
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath };
            Chrome.Ideas.ViewMode = IdeasViewMode.Tree;
            Chrome.Show(PilotPage.Ideas);
        }

        public PilotChrome<RgbaImage> Chrome { get; }

        public int Frame(IdeasScreen screen)
        {
            var before = Chrome.Ideas.RowBuilds;
            Chrome.Render(_sessions, null, null, null, null, null, null, _area, null, screen);
            return Chrome.Ideas.RowBuilds - before;
        }

        public string Painted() => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(_renderer.Surface.Pixels));

        public void Dispose() => _renderer.Dispose();
    }

    [Fact]
    public void AnIdeasTreeRepeatFrameBuildsNoRowAndOneChangedIdeaBuildsItsRowAlone()
    {
        using var page = new IdeasPage();
        var screen = IdeasFrameCostTests.DeSized();
        page.Frame(screen).ShouldBeGreaterThan(100, "the first frame builds the rows");
        page.Frame(screen).ShouldBe(0, "a repeat frame builds none");
        var idea = page.Chrome.Ideas.Board.Unsorted.Items.First(i => i.Idea is not null).Idea.ShouldNotBeNull();
        var changed = screen with { Ideas = [.. screen.Ideas.Select(i => i.Id == idea.Id && i.Repo == idea.Repo ? i with { Title = i.Title + " EDITEDTITLE" } : i)] };
        page.Frame(changed).ShouldBe(1, "one changed idea builds its row alone");
        page.Frame(changed).ShouldBe(0);
    }

    [Fact]
    public void AKeptIdeasTreeFrameIsPixelEqualToAFreshOne()
    {
        var screen = IdeasFrameCostTests.DeSized();
        using var kept = new IdeasPage();
        for (var i = 0; i < 4; i++)
        {
            kept.Frame(screen);
        }
        using var fresh = new IdeasPage();
        fresh.Frame(screen);
        fresh.Frame(screen);
        kept.Painted().ShouldBe(fresh.Painted());
    }
}
