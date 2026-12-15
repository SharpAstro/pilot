using System.Text.Json;
using DIR.Lib;
using Pilot.Contracts;
using Shouldly;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// The asks and always-allow rules the chat's tests show, worded as the node words them: <c>Fixtures/allow-rule-words.json</c>, which
/// AllowRulesTests in Pilot.Node.Tests holds to the node's own code, so a capture never shows words the node would not send (PIL1857).
/// </summary>
internal static class AllowRuleWords
{
    private static readonly Lazy<Dictionary<string, JsonElement>> Items = new(() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "allow-rule-words.json"))).RootElement.EnumerateArray()
            .ToDictionary(i => Text(i, "id"), StringComparer.Ordinal));

    // The node sends the input as it came: an apostrophe stays one.
    private static readonly JsonSerializerOptions AsSent = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Text(JsonElement item, string name) => item.GetProperty(name).GetString().ShouldNotBeNull();

    /// <summary>The rule's words for the fixture's item <paramref name="id"/>.</summary>
    public static string Says(string id) => Text(Items.Value[id], "says");

    /// <summary>The ask the fixture's item <paramref name="id"/> is, as the chat page carries it.</summary>
    public static ChatAsk Ask(string id, string requestId, DateTimeOffset at) => Items.Value[id] is var item
        ? new ChatAsk { Id = requestId, Tool = Text(item, "tool"), Summary = Text(item, "summary"), Input = JsonSerializer.Serialize(item.GetProperty("input"), AsSent), AlwaysSays = Text(item, "says"), At = at }
        : throw new InvalidOperationException();

    /// <summary>The rule the fixture's item <paramref name="id"/> keeps, as the chat page lists it.</summary>
    public static ChatAllowRule Rule(string id, string ruleId, DateTimeOffset at) => new() { Id = ruleId, Tool = Text(Items.Value[id], "tool"), Says = Says(id), At = at };
}

/// <summary>Measures a panel of the chat as it is drawn: every text's ink against the fill under it, every control's edge against the panel's ground.</summary>
internal static class PanelContrast
{
    /// <summary>
    /// Holds the panel on <see cref="Palette.Marked"/> in <paramref name="arranged"/> to WCAG AA in the palette it was built with: 4.5:1 for text, 3:1 for
    /// the edge of a button. A button that takes no press now (its words on its own flat fill) is let off, as the standard does.
    /// </summary>
    public static void ShouldMeetAa(IReadOnlyList<Layout.ArrangedNode<float>> arranged, Palette palette, int buttons)
    {
        var start = -1;
        for (var i = 0; i < arranged.Count && start < 0; i++)
        {
            start = arranged[i].Node.Background == palette.Marked ? i : -1;
        }
        start.ShouldBeGreaterThanOrEqualTo(0, "the panel");
        var (texts, edges) = (0, 0);
        // What is under each depth: the panel's own nodes follow it, deeper than it.
        var fills = new List<(int Depth, RGBAColor32 Fill, bool Off)> { (arranged[start].Depth, palette.Marked, false) };
        for (var i = start + 1; i < arranged.Count && arranged[i].Depth > arranged[start].Depth; i++)
        {
            var (node, depth) = (arranged[i].Node, arranged[i].Depth);
            fills.RemoveAll(f => f.Depth >= depth);
            var off = fills[^1].Off || node.DisabledReason is not null;
            if (node.BorderStyle is { } border && !off)
            {
                Contrast.Ratio(border.Color, palette.Marked).ShouldBeGreaterThanOrEqualTo(3.0, "a button's edge on the panel's ground");
                edges++;
            }
            if (node.Background is { } fill || off != fills[^1].Off)
            {
                fills.Add((depth, node.Background ?? fills[^1].Fill, off));
            }
            if (node is Layout.Node.Leaf { Content: Layout.Content.Text { Value.Length: > 0 } text } && text.Value.Trim().Length > 0 && !off)
            {
                Contrast.Ratio(text.Color, fills[^1].Fill).ShouldBeGreaterThanOrEqualTo(Contrast.AA, $"'{text.Value}'");
                texts++;
            }
        }
        texts.ShouldBeGreaterThan(buttons);
        edges.ShouldBe(buttons, "every button that takes a press has an edge");
    }
}
