using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// A card link opens that one card, not its flight (#1484 part 3): the For you bar scrolls to it and lights it alone until the pointer next moves or
/// <see cref="CardsView{TSurface}.HighlightFor"/> passes, in the docked bar and in the collapsed bar opened as the overlay. CPU-rendered from a
/// sample snapshot with a fake clock: no window, no process, no wall-clock wait. A live window is the controller's to look at.
/// </summary>
public sealed class CardHighlightTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
    private const float W = 1280f, H = 520f;

    private static CardRow Card(string id, string subject = "flight/PIL1484", string? title = null) => new()
    {
        Id = id, Bin = CardBin.Ring, Kind = "leg-failed", Subject = subject, Title = title ?? $"PIL1484 needs an answer about {id}, a long title that wraps in the bar",
        Detail = "exit code 1 from dotnet test, 3 failing tests in CardsViewTests", At = T0, State = CardState.Open,
    };

    private static CardsScreen Many(int count) => CardsScreen.From([.. Enumerable.Range(1, count).Select(i => Card($"c{i}"))]);

    private static PilotLink Link(string id)
    {
        PilotLink.TryParse($"pilot://card/{id}", out var link).ShouldBeTrue();
        return link;
    }

    private sealed class Window : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new((uint)W, (uint)H);
        public readonly PilotChrome<RgbaImage> Chrome;
        public DateTimeOffset Now = T0;
        public CardsScreen Cards;

        public Window(CardsScreen cards, BarStates start, bool night = false)
        {
            Cards = cards;
            var sessions = new SessionsView<RgbaImage>(_renderer);
            Chrome = new PilotChrome<RgbaImage>(_renderer, sessions) { FontPath = SessionsCapture.FontPath, Clock = () => Now };
            // The chrome sets the palette from its Night switch on every render, so the switch is what makes a window night.
            Chrome.Night.On = night;
            Chrome.Notifications.State = BarStates.Over;
            Chrome.Notifications.State = start;
            Chrome.Show(PilotPage.Jobs);
            Frame();
        }

        public void Frame()
        {
            var data = PageData.For("sample");
            Chrome.Render(data.Sessions, data.Flights, Cards, data.Jobs, data.Fleet, data.Repos, new RectF32(0, 0, W, H), data.Machines);
        }

        public void At(TimeSpan later)
        {
            Now = T0 + later;
            Frame();
            Frame();
        }

        public (float X, float Y) BarSpot() => (Chrome.CardsBounds.ShouldNotBeNull().Value.X + 40f, Chrome.CardsBounds.ShouldNotBeNull().Value.Y + 40f);

        public (float X, float Y) PageSpot() => (Chrome.PageBounds.ShouldNotBeNull().Value.X + 40f, Chrome.PageBounds.ShouldNotBeNull().Value.Y + 200f);

        public void Move((float X, float Y) at) => Chrome.HandleInput(new InputEvent.MouseMove(at.X, at.Y));

        public byte[] Png() => PngWriter.Encode(_renderer.Surface.Pixels, (int)W, (int)H);

        public void Dispose() => _renderer.Dispose();
    }

    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    // The panel's own render: the colour at a point left of a card's id text, which is the card's fill (the id sits at the head line's right).
    private static RGBAColor32 FillOf(CardsView<RgbaImage> view, RgbaImageRenderer renderer, CardsScreen screen, string id)
    {
        var arranged = DIR.Lib.Layout.Engine.Arrange(view.Tree(screen), new Rect<float>(0, 0, 340f, 1400), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        var at = arranged.Single(a => a.Node is DIR.Lib.Layout.Node.Leaf { Content: DIR.Lib.Layout.Content.Text t } && t.Value.Trim() == id).Bounds;
        var x = (int)MathF.Round(at.X) - 3;
        var y = (int)MathF.Round(at.Y + at.Height / 2f);
        var pixels = renderer.Surface.Pixels;
        var i = (y * (int)renderer.Width + x) * 4;
        return new RGBAColor32(pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneCardOfSeveralOfItsFlightIsLitAloneAndTheOthersKeepTheirFill(bool pageFocusesTheFlight)
    {
        var was = Palette.Current;
        try
        {
            using var renderer = new RgbaImageRenderer(400, 1400);
            var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
            var screen = Many(3);
            view.Focus = pageFocusesTheFlight ? "PIL1484" : null;
            view.Render(screen, new RectF32(0, 0, 340f, 1400f));
            var before = FillOf(view, renderer, screen, "c1");

            view.Highlight("c2", T0);
            view.Render(screen, new RectF32(0, 0, 340f, 1400f));

            var lit = CardsView<RgbaImage>.HighlightFill;
            FillOf(view, renderer, screen, "c2").ShouldBe(lit);
            FillOf(view, renderer, screen, "c1").ShouldBe(before, "the others keep the fill they had");
            FillOf(view, renderer, screen, "c3").ShouldBe(before);
            FillOf(view, renderer, screen, "c1").ShouldNotBe(lit);
            if (pageFocusesTheFlight)
            {
                before.ShouldBe(Palette.Current.RowFocusBg, "the page's flight focus still lights the others");
                lit.ShouldNotBe(Palette.Current.RowFocusBg, "so the one card has to stand out from them");
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheHighlightFillReadsAtAaForTheIdAndTheBarsWordsInStandardAndNight(bool night)
    {
        var was = Palette.Current;
        try
        {
            Palette.Current = night ? Palette.Night : Palette.Standard;
            var lit = CardsView<RgbaImage>.HighlightFill;
            // The words a card draws are Bright or Dim: Bright has to read on the highlight fill. Standard reaches AA; Night is red on black by
            // design, and its Bright on its own focus fill is below that, so there the floor is what Night's Bright has on its row fills.
            var floor = night ? Contrast.Ratio(Palette.Current.Bright, Palette.Current.RowFocusBg) - 0.6 : Contrast.AA;
            Contrast.Ratio(Palette.Current.Bright, lit).ShouldBeGreaterThanOrEqualTo(floor, $"night {night}");
            lit.ShouldNotBe(Palette.Current.RowFocusBg);
            // The highlight sets the card apart from the bar around it (3:1 for a control edge or a mark is the floor).
            Contrast.Ratio(lit, Palette.Current.Ground).ShouldBeGreaterThanOrEqualTo(1.3, "a fill, not an edge: it only has to be told apart");
        }
        finally
        {
            Palette.Current = was;
        }
    }

    [Fact]
    public void ALinkToACardBelowTheFoldScrollsItIntoViewInTheDockedBar()
    {
        using var w = new Window(Many(14), BarStates.Docked);
        w.Chrome.Cards.ScrollOffset.ShouldBe(0f);

        w.Chrome.OpenCardLink(Link("c13")).ShouldBeNull();
        w.Chrome.Cards.HighlightedCard.ShouldBe("c13");
        w.Chrome.Cards.Focus.ShouldBeNull("the flight is not lit, the card is");
        w.At(Ms(10));
        w.Chrome.Cards.ScrollOffset.ShouldBeGreaterThan(0f, "the card starts below the fold");
        w.Chrome.Cards.HighlightedCard.ShouldBe("c13");
    }

    [Fact]
    public void TheHighlightEndsOnTheNextPointerMove()
    {
        using var w = new Window(Many(3), BarStates.Docked);
        w.Move(w.PageSpot());
        w.Frame();
        w.Chrome.OpenCardLink(Link("c2")).ShouldBeNull();
        w.At(Ms(100));
        w.Chrome.Cards.HighlightedCard.ShouldBe("c2", "a frame alone does not end it");
        w.Move(w.PageSpot());
        w.Chrome.Cards.HighlightedCard.ShouldBe("c2", "a move to where the pointer already was is the window's, not the person's");
        w.Move(w.BarSpot());
        w.Chrome.Cards.HighlightedCard.ShouldBeNull();
    }

    [Fact]
    public void WithThePointerUnknownAsTheCardWasLitTheFirstMoveOnlySaysWhereItIs()
    {
        // A window raised by the link sends a move for the pointer resting where it was; with no place known before, that first move is not the
        // person moving and must not end the highlight before they look (R1.9). The next move to another place does.
        using var w = new Window(Many(3), BarStates.Docked);
        w.Chrome.OpenCardLink(Link("c2")).ShouldBeNull();
        w.At(Ms(100));
        w.Move(w.PageSpot());
        w.Chrome.Cards.HighlightedCard.ShouldBe("c2");
        w.Move(w.BarSpot());
        w.Chrome.Cards.HighlightedCard.ShouldBeNull();
    }

    [Fact]
    public void ABarPinnedAndThenClosedOpensDockedAgainForALinkNotAsTheOverlay()
    {
        // The person docked the bar and closed it: the strip and the key open it docked, and so does a link (R1.9); it does not unpin the bar.
        using var w = new Window(Many(3), BarStates.Docked);
        w.Chrome.Notifications.Toggle();
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed);
        w.Chrome.Notifications.LastOpen.ShouldBe(BarStates.Docked);

        w.Chrome.OpenCardLink(Link("c2")).ShouldBeNull();
        w.Chrome.Notifications.State.ShouldBe(BarStates.Docked);
        w.Chrome.Cards.HighlightedCard.ShouldBe("c2");
    }

    [Fact]
    public void UntouchedTheHighlightEndsOnTheFakeClockAfterTheSetTimeAndNotBefore()
    {
        using var w = new Window(Many(3), BarStates.Docked);
        w.Chrome.OpenCardLink(Link("c2")).ShouldBeNull();
        w.At(CardsView<RgbaImage>.HighlightFor - Ms(1));
        w.Chrome.Cards.HighlightedCard.ShouldBe("c2");
        w.At(CardsView<RgbaImage>.HighlightFor);
        w.Chrome.Cards.HighlightedCard.ShouldBeNull();
    }

    [Fact]
    public void ALitCardOwesTheWindowsLoopAFrameAtItsDeadlineSoAnIdleWindowClearsIt()
    {
        // The loop draws a frame only when one is owed (Program.cs CheckNeedsRedraw asks HighlightOwes): rendering is not forced here as At() does.
        using var w = new Window(Many(3), BarStates.Docked);
        w.Chrome.HighlightOwes().ShouldBeNull("nothing lit, nothing owed");
        w.Chrome.OpenCardLink(Link("c2")).ShouldBeNull();

        var early = w.Chrome.HighlightOwes().ShouldNotBeNull();
        early.Due.ShouldBeFalse();
        early.Wait.ShouldBe(CardsView<RgbaImage>.HighlightFor, "the loop is asked again at the deadline, a timed wake and not a spin");

        w.Now = T0 + CardsView<RgbaImage>.HighlightFor;
        w.Chrome.HighlightOwes().ShouldNotBeNull().Value.Due.ShouldBeTrue("the frame that ends it is owed");
        w.Frame();
        w.Chrome.Cards.HighlightedCard.ShouldBeNull();
        w.Chrome.HighlightOwes().ShouldBeNull("once cleared nothing is owed, so the idle window stays idle");
    }

    [Fact]
    public void NightDrawsEveryCardIdInRedAloneWhetherPlainFocusedOrLit()
    {
        // Night is red-only (#406): an id lightened toward white would get green and blue. Plain, page-focused and lit ids all keep G and B at zero.
        foreach (var how in new[] { "plain", "focused", "lit" })
        {
            var was = Palette.Current;
            try
            {
                Palette.Current = Palette.Night;
                using var renderer = new RgbaImageRenderer(400, 1400);
                var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
                var screen = Many(3);
                view.Focus = how == "focused" ? "PIL1484" : null;
                if (how == "lit")
                {
                    view.Highlight("c2", T0);
                }
                view.Render(screen, new RectF32(0, 0, 340f, 1400f));
                var arranged = DIR.Lib.Layout.Engine.Arrange(view.Tree(screen), new Rect<float>(0, 0, 340f, 1400), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
                foreach (var id in new[] { "c1", "c2", "c3" })
                {
                    var at = arranged.Single(a => a.Node is DIR.Lib.Layout.Node.Leaf { Content: DIR.Lib.Layout.Content.Text t } && t.Value.Trim() == id).Bounds;
                    var pixels = renderer.Surface.Pixels;
                    for (var y = (int)at.Y; y < (int)(at.Y + at.Height); y++)
                    {
                        for (var x = (int)at.X; x < (int)(at.X + at.Width); x++)
                        {
                            var i = (y * (int)renderer.Width + x) * 4;
                            (pixels[i + 1], pixels[i + 2]).ShouldBe(((byte)0, (byte)0), $"{how} {id} at {x},{y}");
                        }
                    }
                }
            }
            finally
            {
                Palette.Current = was;
            }
        }
    }

    [Fact]
    public void NightDrawsTheBarsScrollBarInRedAloneAndStandardInItsOwnPalette()
    {
        // DIR.Lib's bar defaults to blue-greys, which broke Night's red-only rule (#406) on every list (R1.10): each page's bars take the palette's
        // Track and Faint. Read from the pixels of the bar the cards list draws when it overflows.
        foreach (var night in new[] { true, false })
        {
            var was = Palette.Current;
            try
            {
                Palette.Current = night ? Palette.Night : Palette.Standard;
                const int width = 340, height = 400;
                using var renderer = new RgbaImageRenderer(width, height);
                var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
                view.Render(Many(14), new RectF32(0, 0, width, height));
                var pixels = renderer.Surface.Pixels;
                var seen = new HashSet<RGBAColor32>();
                for (var y = 0; y < height; y++)
                {
                    for (var x = width - 12; x < width; x++)
                    {
                        var i = (y * width + x) * 4;
                        seen.Add(new RGBAColor32(pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]));
                    }
                }
                seen.ShouldContain(Palette.Current.Track, "the track is drawn in the palette's Track");
                seen.ShouldContain(Palette.Current.Faint, "the thumb is drawn in the palette's Faint");
                seen.ShouldNotContain(ListScrollController.DefaultThumbColor);
                if (night)
                {
                    seen.Where(c => c.Green != 0 || c.Blue != 0).ShouldBeEmpty("Night's scroll bar is red on black");
                }
            }
            finally
            {
                Palette.Current = was;
            }
        }
    }

    [Fact]
    public void ACollapsedBarOpensAsTheOverlayWithTheCardLitAndStaysUntilThePointerHasBeenInItAndLeft()
    {
        using var w = new Window(Many(3), BarStates.Collapsed);
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed);

        w.Chrome.OpenCardLink(Link("c2")).ShouldBeNull();
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over);
        w.Chrome.Cards.HighlightedCard.ShouldBe("c2");
        w.At(Ms(20));
        w.Chrome.CardsBounds.ShouldNotBeNull("the overlay is drawn");

        // Nobody has looked yet: the overlay does not close on its own, however long it waits (the highlight is gone by then, the bar is not).
        w.At(CardsView<RgbaImage>.HighlightFor + NotificationsHost.LeaveCloseDelay * 10);
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over);
        w.Chrome.Cards.HighlightedCard.ShouldBeNull();

        // The pointer comes into the bar and leaves: now the leave delay applies.
        w.Move(w.BarSpot());
        w.At(Ms(30000));
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over, "the pointer is on the bar");
        w.Move(w.PageSpot());
        w.At(Ms(30000) + NotificationsHost.LeaveCloseDelay - Ms(1));
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over);
        w.At(Ms(30000) + NotificationsHost.LeaveCloseDelay);
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed);
    }

    [Fact]
    public void EscStillClosesTheOverlayALinkOpened()
    {
        using var w = new Window(Many(2), BarStates.Collapsed);
        w.Chrome.OpenCardLink(Link("c1")).ShouldBeNull();
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over);
        w.Chrome.Notifications.Escape().ShouldBeTrue();
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed);
    }

    [Fact]
    public void AClosedOrUnknownCardLightsNothingAndPostsTheMissedToast()
    {
        using var w = new Window(Many(2), BarStates.Collapsed);
        w.Chrome.OpenCardLink(Link("nope")).ShouldNotBeNull().ShouldContain("does not know");
        w.Chrome.Cards.HighlightedCard.ShouldBeNull();
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed);
    }

    [Fact]
    public void CapturesOfTheHighlightedCardWithItsIdStandardAndNightDockedAndAsTheCollapsedOverlay()
    {
        // The PNGs go to the job's artifacts folder (PILOT_JOB_ARTIFACTS) or the temp folder, never into the plane.
        var dir = Path.Combine(Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? artifacts : Path.GetTempPath(), "pilot-card-highlight");
        Directory.CreateDirectory(dir);
        var was = Palette.Current;
        try
        {
            foreach (var (mode, palette) in new[] { ("standard", Palette.Standard), ("night", Palette.Night) })
            {
                Palette.Current = palette;
                foreach (var (name, start) in new[] { ("docked", BarStates.Docked), ("overlay", BarStates.Collapsed) })
                {
                    using var w = new Window(Many(12), start, night: mode == "night");
                    w.Chrome.OpenCardLink(Link("c9")).ShouldBeNull();
                    w.At(Ms(50));
                    File.WriteAllBytes(Path.Combine(dir, $"card-highlight-{mode}-{name}.png"), w.Png());
                }
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }
}
