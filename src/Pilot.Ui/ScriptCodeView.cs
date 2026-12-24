using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The script of a refused or unreviewed script card (#224), drawn as code: a line number on each line and, on the refused one, a gutter marker
/// and a tinted row, so the line is found by its marker and not by colour alone. Its own dark or light ground (the palette's log ground) is what
/// the ink and the tint are measured against.
/// </summary>
internal static class ScriptCodeView
{
    /// <summary>The gutter's marker on the refused line.</summary>
    public const string Marker = "▶";

    private const float RowHeight = 16f;
    private const float MarkerWidth = 16f;
    private const float NumberWidth = 34f;
    private const float Size = 11f;

    /// <summary>The ground the code is drawn on.</summary>
    public static RGBAColor32 Ground(Palette p) => p.LogBg;

    /// <summary>The refused row's tint: the ground with the palette's failed colour mixed in.</summary>
    public static RGBAColor32 Tint(Palette p) => Contrast.Mix(Ground(p), p.Failed, 0.22);

    /// <summary>The ink of the script's text on <paramref name="bg"/>: the palette's body ink, mixed toward its bright one until it reads at 4.5:1.</summary>
    public static RGBAColor32 Ink(Palette p, RGBAColor32 bg) => Contrast.Readable(p.Body, bg, p.Bright);

    /// <summary>The marker's and the line numbers' ink on <paramref name="bg"/>.</summary>
    public static RGBAColor32 Quiet(Palette p, RGBAColor32 bg) => Contrast.Readable(p.Dim, bg, p.Bright);

    /// <summary>
    /// The script as rows: a header naming the shell and folder, the lines in the window round the refused one, and a count of what is left out. A long
    /// encoded run stands as its kind and size (#2127); whenever anything is not drawn the header says how much, so nobody overrules without knowing.
    /// </summary>
    public static Layout.Node Of(ScriptCardDetail detail, Palette p)
    {
        var shown = ScriptText.Show(detail.Script, detail.Line);
        var ground = Ground(p);
        var head = new List<Layout.Node>
        {
            Layout.Builder.Text($"script · {detail.Shell} · {detail.Folder}", 11f, p.Dim).Selectable().WithTooltip($"{detail.Shell} in {detail.Folder}, handed over by {detail.HandedBy}").RowH(20f),
        };
        if (shown.HiddenCharacters > 0)
        {
            var hidden = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{shown.HiddenCharacters:N0} characters of this script are not shown here. Overrule and run runs all of it.");
            head.Add(WrappedProse.Lines([hidden], 11f, p.Body).HAuto());
        }
        var rows = new List<Layout.Node>();
        if (shown.LinesBefore > 0)
        {
            rows.Add(Layout.Builder.Text($"… {shown.LinesBefore} earlier {(shown.LinesBefore == 1 ? "line" : "lines")}", Size, Quiet(p, ground)).RowH(RowHeight));
        }
        foreach (var row in shown.Rows)
        {
            rows.Add(Row(row.First, row.Text, detail.Line >= row.First && detail.Line <= row.Last, p));
        }
        if (shown.LinesAfter > 0)
        {
            rows.Add(Layout.Builder.Text($"… {shown.LinesAfter} more {(shown.LinesAfter == 1 ? "line" : "lines")}", Size, Quiet(p, ground)).RowH(RowHeight));
        }
        // The box takes the card's width, so the ground is behind the code and a long line ends in its ellipsis inside it.
        return Layout.Builder.VStack([.. head, Layout.Builder.VStack([.. rows]).Bg(ground).Pad(6f, 4f).WStar().HAuto()]).WStar().HAuto();
    }

    private static Layout.Node Row(int number, string text, bool refused, Palette p)
    {
        var bg = refused ? Tint(p) : Ground(p);
        var ink = Ink(p, bg);
        var quiet = Quiet(p, bg);
        var gutter = Layout.Builder.Text(refused ? Marker : "", Size, refused ? ink : quiet).WFixed(MarkerWidth);
        var shown = text.Length == 0 ? " " : text;
        var row = Layout.Builder.HStack(
                gutter,
                Layout.Builder.Text(number.ToString(System.Globalization.CultureInfo.InvariantCulture), Size, quiet).WFixed(NumberWidth),
                // A long line ends in an ellipsis and says the whole of it on hover.
                Layout.Builder.Text(shown, Size, ink).Selectable().Whole(shown).WStar())
            .RowH(RowHeight);
        return refused ? row.Bg(bg) : row;
    }
}
