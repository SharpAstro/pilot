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
public sealed record ScriptCardDetail(string? Reason, int? Line, string? LineText, string Shell, string Folder, string HandedBy, string Script);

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
        if (overruled)
        {
            var who = review.OverruledBy is { Length: > 0 } by ? $" by {by}" : "";
            var refusedLine = review.Line is { } at ? $"line {at}" : null;
            var said = string.Join(": ", new[] { refusedLine, reason }.OfType<string>());
            return new ReviewMark(ReviewKind.Overruled, "!", "overruled", $"overruled{who}" + (said.Length == 0 ? "" : $": {said}"));
        }
        return verdict switch
        {
            "run" => new ReviewMark(ReviewKind.Run, "✓", "reviewed", reason is null ? "reviewed: it may run" : $"reviewed: it may run ({reason})"),
            "refuse" => new ReviewMark(ReviewKind.Refused, "✕", "refused", (review.Line is { } line ? $"line {line}" + (reason is null ? "" : ": ") : "") + (reason ?? "refused")),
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
            ? review.Line is { } line ? $"refused at line {line}" : "not reviewed"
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
        if (review.Line is { } line)
        {
            lines.Add($"  review line {line}: {ScriptText.CutLine(review.LineText)}");
        }
        if (review.Reason is { Length: > 0 } reason)
        {
            lines.Add($"  review reason: {ScriptText.Collapse(reason)}");
        }
        foreach (var evidence in review.EvidenceLines ?? [])
        {
            lines.Add($"  review evidence: {ScriptText.Collapse(evidence)}");
        }
        if (review.Tokens is { } tokens)
        {
            lines.Add($"  review tokens: {tokens}");
        }
        return lines;
    }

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
        foreach (var row in shown.Rows)
        {
            // A line of its own is cut from the script's text, so the cut says its true length; a wrapped block is its marker already.
            var (text, cut) = ScriptText.Cut(row.First == row.Last ? lines[row.First - 1] : row.Text);
            characters += cut;
            left += row.Last - row.First;
            var numbers = row.First == row.Last ? $"{row.First}" : $"{row.First}-{row.Last}";
            var mark = card.Line >= row.First && card.Line <= row.Last ? "▶" : " ";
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
        int? line = null;
        string? lineText = null;
        // The card writes "Refused line N: text", the number inside the label, so the field is read by its prefix.
        if (head.FirstOrDefault(l => l.StartsWith(RefusedPrefix, StringComparison.Ordinal)) is { } refused
            && refused.IndexOf(':') is var colon && colon > RefusedPrefix.Length
            && int.TryParse(refused.AsSpan(RefusedPrefix.Length, colon - RefusedPrefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n))
        {
            (line, lineText) = (n, refused[(colon + 1)..].TrimStart());
        }
        return new ScriptCardDetail(Field("Reason") ?? Field("Not reviewed"), line, lineText, shell, folder, by, detail[(at + ScriptMarker.Length)..]);
    }
}
