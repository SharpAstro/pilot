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

    /// <summary>The most lines drawn at once: a longer script shows the window round the refused line, with a count of the rest.</summary>
    public const int Window = 40;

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

    /// <summary>The first and last 1-based line of the window drawn for a script of <paramref name="count"/> lines whose line <paramref name="refused"/> is marked.</summary>
    public static (int First, int Last) WindowOf(int count, int? refused)
    {
        if (count <= Window)
        {
            return (1, count);
        }
        var first = Math.Clamp((refused ?? 1) - Window / 4, 1, count - Window + 1);
        return (first, first + Window - 1);
    }

    /// <summary>The script as rows: a header naming the shell and folder, the lines in the window, and a count of what is left out.</summary>
    public static Layout.Node Of(ScriptCardDetail detail, Palette p)
    {
        var lines = detail.Script.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        var (first, last) = WindowOf(lines.Length, detail.Line);
        var ground = Ground(p);
        var rows = new List<Layout.Node>
        {
            Layout.Builder.Text($"script · {detail.Shell} · {detail.Folder}", 11f, p.Dim).Selectable().WithTooltip($"{detail.Shell} in {detail.Folder}, handed over by {detail.HandedBy}").RowH(20f),
        };
        if (first > 1)
        {
            rows.Add(Layout.Builder.Text($"… {first - 1} earlier {(first == 2 ? "line" : "lines")}", Size, Quiet(p, ground)).RowH(RowHeight));
        }
        for (var n = first; n <= last; n++)
        {
            rows.Add(Row(n, lines[n - 1], n == detail.Line, p));
        }
        if (last < lines.Length)
        {
            rows.Add(Layout.Builder.Text($"… {lines.Length - last} more {(lines.Length - last == 1 ? "line" : "lines")}", Size, Quiet(p, ground)).RowH(RowHeight));
        }
        return Layout.Builder.VStack([.. rows.Take(1), Layout.Builder.VStack([.. rows.Skip(1)]).Bg(ground).Pad(6f, 4f).HAuto()]).HAuto();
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
