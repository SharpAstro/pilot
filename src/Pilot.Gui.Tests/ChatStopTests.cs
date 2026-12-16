using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The chat's Stop (#1848): a button beside the box while the page says a turn runs, Esc in the box doing the same, and stopping and
/// stopped by you said from the node's page, never from the click. CPU-rendered; nothing here waits on the wall clock beyond the follow's read.
/// </summary>
public sealed class ChatStopTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 14, 9, 40, 12, TimeSpan.Zero);
    internal const string Stop = "chat:stop";

    internal static ChatPage Page(bool working, bool stopping = false, ChatStopped? stopped = null) => new()
    {
        Entries = [new TranscriptEntry { Index = 0, Kind = TranscriptKind.User, At = At, Text = "check the flights" }],
        Total = 1,
        Working = working,
        Doing = working ? "running pilot status" : null,
        Stopping = stopping ? true : null,
        Stopped = stopped,
    };

    // A chat holding one read of the page, then closed so no follow runs; the page is what the node said.
    internal static async Task<ChatView<RgbaImage>> OpenAsync(RgbaImageRenderer renderer, ChatPage page, Func<Task<string?>>? stop, bool night = false)
    {
        var chat = new ChatView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Time = new FakeClock(), StoppedBySelf = "gui" };
        chat.Night = new NightSwitch { On = night };
        chat.Load = (after, _) => Task.FromResult(page with { Entries = after < 0 ? page.Entries : [] });
        chat.OnSend = _ => Task.FromResult<string?>(null);
        chat.OnStop = stop;
        chat.Open();
        for (var i = 0; i < 500 && chat.Entries.Count == 0; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        chat.Close();
        return chat;
    }

    private static string Described(ChatView<RgbaImage> chat, int width = 600) =>
        string.Join(' ', Layout.Engine.Arrange(chat.Tree(), new Rect<int>(0, 0, width, 800), CellMeasureContext.PixelAuthored)
            .Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value.Trim()));

    private static List<string> Actions(ChatView<RgbaImage> chat)
    {
        chat.Render(new RectF32(0, 0, 1280, 800));
        var regions = new List<ClickableRegion>();
        chat.CollectPaintedRegions(regions);
        return [.. regions.Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action)];
    }

    private static void Click(ChatView<RgbaImage> chat, string action)
    {
        chat.Render(new RectF32(0, 0, 1280, 800));
        var regions = new List<ClickableRegion>();
        chat.CollectPaintedRegions(regions);
        regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
    }

    private static Rect<float> BoxBounds(ChatView<RgbaImage> chat, RgbaImageRenderer renderer) =>
        Layout.Engine.Arrange(chat.Tree(), new Rect<float>(0, 0, 1280, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))
            .Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.TextEditor }).Select(a => a.Bounds).Single();

    private static TaskCompletionSource<string?> Held() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task StopShowsOnlyWhileTheTurnRunsAndOnlyWithAStopCallback()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        Actions(await OpenAsync(renderer, Page(working: true), () => Task.FromResult<string?>(null))).ShouldContain(Stop);
        Actions(await OpenAsync(renderer, Page(working: false), () => Task.FromResult<string?>(null))).ShouldNotContain(Stop);
        Actions(await OpenAsync(renderer, Page(working: true), null)).ShouldNotContain(Stop);
    }

    [Fact]
    public async Task TheBoxDoesNotMoveWhenStopComesAndGoes()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var idle = BoxBounds(await OpenAsync(renderer, Page(working: false), () => Task.FromResult<string?>(null)), renderer);
        var running = BoxBounds(await OpenAsync(renderer, Page(working: true), () => Task.FromResult<string?>(null)), renderer);
        running.Width.ShouldBe(idle.Width, 0.01f);
        running.Height.ShouldBe(idle.Height, 0.01f);
        running.X.ShouldBe(idle.X, 0.01f);
    }

    [Fact]
    public async Task APressCallsTheCommandOnceAndStoppingIsNotShownFromTheClick()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var hold = Held();
        var calls = 0;
        var chat = await OpenAsync(renderer, Page(working: true), () => { calls++; return hold.Task; });
        chat.Track = (work, _) => work();
        Click(chat, Stop);
        calls.ShouldBe(1);
        // The press is with the node: the button reads as pressed, and no second press goes.
        Actions(chat).ShouldNotContain(Stop);
        chat.HandleStop(new InputEvent.KeyDown(InputKey.Escape, InputModifier.None)).ShouldBeFalse();
        calls.ShouldBe(1);
        // The page still says Working, not Stopping: the click alone says nothing of stopping, in the row or on the button.
        Described(chat).ShouldNotContain("stopping", Case.Insensitive);
        Described(chat).ShouldContain("Stop");
        // Once the node's page says Stopping, both say it.
        var stopping = await OpenAsync(renderer, Page(working: true, stopping: true), () => Task.FromResult<string?>(null));
        Described(stopping).ShouldContain("stopping…");
        Described(stopping).ShouldContain("Stopping…");
        hold.SetResult(null);
    }

    [Fact]
    public async Task EscStopsTheTurnOnceAndKeepsTheBoxsText()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var calls = 0;
        var chat = await OpenAsync(renderer, Page(working: true), () => { calls++; return Held().Task; });
        chat.Track = (work, _) => work();
        chat.Tree();
        chat.Input.InsertText("half a thought");
        chat.Ui.Focus.Focus(chat.Input);
        var esc = new InputEvent.KeyDown(InputKey.Escape, InputModifier.None);
        chat.HandleStop(esc).ShouldBeTrue();
        chat.HandleStop(esc).ShouldBeFalse("a stop is with the node already");
        calls.ShouldBe(1);
        chat.Input.Text.ShouldBe("half a thought");
    }

    [Fact]
    public async Task EscWithNoTurnRunningOrNoStopCallbackIsNotTaken()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var esc = new InputEvent.KeyDown(InputKey.Escape, InputModifier.None);
        var idle = await OpenAsync(renderer, Page(working: false), () => Task.FromResult<string?>(null));
        idle.Tree();
        idle.Ui.Focus.Focus(idle.Input);
        idle.HandleStop(esc).ShouldBeFalse();
        var bare = await OpenAsync(renderer, Page(working: true), null);
        bare.Tree();
        bare.Ui.Focus.Focus(bare.Input);
        bare.HandleStop(esc).ShouldBeFalse();
    }

    [Fact]
    public async Task StoppingAndStoppedAreSaidOnlyFromTheNodesPage()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var stop = () => Task.FromResult<string?>(null);
        Described(await OpenAsync(renderer, Page(working: true), stop)).ShouldNotContain("stopping");
        Described(await OpenAsync(renderer, Page(working: true), stop)).ShouldNotContain("stopped");
        Described(await OpenAsync(renderer, Page(working: true, stopping: true), stop)).ShouldContain("stopping…");
        var stopped = new ChatStopped { By = "gui", At = At };
        Described(await OpenAsync(renderer, Page(working: false, stopped: stopped), stop)).ShouldContain("stopped by you");
        Described(await OpenAsync(renderer, Page(working: false, stopped: stopped with { By = "pilot-tui" }), stop)).ShouldContain("stopped by pilot-tui");
        Described(await OpenAsync(renderer, Page(working: true, stopped: stopped), stop)).ShouldNotContain("stopped by", Case.Insensitive);
    }

    [Fact]
    public async Task ARefusalIsSaidUnderTheBoxInTheNodesWords()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = await OpenAsync(renderer, Page(working: true), () => Task.FromResult<string?>("refused: nothing is running"));
        chat.Track = (work, _) => work();
        Click(chat, Stop);
        for (var i = 0; i < 200 && !Described(chat).Contains("refused: nothing is running", StringComparison.Ordinal); i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Described(chat).ShouldContain("refused: nothing is running");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheButtonsLabelAndEdgeAreReadableInBothPalettes(bool night)
    {
        var palette = night ? Palette.Night : Palette.Standard;
        var theme = UiThemes.For(palette);
        var style = theme.Controls.Standard;
        // The button is drawn on the foot's ground; a fill of its own (when it has one) carries the label, else the label is on the ground.
        var ground = palette.RowAltBg;
        Contrast.Ratio(style.Ink, style.RestFill ?? ground).ShouldBeGreaterThanOrEqualTo(4.5, "label");
        Contrast.Ratio(style.Ink, ground).ShouldBeGreaterThanOrEqualTo(4.5, "label on the foot");
        // The stopped-by line is body text on the foot's ground: 4.5:1 in both palettes (night draws it in its brightest red, Failed).
        var was = Palette.Current;
        Palette.Current = palette;
        try
        {
            Contrast.Ratio(ChatView<RgbaImage>.StoppedInk, ground).ShouldBeGreaterThanOrEqualTo(4.5, "stopped by line");
        }
        finally
        {
            Palette.Current = was;
        }
        // The dimmed Stop and Stopping… (the press is with the node) are a disabled control, drawn in the theme's DisabledInk. By day it
        // reads at 4.5:1 too. At night it cannot: only a red of f0 or more reaches 4.5:1 on this ground, and the enabled label is already ff,
        // so a disabled ink that met it would look the same as the enabled one. WCAG 1.4.3 exempts an inactive control, and the state is
        // not carried by the button alone: the status line says "stopping…" in words. Night's disabled ink is held to being visibly dimmer
        // than the enabled label instead.
        var disabled = style.DisabledInk ?? style.Ink;
        if (night)
        {
            Contrast.Ratio(disabled, ground).ShouldBeLessThan(Contrast.Ratio(style.Ink, ground), "disabled reads dimmer than enabled");
            Contrast.Ratio(disabled, ground).ShouldBeGreaterThan(1.5, "disabled still visible");
        }
        else
        {
            Contrast.Ratio(disabled, ground).ShouldBeGreaterThanOrEqualTo(4.5, "disabled label");
        }
        if (style.Edge is { } edge)
        {
            Contrast.Ratio(edge, ground).ShouldBeGreaterThanOrEqualTo(3.0, "edge");
        }
    }
}
