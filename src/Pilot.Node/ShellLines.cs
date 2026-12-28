using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Pilot.Node;

/// <summary>A shell line that a session's guard hook posted, with when the node heard it.</summary>
public sealed record HeardLine(string Text, DateTimeOffset At);

/// <summary>The lines a session's guard hook posted that are still held, oldest first.</summary>
/// <param name="AllSince">From when on every line of that session is among them: the node's start, the last line that was not kept, or the last post that was cut off.</param>
public sealed record HeardLines(ImmutableList<HeardLine> Lines, DateTimeOffset AllSince);

/// <summary>
/// The shell lines that sessions were let run, as their PreToolUse guard hook posted them (<see cref="HookHttp.GuardAsync"/>), by the session's Claude Code id. Where a shell that Claude Code started beforehand hides
/// what a session wrote, <see cref="CallerChain"/> reads it here. A line can hold a secret, so this is memory only: nothing of it is stored or logged, and it goes with its session.
/// </summary>
/// <remarks>Bounded per session in lines and characters, and in the number of sessions, as not every session that posts is one that the node sees end. A read takes no lock.</remarks>
public sealed class ShellLines(TimeProvider time)
{
    internal const int MaxLines = 100;
    internal const int MaxCharacters = 128 * 1024;
    internal const int MaxSessions = 128;

    private readonly ConcurrentDictionary<string, HeardLines> _sessions = new(StringComparer.Ordinal);
    private readonly Lock _writes = new();

    // What a session that has no entry is not known to have been heard in full since: the start, or the last time that any session's lines were given up.
    private DateTimeOffset _allSince = time.GetUtcNow();

    /// <summary>Keeps the shell line of a PreToolUse input that the guards let through.</summary>
    public void Note(string hookJson)
    {
        if (MergeGuard.ShellCall(hookJson) is var (command, _, _) && SessionOf(hookJson) is { } session)
        {
            Add(session, command);
        }
    }

    /// <summary>A line of this session ran, or may have, and was not heard: what is held of it is not all there was up to now.</summary>
    public void Missed(string hookJson)
    {
        if (MergeGuard.ShellCall(hookJson) is not null && SessionOf(hookJson) is { } session)
        {
            lock (_writes)
            {
                // Whether or not anything was held of it: what is held from now on is not all.
                _sessions.TryRemove(session, out _);
                _allSince = time.GetUtcNow();
            }
        }
    }

    /// <summary>A post was cut off before its body was read, so whose line ran unheard is not known: no session's held lines are all there was up to now. They are kept, as one that has a command's words still says it is the session's.</summary>
    public void MissedUnread()
    {
        lock (_writes)
        {
            _allSince = time.GetUtcNow();
            foreach (var (session, heard) in _sessions)
            {
                _sessions[session] = heard with { AllSince = _allSince };
            }
        }
    }

    public void Add(string session, string line)
    {
        lock (_writes)
        {
            var (lines, allSince) = Of(session);
            lines = lines.Add(new HeardLine(line, time.GetUtcNow()));
            var characters = lines.Sum(l => (long)l.Text.Length);
            while (lines.Count > MaxLines || characters > MaxCharacters)
            {
                // A line from before the last cut-off post does not move the floor back.
                (characters, allSince) = (characters - lines[0].Text.Length, lines[0].At > allSince ? lines[0].At : allSince);
                lines = lines.RemoveAt(0);
            }
            if (!_sessions.ContainsKey(session) && _sessions.Count >= MaxSessions)
            {
                Remove(_sessions.MinBy(s => s.Value.Lines is [.., var last] ? last.At : s.Value.AllSince).Key);
            }
            _sessions[session] = new HeardLines(lines, allSince);
        }
    }

    /// <summary>Gives up what is held of a session: it has ended, or is forgotten.</summary>
    public void Drop(string session)
    {
        lock (_writes)
        {
            Remove(session);
        }
    }

    /// <summary>What is held of a session; where nothing is, no lines, and since when that says anything.</summary>
    public HeardLines Of(string session) => _sessions.TryGetValue(session, out var heard) ? heard : new HeardLines([], _allSince);

    // A session listed live again after a blip posts under the same id: what it has from then on is not all it posted.
    private void Remove(string session)
    {
        if (_sessions.TryRemove(session, out _))
        {
            _allSince = time.GetUtcNow();
        }
    }

    private static string? SessionOf(string hookJson) => MergeGuard.Text((JsonNode.Parse(hookJson) as JsonObject)?["session_id"]) is { Length: > 0 } id ? id : null;
}
