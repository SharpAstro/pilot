namespace Pilot.Contracts;

/// <summary>A node's rolling logs as it reads them from its own data folder (<c>GET /api/v1/logs</c>, #2023). They are in this answer only, never in the snapshot.</summary>
public sealed record NodeLogs
{
    /// <summary>The logs a node has, by name, in the order they are printed.</summary>
    public static readonly IReadOnlyList<string> Names = ["gui", "node"];

    /// <summary>How many lines are read when none are asked for.</summary>
    public const int DefaultTail = 50;

    /// <summary>The name of the machine whose logs these are.</summary>
    public required string Machine { get; init; }

    public required LogTail[] Logs { get; init; }
}

/// <summary>The end of one log: its current file, and from its rolled one what the current one is short of.</summary>
public sealed record LogTail
{
    public required string Name { get; init; }

    /// <summary>The current file, on the machine that was read.</summary>
    public required string Path { get; init; }

    public required bool Exists { get; init; }

    public required string[] Lines { get; init; }

    /// <summary>The logs named <paramref name="names"/> in <paramref name="folder"/>: what a node answers with, and what this machine's <c>pilot logs</c> prints.</summary>
    public static async Task<LogTail[]> ReadAsync(IReadOnlyList<string> names, int tail, string folder, CancellationToken cancellationToken)
    {
        var logs = new LogTail[names.Count];
        for (var i = 0; i < names.Count; i++)
        {
            var log = new RollingLog(names[i], folder: folder);
            var lines = await log.ReadTailAsync(tail, cancellationToken).ConfigureAwait(false);
            logs[i] = new LogTail { Name = names[i], Path = log.Path, Exists = lines is not null, Lines = lines is null ? [] : [.. lines] };
        }
        return logs;
    }
}
