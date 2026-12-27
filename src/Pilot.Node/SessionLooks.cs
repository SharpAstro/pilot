using System.Collections.Concurrent;

namespace Pilot.Node;

/// <summary>
/// Has the node look which sessions run, for a process that is no session's that it knows. One that has just started, or was resumed, is not listed by its process yet, and what it sends then would count as nobody's.
/// A look starts a program and may take seconds, so a process that was looked for in vain is not looked for again at once, and calls that come at the same time share a look.
/// </summary>
/// <param name="look">One listing of the sessions.</param>
/// <param name="logger">Told of a look that failed: then the process stays unknown.</param>
/// <param name="time">The clock; tests hand their own.</param>
public sealed class SessionLooks(Func<CancellationToken, Task> look, ILogger<SessionLooks>? logger = null, TimeProvider? time = null)
{
    /// <summary>How long a look holds for the process it was made for.</summary>
    internal static readonly TimeSpan Holds = TimeSpan.FromSeconds(10);

    // A listing has a limit of its own; whoever asks does not wait longer than this for one that queues behind others.
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<int, Looked> _looks = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private sealed record Looked(DateTimeOffset At, Lazy<Task> Look);

    /// <summary>Returns once the sessions were listed for <paramref name="pid"/>, at once where that was done within the last seconds.</summary>
    public async Task ForAsync(int pid, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        foreach (var old in _looks.Where(l => now - l.Value.At >= Holds))
        {
            _looks.TryRemove(old);
        }
        var looked = _looks.GetOrAdd(pid, _ => new Looked(now, new Lazy<Task>(() => look(CancellationToken.None))));
        try
        {
            await looked.Look.Value.WaitAsync(Longest, _time, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            logger?.LogWarning("process {Pid} is no session's that is known here, and the look for it failed: {Message}", pid, ex.Message);
        }
    }
}
