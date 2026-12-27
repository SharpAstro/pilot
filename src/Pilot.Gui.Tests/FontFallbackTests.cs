using System.Collections.Immutable;
using System.Text;
using DIR.Lib;
using Pilot.Contracts;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// A symbol the UI face lacks (⏸ ⏳ ⌛ ⌚ ⏹ ✋) is drawn from the OS emoji face by coverage (PIL1966), through one resolver over the UI face first and
/// the emoji face second, so every glyph the UI face has still comes from it; then come the machine's own faces for symbols and other scripts. CPU-rendered, no window.
/// </summary>
public sealed class FontFallbackTests
{
    private static readonly string[] Symbols = ["⏸", "⏳", "⌛", "⌚", "⏹", "✋"];

    private const int Box = 48;

    [Fact]
    public void ASymbolTheUiFaceLacksIsInkedFromTheEmojiFaceAndNotWithoutTheFallback()
    {
        var emoji = FontResolver.ResolveEmojiFont();
        if (emoji.Length == 0)
        {
            return;
        }

        var with = InkOf(new FontFaces(SessionsCapture.FontPath, emoji, WindowFonts.Resolver(SessionsCapture.FontPath, emoji)));
        for (var i = 0; i < Symbols.Length; i++)
        {
            with[i].ShouldBeGreaterThan(8, $"{Symbols[i]} drawn with the window's faces");
        }

        var without = InkOf(new FontFaces(SessionsCapture.FontPath, null, null));
        without[0].ShouldBe(0, "⏸ is not in the UI face: without the fallback its box stays empty");
    }

    [Fact]
    public void TheResolverNamesTheUiFaceForWhatItHasAndTheEmojiFaceForTheRest()
    {
        var emoji = FontResolver.ResolveEmojiFont();
        if (emoji.Length == 0)
        {
            return;
        }

        var ui = SessionsCapture.FontPath;
        var resolver = WindowFonts.Resolver(ui, emoji).ShouldNotBeNull();
        var uiOnly = new FontFallbackResolver(ui, []);
        foreach (var symbol in new[] { "☕", "✓", "→", "·", "★", "▸" })
        {
            var rune = Rune.GetRuneAt(symbol, 0);
            uiOnly.CanRender(rune).ShouldBeTrue($"{symbol} is in the UI face");
            resolver.TryResolveFont(rune).ShouldBe(ui, $"{symbol} stays in the UI face");
        }

        resolver.TryResolveFont(Rune.GetRuneAt("\U0001F4A4", 0)).ShouldBe(emoji, "💤 comes from the emoji face");
        WindowFonts.Resolver(ui, emoji).ShouldBeSameAs(resolver, "one resolver per pair of faces");
    }

    // The bundled faces stand in for a machine's: the monospace one lacks ∮, which the UI face has.
    [Fact]
    public void WhatNeitherFaceHasIsAskedOfTheMachinesOwnFacesInTheirOrder()
    {
        var ui = SessionsCapture.FontPath;
        var mono = Path.Combine(Path.GetDirectoryName(ui).ShouldNotBeNull(), "DejaVuSansMono.ttf");
        var integral = new Rune('∮');

        WindowFonts.Chain(mono, "", [ui]).ShouldNotBeNull().TryResolveFont(integral).ShouldBe(ui, "no emoji face: the machine's own is asked");
        WindowFonts.Chain(mono, ui, [Path.Combine("nowhere", "other.ttf")]).ShouldNotBeNull().TryResolveFont(integral).ShouldBe(ui, "the emoji face comes before the machine's own");
        WindowFonts.Chain(mono, "", [ui]).ShouldNotBeNull().TryResolveFont(new Rune('→')).ShouldBe(mono, "what the UI face has stays in it");
        WindowFonts.Chain(mono, "", [Path.Combine("nowhere", "other.ttf")]).ShouldBeNull("nothing beside the UI face is on disk");
    }

    // The words a person typed into the chat and saw nothing of (你好), and a symbol a tool prints: on a machine that has a face for them, as Windows does.
    [Fact]
    public void ChineseJapaneseKoreanAndAToolsSymbolAreInkedFromTheMachinesFaces()
    {
        var ui = SessionsCapture.FontPath;
        var fonts = WindowFonts.For(ui);
        string[] texts = [.. new[] { "你", "好", "の", "한", "⎿" }.Where(t => fonts?.CanRender(t) == true)];
        if (texts.Length == 0)
        {
            return;
        }

        InkOf(new FontFaces(ui, FontResolver.ResolveEmojiFont(), fonts), texts).ShouldAllBe(ink => ink > 8, string.Join(' ', texts));
        InkOf(new FontFaces(ui, null, null), texts).ShouldAllBe(ink => ink == 0, "in the UI face alone they are blank");
    }

    // A character no face has makes every face be read. A line of code in ASCII alone asks no other face, until a narrow column cuts it: the ellipsis that ends
    // it is beyond ASCII, and then each character of the line is looked for, a tab among them.
    [Theory]
    [InlineData(1200)]
    [InlineData(200)]
    public void ATabInCodeIsNeverMeasuredWhetherTheColumnCutsTheLineOrNot(int width)
    {
        var ui = SessionsCapture.FontPath;
        using var renderer = new Recording((uint)width, 120);
        var widget = new Widget(renderer)
        {
            FontPath = ui,
            FontFallback = WindowFonts.Chain(ui, "", [Path.Combine(Path.GetDirectoryName(ui).ShouldNotBeNull(), "DejaVuSansMono.ttf")]).ShouldNotBeNull(),
        };

        widget.Paint(SelectableTree.Of(Layout.Builder.Markdown("```\nall:\n\tcp build/output/pilot-gui.exe /usr/local/bin/pilot-gui\n```", TranscriptEntryView.Prose),
            breakLongWords: true), width, 120);

        renderer.Measured.ShouldContain(t => t.StartsWith("    cp ", StringComparison.Ordinal));
        renderer.Measured.Any(t => t.EndsWith('…')).ShouldBe(width == 200, "the narrow column cuts the line, the wide one does not");
        renderer.Measured.ShouldAllBe(t => !t.Any(char.IsControl));
    }

    [Fact]
    public void EveryWidgetTheChromeHoldsCarriesTheOneResolver()
    {
        var emoji = FontResolver.ResolveEmojiFont();
        if (emoji.Length == 0)
        {
            return;
        }

        using var renderer = new RgbaImageRenderer(64, 64);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        var expected = WindowFonts.Resolver(SessionsCapture.FontPath, emoji).ShouldNotBeNull();
        // Every widget the chrome holds, found by reflection on its members, so a widget added later cannot be missed by a hand-kept list.
        var widgets = typeof(PilotChrome<RgbaImage>)
            .GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            .Where(p => p.GetIndexParameters().Length == 0 && typeof(IPixelWidget).IsAssignableFrom(p.PropertyType))
            .Select(p => p.GetValue(chrome) is { } held ? (p.Name, Widget: held) : default)
            .Where(w => w.Name is not null)
            .ToList();
        widgets.Count.ShouldBeGreaterThanOrEqualTo(20, "the chrome holds 20 widgets: " + string.Join(", ", widgets.Select(w => w.Name)));
        foreach (var (name, widget) in widgets)
        {
            var property = widget.GetType().GetProperty("FontFallback").ShouldNotBeNull(name);
            property.GetValue(widget).ShouldBeSameAs(expected, name);
        }
    }

    private readonly record struct FontFaces(string Ui, string? Emoji, FontFallbackResolver? Fallback);

    // The inked pixels in each symbol's box, one box per symbol in a row.
    private static int[] InkOf(FontFaces faces) => InkOf(faces, Symbols);

    private static int[] InkOf(FontFaces faces, string[] symbols)
    {
        const int height = 80;
        var width = symbols.Length * Box;
        using var renderer = new RgbaImageRenderer((uint)width, height);
        var widget = new Widget(renderer) { FontPath = faces.Ui, EmojiFontPath = faces.Emoji, FontFallback = faces.Fallback };
        var tree = Layout.Builder.HStack([.. symbols.Select(s => Layout.Builder.Text(s, 28f).WFixed(Box))]);
        widget.Paint(tree, width, height);
        var pixels = renderer.Surface.Pixels;
        return [.. symbols.Select((_, i) =>
        {
            var count = 0;
            for (var y = 0; y < height; y++)
            {
                for (var x = i * Box; x < (i + 1) * Box; x++)
                {
                    var at = (y * width + x) * 4;
                    count += pixels[at] != 0 || pixels[at + 1] != 0 || pixels[at + 2] != 0 || pixels[at + 3] != 0 ? 1 : 0;
                }
            }
            return count;
        })];
    }

    // Keeps what it is asked to measure.
    private sealed class Recording(uint width, uint height) : RgbaImageRenderer(width, height)
    {
        public List<string> Measured { get; } = [];

        public override (float Width, float Height) MeasureText(ReadOnlySpan<char> text, string fontFamily, float fontSize)
        {
            Measured.Add(text.ToString());
            return base.MeasureText(text, fontFamily, fontSize);
        }
    }

    private sealed class Widget(Renderer<RgbaImage> renderer) : PixelWidgetBase<RgbaImage>(renderer)
    {
        public void Paint(Layout.Node tree, float width, float height)
        {
            BeginFrame();
            RenderLayout(tree, new RectF32(0, 0, width, height), FontPath, DesignScale.One);
        }
    }
}
