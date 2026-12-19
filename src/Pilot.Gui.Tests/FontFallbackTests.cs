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
/// the emoji face second, so every glyph the UI face has still comes from it. CPU-rendered, no window.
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
    private static int[] InkOf(FontFaces faces)
    {
        const int height = 80;
        var width = Symbols.Length * Box;
        using var renderer = new RgbaImageRenderer((uint)width, height);
        var widget = new Widget(renderer) { FontPath = faces.Ui, EmojiFontPath = faces.Emoji, FontFallback = faces.Fallback };
        var tree = Layout.Builder.HStack([.. Symbols.Select(s => Layout.Builder.Text(s, 28f).WFixed(Box))]);
        widget.Paint(tree, width, height);
        var pixels = renderer.Surface.Pixels;
        return [.. Symbols.Select((_, i) =>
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

    private sealed class Widget(Renderer<RgbaImage> renderer) : PixelWidgetBase<RgbaImage>(renderer)
    {
        public void Paint(Layout.Node tree, float width, float height)
        {
            BeginFrame();
            RenderLayout(tree, new RectF32(0, 0, width, height), FontPath, DesignScale.One);
        }
    }
}
