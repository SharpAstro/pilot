using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1801's capture: the For you panel held under the pointer while DE1's pr-ready card merges. Before the fix it showed the card twice,
/// "for you · DE1 · closed" in its place and "merged" below; after it, once, merged in its place. Drawn at a narrow and a wide window in the
/// standard palette and with the Night switch. Written only in a pilot job (PILOT_JOB_ARTIFACTS), never in a plain test run; it uses only
/// what the view had before the fix, so the same test captures the before on main.
/// </summary>
public sealed class HeldMergeCaptureTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 9, 10, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset MergedAt = Now.AddSeconds(-1);

    private static readonly CardRow Other = new()
    {
        Id = "c1", Bin = CardBin.ForYou, Kind = "leg-failed", Subject = "flight/TIA1818/web-header", Title = "TIA1818 compiles against stale siblings",
        At = Now.AddMinutes(-9), State = CardState.Open,
        Choices = [new CardChoice { Label = "Start web-header", Verb = Verbs.StartLeg, Target = "flight/TIA1818/web-header" }],
    };

    private static readonly CardRow Ready = new()
    {
        Id = "c11", Bin = CardBin.ForYou, Kind = "pr-ready", Subject = "flight/CON134", Title = "CON134's PR #135 is ready to merge",
        Summary = "CON134 is reviewed and its PR is ready. Merge lands it; dismissing leaves the PR open.", At = Now.AddMinutes(-2), State = CardState.Open,
        Choices = [new CardChoice { Label = "Merge", Verb = Verbs.Merge, Target = "flight/CON134", Args = ["c39574434"], Status = ChoiceStatus.Passing }],
    };

    private static readonly CardRow Landed = Ready with
    {
        State = CardState.Closed, ClosedAt = MergedAt, Choices = [Ready.Choices[0] with { Status = ChoiceStatus.Merged }],
    };

    [Fact]
    public void TheHeldPanelIsCapturedAsDe1sCardMergesAtANarrowAndAWideWindowInBothPalettes()
    {
        if (Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is not { Length: > 0 } artifacts)
        {
            return;
        }
        var folder = Directory.CreateDirectory(artifacts).FullName;
        var de1 = new NodeMark("10.0.0.9:47731", "10.0.0.9:47731", "DE1", Here: false);
        var was = Palette.Current;
        try
        {
            foreach (var (mode, palette) in new[] { ("standard", Palette.Standard), ("night", Palette.Night) })
            {
                foreach (var (width, height) in new[] { (900, 700), (1600, 900) })
                {
                    Palette.Current = palette;
                    using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                    var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, Clock = () => Now };
                    chrome.Night.On = mode == "night";
                    chrome.Show(PilotPage.Home);
                    var bounds = new RectF32(0, 0, width, height);
                    chrome.Render(new SessionsScreen([], "test", Now), null, CardsScreen.Merge([(de1, CardsScreen.From([Other, Ready], now: Now))], null), bounds);

                    // The pointer rests on the panel, at the window's right edge, and the merge lands under it.
                    chrome.Cards.Pointer = (width - 24f, height / 3f);
                    chrome.Render(new SessionsScreen([], "test", Now), null, CardsScreen.Merge([(de1, CardsScreen.From([Other, Landed], now: Now))], null), bounds);

                    var png = Path.Combine(folder, $"held-merge-{width}-{mode}.png");
                    File.WriteAllBytes(png, PngWriter.Encode(renderer.Surface.Pixels, width, height));
                    File.ReadAllBytes(png).Take(4).ShouldBe(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' });
                }
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }

    /// <summary>
    /// #1802's capture: a card whose merge GitHub is running, with the note "merging" a node before #1802 sends; it read "Merging… merging"
    /// on its chip, and reads "Merging…". Narrow and wide, both palettes, written only in a pilot job.
    /// </summary>
    [Fact]
    public void TheMergingChipIsCapturedAtANarrowAndAWideWindowInBothPalettes()
    {
        if (Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is not { Length: > 0 } artifacts)
        {
            return;
        }
        var folder = Directory.CreateDirectory(artifacts).FullName;
        var merging = Ready with { Choices = [Ready.Choices[0] with { Status = ChoiceStatus.Merging, Note = "merging" }] };
        var was = Palette.Current;
        try
        {
            foreach (var (mode, palette) in new[] { ("standard", Palette.Standard), ("night", Palette.Night) })
            {
                foreach (var (width, height) in new[] { (900, 700), (1600, 900) })
                {
                    Palette.Current = palette;
                    using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                    var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, Clock = () => Now };
                    chrome.Night.On = mode == "night";
                    chrome.Show(PilotPage.Home);
                    chrome.Render(new SessionsScreen([], "test", Now), null, CardsScreen.From([merging, Other], now: Now), new RectF32(0, 0, width, height));

                    var png = Path.Combine(folder, $"merging-chip-{width}-{mode}.png");
                    File.WriteAllBytes(png, PngWriter.Encode(renderer.Surface.Pixels, width, height));
                    File.ReadAllBytes(png).Take(4).ShouldBe(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' });
                }
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }
}
