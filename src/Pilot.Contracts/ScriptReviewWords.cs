namespace Pilot.Contracts;

/// <summary>How a review is shown (#224): the one wording the jobs list, a job's detail, <c>pilot job &lt;id&gt;</c> and the script cards share.</summary>
public enum ReviewKind
{
    /// <summary>Reviewed, and it may run.</summary>
    Run,

    /// <summary>Refused: it named a line and a reason, nothing ran.</summary>
    Refused,

    /// <summary>The review could not be made, so nothing ran.</summary>
    Unreviewed,

    /// <summary>The person overruled a refusal or a missing review with Run anyway.</summary>
    Overruled,
}

/// <summary>A review's mark: a glyph and a word, never a colour alone.</summary>
public sealed record ReviewMark(ReviewKind Kind, string Glyph, string Word, string Brief);

/// <summary>A script card's detail read back into its parts (<c>ScriptGate.DetailOf</c> writes it).</summary>
public sealed record ScriptCardDetail(string? Reason, int? Line, string? LineText, string Shell, string Folder, string HandedBy, string Script)
{
    /// <summary>The decoded files the script runs, each as <c>name (size, from line n)</c> (#2127); empty on a card stored before the node said them.</summary>
    public IReadOnlyList<string> DecodedRun { get; init; } = [];

    /// <summary>The other decoded files the header names; more of them are counted by <see cref="DecodedMore"/>.</summary>
    public IReadOnlyList<string> DecodedOther { get; init; } = [];

    /// <summary>How many decoded files the header does not name.</summary>
    public int DecodedMore { get; init; }

    /// <summary>What of the script's encoded text was not read.</summary>
    public IReadOnlyList<string> NotRead { get; init; } = [];

    /// <summary>The script file the review read, whole, when the command ran one (#2128); null on a card about a script handed over as text.</summary>
    public string? ScriptFile { get; init; }

    /// <summary>The command that runs <see cref="ScriptFile"/>; null when the card names no file.</summary>
    public string? Command { get; init; }

    /// <summary>Every refused line the card writes out (#2107), the first being <see cref="Line"/>; empty on an unreviewed card.</summary>
    public IReadOnlyList<ScriptRefusedLine> Refused { get; init; } = [];

    /// <summary>How many refused lines the card counts and does not write out.</summary>
    public int RefusedMore { get; init; }
}

/// <summary>Words for a <see cref="ScriptReviewRow"/>; every member of the row may be null, so every reader here says so in words.</summary>
public static class ScriptReviewWords
{
    /// <summary>The mark for a row's review; null when the row has none (an old row, or a job the person handed over), so no mark is drawn.</summary>
    public static ReviewMark? MarkOf(ScriptReviewRow? review)
    {
        if (review is not { Verdict: { Length: > 0 } verdict })
        {
            return null;
        }
        var overruled = review.OverruledBy is not null || review.Source is "overruled" or "runanyway";
        var reason = review.Reason is { Length: > 0 } why ? ScriptText.Collapse(why) : null;
        var refused = RefusedOf(review);
        // Each refused line with its reason; a review that names no line says its reason alone.
        var named = refused.Count == 0
            ? reason
            : string.Join("; ", refused.Take(MaxRefused).Select(r => $"line {r.Line}" + (r.Reason is { Length: > 0 } w ? $": {ScriptText.Collapse(w)}" : ""))
                .Concat(refused.Count > MaxRefused ? [MoreRefused(refused.Count - MaxRefused)] : []));
        // With more than one line, every number stands before the first reason: a long reason cut by a narrow row hides no line.
        if (refused.Select(r => r.Line).Distinct().Skip(1).Any())
        {
            named = $"{LinesSaid(refused)} · {named}";
        }
        if (overruled)
        {
            var who = review.OverruledBy is { Length: > 0 } by ? $" by {by}" : "";
            var said = named ?? "";
            return new ReviewMark(ReviewKind.Overruled, "!", "overruled", $"overruled{who}" + (said.Length == 0 ? "" : $": {said}"));
        }
        return verdict switch
        {
            "run" => new ReviewMark(ReviewKind.Run, "✓", "reviewed", reason is null ? "reviewed: it may run" : $"reviewed: it may run ({reason})"),
            "refuse" => new ReviewMark(ReviewKind.Refused, "✕", "refused", named ?? "refused"),
            _ => new ReviewMark(ReviewKind.Unreviewed, "?", "unreviewed", reason is null ? "the review could not be made" : $"not reviewed: {reason}"),
        };
    }

    /// <summary>
    /// The verdict as the CLI and a job's detail say it: the mark's word, then in brackets the verdict and who gave it (<c>refused (refuse, by model)</c>).
    /// An overruled row's verdict is the run the overrule wrote, so its brackets say what was overruled instead: <c>overruled (refused at line 3, by runanyway)</c>.
    /// </summary>
    public static string Verdict(ScriptReviewRow review, ReviewMark mark)
    {
        var what = mark.Kind == ReviewKind.Overruled
            ? RefusedOf(review) is { Count: > 0 } refused ? $"refused at {LinesSaid(refused)}" : "not reviewed"
            : review.Verdict ?? "";
        var by = review.Source switch
        {
            "unreadable" => ", by the node's scan",
            { Length: > 0 } source => $", by {source}",
            _ => "",
        };
        return $"{mark.Word} ({what}{by})";
    }

    /// <summary>The job-line words after the mark: the refused line and its reason, or the reason alone; empty when there is none.</summary>
    public static string Brief(ScriptReviewRow? review) => MarkOf(review)?.Brief ?? "";

    /// <summary>The lines <c>pilot job &lt;id&gt;</c> prints: verdict and source, the line and its text, the reason, the evidence, the tokens. Empty for a row with no review.</summary>
    public static IReadOnlyList<string> Lines(ScriptReviewRow? review)
    {
        if (MarkOf(review) is not { } mark || review is null)
        {
            return [];
        }
        var lines = new List<string>
        {
            $"  review: {Verdict(review, mark)}"
                + (review.OverruledBy is { } by ? $", overruled by {by}{(review.OverruledAt is { } at ? $" at {at.ToLocalTime():yyyy-MM-dd HH:mm}" : "")}" : ""),
        };
        var refused = RefusedOf(review);
        foreach (var one in refused.Take(MaxRefused))
        {
            lines.Add($"  review line {one.Line}: {ScriptText.CutLine(one.LineText)}");
            if (one.Reason is { Length: > 0 } why)
            {
                lines.Add($"  review reason: {ScriptText.Collapse(why)}");
            }
        }
        if (refused.Count > MaxRefused)
        {
            lines.Add($"  review {MoreRefused(refused.Count - MaxRefused)}");
        }
        // A review with no line (a run, an unreviewed script) says its reason alone.
        if (refused.Count == 0 && review.Reason is { Length: > 0 } reason)
        {
            lines.Add($"  review reason: {ScriptText.Collapse(reason)}");
        }
        foreach (var evidence in review.EvidenceLines ?? [])
        {
            lines.Add($"  review evidence: {ScriptText.Collapse(evidence)}");
        }
        foreach (var file in ReadFiles(review))
        {
            lines.Add($"  review read: {file}");
        }
        foreach (var file in Bounded(review.Decoded, MaxRowFiles, "decoded files"))
        {
            lines.Add($"  review decoded: {file}");
        }
        foreach (var why in Bounded(review.NotRead, MaxNotRead, "things not read"))
        {
            lines.Add($"  review not read: {why}");
        }
        if (review.Tokens is { } tokens)
        {
            lines.Add($"  review tokens: {tokens}");
        }
        return lines;
    }

    /// <summary>The script files the review read (#2128), bounded as the decoded files are; empty for a review of text that no file holds.</summary>
    public static IEnumerable<string> ReadFiles(ScriptReviewRow review) =>
        Bounded(review.Files?.Select(f => f.Path).OfType<string>().ToList(), MaxRowFiles, "files read");

    /// <summary>The most refused lines written out, in the refusal, the card and a job's lines; the rest are counted.</summary>
    public const int MaxRefused = 10;

    /// <summary>A row's refused lines: the list when it has one, else the one line of its own; empty for a row that names none.</summary>
    public static IReadOnlyList<ScriptRefusedLine> RefusedOf(ScriptReviewRow review) =>
        review.Refused is { Length: > 0 } refused ? refused
        : review.Line is { } line ? [new ScriptRefusedLine { Line = line, LineText = review.LineText, Reason = review.Reason }]
        : [];

    /// <summary>The count of refused lines not written out: <c>and 3 more refused lines</c>.</summary>
    public static string MoreRefused(int more) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"and {more:N0} more refused {(more == 1 ? "line" : "lines")}");

    /// <summary>The line numbers of <paramref name="refused"/>, each once: <c>line 7</c>, <c>lines 7 and 14</c>; past <see cref="MaxRefused"/> the rest are counted.</summary>
    public static string LinesSaid(IReadOnlyList<ScriptRefusedLine> refused)
    {
        var numbers = refused.Select(r => r.Line).OfType<int>().Distinct().Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        if (numbers.Count <= 1)
        {
            return $"line {numbers.FirstOrDefault()}";
        }
        return numbers.Count > MaxRefused
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"lines {string.Join(", ", numbers.Take(MaxRefused))} and {numbers.Count - MaxRefused:N0} more")
            : $"lines {string.Join(", ", numbers.SkipLast(1))} and {numbers[^1]}";
    }

    /// <summary>The most decoded files of a review a job's lines and detail name.</summary>
    public const int MaxRowFiles = 8;

    /// <summary>The most things not read that are named.</summary>
    public const int MaxNotRead = 5;

    private const int MaxRunNamed = 4;
    private const int MaxOtherNamed = 8;

    private const string ReasonLabel = "Reason: ";

    private const string RunLabel = "Decoded file run: ";
    private const string OtherLabel = "Decoded file: ";
    private const string MoreLabel = "More decoded files: ";
    private const string NotReadLabel = "Not read: ";

    /// <summary>The first <paramref name="most"/> of <paramref name="all"/>, each on one cut line, and a count of the rest.</summary>
    public static IEnumerable<string> Bounded(IReadOnlyList<string>? all, int most, string things)
    {
        if (all is null)
        {
            yield break;
        }
        foreach (var one in all.Take(most))
        {
            yield return ScriptText.CutLine(one);
        }
        if (all.Count > most)
        {
            yield return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"and {all.Count - most:N0} more {things}");
        }
    }

    /// <summary>
    /// The lines a script card's header says of what its encoded text unpacks to (#2127): the files the script runs, the others (bounded, then
    /// counted) and what was not read. Each is one line after its label, so no name can pass for another line of the header.
    /// </summary>
    /// <param name="files">Each file's name, size, the line its blob stands on and whether the script runs it.</param>
    public static IEnumerable<string> DecodedHeader(IReadOnlyList<(string Name, long? Size, int Line, bool Run)> files, IReadOnlyList<string>? notRead)
    {
        static string Said(string name, long? size, string? from) =>
            ScriptText.CutLine(name) + " (" + string.Join(", ", new[] { size is { } s ? Bytes(s) : null, from }.OfType<string>()) + ")";
        var run = files.Where(f => f.Run).ToList();
        var others = files.Where(f => !f.Run).ToList();
        foreach (var f in run.Take(MaxRunNamed))
        {
            yield return RunLabel + Said(f.Name, f.Size, $"from line {f.Line}");
        }
        foreach (var f in others.Take(MaxOtherNamed))
        {
            yield return OtherLabel + Said(f.Name, f.Size, $"from line {f.Line}");
        }
        var more = Math.Max(0, run.Count - MaxRunNamed) + Math.Max(0, others.Count - MaxOtherNamed);
        if (more > 0)
        {
            yield return MoreLabel + more.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        foreach (var why in Bounded(notRead, MaxNotRead, "things"))
        {
            yield return NotReadLabel + why;
        }
    }

    /// <summary>A size in words: <c>1,234 bytes</c>.</summary>
    public static string Bytes(long size) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{size:N0} {(size == 1 ? "byte" : "bytes")}");

    /// <summary>
    /// A script card's detail as a list of cards says it (#2127): the head, then the script collapsed in the window round the refused line, then
    /// what is left out and how to print the whole. Null when the detail is no script card's or nothing of it needs shortening, so it prints as it is.
    /// </summary>
    public static string? ShownDetail(string cardId, string? detail)
    {
        if (detail is null || ParseCard(detail) is not { } card)
        {
            return null;
        }
        var whole = detail[..detail.IndexOf(ScriptMarker, StringComparison.Ordinal)];
        // The refused line is cut, so a card stored whole is too; a sentence such as the reason is only collapsed.
        var head = string.Join('\n', whole.Split('\n').Select(l => l.StartsWith(RefusedPrefix, StringComparison.Ordinal) ? ScriptText.CutLine(l) : ScriptText.Collapse(l)));
        var lines = card.Script.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        var shown = ScriptText.Show(card.Script, card.Line);
        var characters = shown.HiddenCharacters;
        var left = shown.LinesBefore + shown.LinesAfter;
        var rows = new List<string>();
        var marked = card.Refused.Select(r => r.Line).OfType<int>().ToHashSet();
        foreach (var row in shown.Rows)
        {
            // A line of its own is cut from the script's text, so the cut says its true length; a wrapped block is its marker already.
            var (text, cut) = ScriptText.Cut(row.First == row.Last ? lines[row.First - 1] : row.Text);
            characters += cut;
            left += row.Last - row.First;
            var numbers = row.First == row.Last ? $"{row.First}" : $"{row.First}-{row.Last}";
            var mark = marked.Any(n => n >= row.First && n <= row.Last) ? "▶" : " ";
            rows.Add($"{mark} {numbers}  {text}".TrimEnd());
        }
        if (characters == 0 && head == whole)
        {
            return null;
        }
        var said = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{left:N0} {(left == 1 ? "line" : "lines")} and {characters:N0} {(characters == 1 ? "character" : "characters")} of the script left out; 'pilot card show {cardId}' prints the whole.");
        return $"{head}{ScriptMarker}{string.Join('\n', rows)}\n{said}";
    }

    private const string ScriptMarker = "\n\nScript:\n";

    private const string RefusedPrefix = "Refused line ";

    /// <summary>The head line that counts the refused lines a card does not write out.</summary>
    public const string MoreRefusedLabel = "More refused lines: ";

    /// <summary>Reads a script card's detail: null for a detail that does not carry the script.</summary>
    public static ScriptCardDetail? ParseCard(string? detail)
    {
        var at = detail?.IndexOf(ScriptMarker, StringComparison.Ordinal) ?? -1;
        if (detail is null || at < 0)
        {
            return null;
        }
        var head = detail[..at].Split('\n');
        string? Field(string name) => head.FirstOrDefault(l => l.StartsWith(name + ": ", StringComparison.Ordinal)) is { } l ? l[(name.Length + 2)..] : null;
        if (Field("Shell") is not { } shell || Field("Folder") is not { } folder || Field("Handed over by") is not { } by)
        {
            return null;
        }
        // The card writes "Refused line N: text", the number inside the label, so the field is read by its prefix; its "Reason:" follows it.
        var refusedLines = new List<ScriptRefusedLine>();
        for (var i = 0; i < head.Length; i++)
        {
            if (head[i] is var refused && refused.StartsWith(RefusedPrefix, StringComparison.Ordinal)
                && refused.IndexOf(':') is var colon && colon > RefusedPrefix.Length
                && int.TryParse(refused.AsSpan(RefusedPrefix.Length, colon - RefusedPrefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n))
            {
                var why = i + 1 < head.Length && head[i + 1].StartsWith(ReasonLabel, StringComparison.Ordinal) ? head[i + 1][ReasonLabel.Length..] : null;
                refusedLines.Add(new ScriptRefusedLine { Line = n, LineText = refused[(colon + 1)..].TrimStart(), Reason = why });
            }
        }
        var first = refusedLines.FirstOrDefault();
        string[] All(string label) => [.. head.Where(l => l.StartsWith(label, StringComparison.Ordinal)).Select(l => l[label.Length..])];
        return new ScriptCardDetail(Field("Reason") ?? Field("Not reviewed"), first?.Line, first?.LineText, shell, folder, by, detail[(at + ScriptMarker.Length)..])
        {
            Refused = refusedLines,
            RefusedMore = int.TryParse(All(MoreRefusedLabel).FirstOrDefault(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var unwritten) ? unwritten : 0,
            DecodedRun = All(RunLabel),
            DecodedOther = All(OtherLabel),
            DecodedMore = int.TryParse(All(MoreLabel).FirstOrDefault(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var unnamed) ? unnamed : 0,
            NotRead = All(NotReadLabel),
            ScriptFile = Field("Script file"),
            Command = Field("Command"),
        };
    }
}
