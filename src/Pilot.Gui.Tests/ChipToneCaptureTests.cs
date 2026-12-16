using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1805's capture: one card per status in <see cref="ChoiceStatus.Rows"/> (Blocked with a long check name, Merged closed a second ago so it still
/// shows), drawn at a narrow and a wide window in the standard palette and in Night. Written only in a pilot job (PILOT_JOB_ARTIFACTS), never in a
/// plain test run; it uses only what the view had before the fix, so the same test captures the before and the after.
/// </summary>
public sealed class ChipToneCaptureTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 9, 10, 0, TimeSpan.Zero);

    [Fact]
    public void ACardPerStatusIsCapturedAtANarrowAndAWideWindowInBothPalettes()
    {
        var folder = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? Directory.CreateDirectory(artifacts).FullName : null;
        var cards = ChoiceStatus.Rows.Keys.Select((status, i) =>
        {
            var merged = status == ChoiceStatus.Merged;
            var note = status switch
            {
                ChoiceStatus.Blocked => "required check build-and-test (windows-latest, net10.0) is failing",
                ChoiceStatus.WaitsForLegs => "review-notes-3, web-header",
                _ => null,
            };
            return new CardRow
            {
                Id = $"c{i + 1}", Bin = CardBin.ForYou, Kind = "pr-ready", Subject = $"flight/CON{134 + i}", Title = $"CON{134 + i}'s PR is {status}",
                Summary = "The review passed; the choice shows the state of the merge.", At = Now.AddMinutes(-2 - i),
                State = merged ? CardState.Closed : CardState.Open, ClosedAt = merged ? Now.AddSeconds(-1) : null,
                Choices = [new CardChoice { Label = "Merge", Verb = Verbs.Merge, Target = $"flight/CON{134 + i}", Args = ["c39574434"], Status = status, Note = note }],
            };
        }).ToList();
        var was = Palette.Current;
        try
        {
            foreach (var (mode, palette) in new[] { ("standard", Palette.Standard), ("night", Palette.Night) })
            {
                foreach (var (width, height) in new[] { (900, 2400), (1600, 2000) })
                {
                    Palette.Current = palette;
                    using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                    var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, Clock = () => Now };
                    chrome.Night.On = mode == "night";
                    chrome.Show(PilotPage.Home);
                    chrome.Render(new SessionsScreen([], "test", Now), null, CardsScreen.From(cards, now: Now), new RectF32(0, 0, width, height));

                    // A page that drew something is not one flat colour: some pixel (RGBA, read as one uint, no copy) differs from the first.
                    var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(renderer.Surface.Pixels.AsSpan());
                    var first = pixels[0];
                    pixels.IndexOfAnyExcept(first).ShouldBeGreaterThanOrEqualTo(0, $"{mode} {width} is one flat colour");
                    if (folder is null)
                    {
                        continue;
                    }
                    var png = Path.Combine(folder, $"chip-tones-{width}-{mode}.png");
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
