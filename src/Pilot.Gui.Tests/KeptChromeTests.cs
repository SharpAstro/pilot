using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The window's chrome is kept between frames (PIL1443): Back and Forward, the window's own arrangement, the toasts layer and the For you bar's panel are each
/// built again only when something they read changes (DIR.Lib's <c>KeptLayout.Builds</c>, through the parts' counters), and a kept frame's CPU render is
/// pixel-equal to a fresh chrome's. The clock is fixed, so no frame turns a clock word over.
/// </summary>
public sealed class KeptChromeTests
{
    private const int W = 1400, H = 900;

    private sealed class Window : IDisposable
    {
        private readonly RgbaImageRenderer _renderer;
        private PageData _data = PageData.For("sample");
        public PilotChrome<RgbaImage> Chrome { get; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public CardsScreen Cards { get; set; }

        public Window(int width = W, int height = H, float dpi = 1f, PilotPage page = PilotPage.Home)
        {
            (Width, Height) = (width, height);
            _renderer = new RgbaImageRenderer((uint)width, (uint)height);
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = dpi, Clock = () => PageData.Now };
            Chrome.Play.ShowEverything();
            Chrome.Cards.CanTell = true;
            Chrome.Notifications.State = BarStates.Docked;
            Chrome.Show(page);
            Cards = _data.Cards;
        }

        public void Render() =>
            Chrome.Render(_data.Sessions, _data.Flights, Cards, _data.Jobs, _data.Fleet, _data.Repos, _data.PullRequests, new RectF32(0, 0, Width, Height), _data.Machines, null, _data.Spend, _data.Designs);

        public void Resize(int width, int height)
        {
            _renderer.Resize((uint)width, (uint)height);
            (Width, Height) = (width, height);
        }

        public byte[] Pixels() => [.. _renderer.Surface.Pixels];

        public (int Nav, int Window, int Layer, int Panel) Builds => (Chrome.Nav.Builds, Chrome.WindowBuilds, Chrome.NotificationsLayer.Builds, Chrome.Cards.Builds);

        public void Dispose() => _renderer.Dispose();
    }

    private static Window Settled(int width = W, int height = H, float dpi = 1f, PilotPage page = PilotPage.Home)
    {
        var window = new Window(width, height, dpi, page);
        window.Render();
        window.Chrome.CardsBounds.ShouldNotBeNull("the sample's open cards show the panel");
        return window;
    }

    [Fact]
    public void FiveFramesOfTheSameScreenBuildEachPartOnce()
    {
        using var window = new Window();
        for (var i = 0; i < 5; i++)
        {
            window.Render();
        }
        window.Chrome.CardsBounds.ShouldNotBeNull();
        window.Builds.ShouldBe((1, 1, 1, 1));
    }

    [Fact]
    public void AHoverOverTheRailOrThePageBuildsNoPart()
    {
        using var window = Settled();
        var before = window.Builds;
        foreach (var at in new (float, float)[] { (20, 120), (20, 20), (400, 300), (700, 500) })
        {
            window.Chrome.Pointer = at;
            window.Render();
        }
        window.Builds.ShouldBe(before);
    }

    [Fact]
    public void APointerOverThePanelBuildsOnlyThePanelEachFrame()
    {
        using var window = Settled();
        var before = window.Builds;
        var panel = window.Chrome.CardsBounds.ShouldNotBeNull();
        // The host gives the chrome's pointer and each widget its own (the panel's hover is its own).
        window.Chrome.Pointer = window.Chrome.Cards.Pointer = (panel.X + 40, panel.Y + 60);
        window.Render();
        window.Render();
        var after = window.Builds;
        (after.Nav, after.Window, after.Layer).ShouldBe((before.Nav, before.Window, before.Layer));
        after.Panel.ShouldBe(before.Panel + 2);
        // Off the panel it is kept again.
        window.Chrome.Pointer = window.Chrome.Cards.Pointer = (400, 300);
        window.Render();
        var left = window.Builds.Panel;
        window.Render();
        window.Builds.Panel.ShouldBe(left);
    }

    [Fact]
    public void AScrollOfThePanelWithThePointerOutsideItBuildsThePanelAgain()
    {
        using var window = new Window();
        // Enough cards that the panel scrolls.
        window.Cards = CardsScreen.From([.. Enumerable.Range(0, 200).Select(i => new CardRow { Id = $"c{i}", Bin = CardBin.ForYou, Kind = "note", Subject = $"flight/PIL{i}", Title = $"Card {i}", At = PageData.Now, State = CardState.Open })]);
        window.Chrome.Pointer = window.Chrome.Cards.Pointer = (400, 300);
        window.Render();
        window.Render();
        var before = window.Builds.Panel;
        // A scroll-bar drag that left the panel, or a scroll set by code, moves the offset while the pointer is elsewhere.
        window.Chrome.Cards.ScrollOffset = window.Chrome.Cards.ScrollOffset + 1;
        window.Render();
        window.Builds.Panel.ShouldBeGreaterThan(before, "the kept arrangement is not painted at the old offset");
    }

    [Fact]
    public void ACardAddedBuildsThePanelAndNotTheRail()
    {
        using var window = Settled();
        var before = window.Builds;
        window.Cards = window.Cards with
        {
            Open = [.. window.Cards.Open, new CardRow { Id = "c-new", Bin = CardBin.ForYou, Kind = "note", Subject = "flight/PIL1", Title = "A card that arrived", At = PageData.Now, State = CardState.Open }],
        };
        window.Render();
        var after = window.Builds;
        after.Panel.ShouldBe(before.Panel + 1);
        after.Nav.ShouldBe(before.Nav);
        window.Render();
        window.Builds.ShouldBe(after);
    }

    [Fact]
    public void ANightSwitchBuildsEveryPart()
    {
        using var window = Settled();
        var before = window.Builds;
        window.Chrome.Night.On = true;
        window.Render();
        window.Builds.ShouldBe((before.Nav + 1, before.Window + 1, before.Layer + 1, before.Panel + 1));
        window.Chrome.Night.On = false;
        window.Render();
        window.Builds.ShouldBe((before.Nav + 2, before.Window + 2, before.Layer + 2, before.Panel + 2));
    }

    [Fact]
    public void ADpiChangeBuildsEveryPart()
    {
        using var window = Settled();
        var before = window.Builds;
        window.Chrome.DpiScale = 1.5f;
        window.Render();
        window.Builds.ShouldBe((before.Nav + 1, before.Window + 1, before.Layer + 1, before.Panel + 1));
    }

    [Fact]
    public void ATextScaleChangeBuildsEveryPart()
    {
        using var window = Settled();
        var before = window.Builds;
        window.Chrome.TextScale = 1.5f;
        window.Render();
        window.Builds.ShouldBe((before.Nav + 1, before.Window + 1, before.Layer + 1, before.Panel + 1));
    }

    [Fact]
    public void AResizeBuildsThePartsWhoseBoundsMoved()
    {
        using var window = Settled();
        var before = window.Builds;
        window.Resize(1200, 800);
        window.Render();
        var after = window.Builds;
        // The rail and its Back and Forward keep their width and height; the window, the layer and the panel are laid in the new size.
        after.Nav.ShouldBe(before.Nav);
        after.Window.ShouldBe(before.Window + 1);
        after.Layer.ShouldBe(before.Layer + 1);
        after.Panel.ShouldBe(before.Panel + 1);
    }

    [Fact]
    public void ADifferentPageKeepsTheChromeAndPaintsTheNewPage()
    {
        using var window = Settled();
        var before = window.Builds;
        window.Chrome.Show(PilotPage.Sessions);
        window.Render();
        var after = window.Builds;
        // The page is in the For you bar's key (the Notifications page has no bar), so the window and the layer are built again; the rail's Back and Forward move with the history.
        after.Panel.ShouldBe(before.Panel);
        after.Window.ShouldBe(before.Window + 1);
    }

    [Theory]
    [InlineData(W, H, 1f, false)]
    [InlineData(500, 900, 1.5f, false)]
    [InlineData(W, H, 1f, true)]
    public void AKeptFrameIsPixelEqualToAFreshChromes(int width, int height, float dpi, bool night)
    {
        using var kept = new Window(width, height, dpi);
        kept.Chrome.Night.On = night;
        for (var i = 0; i < 4; i++)
        {
            kept.Render();
        }
        var builds = kept.Builds;
        kept.Render();
        kept.Builds.ShouldBe(builds, "the fifth frame is kept");

        using var fresh = new Window(width, height, dpi);
        fresh.Chrome.Night.On = night;
        fresh.Render();
        kept.Pixels().ShouldBe(fresh.Pixels());
    }

    [Fact]
    public void AKeptFrameAfterAStateChangeIsPixelEqualToAFreshChromes()
    {
        using var kept = new Window();
        kept.Render();
        kept.Chrome.Night.On = true;
        kept.Render();
        kept.Chrome.Night.On = false;
        kept.Cards = kept.Cards with { Open = [.. kept.Cards.Open.Skip(1)] };
        kept.Render();
        kept.Render();

        using var fresh = new Window();
        fresh.Cards = kept.Cards;
        fresh.Render();
        kept.Pixels().ShouldBe(fresh.Pixels());
    }
}
