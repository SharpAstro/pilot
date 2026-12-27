using Pilot.Node.Flights;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>
/// Sessions' transcripts as the transcript page reads them (<c>GET /api/v1/sessions/{id}/transcript</c>): each line of a
/// transcript's JSONL turned into the entries a person reads, kept per session and read on from where the last read
/// stopped, since a transcript only grows. A resumed session's newest transcript holds its earlier history too, so the
/// row's session id is all there is to read.
/// </summary>
public sealed partial class TranscriptBook(ClaudeProfile profile)
{
    /// <summary>How many entries a first read gives: the transcript's last ones.</summary>
    public const int FirstRead = 300;

    /// <summary>How many a later read gives at most.</summary>
    public const int Page = 500;

    /// <summary>How many readers the book keeps: the least recently read go first, and a dropped one is made again by the next read.</summary>
    public const int MaxReaders = 32;

    private readonly Dictionary<string, Reader> _readers = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private long _tick;

    /// <summary>How many readers the book has made in all, a dropped one made again counted again (a test reads it: each made reader parses its transcript whole).</summary>
    internal int ReadersMade { get; private set; }

    /// <summary>How many readers the book holds now.</summary>
    public int ReaderCount
    {
        get
        {
            lock (_lock)
            {
                return _readers.Count;
            }
        }
    }

    /// <summary>Whether the book holds a reader of the session's transcript or of one of its subagents'.</summary>
    public bool Holds(string sessionId)
    {
        lock (_lock)
        {
            return _readers.Keys.Any(k => IsOf(k, sessionId));
        }
    }

    /// <summary>
    /// Drops the readers of an ended or forgotten session and of its subagents (keys <c>id/agent</c>); a later read makes one again,
    /// so every read answers as before.
    /// </summary>
    public void Forget(string sessionId)
    {
        lock (_lock)
        {
            foreach (var key in _readers.Keys.Where(k => IsOf(k, sessionId)).ToList())
            {
                _readers.Remove(key);
            }
        }
    }

    private static bool IsOf(string key, string sessionId) =>
        key.Length >= sessionId.Length && key.StartsWith(sessionId, StringComparison.Ordinal) && (key.Length == sessionId.Length || key[sessionId.Length] == '/');

    /// <summary>The entries after <paramref name="after"/> (its last <see cref="FirstRead"/> for a negative one), of the
    /// session's transcript or with <paramref name="agent"/> its subagent's; null when there is no such transcript.</summary>
    public TranscriptPage? Read(string sessionId, int after, string? agent = null)
    {
        lock (_lock)
        {
            if (ReaderFor(sessionId, agent) is not { } reader)
            {
                return null;
            }
            var entries = reader.Entries;
            var from = after < 0 ? Math.Max(0, entries.Count - FirstRead) : Math.Min(entries.Count, after + 1);
            return new TranscriptPage
            {
                Entries = [.. entries.Skip(from).Take(Page)], Total = entries.Count, Queued = reader.Queued.Count > 0 ? [.. reader.Queued] : null,
            };
        }
    }

    /// <summary>
    /// The latest line that fed the session's turn (<see cref="TurnPrompt"/>), whatever a person reads of it; null when there is
    /// no such transcript or nothing has been said to it yet.
    /// </summary>
    public TurnPrompt? LastPrompt(string sessionId)
    {
        lock (_lock)
        {
            return ReaderFor(sessionId, null)?.LastPrompt;
        }
    }

    /// <summary>How many person messages the session's transcript holds: prompts that are no note and come from no other session (the node's says, hand-backs and tool output are not counted).</summary>
    public int PersonMessages(string sessionId)
    {
        lock (_lock)
        {
            return ReaderFor(sessionId, null) is { } reader ? reader.Entries.Count(e => e is { Kind: TranscriptKind.User, Note: false, From: null }) : 0;
        }
    }

    /// <summary>A person's message in a transcript: its entry's index, the key a send is matched by (<see cref="Reader.Same"/>) and when it was written.</summary>
    public sealed record PersonLine(int Index, string Key, DateTimeOffset? At);

    /// <summary>The person's messages in the session's transcript, among its first <paramref name="count"/> entries; null when there is no such transcript.</summary>
    public PersonLine[]? PersonLines(string sessionId, int count)
    {
        lock (_lock)
        {
            return ReaderFor(sessionId, null) is { } reader ? [.. reader.PersonLines.TakeWhile(l => l.Index < count)] : null;
        }
    }

    /// <summary>What an ended session's transcript came to when it was read: its file, the file's length then, its entry count and its person lines.</summary>
    public sealed record Frozen(string Location, long Length, int Total, PersonLine[] Lines)
    {
        // The entries are not held: a page that reaches into this transcript reads its window through the capped book, so what a past
        // watchtower costs the node is its person lines, not its whole parsed transcript.
        /// <summary>Whether the file is still as long as when it was read (a transcript that grows is read again).</summary>
        public bool Holds() => new FileInfo(Location) is { Exists: true } file && file.Length == Length;
    }

    /// <summary>Reads the session's transcript whole once and returns what the chat keeps of it; null when there is no such transcript.</summary>
    public Frozen? Freeze(string sessionId)
    {
        lock (_lock)
        {
            if (ReaderFor(sessionId, null) is not { } reader)
            {
                return null;
            }
            var length = new FileInfo(reader.Location) is { Exists: true } file ? file.Length : 0;
            return new Frozen(reader.Location, length, reader.Entries.Count, [.. reader.PersonLines]);
        }
    }

    /// <summary>
    /// <paramref name="take"/> entries of the session's transcript from <paramref name="from"/> (none for 0: its length alone),
    /// with how many it has, the question it waits on and what is queued for it; null when there is no such transcript.
    /// This is how the watchtower's chat reads each of its sessions, whole, where <see cref="Read(string, int, string?)"/> pages by <c>after</c>.
    /// </summary>
    public TranscriptWindow? Window(string sessionId, int from, int take)
    {
        lock (_lock)
        {
            if (ReaderFor(sessionId, null) is not { } reader)
            {
                return null;
            }
            var entries = reader.Entries;
            from = Math.Clamp(from, 0, entries.Count);
            return new TranscriptWindow([.. entries.Skip(from).Take(take)], entries.Count, reader.Pending, [.. reader.Queued]);
        }
    }

    // The reader of a session's transcript (or its subagent's), found and refreshed; null when there is none. Call under the lock.
    private Reader? ReaderFor(string sessionId, string? agent)
    {
        var key = agent is null ? sessionId : $"{sessionId}/{agent}";
        if (!_readers.TryGetValue(key, out var reader))
        {
            if (profile.FindTranscript(sessionId) is not { } path)
            {
                return null;
            }
            if (agent is not null)
            {
                // Matched against the files there are, never joined into a path: an id is the caller's to send.
                var file = $"agent-{agent}.jsonl";
                if (ClaudeProfile.SubagentFiles(path).FirstOrDefault(f => string.Equals(Path.GetFileName(f), file, StringComparison.Ordinal)) is not { } found)
                {
                    return null;
                }
                path = found;
            }
            if (_readers.Count >= MaxReaders)
            {
                var oldest = _readers.MinBy(r => r.Value.LastRead).Key;
                _readers.Remove(oldest);
            }
            _readers[key] = reader = new Reader(path);
            ReadersMade++;
        }
        reader.LastRead = ++_tick;
        reader.Refresh();
        return reader;
    }

    /// <summary>A question a reply asked in an <c>&lt;ask&gt;</c> block that nothing has answered: the question and its choices' labels.</summary>
    public sealed record PendingAsk(string Question, string[] Choices);

    /// <summary>
    /// A line that fed a session's turn, as Claude Code recorded where it came from: <paramref name="Origin"/> is its
    /// <c>origin.kind</c> (<c>human</c> for typed or resumed text, <c>peer</c> for a cross-session message), or what the node
    /// makes of a line without one (<c>scheduled</c> for a wake, <c>compact</c> for a summary, <c>command</c> for a slash
    /// command, <c>agent</c> for a subagent's hand-back); <paramref name="From"/> the sender a peer message names, and
    /// <paramref name="Text"/> its words without the envelope, the reminders or the relay's footer.
    /// </summary>
    public sealed record TurnPrompt(string Origin, string? From, string Text)
    {
        /// <summary>
        /// Whether it is the first line that fed the session: the prompt it was started with (a worker's or the watchtower's
        /// brief), which Claude Code records as typed text though the node wrote it.
        /// </summary>
        public bool First { get; init; }
    }

    /// <summary>What <see cref="Window"/> reads of a transcript.</summary>
    public sealed record TranscriptWindow(TranscriptEntry[] Entries, int Total, PendingAsk? Pending, string[] Queued);

    /// <summary>Reads one transcript from where it stopped, keeping a line cut short by a write in progress for the next read.</summary>
    internal sealed class Reader(string path)
    {
        private long _offset;
        // The bytes of a line the last read cut short, waiting for its end; a line that a read holds whole is parsed where it lies.
        // A line used to be gathered byte by byte into a list, which doubled as it grew (a long tool result or a pasted picture
        // made it 32 and 64 MiB on the large object heap), was copied out whole and kept its size for the reader's life (pilot #1443).
        private byte[] _partial = [];
        private int _partialLength;
        private string? _askedIn;
        private bool _nodeSpoke;
        private bool _fedBefore;
        private int _lines;
        // The standing job (#1858) whose run's turn the entries being read belong to: set by the run's message, kept through tool results
        // and replies, and ended by the next prompt of any other kind.
        private string? _job;

        /// <summary>When the book last read this reader, as its own counter's tick: the least recent is dropped first.</summary>
        public long LastRead { get; set; }

        /// <summary>The transcript file this reader reads.</summary>
        public string Location => path;

        public List<TranscriptEntry> Entries { get; } = [];

        /// <summary>
        /// The person's messages among <see cref="Entries"/> (user entries from no other session), each with its index and the key the
        /// chat matches a send by (<see cref="Same"/>), made once as the entry is read: the chat matched every one at every poll by
        /// copying every entry of every watchtower's transcript and keying each again (pilot #1443).
        /// </summary>
        public List<PersonLine> PersonLines { get; } = [];

        /// <summary>The latest line that fed the session's turn, read before the entries drop the meta lines.</summary>
        public TurnPrompt? LastPrompt { get; private set; }

        /// <summary>The messages queued for the session that it has not taken yet, oldest first.</summary>
        public List<string> Queued { get; } = [];

        /// <summary>The question it asked in an <c>&lt;ask&gt;</c> block that has no answer yet, else null.</summary>
        public PendingAsk? Pending { get; private set; }

        public void Refresh()
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (file.Length < _offset)
                {
                    // Rewritten from the start (compacted): read it all again.
                    _offset = 0;
                    _lines = 0;
                    _partial = [];
                    _partialLength = 0;
                    Entries.Clear();
                    PersonLines.Clear();
                    Queued.Clear();
                    Pending = null;
                    _askedIn = null;
                    _nodeSpoke = false;
                    LastPrompt = null;
                    _fedBefore = false;
                    _job = null;
                }
                file.Seek(_offset, SeekOrigin.Begin);
                var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    int read;
                    while ((read = file.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        _offset += read;
                        var start = 0;
                        while (Array.IndexOf(buffer, (byte)'\n', start, read - start) is var end and >= 0)
                        {
                            if (_partialLength == 0)
                            {
                                Line(buffer.AsMemory(start, end - start));
                            }
                            else
                            {
                                Keep(buffer.AsSpan(start, end - start));
                                Line(_partial.AsMemory(0, _partialLength));
                                _partialLength = 0;
                                // A long line's room is let go once it is read: kept, one 30 MB line held 64 MiB for the reader's life.
                                if (_partial.Length > 1024 * 1024)
                                {
                                    _partial = [];
                                }
                            }
                            start = end + 1;
                        }
                        Keep(buffer.AsSpan(start, read - start));
                    }
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        // Adds bytes to the line the reads have cut short, growing its room by half again as needed.
        private void Keep(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
            {
                return;
            }
            if (_partialLength + bytes.Length > _partial.Length)
            {
                var grown = new byte[Math.Max(_partialLength + bytes.Length, Math.Max(4096, _partial.Length + _partial.Length / 2))];
                _partial.AsSpan(0, _partialLength).CopyTo(grown);
                _partial = grown;
            }
            bytes.CopyTo(_partial.AsSpan(_partialLength));
            _partialLength += bytes.Length;
        }

        // One line of the transcript, its UTF-8 bytes as they lie in the read buffer or the cut-short line's room: parsed from the
        // bytes themselves, with no string of the whole line made first.
        private void Line(ReadOnlyMemory<byte> line)
        {
            // The line's number in the file, from 1: the key of a line that has neither uuid nor message id.
            var lineNo = ++_lines;
            if (line.IsEmpty)
            {
                return;
            }
            try
            {
                using var doc = JsonDocument.Parse(line);
                // A uuid names its line. Without one the message id is not enough (the lines of one assistant message share it), so
                // it is joined with the line's number in the file, which is the same at every read of the file: one id per entry.
                var lineKey = Str(doc.RootElement, "uuid")
                    ?? (doc.RootElement.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object && Str(msg, "id") is { } messageId ? $"{messageId}@L{lineNo}" : null)
                    ?? $"L{lineNo}";
                var ordinal = 0;
                Queue(doc.RootElement);
                Ask(doc.RootElement);
                if (Fed(doc.RootElement) is { } fed)
                {
                    LastPrompt = _fedBefore ? fed : fed with { First = true };
                    _fedBefore = true;
                }
                var at = doc.RootElement.TryGetProperty("timestamp", out var t) && t.TryGetDateTimeOffset(out var when) ? when : (DateTimeOffset?)null;
                foreach (var read in Read(doc.RootElement))
                {
                    var entry = Noted(read);
                    // The node's own asks of its brain and the brain's answers to them (PIL855) are the node's business, not the
                    // person's conversation: they are left out, so they neither show in the chat nor count as the person's messages.
                    if (BrainClient.IsBrainExchange(entry))
                    {
                        continue;
                    }
                    // A reply to the person that also answers the node keeps only their part.
                    if (entry.Kind == TranscriptKind.Assistant && BrainClient.IsAnswer(entry.Text))
                    {
                        entry = entry with { Text = BrainClient.ForPerson(entry.Text) };
                    }
                    entry = Standing(entry);
                    var added = entry with { Index = Entries.Count, Id = $"{lineKey}:{ordinal++}", At = at, Text = Clip(entry.Text), Full = entry.Full is { } full ? Clip(full) : null };
                    if (added is { Kind: TranscriptKind.User, From: null })
                    {
                        PersonLines.Add(new PersonLine(added.Index, Same(added.Text), added.At));
                    }
                    Entries.Add(added);
                }
            }
            catch (JsonException)
            {
            }
        }

        /// <summary>
        /// Marks what belongs to a standing run (#1858): the run's message, a note beginning <c>[standing job sj1, ...]</c>, carries its job, and so
        /// does each entry of the turn that answers it, up to the next prompt (a tool result is not one). A reply that is only
        /// <see cref="StandingJobs.QuietMarker"/> keeps no words and is marked quiet, so a client folds the run; a reply with words has the
        /// marker cut out of them and is shown whole as the report.
        /// </summary>
        private TranscriptEntry Standing(TranscriptEntry entry)
        {
            if (entry.Kind == TranscriptKind.User)
            {
                _job = entry.Note ? StandingJobs.JobOf(entry.Text) : null;
                return _job is null ? entry : entry with { Job = _job };
            }
            if (_job is null)
            {
                return entry;
            }
            entry = entry with { Job = _job };
            if (entry.Kind == TranscriptKind.Assistant && entry.Text.Contains(StandingJobs.QuietMarker, StringComparison.Ordinal))
            {
                var words = StandingJobs.WithoutMarker(entry.Text);
                return words.Length == 0 ? entry with { Text = "", Quiet = true } : entry with { Text = words };
            }
            return entry;
        }

        /// <summary>
        /// Keeps <see cref="Pending"/>: a reply that holds an <see cref="Asked(string)"/> block is pending until the person says something
        /// (their answer: a choice's label, or their own words) or the session's next message begins in the same turn (it moved
        /// on without the answer). What the node says in its own name (a card, a nudge) is not an answer, and it resumes the
        /// session, whose reply to it is not a move on either: after one, the question stays pending until the person says
        /// something or a later <c>&lt;ask&gt;</c> replaces it. The session ended its turn on the question, so the answer
        /// resumes it: nothing blocks, as an <c>AskUserQuestion</c> call would.
        /// </summary>
        private void Ask(JsonElement line)
        {
            var type = Str(line, "type");
            // A message taken mid-turn (the person's tell while the session is working) is an attachment, not a user line.
            if (type == "attachment" && line.TryGetProperty("attachment", out var attachment) && Str(attachment, "type") == "queued_command")
            {
                var origin = attachment.TryGetProperty("origin", out var o) ? o : default;
                Said(Relayed(PromptText(attachment), origin) ?? PromptText(attachment));
                return;
            }
            if (type is not ("assistant" or "user") || !line.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
                || !message.TryGetProperty("content", out var content))
            {
                return;
            }
            if (type == "user")
            {
                if (Pending is null)
                {
                    return;
                }
                if (line.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True)
                {
                    // A meta line is Claude Code's own, except a relay that began a turn: a say to a session between turns.
                    if (line.TryGetProperty("origin", out var metaOrigin)
                        && Relayed(content.ValueKind == JsonValueKind.String ? content.GetString() ?? "" : "", metaOrigin) is { } relayed)
                    {
                        Said(relayed);
                    }
                    return;
                }
                Said(content.ValueKind switch
                {
                    JsonValueKind.String => content.GetString(),
                    JsonValueKind.Array => string.Join("\n", content.EnumerateArray().Where(p => Str(p, "type") == "text").Select(p => Str(p, "text")).OfType<string>()),
                    _ => null,
                });
                return;
            }

            var id = Str(message, "id") ?? Str(line, "uuid");
            if (Pending is not null && !_nodeSpoke && id is not null && id != _askedIn)
            {
                Pending = null;
            }
            if (content.ValueKind != JsonValueKind.Array)
            {
                return;
            }
            foreach (var part in content.EnumerateArray())
            {
                if (Str(part, "type") == "text" && Str(part, "text") is { } text && Asked(text) is { } ask)
                {
                    Pending = new PendingAsk(ask.Question.Length > 300 ? ask.Question[..300] : ask.Question, ask.Choices);
                    _askedIn = id;
                    _nodeSpoke = false;
                }
            }
        }

        /// <summary>
        /// Something said to the session (a user line, or a message it took mid-turn) while a question may be pending. A card the
        /// node said is not an answer, nor is what another session said, nor what Claude Code hands the session itself (a subagent's
        /// hand-back, a task finishing): only the person's own words end the question.
        /// </summary>
        private void Said(string? said)
        {
            if (Pending is null || said is not { Length: > 0 })
            {
                return;
            }
            var text = said.TrimStart();
            if (text.StartsWith(NodeVoice.Prefix, StringComparison.Ordinal) || SessionVoice.Is(text))
            {
                // The node's card, or another session, wakes the session: what it does next is about that, not an answer to or a drop of the question.
                _nodeSpoke = true;
            }
            else if (!text.StartsWith("<task-notification", StringComparison.Ordinal) && !text.StartsWith("<agent-message", StringComparison.Ordinal))
            {
                Pending = null;
            }
        }

        /// <summary>
        /// What the node says in its own name is a note: a prompt that begins <see cref="NodeVoice.Prefix"/> (a card it said, a
        /// nudge, a wake-up) with the prefix cut off, and a <c>/compact</c> it ran. What another session says is under its name,
        /// the mark cut off (<see cref="SessionVoice"/>). The line the relay adds to a message is cut
        /// off every prompt: a person reads what was said, not how it was carried.
        /// </summary>
        private static TranscriptEntry Noted(TranscriptEntry entry)
        {
            if (entry.Kind != TranscriptKind.User)
            {
                return entry;
            }
            var text = entry.Text;
            if (text.EndsWith(')') && text.LastIndexOf("\n\n" + ClaudeCliDelivery.RelayMark, StringComparison.Ordinal) is var mark and >= 0)
            {
                text = text[..mark].TrimEnd();
            }
            if (text.StartsWith(NodeVoice.Prefix, StringComparison.Ordinal))
            {
                return entry with { Text = text[NodeVoice.Prefix.Length..].TrimStart(), Note = true };
            }
            if (SessionVoice.TryRead(text, out var from, out var words))
            {
                return entry with { Text = words.TrimStart(), From = from };
            }
            return entry with { Text = text, Note = entry.Note || text == "/compact" || text.StartsWith("/compact ", StringComparison.Ordinal) };
        }

        /// <summary>
        /// Keeps <see cref="Queued"/>: Claude Code records a message handed to a busy session as an enqueue, and the
        /// session takes it at its next step, as a new turn (a dequeue, then a user line with its text) or mid-turn (a
        /// remove, then an attachment with its text). What Claude Code queues for itself (a task finishing, a
        /// subagent's hand-back) is left out: those are not someone's words waiting to be read.
        /// </summary>
        private void Queue(JsonElement line)
        {
            var type = Str(line, "type");
            if (type == "queue-operation" && Str(line, "operation") == "enqueue")
            {
                if (Str(line, "content") is { Length: > 0 } content && !content.TrimStart().StartsWith('<'))
                {
                    Queued.Add(content.Trim());
                }
                return;
            }
            if (Queued.Count == 0)
            {
                return;
            }
            var taken = type switch
            {
                "queue-operation" when Str(line, "operation") == "remove" => Str(line, "content"),
                "attachment" when line.TryGetProperty("attachment", out var attachment) => PromptText(attachment),
                "user" when line.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
                    && message.TryGetProperty("content", out var content) => content.ValueKind switch
                    {
                        JsonValueKind.String => content.GetString(),
                        JsonValueKind.Array => string.Join("\n", content.EnumerateArray().Select(p => Str(p, "text")).OfType<string>()),
                        _ => null,
                    },
                _ => null,
            };
            if (taken is { Length: > 0 })
            {
                // Compared on the first of the queued words: a long message can come back with more round it, a resume delivers
                // the words without the relay's footer, and line endings and runs of spaces are not words. A slash command comes
                // back in Claude Code's tags, not as the words queued: read as those words, or every /compact the node sends stays
                // "queued" for the life of the transcript (SE1, 2026-12-14: 67 compactions of the watchtower, each run, all listed).
                var words = Same(SlashCommand(taken) ?? taken);
                var i = Queued.FindIndex(q => words.Contains(Same(q)[..Math.Min(200, Same(q).Length)], StringComparison.Ordinal));
                if (i >= 0)
                {
                    Queued.RemoveAt(i);
                }
            }
        }

        // A message as it is compared: without the relay's footer, the node's prefix or a session's mark, with its line endings
        // and runs of whitespace as single spaces.
        internal static string Same(string text)
        {
            text = Unrelayed(text);
            if (text.StartsWith(NodeVoice.Prefix, StringComparison.Ordinal))
            {
                text = text[NodeVoice.Prefix.Length..];
            }
            else if (SessionVoice.TryRead(text, out _, out var words))
            {
                text = words;
            }
            return WhiteSpace().Replace(text, " ").Trim();
        }

        /// <summary>The mark at the end of a text <see cref="Clip"/> cut.</summary>
        internal const string Clipped = "…";

        // A card's chat message is cut inside its block, so the person's words under it are kept (CardContext.Clip); any other text at its end.
        internal static string Clip(string text) => text.Length <= TranscriptPage.TextLimit ? text
            : CardContext.Clip(text, TranscriptPage.TextLimit) ?? text[..TranscriptPage.TextLimit] + Clipped;
    }

    /// <summary>
    /// The line as something that fed the session's turn, or null for one that did not: a tool's result, an assistant's
    /// reply, a meta line Claude Code adds of its own (a local command's caveat), and a background task finishing mid-turn,
    /// which is Claude Code's and leaves the turn whose it was. Meta lines that begin a turn are kept (a cross-session
    /// message, a scheduled wake): the turn is then not the person's, though a person reading the transcript never sees them.
    /// </summary>
    internal static TurnPrompt? Fed(JsonElement line)
    {
        var type = Str(line, "type");
        JsonElement origin;
        string text;
        var midTurn = false;
        if (type == "attachment" && line.TryGetProperty("attachment", out var attachment) && Str(attachment, "type") == "queued_command")
        {
            origin = attachment.TryGetProperty("origin", out var o) ? o : default;
            text = PromptText(attachment);
            midTurn = true;
        }
        else if (type == "user" && line.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.Array && content.EnumerateArray().Any(p => Str(p, "type") == "tool_result"))
            {
                return null;
            }
            if (line.TryGetProperty("isCompactSummary", out var summary) && summary.ValueKind == JsonValueKind.True)
            {
                return new TurnPrompt("compact", null, "");
            }
            origin = line.TryGetProperty("origin", out var o) ? o : default;
            text = content.ValueKind switch
            {
                JsonValueKind.String => content.GetString() ?? "",
                JsonValueKind.Array => string.Join("\n", content.EnumerateArray().Where(p => Str(p, "type") == "text").Select(p => Str(p, "text")).OfType<string>()),
                _ => "",
            };
        }
        else
        {
            return null;
        }
        switch (Str(origin, "kind"))
        {
            case "task-notification":
                return midTurn ? null : new TurnPrompt("task-notification", null, "");
            case "peer":
                var said = Str(origin, "body") ?? (Envelope().Match(text) is { Success: true } envelope ? envelope.Groups["body"].Value : text);
                var handBack = origin.TryGetProperty("handback", out _) || origin.TryGetProperty("senderTaskId", out _);
                return new TurnPrompt(handBack ? "agent" : "peer", Str(origin, "name"), Unrelayed(said));
            case { } kind and not "human":
                return new TurnPrompt(kind, null, Unrelayed(text));
            case null when !midTurn && line.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True:
                // A wake Claude Code scheduled begins a turn of its own; any other meta line (a local command's caveat) feeds none.
                return Str(line, "turnOrigin") == "scheduled" || Str(line, "promptSource") == "system" ? new TurnPrompt("scheduled", null, Unrelayed(text)) : null;
        }
        text = Unrelayed(Reminder().Replace(text, ""));
        if (text.Length == 0)
        {
            return null;
        }
        // An agent-message without a peer origin is still a hand-back; a slash command and its output are not someone's words.
        return AgentMessage().IsMatch(text) ? new TurnPrompt("agent", null, text)
            : text.StartsWith("<command-", StringComparison.Ordinal) || text.StartsWith("<local-command-", StringComparison.Ordinal) ? new TurnPrompt("command", null, text)
            : new TurnPrompt("human", null, text);
    }

    // Words without the closing line the relay adds.
    private static string Unrelayed(string text)
    {
        text = text.Trim();
        return text.EndsWith(')') && text.LastIndexOf(ClaudeCliDelivery.RelayMark, StringComparison.Ordinal) is var mark and >= 0 ? text[..mark].TrimEnd() : text;
    }

    /// <summary>
    /// What one transcript line says, as entries (their index and time still to be set): none for the bookkeeping lines a
    /// person does not read.
    /// </summary>
    internal static IEnumerable<TranscriptEntry> Read(JsonElement line)
    {
        var type = Str(line, "type");
        // A message taken in mid-turn (a say, a subagent's hand-back, a background task finishing) is an attachment, not a
        // user line.
        if (type == "attachment" && line.TryGetProperty("attachment", out var attachment) && Str(attachment, "type") == "queued_command")
        {
            var origin = attachment.TryGetProperty("origin", out var o) ? o : default;
            if (Relayed(PromptText(attachment), origin) is { } relayed)
            {
                foreach (var entry in RelayEntry(relayed, origin))
                {
                    yield return entry;
                }
                yield break;
            }
            foreach (var entry in Prompt(PromptText(attachment), origin))
            {
                yield return entry;
            }
            yield break;
        }
        if (type == "user" && line.TryGetProperty("isMeta", out var metaLine) && metaLine.ValueKind == JsonValueKind.True
            && line.TryGetProperty("origin", out var metaOrigin) && line.TryGetProperty("message", out var metaMessage) && metaMessage.ValueKind == JsonValueKind.Object
            && metaMessage.TryGetProperty("content", out var metaContent) && metaContent.ValueKind == JsonValueKind.String
            && Relayed(metaContent.GetString() ?? "", metaOrigin) is { } metaRelayed)
        {
            // A relay that reached the session between turns begins one as a meta line, framed "Another Claude session sent a
            // message:"; it is read as the words inside the envelope, like the same relay taken mid-turn.
            foreach (var entry in RelayEntry(metaRelayed, metaOrigin))
            {
                yield return entry;
            }
            yield break;
        }
        if (type is not ("user" or "assistant") || line.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True
            || !line.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content))
        {
            yield break;
        }
        var apiError = line.TryGetProperty("isApiErrorMessage", out var e) && e.ValueKind == JsonValueKind.True;
        var lineOrigin = line.TryGetProperty("origin", out var lo) ? lo : default;
        if (content.ValueKind == JsonValueKind.String)
        {
            foreach (var entry in Said(type, apiError, content.GetString() ?? "", lineOrigin))
            {
                yield return entry;
            }
            yield break;
        }
        if (content.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }
        foreach (var part in content.EnumerateArray())
        {
            switch (Str(part, "type"))
            {
                case "text" when Str(part, "text") is { Length: > 0 } text:
                    foreach (var entry in Said(type, apiError, text, lineOrigin))
                    {
                        yield return entry;
                    }
                    break;
                case "thinking" when Str(part, "thinking") is { Length: > 0 } thought:
                    yield return new TranscriptEntry { Index = 0, Kind = TranscriptKind.Thinking, Text = thought.Trim() };
                    break;
                case "tool_use":
                    var (asked, full) = part.TryGetProperty("input", out var input) ? Asked(input, Str(part, "name")) : ("", null);
                    yield return new TranscriptEntry
                    {
                        Index = 0, Kind = TranscriptKind.ToolUse, Text = asked, Full = full, Tool = Str(part, "name") ?? "tool", ToolUseId = Str(part, "id"),
                        Description = !(Str(part, "name") ?? "").StartsWith("mcp__", StringComparison.Ordinal) && input.ValueKind == JsonValueKind.Object && Str(input, "description") is { Length: > 0 } description ? description.ReplaceLineEndings(" ").Trim() : null,
                    };
                    break;
                case "tool_result":
                    var error = part.TryGetProperty("is_error", out var failed) && failed.ValueKind == JsonValueKind.True;
                    var result = ResultText(part).Trim();
                    yield return new TranscriptEntry
                    {
                        Index = 0, Kind = error ? TranscriptKind.Error : TranscriptKind.ToolResult, Text = result, ToolUseId = Str(part, "tool_use_id"),
                        Denied = DenialOf(result),
                    };
                    break;
            }
        }
    }

    /// <summary>
    /// The words of a cross-session message (a peer origin that is no subagent's hand-back), without the envelope or the frame
    /// round it: the origin's <c>body</c>, else the envelope's; null for anything else.
    /// </summary>
    private static string? Relayed(string text, JsonElement origin)
    {
        if (Str(origin, "kind") != "peer" || origin.TryGetProperty("handback", out _) || origin.TryGetProperty("senderTaskId", out _)
            || AgentMessage().IsMatch(text.Trim()))
        {
            return null;
        }
        return Str(origin, "body") ?? (Envelope().Match(text) is { Success: true } envelope ? envelope.Groups["body"].Value : null);
    }

    /// <summary>
    /// A relayed message as an entry: the person's say (sent as the controller) and the node's own (a card, a nudge, which
    /// <see cref="Reader"/> makes a note by its prefix) under no name, so the chat stamps the person's and counts it; another
    /// session's under its name, so it is neither counted nor stamped as the person's.
    /// </summary>
    private static IEnumerable<TranscriptEntry> RelayEntry(string body, JsonElement origin)
    {
        var text = Reminder().Replace(body, "").Trim();
        if (text.Length == 0)
        {
            yield break;
        }
        var name = Str(origin, "name");
        var from = name is null || string.Equals(name, ClaudeCliDelivery.ControllerName, StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(NodeVoice.Prefix, StringComparison.Ordinal) ? null : name;
        yield return new TranscriptEntry { Index = 0, Kind = TranscriptKind.User, Text = text, From = from };
    }

    // A user or assistant line's text: the assistant's words as they are, a prompt tidied.
    private static IEnumerable<TranscriptEntry> Said(string? type, bool apiError, string text, JsonElement origin)
    {
        if (apiError || type != "user")
        {
            if (text.Trim().Length > 0)
            {
                yield return new TranscriptEntry { Index = 0, Kind = apiError ? TranscriptKind.Error : TranscriptKind.Assistant, Text = (apiError ? text : Plain(text)).Trim() };
            }
            yield break;
        }
        foreach (var entry in Prompt(text, origin))
        {
            yield return entry;
        }
    }

    /// <summary>
    /// A prompt as a person reads it: the system reminders Claude Code adds taken out; a background task finishing, or a
    /// local command's output, as a note; a slash command as the command typed; a subagent's hand-back or a teammate's
    /// message as what it reported, under its name.
    /// </summary>
    internal static IEnumerable<TranscriptEntry> Prompt(string text, JsonElement origin)
    {
        text = Reminder().Replace(text, "").Trim();
        if (text.Length == 0)
        {
            yield break;
        }
        if (AgentMessage().Match(text) is { Success: true } peer)
        {
            var id = peer.Groups["from"].Value;
            yield return new TranscriptEntry
            {
                Index = 0, Kind = TranscriptKind.User, Text = Report(peer.Groups["body"].Value),
                From = Str(origin, "name") ?? id, FromAgent = Str(origin, "from") ?? id,
            };
            yield break;
        }
        var notifications = TaskNotification().Matches(text);
        if (notifications.Count > 0)
        {
            foreach (Match notification in notifications)
            {
                var body = notification.Groups["body"].Value;
                yield return new TranscriptEntry
                {
                    Index = 0, Kind = TranscriptKind.User, Note = true,
                    Text = Tag(body, "summary") ?? (Tag(body, "status") is { } status ? $"a background task {status}" : "a background task finished"),
                };
            }
            yield break;
        }
        if (SlashCommand(text) is { } command)
        {
            yield return new TranscriptEntry { Index = 0, Kind = TranscriptKind.User, Text = command };
            yield break;
        }
        if (text.StartsWith("<local-command-", StringComparison.Ordinal))
        {
            // The caveat that comes before a local command's output is Claude Code's, to the model; only the output is read.
            if ((Tag(text, "local-command-stdout") ?? Tag(text, "local-command-stderr")) is { Length: > 0 } output)
            {
                yield return new TranscriptEntry { Index = 0, Kind = TranscriptKind.User, Note = true, Text = output };
            }
            yield break;
        }
        yield return new TranscriptEntry { Index = 0, Kind = TranscriptKind.User, Text = text };
    }

    // A hand-back's report without the frame the harness puts round it: the line saying what it is, and the two spaces
    // every line of the report is indented by.
    private static string Report(string body)
    {
        body = body.Trim('\n', '\r');
        const string Follows = "The report follows:";
        if (body.StartsWith('[') && body.IndexOf(Follows, StringComparison.Ordinal) is var at and >= 0)
        {
            body = body[(at + Follows.Length)..].TrimStart('\r').TrimStart('\n');
            body = string.Join("\n", body.ReplaceLineEndings("\n").Split('\n').Select(l => l.StartsWith("  ", StringComparison.Ordinal) ? l[2..] : l.TrimStart()));
        }
        return body.Trim();
    }

    /// <summary>
    /// What refused a tool call, from Claude Code's own wording, or null when nothing did: the result of a refused call is
    /// its only record, so the reason has to be shown as plainly as Claude Code shows it in the terminal.
    /// </summary>
    internal static string? DenialOf(string result)
    {
        if (result.StartsWith("The user doesn't want to proceed with this tool use", StringComparison.Ordinal))
        {
            return "you said no";
        }
        if (!result.StartsWith("Permission ", StringComparison.Ordinal))
        {
            return null;
        }
        if (Classifier().Match(result) is { Success: true } reason)
        {
            return "auto mode: " + reason.Groups[1].Value.Trim();
        }
        if (result.StartsWith("Permission for this command was denied by a built-in Claude Code safety check", StringComparison.Ordinal))
        {
            return "a built-in safety check";
        }
        if (result.Contains("running in don't ask mode", StringComparison.Ordinal))
        {
            return "don't-ask mode";
        }
        return DenyRule().IsMatch(result) ? "permissions" : null;
    }

    // What a tool was asked, in a line: the field that says it best for the common tools, else the first string field;
    // and the field whole where the line had to fold it. An input with none of the command, path or pattern fields (an MCP tool's
    // arguments) keeps that line and puts every argument in Full, so the unfolded call shows all it was asked (PIL1856).
    internal static (string Line, string? Full) Asked(JsonElement input, string? tool = null)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return ("", null);
        }
        if (tool is not null && tool.StartsWith("mcp__", StringComparison.Ordinal))
        {
            // An MCP tool is decided by its name, not by which fields it has: every argument is kept in Full, and the line is the field that
            // says it best, an array command (pilot run takes one) worded as its items joined, else the first string argument.
            var best = ((string[])["command", "file_path", "notebook_path", "pattern", "path", "url", "query", "prompt", "skill"])
                .Select(field => Words(input, field)).FirstOrDefault(v => v is { Length: > 0 })
                ?? input.EnumerateObject().Select(p => Words(input, p.Name)).FirstOrDefault(v => v is { Length: > 0 });
            return (best?.ReplaceLineEndings(" ") ?? "", Arguments(input) is { Length: > 0 } every ? every : null);
        }
        // An AskUserQuestion's input holds no string field: its line is the question.
        if (FirstQuestion(input) is { } question)
        {
            return (question.Text.ReplaceLineEndings(" "), null);
        }
        var named = ((string[])["command", "file_path", "notebook_path", "pattern", "path", "url", "query", "description", "prompt", "skill"])
            .Select(field => Str(input, field)).FirstOrDefault(v => v is { Length: > 0 });
        var value = named ?? input.EnumerateObject().Select(p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null).FirstOrDefault(v => v is { Length: > 0 });
        if (named is null && Arguments(input) is { Length: > 0 } arguments)
        {
            return (value?.ReplaceLineEndings(" ") ?? "", arguments);
        }
        if (value is null)
        {
            return ("", null);
        }
        var line = value.ReplaceLineEndings(" ");
        return (line, line == value ? null : value);
    }

    // An argument as words: a string as it is, an array of strings as its items joined by a space; null for any other shape.
    private static string? Words(JsonElement input, string name)
    {
        if (!input.TryGetProperty(name, out var v))
        {
            return null;
        }
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Array => string.Join(' ', v.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString())),
            _ => null,
        };
    }

    // Every argument, one name: value per line; a string as it is, an array or object as compact JSON, a number or boolean as JSON writes it.
    private static string Arguments(JsonElement input) =>
        string.Join('\n', input.EnumerateObject().Select(p => $"{p.Name}: {(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText())}"));

    // The first question of an AskUserQuestion input (<c>questions[0]</c>): its text (else its header) and its options' labels; null when it holds none.
    private static (string Text, string[] Choices)? FirstQuestion(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("questions", out var questions) || questions.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        foreach (var q in questions.EnumerateArray())
        {
            if (q.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var choices = q.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array
                ? options.EnumerateArray().Select(o => o.ValueKind == JsonValueKind.String ? o.GetString() : Str(o, "label")).OfType<string>().Where(l => l.Length > 0).ToArray()
                : [];
            return (Str(q, "question") ?? Str(q, "header") ?? "a question", choices);
        }
        return null;
    }

    private static string PromptText(JsonElement attachment)
    {
        if (!attachment.TryGetProperty("prompt", out var prompt))
        {
            return "";
        }
        return prompt.ValueKind switch
        {
            JsonValueKind.String => prompt.GetString() ?? "",
            JsonValueKind.Array => string.Join("\n", prompt.EnumerateArray().Select(p => Str(p, "text")).OfType<string>()),
            _ => "",
        };
    }

    internal static string ResultText(JsonElement result)
    {
        if (!result.TryGetProperty("content", out var content))
        {
            return "";
        }
        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? "";
        }
        return content.ValueKind == JsonValueKind.Array
            ? string.Join("\n", content.EnumerateArray().Select(c => Str(c, "text")).OfType<string>())
            : "";
    }

    // A slash command as it was typed or sent (/compact keep the leg), from the tags Claude Code records it in
    // (<command-name>/compact</command-name> <command-message>compact</command-message> <command-args>keep the leg</command-args>),
    // or null for a line that is not one.
    private static string? SlashCommand(string text) =>
        text.StartsWith("<command-", StringComparison.Ordinal) && Tag(text, "command-name") is { } command
            ? $"{command} {Tag(text, "command-args")}".Trim()
            : null;

    // The text inside the first <name>…</name>, trimmed, or null without one.
    private static string? Tag(string text, string name)
    {
        var open = $"<{name}>";
        var start = text.IndexOf(open, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }
        start += open.Length;
        var end = text.IndexOf($"</{name}>", start, StringComparison.Ordinal);
        return (end < 0 ? text[start..] : text[start..end]).Trim();
    }

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>
    /// The question a watchtower reply asks, as a block the node parses: <c>&lt;ask&gt;</c>, the question, one <c>- choice</c> line
    /// per choice, <c>&lt;/ask&gt;</c>. The watchtower is a background session whose <c>AskUserQuestion</c> would block with
    /// nobody to answer it, so it asks in its reply and ends its turn; the answer is a say that resumes it.
    /// </summary>
    internal static (string Question, string[] Choices)? Asked(string text)
    {
        if (AskBlock().Match(text) is not { Success: true } block)
        {
            return null;
        }
        var (question, choices) = AskChoices.Split(block.Groups["body"].Value);
        return question.Length == 0 ? null : (question, choices);
    }

    // A reply as a person reads it: its ask block is the question, and the choices are the buttons under it.
    private static string Plain(string text) => AskBlock().Replace(text, m => Asked(m.Value) is { } ask ? ask.Question : "");

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();

    [GeneratedRegex(@"<ask>(?<body>.*?)</ask>", RegexOptions.Singleline)]
    private static partial Regex AskBlock();

    [GeneratedRegex(@"<system-reminder>.*?(</system-reminder>|$)", RegexOptions.Singleline)]
    private static partial Regex Reminder();

    [GeneratedRegex(@"^<agent-message from=""(?<from>[^""]*)"">(?<body>.*?)(</agent-message>\s*)?$", RegexOptions.Singleline)]
    private static partial Regex AgentMessage();

    [GeneratedRegex(@"<task-notification>(?<body>.*?)(</task-notification>|$)", RegexOptions.Singleline)]
    private static partial Regex TaskNotification();

    [GeneratedRegex(@"<cross-session-message\b[^>]*>(?<body>.*?)(</cross-session-message>|$)", RegexOptions.Singleline)]
    private static partial Regex Envelope();

    [GeneratedRegex(@"^Permission for this action was denied by the Claude Code auto mode classifier\. Reason: (\[[^\]]+\]|[^.\n]{1,120})")]
    private static partial Regex Classifier();

    [GeneratedRegex(@"^Permission to use \S+ (?:with [\s\S]*?)?has been denied")]
    private static partial Regex DenyRule();
}