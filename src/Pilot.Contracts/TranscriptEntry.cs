using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>
/// One thing a session's transcript says, as the transcript page shows it: a prompt, the assistant's words, a tool call
/// in a line, what the tool gave back (its first lines), or an error.
/// </summary>
public sealed record TranscriptEntry
{
    /// <summary>Its place in the transcript, from 0: a client asks for what comes after the last one it has.</summary>
    public required int Index { get; init; }

    /// <summary>
    /// What names this entry whatever its <see cref="Index"/> becomes: stable across reads and across a chat feed's generations
    /// (the session, the transcript line's uuid and the block's place in that line; a divider's names its generation's session),
    /// so a client keys its list on it. Null from an older node. Optional, so it does not raise <see cref="NodeWire.Version"/>.
    /// </summary>
    public string? Id { get; init; }

    public DateTimeOffset? At { get; init; }

    public required TranscriptKind Kind { get; init; }

    /// <summary>What it says, clipped to <see cref="TranscriptPage.TextLimit"/>.</summary>
    public required string Text { get; init; }

    /// <summary>The tool, for a call or its result (<c>Bash</c>, <c>Edit</c>).</summary>
    public string? Tool { get; init; }

    /// <summary>The call's id, on a tool call and on what it gave back: a client shows the two as one.</summary>
    public string? ToolUseId { get; init; }

    /// <summary>The call's whole input where <see cref="Text"/> is its line: a command over several lines.</summary>
    public string? Full { get; init; }

    /// <summary>
    /// What the call says it does, in Claude Code's own words (the <c>description</c> input of Bash, PowerShell and any tool
    /// that has one), on a tool call; null without one. <see cref="Text"/> and <see cref="Full"/> stay the command, so a
    /// client or a node that does not know this still reads the call.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// A prompt Claude Code or the node wrote rather than a person: a background task finishing, a command's output, a card
    /// the node said to the watchtower, a nudge, a compaction. Shown dim, as a note.
    /// </summary>
    public bool Note { get; init; }

    /// <summary>Who reported, on a prompt that is a subagent's hand-back or a teammate's message: its name.</summary>
    public string? From { get; init; }

    /// <summary>The reporting agent's id, beside <see cref="From"/>.</summary>
    public string? FromAgent { get; init; }

    /// <summary>
    /// Why a call was refused, on a refused call's result: <c>auto mode: &lt;its reason&gt;</c>, <c>a built-in safety
    /// check</c>, <c>don't-ask mode</c>, <c>permissions</c> or <c>you said no</c>.
    /// </summary>
    public string? Denied { get; init; }

    /// <summary>
    /// The id of the send (<c>CommandRequest.RequestId</c>) this prompt is, on a user prompt the node delivered to the watchtower
    /// from a chat send; null for any other and from an older node. A client shows an entry and its own pending echo with the
    /// same id as one row. Optional, so it does not raise <see cref="NodeWire.Version"/>.
    /// </summary>
    public string? SendId { get; init; }

    /// <summary>
    /// The id of the standing job (<c>sj1</c>, #1858) whose run this entry belongs to: set on the run's message (a note) and on each entry
    /// of the turn that answers it, up to the next prompt that is not a tool result. Null for any other and from an older node. Optional,
    /// so it does not raise <see cref="NodeWire.Version"/>.
    /// </summary>
    public string? Job { get; init; }

    /// <summary>
    /// True on the reply of a standing run that said only the quiet marker (nothing needed the person): its <see cref="Text"/> is empty, so a
    /// client folds the run instead of showing words. Null otherwise, and from an older node. Optional, as <see cref="Job"/> is.
    /// </summary>
    public bool? Quiet { get; init; }
}

/// <summary>
/// How the node's own words to a session are told from a person's in its transcript: the node says them with
/// <see cref="Prefix"/> in front, and a reader of the transcript takes such a prompt as a <see cref="TranscriptEntry.Note"/>
/// (the prefix cut off), so a client shows a card the node said, a nudge or a wake-up dim, apart from what the person said.
/// The watchtower's brief tells it the same.
/// </summary>
public static class NodeVoice
{
    /// <summary>What a message from the node begins with.</summary>
    public const string Prefix = "[node] ";
}

/// <summary>
/// How what a session says to another one, or a program that nobody was seen to start, is told from what the person says, whichever way it gets there: the node says it with its sender in front
/// (<c>[session de1-tia1-parser] </c>, <c>[program cli] </c>). A reader of the transcript shows such a prompt under that name (<see cref="TranscriptEntry.From"/>), and nothing that begins so is the person's word.
/// The briefs tell the sessions the same.
/// </summary>
public static class SessionVoice
{
    private const string Session = "[session ";
    private const string Program = "[program ";
    private const string Remote = "[remotely from ";

    /// <summary>The longest name that is said; a session's name is what somebody wrote.</summary>
    private const int NameLimit = 100;

    /// <summary>What stands in front of the words of <paramref name="who"/>: a session's, or a program's where no session was <paramref name="seen"/> to send them. No name ends it early.</summary>
    public static string Mark(string who, bool seen = true)
    {
        return $"{(seen ? Session : Program)}{Safe(who)}] ";
    }

    /// <summary>What stands in front of words that came over a remote connection (#774) from <paramref name="device"/>: the person's most likely, but the device may be in other hands, so they are not taken for theirs.</summary>
    public static string MarkRemote(string device) => $"{Remote}{Safe(device)}] ";

    private static string Safe(string who)
    {
        var name = string.Concat(who.Trim().Select(c => c is '[' or ']' || char.IsControl(c) ? '-' : c));
        return name.Length == 0 ? "unnamed" : name.Length > NameLimit ? name[..NameLimit] : name;
    }

    /// <summary>Whether <paramref name="text"/> begins with such a mark: whose it is (<c>de1-tia1-parser</c>, <c>program cli</c>, <c>remotely from LE1</c>), and the words after it.</summary>
    public static bool TryRead(string text, out string from, out string words)
    {
        (from, words) = ("", text);
        var session = text.StartsWith(Session, StringComparison.Ordinal);
        if (!Is(text) || text.IndexOf("] ", StringComparison.Ordinal) is not (> 0 and var end))
        {
            return false;
        }
        (from, words) = (text[(session ? Session.Length : 1)..end], text[(end + 2)..]);
        return true;
    }

    /// <summary>Whether <paramref name="text"/> begins with such a mark, however it goes on: then it is not the person's word.</summary>
    public static bool Is(string text) =>
        text.StartsWith(Session, StringComparison.Ordinal) || text.StartsWith(Program, StringComparison.Ordinal) || text.StartsWith(Remote, StringComparison.Ordinal);
}

/// <summary>What a transcript entry is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TranscriptKind>))]
public enum TranscriptKind
{
    /// <summary>A prompt: someone's, or a say the node delivered.</summary>
    [JsonStringEnumMemberName("user")]
    User,

    [JsonStringEnumMemberName("assistant")]
    Assistant,

    [JsonStringEnumMemberName("thinking")]
    Thinking,

    /// <summary>A tool call, in a line: the tool and what it was asked (a command, a file, a pattern).</summary>
    [JsonStringEnumMemberName("toolUse")]
    ToolUse,

    /// <summary>What a tool gave back.</summary>
    [JsonStringEnumMemberName("toolResult")]
    ToolResult,

    /// <summary>A tool that failed, or the API stopping the session.</summary>
    [JsonStringEnumMemberName("error")]
    Error,

    /// <summary>Where a fresh session began in the watchtower's chat (<see cref="ChatPage"/>); its text says so, and when.</summary>
    [JsonStringEnumMemberName("divider")]
    Divider,
}

/// <summary>A run of a session's transcript: the entries after the one asked for (or its last ones), and how many it has.</summary>
public sealed record TranscriptPage
{
    /// <summary>How much of an entry's text is sent: a tool's output can be megabytes.</summary>
    public const int TextLimit = 4000;

    public required TranscriptEntry[] Entries { get; init; }

    /// <summary>How many entries the transcript has in all.</summary>
    public required int Total { get; init; }

    /// <summary>
    /// Messages handed to the session that it has not read yet, oldest first: Claude Code queues what is typed or said
    /// while a turn runs, and the session reads it at its next step. Null with none.
    /// </summary>
    public string[]? Queued { get; init; }
}
