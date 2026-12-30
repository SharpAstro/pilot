using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The script of a refused or unreviewed script card (#224), drawn as code: a line number on each line and, on each refused one, a gutter marker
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
    // A row that is clicked is a hit target of its own.
    private const float FoldHeight = 24f;
    private const float Indent = 14f;

    /// <summary>The ground the code is drawn on.</summary>
    public static RGBAColor32 Ground(Palette p) => p.LogBg;

    /// <summary>The refused row's tint: the ground with the palette's failed colour mixed in.</summary>
    public static RGBAColor32 Tint(Palette p) => Contrast.Mix(Ground(p), p.Failed, 0.22);

    /// <summary>The ink of the script's text on <paramref name="bg"/>: the palette's body ink, mixed toward its bright one until it reads at 4.5:1.</summary>
    public static RGBAColor32 Ink(Palette p, RGBAColor32 bg) => Contrast.Readable(p.Body, bg, p.Bright);

    /// <summary>The marker's and the line numbers' ink on <paramref name="bg"/>.</summary>
    public static RGBAColor32 Quiet(Palette p, RGBAColor32 bg) => Contrast.Readable(p.Dim, bg, p.Bright);

    /// <summary>
    /// The script as rows: a header naming the script file it is read from (#2128), or "script", with the shell and folder, the lines in the window round the refused one, and a count of what is left out. A long
    /// encoded run stands as its kind and size (#2127); whenever anything is not drawn the header says how much, so nobody overrules without knowing.
    /// </summary>
    public static Layout.Node Of(ScriptCardDetail detail, Palette p)
    {
        var shown = ScriptText.Show(detail.Script, detail.Line);
        var ground = Ground(p);
        // A file's name stands where "script" does; its whole path is on hover, and the line numbers below are the file's own.
        var (name, path) = detail.ScriptFile is { Length: > 0 } file ? (FileName(file), $"{file}\n") : ("script", "");
        var head = new List<Layout.Node>
        {
            Layout.Builder.Text($"{name} · {detail.Shell} · {detail.Folder}", 11f, p.Dim).Selectable()
                .WithTooltip($"{path}{detail.Shell} in {detail.Folder}, handed over by {detail.HandedBy}").WStar().RowH(20f),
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
        var marked = detail.Refused.Select(r => r.Line).OfType<int>().ToHashSet();
        foreach (var row in shown.Rows)
        {
            rows.Add(Row(row.First, row.Text, marked.Any(n => n >= row.First && n <= row.Last), p));
        }
        if (shown.LinesAfter > 0)
        {
            rows.Add(Layout.Builder.Text($"… {shown.LinesAfter} more {(shown.LinesAfter == 1 ? "line" : "lines")}", Size, Quiet(p, ground)).RowH(RowHeight));
        }
        // The box takes the card's width, so the ground is behind the code and a long line ends in its ellipsis inside it.
        return Layout.Builder.VStack([.. head, Layout.Builder.VStack([.. rows]).Bg(ground).Pad(6f, 4f).WStar().HAuto()]).WStar().HAuto();
    }

    // Either separator, whichever machine wrote the card.
    private static string FileName(string path)
    {
        var name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        return ScriptText.Printable(name.Length > 0 ? name : path);
    }

    /// <summary>The most other decoded files listed, and the most things not read said, before a count stands for the rest.</summary>
    private const int MaxListed = 50;

    private const int MaxSaid = 8;

    /// <summary>The mark before words that warn: beside the words, never colour alone.</summary>
    public const string Warning = "!";

    /// <summary>
    /// What the script's encoded text unpacks to (#2127), under the script: each file the script runs, open, with its name and the line it came
    /// from; the others as one folded list that opens each by a click; and what was not read, in words.
    /// </summary>
    /// <param name="open">Whether a fold is open: <c>files</c> for the list, a file's index for one file.</param>
    /// <param name="toggle">Opens or folds one.</param>
    public static Layout.Node Decoded(CardDecoded decoded, Palette p, string cardId, Func<string, bool> open, Action<string> toggle)
    {
        var ground = Ground(p);
        var ink = Ink(p, ground);
        var quiet = Quiet(p, ground);
        var rows = new List<Layout.Node>();
        var others = new List<int>();
        for (var i = 0; i < decoded.Files.Length; i++)
        {
            var file = decoded.Files[i];
            if (file.RunOn.Length == 0)
            {
                others.Add(i);
                continue;
            }
            var name = ScriptText.Printable(file.Name);
            rows.Add(Layout.Builder.Text(name, Size, ink).Selectable().Whole(name).WStar().RowH(RowHeight));
            rows.Add(WrappedProse.Lines([$"run by the script · {About(file)}"], Size, quiet).HAuto());
            Body(rows, file, p, cardId);
        }
        if (others.Count > 0)
        {
            var list = open("files");
            rows.Add(Fold(list, $"{others.Count} {(decoded.Files.Length == others.Count ? "decoded" : "other")} {(others.Count == 1 ? "file" : "files")}", cardId, "files", toggle, p));
            foreach (var i in list ? others.Take(MaxListed) : [])
            {
                var file = decoded.Files[i];
                var key = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var shown = open(key);
                rows.Add(Fold(shown, ScriptText.Printable(file.Name), cardId, key, toggle, p));
                // Set in under its fold's name, so it is read as that file's and not the next one's.
                rows.Add(WrappedProse.Lines([About(file)], Size, quiet).HAuto().Pad(Indent, 0f));
                if (shown)
                {
                    Body(rows, file, p, cardId);
                }
            }
            if (list && others.Count > MaxListed)
            {
                rows.Add(Layout.Builder.Text($"… {others.Count - MaxListed} more files", Size, quiet).RowH(RowHeight));
            }
        }
        // What was not read is the whole blob's, not the last file's.
        if (decoded.NotRead.Length > 0 && decoded.Files.Length > 0)
        {
            rows.Add(Layout.Builder.Spacer().RowH(8f));
        }
        foreach (var why in decoded.NotRead.Take(MaxSaid))
        {
            rows.Add(WrappedProse.Lines([$"{Warning} Not read: {ScriptText.CutLine(why)}"], Size, ink).HAuto());
        }
        if (decoded.NotRead.Length > MaxSaid)
        {
            rows.Add(Layout.Builder.Text($"{Warning} … {decoded.NotRead.Length - MaxSaid} more things not read", Size, ink).RowH(RowHeight));
        }
        return Layout.Builder.VStack([.. rows]).Bg(ground).Pad(6f, 4f).WStar().HAuto();
    }

    /// <summary>A line of the decoded files' box that says one thing of them: that they are being read, or why they could not be.</summary>
    public static Layout.Node Status(string said, Palette p) =>
        WrappedProse.Lines([said], Size, Ink(p, Ground(p))).HAuto().Bg(Ground(p)).Pad(6f, 4f).WStar();

    private static string About(CardDecodedFile file) =>
        $"from line {file.Line} · {ScriptReviewWords.Bytes(file.Size)}" + (file.Outside ? $" · {Warning} its name leaves the folder" : "");

    private static Layout.Node Fold(bool open, string said, string cardId, string part, Action<string> toggle, Palette p) =>
        Layout.Builder.Text($"{(open ? "▾" : "▸")} {said}", Size, Ink(p, Ground(p)))
            .Whole(said)
            .BgHover(p.CardHover)
            .Follows(new HitResult.ButtonHit($"card:{cardId}:decoded:{part}"), _ => toggle(part))
            .WStar()
            .RowH(FoldHeight);

    // A file's text as code, in the same window as the script with a count of the rest; or why it has none.
    private static void Body(List<Layout.Node> rows, CardDecodedFile file, Palette p, string cardId)
    {
        if (file.Text is not { } text)
        {
            rows.Add(WrappedProse.Lines([$"{Warning} Not read: {file.NotRead}"], Size, Ink(p, Ground(p))).HAuto());
            return;
        }
        var shown = ScriptText.Show(text, null);
        foreach (var row in shown.Rows)
        {
            rows.Add(Row(row.First, ScriptText.Printable(ScriptText.CutLine(row.Text.Replace('\t', ' '))), false, p));
        }
        if (shown.LinesAfter > 0)
        {
            var more = $"… {shown.LinesAfter} more {(shown.LinesAfter == 1 ? "line" : "lines")}: pilot card show {cardId}";
            rows.Add(Layout.Builder.Text(more, Size, Quiet(p, Ground(p))).Selectable().Whole(more).RowH(RowHeight));
        }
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
