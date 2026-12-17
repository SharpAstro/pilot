using System.Globalization;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// A transcript's entries as rows, shared by the Sessions page's <see cref="TranscriptPane"/> and the Chat page's
/// <see cref="ChatView{TSurface}"/>: a prompt, the assistant's words as Markdown, each tool call in one line with what it
/// gave back folded under it, errors in red, and where a fresh watchtower began a divider. It holds what a reader opened
/// (an entry past its first lines, a call's output) and the Markdown trees it parsed, so the owner builds the rows every
/// frame without parsing again; the owner decides what surrounds them (the follow loop, the scroll, the head).
/// </summary>
internal sealed class TranscriptEntryView
{
    internal static RGBAColor32 Bright => Palette.Current.Bright;
    internal static RGBAColor32 Body => Palette.Current.Body;
    internal static RGBAColor32 Dim => Palette.Current.Dim;
    internal static RGBAColor32 Faint => Palette.Current.Faint;
    internal static RGBAColor32 Prompt => Palette.Current.Held;
    internal static RGBAColor32 Tool => Palette.Current.Landed;
    internal static RGBAColor32 Failed => Palette.Current.Failed;
    internal static RGBAColor32 Ok => Palette.Current.Ok;
    internal static RGBAColor32 Running => Palette.Current.Running;
    internal static RGBAColor32 RowHover => UiThemes.NeutralNow.Hover;

    // A tool line's words, its tool's name and its running mark are read on the row as drawn, hovered included, at WCAG's 4.5:1 (3:1 for the mark),
    // which Dim, Landed and Running do not give on the hover tint by day, and no night red but FailedText gives at all (its other reds are dim by
    // design): the night line is that one red (PIL1856). The shape and the words ("running 12s", the hollow circle) say the state, never the colour alone.
    private static bool IsNight => ReferenceEquals(Palette.Current, Palette.Night);
    internal static RGBAColor32 WordsInk => IsNight ? Palette.Current.FailedText : Body;
    /// <summary>
    /// The ink of a standing job's dim words (#1858: its folded run line, its strip's status): Dim where Dim reads at 4.5:1 on the page's ground, else
    /// the body's words. Night's dim reds never do, so night is the one red its text reaches 4.5:1 with.
    /// </summary>
    internal static RGBAColor32 StandingInk => IsNight ? Palette.Current.FailedText : Contrast.Ratio(Dim, Palette.Current.Ground) >= 4.5 ? Dim : Body;
    // The strong words beside them (what is asked, a rule): Bright by day; at night the same one red, as Bright is 3.3:1 on a lit ground there.
    internal static RGBAColor32 StrongInk => IsNight ? Palette.Current.FailedText : Bright;
    internal static RGBAColor32 ToolInk => IsNight ? Palette.Current.FailedText : Palette.Current.Link;
    // A link in the assistant's words is read at 4.5:1 on the chat's ground: LinkSoft does by day, and night's does not (2.4:1), so night takes the one
    // red that does, the brightest on the page (PIL1860). A link is told from the words around it by that, and by the away mark where it leaves the app.
    internal static RGBAColor32 LinkInk => IsNight ? Palette.Current.FailedText : Palette.Current.LinkSoft;
    internal static RGBAColor32 RunningInk => IsNight ? Palette.Current.FailedText : Running;

    // Unfolded command and output sit in a shaded block, on colours whose contrast against both the block and the pane's
    // ground stays above WCAG's 4.5:1 floor (the tests check it).
    internal static RGBAColor32 OutputShade => Palette.Current.OutputShade;
    internal static RGBAColor32 OutputText => Palette.Current.OutputText;
    internal static RGBAColor32 OutputFailed => Palette.Current.OutputFailed;

    // The assistant's words and a subagent's report as Markdown at full contrast: they are the body of the page, the tool
    // lines around them are the furniture. Its thinking is read as much as its words (what it is about to do and why), so
    // it is body text a step below them, not furniture: it was the faintest grey, below the tool lines (DE1, 2026-10-25).
    internal static Layout.MarkdownStyle Prose => new()
    {
        Text = Bright, Strong = Palette.Current.Strong, Emphasis = Body, Link = LinkInk, Muted = Body, Code = OutputText, CodeBackground = OutputShade,
    };
    internal static Layout.MarkdownStyle Thought => new()
    {
        Text = Body, Strong = Bright, Emphasis = Body, Code = OutputText, Link = LinkInk, Muted = Dim, CodeBackground = OutputShade,
    };

    // The label column: wide enough for a tool's name.
    private const float LabelWidth = 96f;

    // The time column down the right of every entry and tool line: hh:mm:ss, wide enough for any. A page too narrow to give it its
    // seconds (TimeMin) drops it; the stamp stays on the entry's hover. The columns of a row share the width by these weights, the
    // body taking most, so a narrow page narrows the label and the time before the words and never runs a column past the page (PIL380).
    private const float TimeWidth = 74f;
    private const float TimeMin = 64f;
    private const float LabelWeight = 2f;
    private const float BodyWeight = 8f;

    // Kept clear right of the time: a feed's scrollbar is drawn over the rows' right edge, and took the seconds' last digit
    // ("20:40:3"). The bar's width with a pixel either side; gone once DIR.Lib reserves the bar's column: SharpAstro/DIR.Lib#161.
    internal const float ScrollGutter = ListScrollController.ScrollBarBaseWidthPx + 4f;

    // A call's line: the tool's column, the caret's column the unfolded body is indented by, and how many of a failed
    // call's last lines show while it is folded.
    private const float ToolWidth = 84f;
    private const float CaretWidth = 16f;
    private const int FailedLines = 3;

    // The column of a running call's "running 1m 05s" is as wide as this, the widest it says within an hour, so it does not change with the
    // seconds. It is served before the call's words but for the width they always keep: at a fixed 108 it left them less than their own
    // ellipsis on a page about 270 wide, and that was drawn over it (PIL1856). Where it is short it says the time alone.
    private const string RunningSample = "running 00m 00s";
    private const float WordsMin = 60f;

    // A line this long may be cut in a narrow column, so it has its hover.
    private const int ShortLine = 30;
    private const int WrappedProseOneLineChars = 80;

    /// <summary>The gap between consecutive rows: tool lines sit close together.</summary>
    internal const float ToolGap = 2f;

    /// <summary>The space above and below Claude's words and a prompt, more than <see cref="ToolGap"/> so they stand apart from the tool lines.</summary>
    internal const float ProseSpace = 10f;

    // The entries opened past their first lines, by index: a click on "+N lines" opens one, another closes it.
    private readonly HashSet<int> _expanded = [];

    // Each Markdown entry's tree, by its index and whether it is opened.
    // The parsed tree and the shown one (parsed, walked for leg tips, selectable, long words broken): the walk is made once for the book it was made with,
    // and never for an entry that has no word that could name a leg (#954).
    private sealed class Doc(Layout.Node parsed, Layout.Node shown, LegBook? book)
    {
        public Layout.Node Parsed => parsed;
        public Layout.Node Shown { get; set; } = shown;
        public LegBook? Book { get; set; } = book;
    }

    private readonly Dictionary<(int Index, bool Open, bool Night), Doc> _markdown = [];

    private LegBook _legs = LegBook.Empty;
    private LegText _legText = new(LegBook.Empty);

    /// <summary>The legs the window knows (<see cref="PilotChrome{TSurface}.Legs"/>): a leg's name in a message says what the leg is for, its state and its flight.</summary>
    public LegBook Legs
    {
        get => _legs;
        set
        {
            if (!ReferenceEquals(_legs, value))
            {
                _legs = value;
                _legText = new LegText(value);
            }
        }
    }

    /// <summary>How many walks for leg tips the view has made over Markdown it parsed: a second frame with the same book adds none.</summary>
    internal int Walks { get; private set; }

    /// <summary>How many Markdown documents the view has parsed.</summary>
    internal int Parses { get; private set; }

    // The Markdown of an entry as shown: parsed once, walked for the legs it names only if it has a word that could, and again only when the book changed.
    private Layout.Node Shown(Doc? held, string source, Func<string, Layout.Node> parse, out Doc doc)
    {
        var names = LegWords.MayName(source) && _legs.Count > 0;
        if (held is not null)
        {
            doc = held;
            if (names && !ReferenceEquals(held.Book, _legs))
            {
                Walks++;
                held.Shown = SelectableTree.Of(_legText.Walk(held.Parsed), breakLongWords: true);
                held.Book = _legs;
            }
            return held.Shown;
        }
        Parses++;
        var parsed = parse(source);
        if (names)
        {
            Walks++;
        }
        doc = new Doc(parsed, SelectableTree.Of(names ? _legText.Walk(parsed) : parsed, breakLongWords: true), names ? _legs : null);
        return doc.Shown;
    }

    /// <summary>Called when what a click opened or closed changed: the owner redraws.</summary>
    public Action? Changed { get; set; }

    /// <summary>Puts text on the clipboard: a refused command's Copy. Null where the host has no clipboard.</summary>
    public Action<string>? CopyText { get; set; }

    /// <summary>Opens a link in what the assistant wrote. Null leaves links as coloured text.</summary>
    public Action<string>? OpenLink { get; set; }

    /// <summary>
    /// Opens a <c>pilot:</c> link in what the assistant wrote (a card in the For you panel, a flight, a session); set only by the chat (PIL1860). With it
    /// the assistant's words go through <see cref="ChatLinks.Rewrite"/> first, so a card, a PR and a web address in them are links. Null (the Sessions
    /// page's transcript) leaves the words as they are and a <c>pilot:</c> link as coloured text: web links only.
    /// </summary>
    public Action<PilotLink>? OpenPilotLink { get; set; }

    /// <summary>
    /// Opens a file the assistant named (a <c>file:</c> link made by <see cref="ChatLinks"/>) at its line, in an editor: set by the chat's host, which finds the
    /// file and starts the editor off the render thread. Never the shell's open: a session's words are no reason to run a file on this machine. Null leaves
    /// a file link doing nothing (the Sessions page's transcript has none).
    /// </summary>
    public Action<FileRef>? OpenFile { get; set; }

    // An assistant's Markdown as parsed: with its references made links where the owner opens pilot: links, else as written.
    private string LinkedWords(string markdown, bool assistant) => assistant && OpenPilotLink is not null ? ChatLinks.Rewrite(markdown) : markdown;

    private Action<string>? OnLink => OpenLink is null && OpenPilotLink is null && OpenFile is null ? null : Follow;

    /// <summary>The subagents of the session the entries are from, as its row lists them now; none for a chat.</summary>
    public IReadOnlyList<SubagentRow> Subagents { get; set; } = [];

    /// <summary>Opens a subagent's transcript, which a call that started it and a report from it link to. Null leaves those as plain words.</summary>
    public Action<SubagentRow>? OpenAgent { get; set; }

    /// <summary>A run of identical errors shown as one entry: how many, and when the first came (the entry itself is the last).</summary>
    internal sealed record ErrorRun(int Count, DateTimeOffset? First);

    /// <summary>The runs of identical errors folded into an entry, by that entry's index; the owner sets it before <see cref="Rows"/>. Null for none.</summary>
    internal IReadOnlyDictionary<int, ErrorRun>? Runs { get; set; }

    /// <summary>
    /// One run of a standing job (#1858) folded into a line: its job id, how many tool calls it made (folded away under it), whether its reply was the
    /// quiet marker (nothing new) or words (reported), and its first entry's time.
    /// </summary>
    internal sealed record JobRun(string Job, int Calls, bool Quiet, bool Reported, DateTimeOffset? At);

    /// <summary>The standing runs folded into a line, by the index of the run's first entry (its message); the owner sets it before <see cref="Rows"/>. Null for none.</summary>
    internal IReadOnlyDictionary<int, JobRun>? JobRuns { get; set; }

    /// <summary>The entries folded under a run's line, by index, with that line's index: listed only while the line is open. Null for none.</summary>
    internal IReadOnlyDictionary<int, int>? JobFolded { get; set; }

    /// <summary>The index of the run that is still working (the one the feed ends on, while the turn runs); null for none.</summary>
    internal int? JobRunning { get; set; }

    /// <summary>A job's interval in words (<c>1h</c>) as the page's schedules give it now; null where the job stands no more.</summary>
    internal Func<string, string?>? JobEvery { get; set; }

    // The words of a run's folded line, also its cache key: the job, its interval, when it ran and what it came to. Words win over the quiet
    // marker, as in the node's own record of the run (StandingJobs.IsQuiet).
    private string? JobLine(TranscriptEntry entry)
    {
        if (JobRuns is not { } runs || !runs.TryGetValue(entry.Index, out var run))
        {
            return null;
        }
        var every = JobEvery?.Invoke(run.Job);
        var when = run.At ?? entry.At;
        var ran = when is { } at ? $" · ran {PageTime.Text(at, "HH:mm")}" : "";
        var outcome = JobRunning == entry.Index ? "running" : run.Reported ? "reported" : run.Quiet ? "nothing new" : "no reply";
        var calls = run.Calls > 0 ? $" · {run.Calls} tool {(run.Calls == 1 ? "call" : "calls")}" : "";
        return $"↻ {run.Job}{(every is null ? "" : $" every {every}")}{ran} · {outcome}{calls}";
    }

    // The run's line; one with tool calls opens on a click, as a call's own line does, and lists them under it.
    private Layout.Node JobRow(TranscriptEntry entry, string line)
    {
        var calls = JobRuns is { } runs && runs.TryGetValue(entry.Index, out var run) ? run.Calls : 0;
        var hover = entry.Text.Length > 0 ? $"{line}\n{entry.Text}" : line;
        // A line that opens is a control, whose label is not selected by a drag; one with no calls is content and is.
        var words = Cells ? Layout.Builder.Text(line, 12f, StandingInk).Selectable(calls == 0).WStar() : WrappedProse.OneLine(line, 12f, StandingInk, selectable: calls == 0);
        if (calls > 0)
        {
            hover += $"\n(click to {(_expanded.Contains(entry.Index) ? "fold" : "show")} its tool {(calls == 1 ? "call" : "calls")})";
        }
        var row = Layout.Builder.HStack(words.WStar(BodyWeight, WordsMin).Whole(hover), Stamp(entry.At).CollapseBelow(TimeMin))
            .WithGap(6f);
        return calls == 0 ? row : row.BgHover(RowHover).Follows(new HitResult.ButtonHit($"transcript:job:{entry.Index}"), _ => Toggle(entry.Index));
    }

    private ErrorRun? RunOf(TranscriptEntry entry) => Runs is { } runs && runs.TryGetValue(entry.Index, out var run) ? run : null;

    /// <summary>What the person's own prompts are labelled: the Sessions page's <c>prompt</c>, the chat's <c>you</c>.</summary>
    public string PromptLabel { get; set; } = "prompt";

    /// <summary>What the assistant's words are labelled.</summary>
    public string AssistantLabel { get; set; } = "claude";

    /// <summary>
    /// What a click on a divider does, given its entry: the action to run, or null for a divider that is only a rule (PIL1151: the design chat's
    /// "published v2" line opens that version). Set before the first <see cref="Rows"/>; a kept row is not rebuilt when it changes.
    /// </summary>
    public Func<TranscriptEntry, Action?>? OpenDivider { get; set; }

    /// <summary>How many source lines of the assistant's reply show before a "+N lines" fold; the chat shows a reply whole.</summary>
    public int AssistantLines { get; set; } = 40;

    /// <summary>
    /// The room kept clear right of each row's time for the feed's scroll bar: <see cref="ScrollGutter"/> where one is drawn, 0 where the owner's
    /// feed draws none (a terminal's). In cells the gutter left the time's eight characters a box of exactly eight cells, so a row whose right edge
    /// fell between two cells lost the seconds' last digit (PIL1151, the design page at 160 columns). A change rebuilds the kept rows.
    /// </summary>
    public float StampGutter
    {
        get => _stampGutter;
        set
        {
            if (!_stampGutter.Equals(value))
            {
                _stampGutter = value;
                _rows.Clear();
            }
        }
    }

    private float _stampGutter = ScrollGutter;

    /// <summary>The window's shared gallery (PIL1366): a person's message with a picture shows a thumbnail that opens window-wide. Null in a host with no pictures.</summary>
    public AttachmentGallery? Gallery { get; set; }

    /// <summary>The node the pictures of this transcript are held on; null for this node.</summary>
    public NodeMark? PictureNode { get; set; }

    /// <summary>True in a terminal: a picture is a line of words there, never a thumbnail.</summary>
    public bool Cells { get; set; }

    /// <summary>The short marker for <paramref name="count"/> pictures, where a line shows no thumbnail.</summary>
    internal static string PictureMarker(int count) => count == 1 ? "[picture attached]" : $"[{count} pictures attached]";

    /// <summary>A queued or outbox line as shown: its words, and a short marker where a picture came with it, never the path.</summary>
    internal static string WithoutPath(string text, int extra = 0)
    {
        var (words, pictures) = TellPictures.Split(text);
        var count = pictures.Count + extra;
        return count == 0 ? text : words.Length == 0 ? PictureMarker(count) : $"{words}\n{PictureMarker(count)}";
    }

    // The pictures a person's message names, from the text a row shows (a relayed message's body, a card tell's words).
    private static IReadOnlyList<(string Id, string Ext)> PicturesOf(TranscriptEntry entry)
    {
        if (entry is not { Kind: TranscriptKind.User, From: null, Note: false } || !entry.Text.Contains(TellPictures.Lead, StringComparison.Ordinal))
        {
            return [];
        }
        var words = CrossSessionMessage.Parse(entry.Text)?.Body ?? entry.Text;
        if (CrossSessionMessage.TryParseWatchtower(words) is { } tower)
        {
            words = tower.Body;
        }
        return TellPictures.Split(words).Pictures;
    }

    // What a kept row's pictures were when it was built: which copies the host had given up on. A copy that fails to fetch later changes it, so the row is rebuilt to say so.
    private string PictureState(TranscriptEntry entry)
    {
        var pictures = PicturesOf(entry);
        return pictures.Count == 0 ? "" : string.Concat(pictures.Select(p => Gallery?.Failed?.Invoke(new AttachmentRef(p.Id, "", p.Ext, PictureNode)) == true ? 'x' : '.'));
    }

    private IEnumerable<Layout.Node> PictureNodes(TranscriptEntry entry, IReadOnlyList<(string Id, string Ext)> pictures)
    {
        for (var i = 0; i < pictures.Count; i++)
        {
            var (id, ext) = pictures[i];
            if (Cells || Gallery is null)
            {
                yield return Layout.Builder.Text($"[picture, {ext.ToUpperInvariant()}: shown in the window]", 12f, Dim).Selectable();
                continue;
            }
            yield return Gallery.Single($"chat:{entry.Index}:{i}", new AttachmentRef(id, "picture", ext, PictureNode),
                words => WrappedProse.Of(words, 11f, Dim, 3).WStar());
        }
    }

    /// <summary>Forgets what was opened and parsed: another transcript is about to show.</summary>
    public void Reset()
    {
        _expanded.Clear();
        _markdown.Clear();
        _rows.Clear();
        _tick?.Dispose();
        _tick = null;
    }

    /// <summary>
    /// A subagent's name without its plugin prefix (<c>pilot:reviewer</c> is <c>reviewer</c>), or <c>subagent</c> where its
    /// record does not say.
    /// </summary>
    internal static string TypeName(string? type)
    {
        if (type is not { Length: > 0 })
        {
            return "subagent";
        }
        var name = type[(type.LastIndexOf(':') + 1)..];
        return name.Length > 0 ? name : type;
    }

    // What a chip's label says of what the subagent is about: its description, else its prompt's first line, clipped.
    private const int AboutChars = 28;

    /// <summary>
    /// Each subagent's label: its type, a number where that type was started more than once (in the order they started),
    /// and what it is about: "reviewer 3: TableHeader resize".
    /// </summary>
    internal string[] Labels()
    {
        var counts = Subagents.GroupBy(s => TypeName(s.Type), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        return [.. Subagents.Select(s =>
        {
            var name = TypeName(s.Type);
            seen[name] = seen.GetValueOrDefault(name) + 1;
            var label = counts[name] > 1 ? $"{name} {seen[name]}" : name;
            var about = (s.Description is { Length: > 0 } d ? d : s.Prompt)?.ReplaceLineEndings(" ").Trim();
            return about is { Length: > 0 } ? $"{label}: {(about.Length > AboutChars ? about[..(AboutChars - 1)] + "…" : about)}" : label;
        })];
    }

    // The label a subagent has in the chips, for the link on the call that started it.
    private string LabelOf(SubagentRow subagent) => Labels()[IndexOf(subagent)];

    /// <summary>A message handed to the session that it has not read yet: last, dim, and saying so.</summary>
    internal static Layout.Node Waiting(string text) => Waiting(text, null, null, null);

    /// <summary>
    /// A message handed to the stream watchtower that it has not read yet (PIL855): what it waits for in plain words ("read at its next
    /// step" for a message sent while it works, "queued behind its start" for one held while it starts; the node's
    /// <see cref="ChatPage.QueuedBehind"/>), the message, <paramref name="aside"/> (the Answer now
    /// pill) beside it and <paramref name="refusal"/> (the node's reason for refusing it) under it. Without <paramref name="behind"/> it is
    /// <see cref="Waiting(string)"/>'s line. The words are <see cref="Dim"/> where there is something to act on: <see cref="Faint"/> is
    /// short of 4.5:1 on the page.
    /// </summary>
    internal static Layout.Node Waiting(string text, string? behind, Layout.Node? aside, Layout.Node? refusal)
    {
        var acting = behind is { Length: > 0 };
        var label = behind == ChatPage.ReadAtNextStep ? "sent" : "queued";
        List<Layout.Node> parts =
        [
            behind is { Length: > 0 } waitingOn
                ? WrappedProse.Of(waitingOn, 12f, Dim)
                : Layout.Builder.Text("not read yet: it reads this at its next step", 11f, Faint).Selectable(),
            // With something to act on the message wraps whole (a long one is read in full, not cut at the edge); the plain line keeps its lines.
            .. text.ReplaceLineEndings("\n").Split('\n').Take(6).Select(l => acting && l.Length > 0
                ? WrappedProse.Of(l, 13f, Dim)
                : WrappedProse.OneLine(l, 13f, Dim)),
        ];
        // The pill sits under the words, not beside them: beside them it took width from the body, so a line with a pill and one without
        // started their words at different places.
        if (aside is not null)
        {
            parts.Add(Layout.Builder.HStack(aside, Layout.Builder.Spacer().WStar()).WithGap(0f));
        }
        if (refusal is not null)
        {
            parts.Add(refusal);
        }
        return Layout.Builder.HStack(
                // A message the watchtower has already (mid-turn) is "sent", read at its next step; only one held while it starts is "queued".
                Layout.Builder.Text(label, 12f, acting ? Dim : Faint).Selectable().WStar(LabelWeight, 0f, LabelWidth).Whole(label),
                Layout.Builder.VStack([.. parts]).WithGap(2f).WStar(BodyWeight))
            .WithGap(10f);
    }

    /// <summary>The least height of the reply in progress (<see cref="Streaming"/>): its first lines, so the words arriving never push the rows under it.</summary>
    internal const float StreamingMinHeight = 3 * 20f;

    private (string Text, bool Night, Doc Doc)? _streaming;

    /// <summary>
    /// The watchtower's reply as it is written (PIL855): the words so far as Markdown in the bubble a finished reply has, its label saying it
    /// is still writing, with room for <see cref="StreamingMinHeight"/> held so the rows after it do not jump as the first lines arrive. The
    /// tree is parsed again only when the words change.
    /// </summary>
    internal Layout.Node Streaming(string text)
    {
        var night = ReferenceEquals(Palette.Current, Palette.Night);
        Doc? streamed = _streaming is { } cached && cached.Text == text && cached.Night == night ? cached.Doc : null;
        Shown(streamed, text, words => Layout.Builder.Markdown(LinkedWords(words, true), Prose with { OnLink = OnLink }), out var streamDoc);
        _streaming = (text, night, streamDoc);
        var body = Layout.Builder.HStack(
                streamDoc.Shown.WStar(),
                Layout.Builder.Spacer().WFixed(0f).HFixed(StreamingMinHeight))
            .WithGap(0f);
        var label = Layout.Builder.VStack(
                Layout.Builder.Text(AssistantLabel, 12f, Bright).Selectable().Whole(AssistantLabel),
                Layout.Builder.Text("writing…", 11f, Dim).Selectable())
            .WStar(LabelWeight, 0f, LabelWidth);
        return Layout.Builder.HStack(
                label,
                body.WStar(BodyWeight),
                Layout.Builder.Spacer().WStar(1f, 0f, TimeWidth).CollapseBelow(TimeMin))
            .WithGap(10f)
            .Pad(0f, ProseSpace);
    }

    // A row built once and kept, with what it was built from. DIR.Lib's measure memo and scroll cull key on the node's REFERENCE, so a
    // row that is the same node frame after frame is measured once and, off screen, not laid out at all (DIR.Lib#170): a frame's cost
    // follows the rows in view, not the transcript's length (PIL907). Open is the entry's fold; Live counts only for a call with nothing
    // back yet; Link and LinkLabel are the subagent a call started or a report came from, and the label the chips give it.
    private sealed class KeptRow
    {
        public required TranscriptEntry Entry;
        public required TranscriptEntry? Answer;
        public required ErrorRun? Run;
        public string? Job;
        public required bool Open;
        public required int State;
        public required SubagentRow? Link;
        public required string? LinkLabel;
        public required Layout.Node Node;
        public required string Pictures;
        // The book the row was built with, null for a row whose words cannot name a leg: it is then never built again for a change of the book.
        public LegBook? Book;
        public int Pass;
    }

    // A call's state in a kept row: finished (a result came, or not a call), cut off (nothing came and nothing runs it), or running for
    // CallRunning + whole seconds. A tick changes the seconds, so only a running row is built again.
    private const int CallDone = 0;
    private const int CallCutOff = 1;
    private const int CallRunning = 2;

    // The built rows by the entry's feed index, like _expanded and _markdown.
    private readonly Dictionary<int, KeptRow> _rows = [];
    private int _pass;

    /// <summary>The clock a running call's seconds are counted by, and the timer that redraws at the next one: the system's, a fake in a test.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>Whether the last <see cref="Rows"/> held a call marked as running: the chat's foot then says "working…" and not the call again.</summary>
    internal bool AnyRunning { get; private set; }

    // What the node's Doing line says of each call this feed marks running (ToolCallWords.Doing), so the foot hides only a line that repeats one.
    private readonly HashSet<string> _runningDoing = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="doing"/> (the node's line of what the watchtower does) words a call the last <see cref="Rows"/> marked running.</summary>
    internal bool WordsARunningCall(string? doing) => doing is { Length: > 0 } && _runningDoing.Contains(doing);

    // The one timer, a one-shot at the next second a running call's elapsed time changes: never a loop, gone when no call runs.
    private ITimer? _tick;
    private DateTimeOffset _tickDue;
    private volatile bool _tickFired;

    private void ArmTick(DateTimeOffset? due, DateTimeOffset now)
    {
        if (due is not { } at)
        {
            _tick?.Dispose();
            _tick = null;
            return;
        }
        if (_tick is not null && !_tickFired && _tickDue == at)
        {
            return;
        }
        _tick?.Dispose();
        _tickDue = at;
        _tickFired = false;
        _tick = Time.CreateTimer(_ => { _tickFired = true; Changed?.Invoke(); }, null, at > now ? at - now : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    /// <summary>How long a running call has run, in words: <c>12s</c>, <c>1m 05s</c>, <c>2h 03m</c>.</summary>
    internal static string Elapsed(int seconds) => seconds < 60 ? $"{seconds}s" : seconds < 3600 ? $"{seconds / 60}m {seconds % 60:00}s" : $"{seconds / 3600}h {seconds % 3600 / 60:00}m";

    // What a row's build reads that is not in its entry: the labels, the links' openers and the palette. A change of any of them
    // builds every row again.
    private (string Prompt, string Assistant, int Lines, Action<string>? OpenLink, Action<PilotLink>? OpenPilotLink, Action<SubagentRow>? OpenAgent, Action<string>? Copy, Palette Palette, NodeMark? Node, bool Cells, Action<FileRef>? OpenFile)? _rowsBuiltWith;

    /// <summary>The entry's index of each row the last <see cref="Rows"/> gave, in the rows' order (a result shown under its call has no row of its own).</summary>
    internal List<int> RowIndices { get; } = [];

    /// <summary>How many rows <see cref="Rows"/> built (rather than handed back from its cache) over its last call.</summary>
    internal int RowsBuilt { get; private set; }

    /// <summary>
    /// The entries as rows: a tool call and what it gave back as one, the result folded under the call; a result whose call
    /// came before the entries held, on its own. <paramref name="live"/>: the session is still running, so a call with
    /// nothing back yet is running rather than cut off. Each row is kept per entry and handed back as the same node (already
    /// stretched to the page's width) while its entry, its result, its fold, its live state, its subagent link and the palette
    /// are what it was built from; only a row one of them changed is built again, and a row whose entry is no longer listed goes.
    /// <paramref name="running"/> (PIL1856): the ids of the calls the node says run now (<see cref="ChatPage.Running"/>); null when it says
    /// nothing, and a call then runs while <paramref name="live"/>, with no result and nothing but calls and their results after it.
    /// A running call says so in words with how long it has run, and the view redraws (<see cref="Changed"/>) at the next second.
    /// </summary>
    internal List<Layout.Node> Rows(List<TranscriptEntry> entries, bool live, IReadOnlyCollection<string>? running = null)
    {
        var built = (Prompt: PromptLabel, Assistant: AssistantLabel, Lines: AssistantLines, OpenLink, OpenPilotLink, OpenAgent, Copy: CopyText, Palette: Palette.Current, Node: PictureNode, Cells: Cells, OpenFile: OpenFile);
        if (_rowsBuiltWith != built)
        {
            _rows.Clear();
            _rowsBuiltWith = built;
        }
        var pass = ++_pass;
        var seen = 0;
        RowsBuilt = 0;
        RowIndices.Clear();
        var results = new Dictionary<string, TranscriptEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.Kind is TranscriptKind.ToolResult or TranscriptKind.Error && entry.ToolUseId is { } id)
            {
                results.TryAdd(id, entry);
            }
        }
        var calls = entries.Where(e => e.Kind == TranscriptKind.ToolUse && e.ToolUseId is not null).Select(e => e.ToolUseId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        // Without the node's list of running calls (an older node, a non-stream session, the Sessions page) a call is running while the session is
        // live, it has no result, and nothing but calls and their results follows it: the entries from here on are all of that kind.
        var tail = entries.Count;
        while (tail > 0 && entries[tail - 1] is { Kind: TranscriptKind.ToolUse } or { Kind: TranscriptKind.ToolResult or TranscriptKind.Error, ToolUseId: not null })
        {
            tail--;
        }
        var runningIds = running is null ? null : running.ToHashSet(StringComparer.Ordinal);
        var now = Time.GetUtcNow();
        DateTimeOffset? nextTick = null;
        AnyRunning = false;
        _runningDoing.Clear();
        string[]? labels = null;
        var nodes = new List<Layout.Node>(entries.Count);
        for (var position = 0; position < entries.Count; position++)
        {
            var entry = entries[position];
            if (JobFolded is { } folded && folded.TryGetValue(entry.Index, out var line) && !_expanded.Contains(line))
            {
                continue;
            }
            TranscriptEntry? result = null;
            SubagentRow? link = null;
            string? linkLabel = null;
            var state = CallDone;
            if (entry.Kind == TranscriptKind.ToolUse)
            {
                result = entry.ToolUseId is { } id && results.TryGetValue(id, out var found) ? found : null;
                if (result is null)
                {
                    var isRunning = runningIds is not null
                        ? entry.ToolUseId is { } running1 && runningIds.Contains(running1)
                        : live && position >= tail;
                    if (isRunning)
                    {
                        AnyRunning = true;
                        var seconds = entry.At is { } began ? Math.Max(0, (int)(now - began).TotalSeconds) : 0;
                        // Past an hour the words show hours and minutes only, so the row (and the timer) moves on by the minute, not the second.
                        seconds = seconds >= 3600 ? seconds / 60 * 60 : seconds;
                        var step = seconds >= 3600 ? 60 : 1;
                        _runningDoing.Add(ToolCallWords.Doing(entry.Tool ?? "tool", entry.Full ?? entry.Text, entry.Description));
                        state = CallRunning + seconds;
                        if (entry.At is { } from && (from + TimeSpan.FromSeconds(seconds + step)) is var next && (nextTick is null || next < nextTick))
                        {
                            nextTick = next;
                        }
                    }
                    else
                    {
                        state = CallCutOff;
                    }
                }
                if (StartedBy(entry) is { } started)
                {
                    link = started;
                    labels ??= Labels();
                    linkLabel = labels[IndexOf(started)];
                }
            }
            else if (entry.Kind is TranscriptKind.ToolResult or TranscriptKind.Error && entry.ToolUseId is { } resultOf && calls.Contains(resultOf))
            {
                // Shown under its call.
                continue;
            }
            else if (entry.From is not null)
            {
                link = ReporterOf(entry);
            }
            var open = _expanded.Contains(entry.Index);
            var pictures = PictureState(entry);
            var jobLine = JobLine(entry);
            var bookUsed = LegWords.MayName(entry.Text) ? _legs : null;
            if (_rows.TryGetValue(entry.Index, out var kept) && ReferenceEquals(kept.Entry, entry) && ReferenceEquals(kept.Answer, result) && Equals(kept.Run, RunOf(entry)) && kept.Job == jobLine
                && kept.Pictures == pictures && ReferenceEquals(kept.Book, bookUsed) && kept.Open == open && kept.State == state && Equals(kept.Link, link) && kept.LinkLabel == linkLabel)
            {
                kept.Pass = pass;
                nodes.Add(kept.Node);
                RowIndices.Add(entry.Index);
                seen++;
                continue;
            }
            // Stretched here, inside the kept node: the owners add no wrapper of their own, whose reference would change every frame.
            var node = (jobLine is not null ? JobRow(entry, jobLine) : entry.Kind == TranscriptKind.ToolUse ? Call(entry, result, state) : entry.Kind == TranscriptKind.Divider ? Divider(entry, OpenDivider?.Invoke(entry)) : Row(entry)).WStar();
            _rows[entry.Index] = new KeptRow { Entry = entry, Answer = result, Run = RunOf(entry), Job = jobLine, Open = open, State = state, Link = link, LinkLabel = linkLabel, Node = node, Pictures = pictures, Book = bookUsed, Pass = pass };
            nodes.Add(node);
            RowIndices.Add(entry.Index);
            seen++;
            RowsBuilt++;
        }
        ArmTick(nextTick, now);
        if (_rows.Count != seen)
        {
            // Entries that are not listed any more (the list is shorter, or another transcript is shown): their rows go.
            foreach (var gone in _rows.Where(r => r.Value.Pass != pass).Select(r => r.Key).ToList())
            {
                _rows.Remove(gone);
            }
        }
        return nodes;
    }

    // The subagent a call started, and the one a report is from: what a call's line and a report's header link to.
    private SubagentRow? StartedBy(TranscriptEntry call) =>
        Subagents.FirstOrDefault(s => s.ToolUseId is not null && s.ToolUseId == call.ToolUseId);

    private SubagentRow? ReporterOf(TranscriptEntry entry) => Subagents.FirstOrDefault(s => s.Id == entry.FromAgent);

    private int IndexOf(SubagentRow subagent)
    {
        for (var i = 0; i < Subagents.Count; i++)
        {
            if (ReferenceEquals(Subagents[i], subagent))
            {
                return i;
            }
        }
        return -1;
    }

    // Where a fresh watchtower began in the chat: a rule with what the node said of it (and when) in the middle.
    private static Layout.Node Divider(TranscriptEntry entry, Action? open)
    {
        var rule = Layout.Builder.Spacer().WStar().HFixed(1f).Bg(Faint);
        var said = entry.At is { } at ? $"{entry.Text} · {PageTime.Text(at, "d MMM HH:mm")}" : entry.Text;
        // A line that opens something is a control, whose label is not selected by a drag; a plain one is content and is.
        var label = Layout.Builder.Text(said, 12f, open is null ? Dim : Bright, TextAlign.Center);
        var line = Layout.Builder.HStack(
                Layout.Builder.VStack(Layout.Builder.Spacer().HStar(), rule, Layout.Builder.Spacer().HStar()).WStar(),
                (open is null ? label.Selectable() : label).WStarUpToContent(BodyWeight).WithTooltip((entry.At is { } when ? said + " · " + PageTime.Utc(when) : said) + (open is null ? "" : " (click to show it)")),
                Layout.Builder.VStack(Layout.Builder.Spacer().HStar(), rule, Layout.Builder.Spacer().HStar()).WStar())
            .WithGap(10f)
            .Pad(0f, ProseSpace);
        // A divider that opens something is a button: lit under the pointer, one hit of its own.
        return open is null ? line : line.BgHover(Palette.Current.RowHoverBg).Follows(new HitResult.ButtonHit($"chat:divider:{entry.Id}"), _ => open());
    }

    // A tool call as one line: a caret, its state (a check, a cross, or a dot while running or cut off where the session
    // ended first), the tool and what the call says it does (Claude Code's own description of it, else its short form). A
    // click on the line unfolds the command and what it gave back; folded, only a failure shows anything, its last lines.
    private Layout.Node Call(TranscriptEntry call, TranscriptEntry? result, int state)
    {
        var failed = result is { Kind: TranscriptKind.Error } || result?.Denied is not null;
        var running = state >= CallRunning;
        // A call cut off is a hollow circle, not the running dot: the shape says it, and its hover says why (colour never carries it alone).
        var (mark, markColor) = result is null ? (running ? "●" : "○", running ? RunningInk : WordsInk) : failed ? ("✗", Failed) : ("✓", Ok);
        var open = _expanded.Contains(call.Index);
        var tool = call.Tool ?? "tool";
        var name = ToolCallWords.Name(tool);
        // One phrasing of the call, shared with the node's Doing line: Claude Code's description, else what the tool runs in plain words.
        var said = ToolCallWords.Does(tool, call.Text, call.Description);
        var markNode = Layout.Builder.Text(mark, 12f, markColor).Selectable().WAuto();
        if (result is null && !running)
        {
            markNode = markNode.WithTooltip("no result came: the session ended or went on before this call finished");
        }
        // One line, ending in an ellipsis where the column is narrower (never clipped), the whole command on hover; in cells one line of words.
        var words = Cells ? Layout.Builder.Text(said, 13f, WordsInk).Selectable().WStar() : WrappedProse.OneLine(said, 13f, WordsInk);
        // The hover holds what the line may not: a file call's whole path where the line names the file only (whatever the name's length),
        // else the whole line where a narrow column can cut it. A line over 80 characters brings its own hover in the pixel chat
        // (WrappedProse.OneLine); in cells it is a plain leaf, so it is given the whole text at any length.
        var input = call.Text.Trim().Split('\n', 2)[0].Trim();
        var namesAFile = input.Length > 0 && input != said && call.Tool is "Read" or "Edit" or "Write" or "MultiEdit" or "NotebookEdit";
        if (namesAFile && input.Length > 0 && input != said)
        {
            words = words.Whole(input);
        }
        else if (Cells ? said.Length > ShortLine : said.Length > ShortLine && said.Length <= WrappedProseOneLineChars)
        {
            words = words.Whole(said);
        }
        else if (input.Length > 0 && input != said && (Cells || said.Length <= WrappedProseOneLineChars))
        {
            words = words.Whole(input);
        }
        var parts = new List<Layout.Node>
        {
            markNode,
            // Fixed, not weighted: a weighted column gave width back to the running column and moved the words about 9 px when the call finished.
            Layout.Builder.Text(name, 12f, ToolInk).Selectable().WFixed(ToolWidth).Whole(tool),
            words.WStar(BodyWeight, WordsMin),
        };
        if (running)
        {
            // In words as well as colour: how long it has run, in a column of its own so the line's words do not move as the seconds change.
            var time = call.At is null ? null : Elapsed(state - CallRunning);
            var elapsed = time is null ? "running" : $"running {time}";
            Layout.Node Says(string text, string? sample) => Layout.Builder.Text(text, 12f, RunningInk, TextAlign.Far, widthSample: sample).Selectable().WithTooltip($"{elapsed}: no result yet for {said}");
            var label = Says(elapsed, elapsed.Length > RunningSample.Length ? elapsed : RunningSample);
            parts.Add((time is null ? label : label.OrWhenNarrow(Says(time, null))).WStarUpToContent());
            // The dot says it on hover too: where the column is short, the word is not on the line.
            parts[0] = parts[0].WithTooltip(elapsed);
        }
        parts.Add(Stamp(call.At).CollapseBelow(TimeMin));
        var line = Layout.Builder.HStack([.. parts])
            .WithGap(6f)
            .BgHover(RowHover)
            .Follows(new HitResult.ButtonHit($"transcript:call:{call.Index}"), _ => Toggle(call.Index));
        var body = new List<Layout.Node>();
        // A call that started a subagent leads to its transcript.
        if (StartedBy(call) is { } started)
        {
            body.Add(AgentLink(started, $"open {LabelOf(started)} transcript", $"transcript:spawn:{call.Index}"));
        }
        // The command and its output as one shaded block, in the monospace face.
        var block = new List<Layout.Node>();
        var command = call.Full ?? call.Text;
        // Unfolded, the whole command (an MCP call's every argument): the line above may have cut it.
        if (open && command.Length > 0)
        {
            block.AddRange(command.ReplaceLineEndings("\n").Split('\n').Select(l => Mono(l, Bright)));
        }
        if (result?.Denied is { } denied)
        {
            body.Add(Layout.Builder.Text($"Denied · {denied}", 13f, Failed).Selectable());
            if (command.Length > 0 && CopyText is { } copy)
            {
                body.Add(Layout.Builder.HStack(
                        // Copy the command stays a word for want of a glyph: SharpAstro/DIR.Lib#151.
                        Layout.Builder.Button("Copy the command", Layout.ButtonKind.Standard, () => copy(command), UiThemes.Current, hit: new HitResult.ButtonHit($"transcript:copy:{call.Index}")).WAuto(),
                        Layout.Builder.Spacer().WStar()));
            }
        }
        else if (result is not null)
        {
            if (call.Tool == "Read" && result.Kind == TranscriptKind.ToolResult)
            {
                // A file read in full says nothing a reader wants in the transcript: how much was read is enough.
                var count = result.Text.Length == 0 ? 0 : result.Text.ReplaceLineEndings("\n").Split('\n').Length;
                body.Add(Layout.Builder.Text($"└ Read {count} {(count == 1 ? "line" : "lines")}", 12f, Faint).Selectable());
            }
            else if (open || failed)
            {
                // Unfolded, all of it; folded, a failure's last lines.
                var all = result.Text.Length == 0 ? ["(no output)"] : result.Text.ReplaceLineEndings("\n").Split('\n');
                var shown = open ? all : all[Math.Max(0, all.Length - FailedLines)..];
                if (block.Count > 0)
                {
                    block.Add(Layout.Builder.Spacer().WFixed(1f).HFixed(4f));
                }
                block.AddRange(shown.Select(l => Mono(l, failed ? OutputFailed : OutputText)));
            }
        }
        if (block.Count > 0)
        {
            body.Add(Layout.Builder.VStack([.. block]).Pad(8f, 6f).Bg(OutputShade).WStar());
        }
        var row = Layout.Builder.TreeRow(0, hasChildren: true, open, () => Toggle(call.Index), line, new Layout.TreeRowStyle(Dim));
        // Under a line of its own (a read's count) the call's line is stretched across: left at its natural width in the
        // stack, it took the caret's, its text none, and the time was painted over the path (DE1, 2026-10-25).
        return body.Count == 0
            ? row
            : Layout.Builder.VStack(row.WStar(), Layout.Builder.HStack(Layout.Builder.Spacer().WFixed(CaretWidth), Layout.Builder.VStack([.. body]).WStar()).WStar()).WithGap(2f);
    }

    // When an entry was written, in this machine's time, the day and zone on hover; blank for one the transcript gave no
    // time. Every entry is stamped by Claude Code, and a reader asks "when was that" of a long run (SE1, 2026-10-25).
    internal Layout.Node Stamp(DateTimeOffset? at) =>
        at is { } when
            ? Layout.Builder.HStack(
                    Layout.Builder.Text(PageTime.Text(when, "HH:mm:ss"), 11f, Faint, TextAlign.Far).Selectable().WStar()
                        .WithTooltip(PageTime.Hover(when), Layout.DockSide.Left),
                    Layout.Builder.Spacer().WFixed(StampGutter))
                .WStar(1f, 0f, TimeWidth)
            : Layout.Builder.Spacer().WStar(1f, 0f, TimeWidth);

    // A line of a command or its output. One helper for all of it, so a monospace face for a text leaf lands here once:
    // DIR.Lib has none yet (SharpAstro/DIR.Lib#152). An empty line keeps its height as a space.
    // Stretched across its column so a line wider than it ends in an ellipsis (whole on hover) instead of a clip cutting it.
    private static Layout.Node Mono(string line, RGBAColor32 color) =>
        line.Length == 0
            ? Layout.Builder.Text(" ", 13f, color).Selectable()
            : WrappedProse.OneLine(line, 13f, color);

    private Layout.Node Row(TranscriptEntry entry)
    {
        // A message relayed from another session (or from the person, through the node) is said as from its sender, without its envelope.
        if (entry is { Kind: TranscriptKind.User, From: null, Note: false })
        {
            // Another node's watchtower passing work on: said as that node's, dim, not as the person's.
            var words = CrossSessionMessage.Parse(entry.Text)?.Body ?? entry.Text.Trim();
            if (CrossSessionMessage.TryParseWatchtower(words) is { } tower)
            {
                var (towerWords, towerPictures) = TellPictures.Split(tower.Body);
                return Said(entry, $"{tower.Node}'s watchtower", Tool, Dim, towerWords, towerPictures);
            }
        }
        if (entry is { Kind: TranscriptKind.User, From: null, Note: false } && CrossSessionMessage.Parse(entry.Text) is { } relayed)
        {
            var mine = relayed.From == CrossSessionMessage.Controller;
            var (relayedWords, relayedPictures) = TellPictures.Split(relayed.Body);
            return Said(entry, mine ? PromptLabel : relayed.From, mine ? Prompt : Tool, mine ? Bright : Body, relayedWords, relayedPictures);
        }
        var (label, labelColor, textColor, lines) = entry switch
        {
            { Kind: TranscriptKind.User, From: { } from } => (from, Tool, Body, 12),
            // A card notice (ChatView.AsQuoted made its quotes) shows whole: a header, up to five lines a card, the instruction.
            { Kind: TranscriptKind.User, Note: true } when entry.Text.Contains("\n> card ", StringComparison.Ordinal) => ("", Faint, Faint, 64),
            { Kind: TranscriptKind.User, Note: true } => ("", Faint, Faint, 2),
            { Kind: TranscriptKind.User } => (PromptLabel, Prompt, Bright, 12),
            { Kind: TranscriptKind.Assistant } => (AssistantLabel, Bright, Bright, AssistantLines),
            { Kind: TranscriptKind.Thinking } => ("thinking", Dim, Body, 8),
            { Kind: TranscriptKind.ToolUse } => (entry.Tool ?? "tool", Tool, Dim, 1),
            { Kind: TranscriptKind.ToolResult } => ("└", Faint, Faint, 3),
            _ => ("error", Failed, Failed, 4),
        };
        var body = new List<Layout.Node>();
        if (entry.From is not null)
        {
            body.Add(ReporterOf(entry) is { } reporter
                ? Layout.Builder.HStack(Layout.Builder.Text("reported · ", 12f, Dim).WAuto(), AgentLink(reporter, "open its transcript", $"transcript:report:{entry.Index}"), Layout.Builder.Spacer().WStar())
                : Layout.Builder.Text("reported", 12f, Dim).Selectable());
        }
        if (entry.Denied is { } denied)
        {
            body.Add(Layout.Builder.Text($"Denied · {denied}", 13f, Failed).Selectable());
        }
        // What the assistant wrote, and what a subagent reported, is Markdown; prompts and notes are said as typed.
        body.AddRange(entry is { Kind: TranscriptKind.Assistant or TranscriptKind.Thinking } or { From: not null }
            ? FoldedMarkdown(entry, entry.Kind == TranscriptKind.Thinking ? Thought : Prose, lines)
            : Folded(entry, PicturesOf(entry).Count > 0 ? TellPictures.Split(entry.Text).Words : entry.Text, textColor, lines, ""));
        body.AddRange(PictureNodes(entry, PicturesOf(entry)));
        if (entry.Kind == TranscriptKind.Error && RunOf(entry) is { } run)
        {
            // ASCII hyphen: the times are this machine's, the last one is also the stamp column's.
            var first = (run.First ?? entry.At) is { } f ? PageTime.Text(f, "HH:mm") : null;
            var last = entry.At is { } l ? PageTime.Text(l, "HH:mm") : null;
            body.Add(Layout.Builder.Text(first is null || last is null ? $"x{run.Count}" : $"x{run.Count}, {first}-{last}", 11f, Dim).Selectable());
        }
        var row = Layout.Builder.HStack(
                Layout.Builder.Text(label, 12f, labelColor).Selectable().WStar(LabelWeight, 0f, LabelWidth).Whole(label),
                Layout.Builder.VStack([.. body]).WStar(BodyWeight),
                ListTable.Top(Stamp(entry.At)).WStar(1f, 0f, TimeWidth).CollapseBelow(TimeMin))
            .WithGap(10f);
        // Claude's words, its thinking and a prompt stand apart from the tool lines around them.
        return entry.Kind is TranscriptKind.Assistant or TranscriptKind.Thinking or TranscriptKind.User ? row.Pad(0f, ProseSpace) : row;
    }

    // A prompt row with its own label and words: a relayed message's sender and body.
    private Layout.Node Said(TranscriptEntry entry, string label, RGBAColor32 labelColor, RGBAColor32 textColor, string text, IReadOnlyList<(string Id, string Ext)> pictures) =>
        Layout.Builder.HStack(
                Layout.Builder.Text(label, 12f, labelColor).Selectable().WStar(LabelWeight, 0f, LabelWidth).Whole(label),
                Layout.Builder.VStack([.. Folded(entry, text, textColor, 12, ""), .. PictureNodes(entry, pictures)]).WStar(BodyWeight),
                ListTable.Top(Stamp(entry.At)).WStar(1f, 0f, TimeWidth).CollapseBelow(TimeMin))
            .WithGap(10f)
            .Pad(0f, ProseSpace);

    // An entry's text, its first lines only until it is opened: the line saying how many more is what opens it, and
    // closes it again.
    private IEnumerable<Layout.Node> Folded(TranscriptEntry entry, string text, RGBAColor32 color, int lines, string lead)
    {
        var all = text.ReplaceLineEndings("\n").Split('\n');
        var open = _expanded.Contains(entry.Index);
        var shown = open ? all : all.Take(lines);
        foreach (var (line, i) in shown.Select((l, i) => (l, i)))
        {
            // Wrapped, never cut: a long message (a choice's answer carries its question) ended in an ellipsis (SE1, 2026-10-28).
            var said = i == 0 ? lead + line : lead.Length > 0 ? "  " + line : line;
            yield return said.Length == 0 ? Layout.Builder.Text(" ", 13f, color).Selectable() : WrappedProse.Of(said, 13f, color, selectable: true, legs: LegWords.MayName(said) ? _legText : null);
        }
        if (Fold(entry, all.Length, lines) is { } fold)
        {
            yield return fold;
        }
    }

    // An entry's Markdown, drawn from its first source lines until it is opened, as Folded draws plain text.
    private IEnumerable<Layout.Node> FoldedMarkdown(TranscriptEntry entry, Layout.MarkdownStyle style, int lines)
    {
        var all = entry.Text.ReplaceLineEndings("\n").Split('\n');
        var open = _expanded.Contains(entry.Index);
        // Parsed once per entry, folded or opened: the tree is rebuilt every frame, and a node is immutable.
        var key = (entry.Index, open, ReferenceEquals(Palette.Current, Palette.Night));
        var source = open || all.Length <= lines ? entry.Text : string.Join("\n", all.Take(lines));
        // A long word of it (a path, a check's name) is cut after its separators: Markdown wraps at white space only (PIL380); the walk for leg tips comes before that cut.
        var document = Shown(_markdown.GetValueOrDefault(key), source, words => Layout.Builder.Markdown(LinkedWords(words, entry.Kind == TranscriptKind.Assistant), style with { OnLink = OnLink }), out var doc);
        _markdown[key] = doc;
        yield return document;
        if (Fold(entry, all.Length, lines) is { } fold)
        {
            yield return fold;
        }
    }

    // A line that opens a subagent's transcript, in place of the session's.
    private Layout.Node AgentLink(SubagentRow subagent, string label, string action) =>
        OpenAgent is not { } open
            ? Layout.Builder.Text(label, 12f, Dim)
            : Layout.Builder.Text($"{label} ›", 12f, Tool).WAuto().BgHover(RowHover)
                .Follows(new HitResult.ButtonHit(action), _ => open(subagent));

    /// <summary>
    /// A link in the transcript, opened only when it is a web page: the opener runs whatever it is handed, and a session's
    /// words are no reason to run a file on this machine.
    /// </summary>
    internal void Follow(string url)
    {
        // A pilot: link goes to its own opener and only there: never to the web opener, which would hand it to the shell.
        if (url.StartsWith(PilotLink.Scheme + ":", StringComparison.OrdinalIgnoreCase))
        {
            if (OpenPilotLink is { } open && PilotLink.TryParse(url, out var link))
            {
                open(link);
            }
            return;
        }
        // A file: link goes to the file opener and only there, for the same reason: it is looked at in an editor, never handed to the shell.
        if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (OpenFile is { } openFile && FileRef.TryFromUrl(url, out var file))
            {
                openFile(file);
            }
            return;
        }
        if (WebLink(url) is { } web)
        {
            OpenLink?.Invoke(web);
        }
    }

    /// <summary>The address of <paramref name="url"/> when it is a web page, else null: the one rule for a link in words a session wrote, here and on the flight page.</summary>
    internal static string? WebLink(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" ? uri.AbsoluteUri : null;

    // The line under a folded entry that opens it and closes it again, or null for one short enough to show whole.
    private Layout.Node? Fold(TranscriptEntry entry, int count, int lines)
    {
        if (count <= lines)
        {
            return null;
        }
        var more = count - lines;
        var label = _expanded.Contains(entry.Index) ? "(click to collapse)" : $"… +{more} {(more == 1 ? "line" : "lines")} (click to expand)";
        return Layout.Builder.Text(label, 11f, Dim).WAuto().BgHover(RowHover)
            .Follows(new HitResult.ButtonHit($"transcript:fold:{entry.Index}"), _ => Toggle(entry.Index));
    }

    internal void Toggle(int index)
    {
        if (!_expanded.Remove(index))
        {
            _expanded.Add(index);
        }
        Changed?.Invoke();
    }
}
