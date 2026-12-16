using DIR.Lib;
using Pilot.Contracts;
using static Pilot.Ui.TranscriptEntryView;

namespace Pilot.Ui;

/// <summary>
/// The watchtower chat's model and effort switch and its context and spend meter (PIL1859), under the box. Both read the node's page only: the
/// chosen pair is <see cref="ChatPage.WatchtowerSetting"/> (never the click), a press goes to the node's <c>watchtower-model</c> and shows working
/// until it answers, a switch that waits says why in a row kept for it, and the meter is built from the session row of the held page.
/// </summary>
internal sealed partial class ChatView<TSurface>
{
    /// <summary>Switches the watchtower to a pair (<c>opus-high</c>, or a bare model), as the node's <c>watchtower-model</c>: null when the node took it, else its refusal. Unset where there is no such verb to call.</summary>
    public Func<string, Task<string?>>? OnSwitchModel { get; set; }

    /// <summary>Switches another node's watchtower, given that node; as <see cref="OnSwitchModel"/>.</summary>
    public Func<NodeMark, string, Task<string?>>? OnSwitchModelOn { get; set; }

    private Func<string, Task<string?>>? CurrentSwitch() => Node is { } node
        ? (OnSwitchModelOn is { } on ? pair => on(node, pair) : null)
        : OnSwitchModel;

    private const string SwitchKeyPrefix = "chat:switch:";

    private readonly ListCursor _switchBars = new();

    /// <summary>The width of the meter's bar, and the height of its row, so the row and the switch's bars share named sizes.</summary>
    internal const float MeterBarWidth = 110f;
    internal const float MeterBarHeight = 6f;
    internal const float MeterRowHeight = 18f;

    /// <summary>The space over the bar that centres it in the row: (<see cref="MeterRowHeight"/> - <see cref="MeterBarHeight"/>) / 2, declared so no view computes a size.</summary>
    internal const float MeterBarTop = 6f;
    internal const float SwitchNoteHeight = 16f;

    private static string ModelOf(string pair) => pair.Contains('-') ? pair[..pair.IndexOf('-')] : pair;

    private static string? EffortOf(string pair) => pair.Contains('-') ? pair[(pair.IndexOf('-') + 1)..] : null;

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>
    /// The two bars and the reserved row under them: the node's pair, a press working or refused, or when a waiting switch happens. None unless the page
    /// carries a session row, its pair and the pairs it offers (so a node whose wire has the verb) and this chat has a command to send to its node.
    /// </summary>
    private IEnumerable<Layout.Node> SwitchRows(Held held)
    {
        if (Embedded || held.Row is null || held.Setting is not { Length: > 0 } setting || held.Pairs is not { Length: > 0 } choices || CurrentSwitch() is not { } send)
        {
            yield break;
        }
        var models = choices.Select(ModelOf).Distinct().ToArray();
        var efforts = choices.Select(EffortOf).OfType<string>().Distinct().ToArray();
        var model = ModelOf(setting);
        var effort = EffortOf(setting);

        var modelItems = models.Select(m => (Capital(m), $"{SwitchKeyPrefix}model:{m}")).ToArray();
        var effortItems = efforts.Select(e => (e, $"{SwitchKeyPrefix}effort:{e}")).ToArray();
        var modelBar = PressBar.Build(Presses, _switchBars, "chat:switch:model", modelItems, Array.IndexOf(models, model), i =>
            Switch(PairFor(choices, models[i], effort), modelItems[i].Item2, send)).WAuto().WithTooltip("The watchtower's model", Layout.DockSide.Top);
        var effortBar = PressBar.Build(Presses, _switchBars, "chat:switch:effort", effortItems, effort is null ? -1 : Array.IndexOf(efforts, effort), i =>
            Switch($"{model}-{efforts[i]}", effortItems[i].Item2, send)).WAuto().WithTooltip("The watchtower's effort", Layout.DockSide.Top);
        yield return Layout.Builder.HStack(modelBar, effortBar).WithGap(12f).WStar().HAuto();

        var refusal = models.Select(m => $"{SwitchKeyPrefix}model:{m}").Concat(efforts.Select(e => $"{SwitchKeyPrefix}effort:{e}"))
            .Select(Presses.RefusedOf).FirstOrDefault(why => why is not null);
        var waits = held.SwitchWaits is { Length: > 0 } why2 ? $"Switches to {Capital(model)}{(effort is null ? "" : $" at {effort}")} · {why2}" : null;
        // One row is kept for it, so the bars and the box never move as a note comes and goes.
        var note = refusal ?? waits;
        var ink = refusal is not null ? Failed : WordsInk;
        yield return (note is null
            ? Layout.Builder.Text(" ", 11f, Dim)
            : WrappedProse.OneLine(note, 11f, ink, vAlign: TextAlign.Center, cut: true).Whole(note)).RowH(SwitchNoteHeight);
    }

    /// <summary>The pair a model press asks for: the model at the current effort where the node offers it, else at the first effort it offers; a bare model stays bare.</summary>
    private static string PairFor(string[] choices, string model, string? effort)
    {
        if (effort is null)
        {
            return model;
        }
        var pair = $"{model}-{effort}";
        return choices.Contains(pair) ? pair : choices.FirstOrDefault(c => ModelOf(c) == model) ?? model;
    }

    private void Switch(string pair, string key, Func<string, Task<string?>> send)
    {
        if (Presses.AnyPendingWith(SwitchKeyPrefix))
        {
            return;
        }
        var run = SwitchAsync(pair, key, send);
        Track?.Invoke(() => run, "chat model");
    }

    private async Task SwitchAsync(string pair, string key, Func<string, Task<string?>> send)
    {
        foreach (var held in Volatile.Read(ref _held).Pairs ?? [])
        {
            Presses.NoteRefused($"{SwitchKeyPrefix}model:{ModelOf(held)}", null);
            if (EffortOf(held) is { } e)
            {
                Presses.NoteRefused($"{SwitchKeyPrefix}effort:{e}", null);
            }
        }
        await Presses.PressAsync(key, key, _ => send(pair));
        Refresh();
        Changed?.Invoke();
    }

    /// <summary>The meter: a thin bar and the words beside it, wrapping to a second row where narrow; null with no session on the page.</summary>
    private Layout.Node? MeterRow(Held held)
    {
        if (Embedded || held.Row is not { } row)
        {
            return null;
        }
        var words = ChatMeter.Words(row, held.CompactShare, Time.GetUtcNow());
        var near = ChatMeter.Near(row, held.CompactShare);
        var ink = near ? StrongInk : WordsInk;
        if (Cells)
        {
            return WrappedProse.OneLine($"{ChatMeter.CellBar(row)} {words}", 12f, ink, cut: true).RowH(MeterRowHeight).Whole(words);
        }
        var fraction = ChatMeter.Fraction(row);
        var fill = MeterFill(Palette.Current, near);
        var bar = Layout.Builder.VStack(
                Layout.Builder.Spacer().RowH(MeterBarTop),
                MeterBar(fraction, fill).RowH(MeterBarHeight))
            .WFixed(MeterBarWidth).RowH(MeterRowHeight);
        var parts = new List<Layout.Node> { bar.WFixed(MeterBarWidth) };
        parts.AddRange(words.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => (Layout.Node)Layout.Builder.Text(w + " ", StatusSize, ink).WAuto().Selectable().RowH(MeterRowHeight)));
        return Layout.Builder.WrapH([.. parts]).WithMaxLines(2, ellipsis: true).WStar().WithTooltip(words, Layout.DockSide.Top);
    }

    /// <summary>
    /// The fill's colour: day's dim ink, or its amber Held at and past the compact share; at night, whose palette is red on black, the brightest red (FailedText,
    /// 4.58:1 on the foot), since Dim is 1.7:1 there. Near full is said in words too, so the colour never carries it alone.
    /// </summary>
    internal static RGBAColor32 MeterFill(Palette palette, bool near) =>
        ReferenceEquals(palette, Palette.Night) ? palette.FailedText : near ? palette.Held : palette.Dim;

    private static Layout.Node MeterBar(float fraction, RGBAColor32 fill)
    {
        var filled = Math.Clamp(fraction, 0f, 1f);
        return filled switch
        {
            <= 0f => Layout.Builder.Spacer().Bg(SessionsView<TSurface>.Track),
            >= 1f => Layout.Builder.Spacer().Bg(fill),
            _ => Layout.Builder.HStack(
                    Layout.Builder.Spacer().Bg(fill).WStar(filled).HStar(),
                    Layout.Builder.Spacer().WStar(1f - filled).HStar())
                .Bg(SessionsView<TSurface>.Track),
        };
    }
}
