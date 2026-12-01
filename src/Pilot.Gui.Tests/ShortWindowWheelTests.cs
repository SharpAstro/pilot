using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #747, the live check PIL740's review asked a person for: on a window shorter than 480 design units the whole Flights page, canvas included, is laid
/// out 480 tall inside a scroll, and the map's pan is nested in it. The GUI hands a wheel to the chrome, then the router, and only then to the page:
/// the router gave the wheel to that page scroll, so over the map the page moved and the map never panned. The chrome now gives the map its wheel
/// ahead of the router; off the map the wheel goes on to the router, and so to the page scroll.
/// </summary>
public sealed class ShortWindowWheelTests
{
    private const int Width = 1280;
    private const int Height = 400;

    private static FlightRow Flight(string code) => new()
    {
        Code = code, Repo = "tianwen", RepoPath = "/r/tianwen", Issue = 1, Title = code, Branch = "flight/" + code.ToLowerInvariant(),
        Worktree = "/r/tianwen/.claude/worktrees/" + code.ToLowerInvariant(), Base = "origin/main", State = FlightState.Flying, CreatedAt = Live.At,
    };

    private static FlightsScreen Screen()
    {
        var rows = Enumerable.Range(0, 4).Select(i => Flight("F" + i)).ToArray();
        var legs = rows.SelectMany(f => Enumerable.Range(1, 24).Select(n =>
            new LegRow { Flight = f.Code, Name = "leg" + n, Order = n, Goal = "g", DoneWhen = "d", State = n == 1 ? LegState.Done : LegState.Planned }));
        var lines = FlightLine.Build(rows, [], Live.At, legs).Select((l, i) => l with { Node = new NodeMark("n" + i % 2, "n", "N" + i % 2, i % 2 == 0) });
        return new FlightsScreen([.. lines], "test", Live.At);
    }

    // The chrome on the Flights page's canvas in a window 400 tall, rendered once so the map and its scroll are laid out.
    private static (RgbaImageRenderer Renderer, PilotChrome<RgbaImage> Chrome) ShortChrome()
    {
        var renderer = new RgbaImageRenderer(Width, Height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Flights.Mode = FlightsViewMode.Canvas;
        chrome.Show(PilotPage.Flights);
        var data = PageData.For("long");
        chrome.Render(data.Sessions, Screen(), data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, Width, Height), data.Machines, null, data.Spend);
        return (renderer, chrome);
    }

    [Fact]
    public void OnAShortWindowTheChromeGivesTheMapItsWheelAheadOfThePageScroll()
    {
        var (renderer, chrome) = ShortChrome();
        using var _ = renderer;
        chrome.Flights.PageHeight.ShouldNotBeNull().ShouldBeLessThan(480f);
        var body = chrome.Flights.MapBody.ShouldNotBeNull();
        var (x, y) = (body.X + body.Width / 2f, body.Y + body.Height / 2f);
        var y0 = chrome.Flights.Viewport.PanY;
        var page = chrome.Flights.ShortPageOffset;

        // Taken by the chrome, so the router (and its page scroll) never sees it.
        chrome.HandleInput(new InputEvent.Scroll(-1f, x, y, InputModifier.None)).ShouldBeTrue();

        chrome.Flights.Viewport.PanY.ShouldBeLessThan(y0);
        chrome.Flights.ShortPageOffset.ShouldBe(page);
    }

    [Fact]
    public void OffTheMapTheWheelGoesOnToTheRouterAndSoToThePageScroll()
    {
        var (renderer, chrome) = ShortChrome();
        using var _ = renderer;
        var body = chrome.Flights.MapBody.ShouldNotBeNull();
        var (x0, y0) = (chrome.Flights.Viewport.PanX, chrome.Flights.Viewport.PanY);

        // Above the map (the page's header): the chrome leaves it, and the map does not move.
        chrome.HandleInput(new InputEvent.Scroll(-1f, body.X + body.Width / 2f, body.Y - 5f, InputModifier.None)).ShouldBeFalse();
        (chrome.Flights.Viewport.PanX, chrome.Flights.Viewport.PanY).ShouldBe((x0, y0));
    }
}
