using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The For you bar's Edge-style unpinned behaviour (#1421), on the host with a driven clock: no renderer, no window. A pointer resting on the collapsed
/// strip opens the bar over the page after a short delay; once it leaves, the bar collapses after another unless it returns or a hold applies; the
/// chord opens it held; docked ignores the pointer; and hovering never writes gui-settings.json.
/// </summary>
public sealed class NotificationsHoverTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static NotificationsHost Collapsed(BarStates last = BarStates.Over)
    {
        var host = new NotificationsHost { State = last };
        host.State = BarStates.Collapsed;
        return host;
    }

    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    [Fact]
    public void ThePointerOnTheStripOpensItOverAfterTheOpenDelayAndNotBefore()
    {
        var host = Collapsed();
        host.PointerOver(true, T0);
        host.Advance(T0 + NotificationsHost.HoverOpenDelay - Ms(1));
        host.State.ShouldBe(BarStates.Collapsed, "one tick short of the delay opens nothing");
        host.Advance(T0 + NotificationsHost.HoverOpenDelay);
        host.State.ShouldBe(BarStates.Over);
        host.HoverOpened.ShouldBeTrue();

        var left = Collapsed();
        left.PointerOver(true, T0);
        left.PointerOver(false, T0 + Ms(100));
        left.Advance(T0 + Ms(1000));
        left.State.ShouldBe(BarStates.Collapsed, "leaving before the delay opens nothing");
    }

    [Fact]
    public void AHoverOpenedBarCollapsesTheLeaveDelayAfterThePointerLeftAndAReturnKeepsIt()
    {
        var host = Collapsed();
        host.PointerOver(true, T0);
        host.Advance(T0 + NotificationsHost.HoverOpenDelay);
        var left = T0 + Ms(1000);
        host.PointerOver(false, left);
        host.Advance(left + NotificationsHost.LeaveCloseDelay - Ms(1));
        host.State.ShouldBe(BarStates.Over, "not before the delay");
        host.Advance(left + NotificationsHost.LeaveCloseDelay);
        host.State.ShouldBe(BarStates.Collapsed);

        var back = Collapsed();
        back.PointerOver(true, T0);
        back.Advance(T0 + NotificationsHost.HoverOpenDelay);
        back.PointerOver(false, left);
        back.PointerOver(true, left + Ms(200));
        back.Advance(left + Ms(5000));
        back.State.ShouldBe(BarStates.Over, "a return within the delay keeps it open");
    }

    [Fact]
    public void AHoldKeepsItOpenPastTheDelayAndTheDelayStartsWhenTheHoldEnds()
    {
        var held = true;
        var host = Collapsed();
        host.HeldOpen = () => held;
        host.PointerOver(true, T0);
        host.Advance(T0 + NotificationsHost.HoverOpenDelay);
        var left = T0 + Ms(1000);
        host.PointerOver(false, left);
        host.Advance(left + NotificationsHost.LeaveCloseDelay * 3);
        host.State.ShouldBe(BarStates.Over, "held open past the delay");

        var ended = left + Ms(3000);
        held = false;
        host.Advance(ended);
        host.Advance(ended + NotificationsHost.LeaveCloseDelay - Ms(1));
        host.State.ShouldBe(BarStates.Over, "the delay starts when the hold ends, not when the pointer left");
        host.Advance(ended + NotificationsHost.LeaveCloseDelay);
        host.State.ShouldBe(BarStates.Collapsed);
    }

    [Fact]
    public void TheChordOpensItHeldAndOnlyTheChordEscapeOrAPressOutsideCloseIt()
    {
        var host = Collapsed();
        host.Toggle();
        host.State.ShouldBe(BarStates.Over);
        host.HoverOpened.ShouldBeFalse("the chord opens it held");
        host.PointerOver(true, T0);
        host.PointerOver(false, T0 + Ms(100));
        host.Advance(T0 + Ms(10_000));
        host.State.ShouldBe(BarStates.Over, "leaving does not close a held bar");

        host.Toggle();
        host.State.ShouldBe(BarStates.Collapsed, "the chord closes it");

        host.Toggle();
        host.Escape().ShouldBeTrue();
        host.State.ShouldBe(BarStates.Collapsed, "Esc closes it");

        host.Toggle();
        host.State = BarStates.Collapsed;
        host.State.ShouldBe(BarStates.Collapsed, "a press outside sets the state collapsed (OutsideAction)");
        host.Escape().ShouldBeFalse("nothing to close");
    }

    [Fact]
    public void ADockedBarIgnoresThePointerAndEscape()
    {
        var host = new NotificationsHost { State = BarStates.Docked };
        host.PointerOver(true, T0);
        host.PointerOver(false, T0 + Ms(100));
        host.Advance(T0 + Ms(10_000));
        host.State.ShouldBe(BarStates.Docked);
        host.HoverPending.ShouldBeFalse();
        host.Escape().ShouldBeFalse();
        host.State.ShouldBe(BarStates.Docked);
    }

    [Fact]
    public void ThePinDocksAnOverBarAndUnpinningLeavesItOpenAsIfHovered()
    {
        var held = Collapsed();
        held.Toggle();
        held.TogglePin();
        held.State.ShouldBe(BarStates.Docked, "the pin docks an open bar");

        held.TogglePin();
        held.State.ShouldBe(BarStates.Over, "unpinning leaves it open");
        held.HoverOpened.ShouldBeTrue("as if hovered");
        held.Advance(T0 + Ms(10_000));
        held.State.ShouldBe(BarStates.Over, "the pointer is on the pin, so it stays");
        var left = T0 + Ms(20_000);
        held.PointerOver(false, left);
        held.Advance(left + NotificationsHost.LeaveCloseDelay - Ms(1));
        held.State.ShouldBe(BarStates.Over);
        held.Advance(left + NotificationsHost.LeaveCloseDelay);
        held.State.ShouldBe(BarStates.Collapsed, "it closes once the pointer has left");
    }

    [Fact]
    public void TheHostOwesAFrameWhileAHoverDeadlineIsPendingAndNotOtherwise()
    {
        var host = Collapsed();
        host.Animating.ShouldBeFalse();
        host.PointerOver(true, T0);
        host.Animating.ShouldBeTrue("an open is due");
        host.PointerOver(false, T0 + Ms(10));
        host.Animating.ShouldBeFalse("cancelled by leaving");

        host.PointerOver(true, T0 + Ms(20));
        host.Advance(T0 + Ms(20) + NotificationsHost.HoverOpenDelay);
        host.State.ShouldBe(BarStates.Over);
        host.Animating.ShouldBeFalse("open with the pointer on it: nothing due");
        host.PointerOver(false, T0 + Ms(1000));
        host.Animating.ShouldBeTrue("a close is due");
        host.Advance(T0 + Ms(1000) + NotificationsHost.LeaveCloseDelay);
        host.Animating.ShouldBeFalse("collapsed, nothing due");
    }

    [Fact]
    public void AHoverOpenAndCloseLeavesTheFileUnwrittenAndABarLeftOverLoadsAsTheStrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pilot-hover-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "gui.json");
            using (var file = GuiSettingsFile.Open(path))
            {
                var host = new NotificationsHost();
                file.Attach(host);
                host.State = BarStates.Collapsed;
                host.Toggle();
                host.State = BarStates.Collapsed;
                host.TogglePin();
                host.State = BarStates.Collapsed;
                // The setup above is a person's choices and may write; the file is now what it is, and hovering must not change it.
                host.State = BarStates.Over;
                host.State = BarStates.Collapsed;
                file.Flush();
                File.Delete(path);

                host.PointerOver(true, T0);
                host.Advance(T0 + NotificationsHost.HoverOpenDelay);
                host.State.ShouldBe(BarStates.Over);
                host.PointerOver(false, T0 + Ms(1000));
                host.Advance(T0 + Ms(1000) + NotificationsHost.LeaveCloseDelay);
                host.State.ShouldBe(BarStates.Collapsed);
                file.Flush();
                File.Exists(path).ShouldBeFalse("a hover open and close is never written");
            }

            File.Delete(path);
            using (var file = GuiSettingsFile.Open(path))
            {
                var host = new NotificationsHost();
                file.Attach(host);
                host.State = BarStates.Over;
                file.Flush();
            }
            using (var again = GuiSettingsFile.Open(path))
            {
                var back = new NotificationsHost();
                again.Attach(back);
                back.State.ShouldBe(BarStates.Collapsed, "a bar left over starts as the strip");
                back.LastOpen.ShouldBe(BarStates.Over);
            }

            File.WriteAllText(path, """{ "notificationsBar": "over" }""");
            using var old = GuiSettingsFile.Open(path);
            var fromOld = new NotificationsHost();
            old.Attach(fromOld);
            fromOld.State.ShouldBe(BarStates.Collapsed, "a file saying over loads collapsed");
            fromOld.LastOpen.ShouldBe(BarStates.Over);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // The window path (#1421): the chrome's own HandleInput with moves and a window leave, frames drawn on the CPU at a driven clock.
    private const int W = 1920, H = 1080;

    private static CardRow AnswerCard() => new()
    {
        Id = "a1", Bin = CardBin.Ring, Kind = "pr-review-design", Subject = "pr/acme/widget#7", Title = "A question of design", Summary = "Which way?",
        At = Live.At, State = CardState.Open,
        Choices = [new CardChoice { Label = "Answer", Verb = Verbs.FixPr, Target = "pr/acme/widget#7", AsksFor = "Your answer" }],
    };

    private sealed class Window : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new(W, H);
        public readonly PilotChrome<RgbaImage> Chrome;
        public DateTimeOffset Now = T0;
        public readonly CardsScreen Cards = CardsScreen.From([AnswerCard()]);

        public Window(BarStates start = BarStates.Collapsed, PilotPage page = PilotPage.Jobs)
        {
            var sessions = new SessionsView<RgbaImage>(_renderer);
            Chrome = new PilotChrome<RgbaImage>(_renderer, sessions) { FontPath = SessionsCapture.FontPath };
            Chrome.Clock = () => Now;
            Chrome.Notifications.State = BarStates.Over;
            Chrome.Notifications.State = start;
            Chrome.Show(page);
            // As Pilot.Gui's Program.cs builds it: the router over the chrome's widgets, a key nothing painted took going to the page.
            Router = new InputRouter(sessions.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => Chrome.Widgets, Unhandled = evt => Chrome.PageWidget.HandleInput(evt) };
            Frame();
        }

        /// <summary>The window's router, for a press or a key that goes past the chrome's own handler as the window sends it.</summary>
        public InputRouter Router { get; }

        public void Frame()
        {
            var data = PageData.For("sample");
            Chrome.Render(data.Sessions, data.Flights, Cards, data.Jobs, data.Fleet, data.Repos, new RectF32(0, 0, W, H), data.Machines);
            Router.AfterPaint();
        }

        /// <summary>One input as the window gives it: the chrome's handler first, then the router; true when either took it.</summary>
        public bool Send(InputEvent evt)
        {
            var taken = Chrome.HandleInput(evt) || Router.Handle(evt);
            Frame();
            return taken;
        }

        /// <summary>The centre of the painted text field <paramref name="input"/>, in the cards panel.</summary>
        public (float X, float Y) FieldSpot(TextInputState input)
        {
            var regions = new List<ClickableRegion>();
            Chrome.Cards.CollectPaintedRegions(regions);
            var r = regions.Last(x => x.Result is HitResult.TextInputHit hit && ReferenceEquals(hit.Input, input));
            return (r.X + r.Width / 2f, r.Y + r.Height / 2f);
        }

        public void At(TimeSpan later)
        {
            Now = T0 + later;
            Frame();
        }

        public (float X, float Y) Strip()
        {
            var regions = new List<ClickableRegion>();
            Chrome.NotificationsLayer.CollectPaintedRegions(regions);
            var r = regions.Single(x => x.Result is HitResult.ButtonHit b && b.Action == NotificationsHost.HandleAction);
            return (r.X + r.Width / 2f, r.Y + r.Height / 2f);
        }

        public (float X, float Y) PageSpot() => (Chrome.PageBounds.ShouldNotBeNull().Value.X + 40f, Chrome.PageBounds.ShouldNotBeNull().Value.Y + 200f);

        public (float X, float Y) BarSpot() => (Chrome.CardsBounds.ShouldNotBeNull().Value.X + 40f, Chrome.CardsBounds.ShouldNotBeNull().Value.Y + 40f);

        public void Move((float X, float Y) at) => Chrome.HandleInput(new InputEvent.MouseMove(at.X, at.Y));

        public void Dispose() => _renderer.Dispose();
    }

    [Fact]
    public void AMoveOntoTheStripAndAFramePastTheOpenDelayOpenTheBarOverThePageWithThePageUnchanged()
    {
        using var w = new Window();
        var page = w.Chrome.PageBounds;
        w.Move(w.Strip());
        w.At(NotificationsHost.HoverOpenDelay - Ms(1));
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed);
        w.At(NotificationsHost.HoverOpenDelay);
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over);
        w.Chrome.Notifications.HoverOpened.ShouldBeTrue();
        w.Chrome.PageBounds.ShouldBe(page, "the open-over bar reflows nothing");
        w.Chrome.CardsBounds.ShouldNotBeNull();
    }

    [Fact]
    public void AMoveOntoThePageCollapsesAHoverOpenedBarAfterTheLeaveDelayAndNotBefore()
    {
        using var w = new Window();
        w.Move(w.Strip());
        w.At(NotificationsHost.HoverOpenDelay);
        w.Move(w.BarSpot());
        w.At(Ms(2000));
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over, "the pointer on the bar keeps it");
        var left = Ms(3000);
        w.Now = T0 + left;
        w.Move(w.PageSpot());
        w.At(left + NotificationsHost.LeaveCloseDelay - Ms(1));
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over);
        w.At(left + NotificationsHost.LeaveCloseDelay);
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed);
    }

    [Fact]
    public void ThePointerLeavingTheWindowFromOverTheBarCollapsesItAfterTheLeaveDelay()
    {
        using var w = new Window();
        w.Move(w.Strip());
        w.At(NotificationsHost.HoverOpenDelay);
        w.Move(w.BarSpot());
        var left = Ms(1000);
        w.Now = T0 + left;
        w.Chrome.HandleInput(new InputEvent.PointerLeft());
        w.Chrome.Pointer.ShouldBeNull();
        w.At(left + NotificationsHost.LeaveCloseDelay - Ms(1));
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over);
        w.At(left + NotificationsHost.LeaveCloseDelay);
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed);
    }

    [Fact]
    public void AnAnswerFieldWithTheKeyboardKeepsTheBarOpenWithThePointerAwayUntilItLosesIt()
    {
        using var w = new Window();
        w.Move(w.Strip());
        w.At(NotificationsHost.HoverOpenDelay);
        var card = w.Cards.Open[0];
        var field = w.Chrome.Cards.WordsOf(card, card.Choices[0]);
        // A press on the field's painted region and typing, as the window sends them: the chrome's handler, then the router.
        var at = w.FieldSpot(field);
        w.Move(at);
        w.Send(new InputEvent.MouseDown(at.X, at.Y));
        w.Send(new InputEvent.MouseUp(at.X, at.Y, MouseButton.Left));
        w.Chrome.Cards.Ui.Focus.Current.ShouldBeSameAs(field, "the press gave the answer field the keyboard");
        w.Send(new InputEvent.TextInput("y"));
        field.Text.ShouldBe("y", "the typing reached the field");
        w.Now = T0 + Ms(1000);
        w.Move(w.PageSpot());
        w.At(Ms(10_000));
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over, "held while the field has the keyboard, the pointer on the page");

        w.Chrome.Cards.Ui.Focus.BlurIfFocused(field);
        w.At(Ms(10_001));
        w.At(Ms(10_001) + NotificationsHost.LeaveCloseDelay - Ms(1));
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over, "the leave delay starts when the field lost the keyboard");
        w.At(Ms(10_001) + NotificationsHost.LeaveCloseDelay);
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed, "it closes once the field lost the keyboard");
    }

    [Fact]
    public void EscClosesThePagesOpenTranscriptBeforeTheBarOverIt()
    {
        using var w = new Window(page: PilotPage.Sessions);
        w.Chrome.Sessions.Transcript.Load = (_, _, _, _) => Task.FromResult(new TranscriptPage { Entries = [], Total = 0 });
        w.Send(new InputEvent.KeyDown(InputKey.Down, InputModifier.None));
        w.Send(new InputEvent.KeyDown(InputKey.Enter, InputModifier.None));
        w.Chrome.Sessions.Transcript.IsOpen.ShouldBeTrue("Enter opens the selected row's transcript");
        w.Chrome.Notifications.Toggle();
        w.Frame();
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over);

        var esc = new InputEvent.KeyDown(InputKey.Escape, InputModifier.None);
        w.Send(esc).ShouldBeTrue();
        w.Chrome.Sessions.Transcript.IsOpen.ShouldBeFalse("the page's open layer takes the first Esc");
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over, "and the bar stays");
        w.Send(esc).ShouldBeTrue();
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed, "the next Esc, which the page does not take, closes the bar");
    }

    [Fact]
    public void EscClosesABarOpenedByTheChordOrByHoverAndLeavesADockedBarAlone()
    {
        using var w = new Window();
        var esc = new InputEvent.KeyDown(InputKey.Escape, InputModifier.None);
        w.Chrome.HandleInput(esc).ShouldBeFalse("nothing is open");

        w.Chrome.Notifications.Toggle();
        w.Frame();
        w.Chrome.HandleInput(esc).ShouldBeTrue();
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed, "the chord's bar");

        w.Move(w.Strip());
        w.At(NotificationsHost.HoverOpenDelay);
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over);
        w.Chrome.HandleInput(esc).ShouldBeTrue();
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed, "a hover-opened bar");

        w.Chrome.Notifications.State = BarStates.Docked;
        w.Frame();
        w.Chrome.HandleInput(esc).ShouldBeFalse();
        w.Chrome.Notifications.State.ShouldBe(BarStates.Docked, "a docked bar is left to the page");
    }

    [Fact]
    public void ABarClosedByEscOrTheChordStaysClosedUnderAPointerThatHasNotMoved()
    {
        using var w = new Window();
        var esc = new InputEvent.KeyDown(InputKey.Escape, InputModifier.None);
        w.Move(w.Strip());
        w.At(NotificationsHost.HoverOpenDelay);
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over);
        w.Chrome.HandleInput(esc).ShouldBeTrue();
        w.At(Ms(1000));
        w.At(Ms(5000));
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed, "Esc with the pointer still on the strip");

        w.Move(w.Strip());
        w.At(Ms(5000) + NotificationsHost.HoverOpenDelay);
        w.Chrome.Notifications.State.ShouldBe(BarStates.Over, "a fresh move onto the strip opens it again");

        w.Chrome.Notifications.Toggle();
        w.Frame();
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed, "the chord closes it");
        w.At(Ms(9000));
        w.At(Ms(12_000));
        w.Chrome.Notifications.State.ShouldBe(BarStates.Collapsed, "the chord with the pointer still on the strip");
    }

    [Fact]
    public void ADockedBarDrawsNoStripOnTheNotificationsPage()
    {
        using var w = new Window(BarStates.Docked);
        w.Chrome.Show(PilotPage.Notifications);
        w.Frame();
        var regions = new List<ClickableRegion>();
        w.Chrome.NotificationsLayer.CollectPaintedRegions(regions);
        regions.Any(x => x.Result is HitResult.ButtonHit { Action: NotificationsHost.HandleAction }).ShouldBeFalse("a docked bar shows no strip over the list");
    }

    [Fact]
    public void ADockedBarIgnoresTheMoves()
    {
        using var w = new Window(BarStates.Docked);
        w.Move((W - 5f, 300f));
        w.Move(w.PageSpot());
        w.Chrome.HandleInput(new InputEvent.PointerLeft());
        w.At(Ms(10_000));
        w.Chrome.Notifications.State.ShouldBe(BarStates.Docked);
        w.Chrome.Notifications.HoverPending.ShouldBeFalse();
    }
}
