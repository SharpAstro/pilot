namespace Pilot.Node.Sessions;

/// <summary>
/// What a permission prompt asks, said in plain words: the one place that turns a tool call (its name and the line the transcript or
/// the PermissionRequest hook kept of its input) into <c>run: git push origin main (Bash)</c>, so the 'waits on you' card of a leg's
/// worker and of any other session say the same thing. The tool stays in brackets so the owner can match it to the prompt.
/// </summary>
public static class PermissionAsks
{
    /// <summary>The longest part of a command, file or url the phrase quotes; the tool in brackets always follows whole.</summary>
    public const int QuoteLength = 100;

    /// <summary>
    /// The phrase for a call, to follow "wants to": <c>run: dotnet test (Bash)</c>. <paramref name="plane"/> is the folder of the leg
    /// the worker flies, so an EnterWorktree into it reads as its own plane.
    /// </summary>
    public static string Describe(string tool, string? summary, string? plane = null) => Describe(tool, summary, plane, Quote);

    private static string Describe(string tool, string? summary, string? plane, Func<string, string> quote)
    {
        var what = summary is { Length: > 0 } s ? s.Trim() : null;
        var tag = $" ({tool})";
        switch (tool)
        {
            case "EnterWorktree":
                return what is null
                    ? "switch its folder to a new worktree" + tag
                    : $"switch its folder to {(SamePlace(what, plane) ? "its own plane" : quote(what))}{tag}";
            case "Bash" or "PowerShell" when what is not null:
                return $"run: {quote(what)}{tag}";
            case "Edit" or "Write" or "MultiEdit" or "NotebookEdit" when what is not null:
                return $"edit {quote(what)}{tag}";
            case "Read" or "Glob" or "Grep" when what is not null:
                return $"read {quote(what)}{tag}";
            case "WebFetch" when what is not null:
                return $"fetch {quote(what)}{tag}";
            case "WebSearch" when what is not null:
                return $"search the web for {quote(what)}{tag}";
            default:
                return what is null ? $"use {tool}" : $"use {tool}: {quote(what)}";
        }
    }

    /// <summary>
    /// An always-allow rule in plain words: <c>run commands starting git push (Bash)</c>, <c>fetch anything on example.com (WebFetch)</c>.
    /// <paramref name="match"/> is an <see cref="AllowRule"/> match kind. Always whole, never cut to <see cref="QuoteLength"/>: these words are how the
    /// person sees what they keep and tells two rules apart when they revoke one.
    /// </summary>
    public static string RuleWords(string tool, string match, string value, bool unsandboxed = false)
    {
        var words = match switch
        {
            AllowRule.Prefix => $"run commands starting {value} ({tool})",
            AllowRule.Host => $"fetch anything on {value} ({tool})",
            AllowRule.ToolWhole => $"use {tool}, given nothing",
            AllowRule.Input => $"use {tool}, given exactly {value}",
            _ => Describe(tool, value, null, static whole => whole),
        };
        return unsandboxed ? words + ", outside the sandbox" : words;
    }

    /// <summary>
    /// The phrase for <see cref="Pilot.Contracts.SessionRow.Asking"/> (<c>Bash: git push origin main</c>, or just the tool's name);
    /// null for a missing one, and for a question (AskUserQuestion), which is no call and keeps its own words.
    /// </summary>
    public static string? FromAsking(string? asking, string? plane = null)
    {
        if (Split(asking) is not var (tool, summary))
        {
            return null;
        }
        return tool == "AskUserQuestion" ? null : Describe(tool, summary, plane);
    }

    /// <summary>The tool and the line of its input that <see cref="Pilot.Contracts.SessionRow.Asking"/> holds, or null for none.</summary>
    public static (string Tool, string? Summary)? Split(string? asking)
    {
        if (asking is not { Length: > 0 })
        {
            return null;
        }
        var split = asking.IndexOf(": ", StringComparison.Ordinal);
        return (split > 0 ? asking[..split] : asking, split > 0 ? asking[(split + 2)..] : null);
    }

    /// <summary>The one line a hook or a pending call keeps of a call, as <see cref="Pilot.Contracts.SessionRow.Asking"/> says it.</summary>
    public static string? Asking(string? tool, string? summary) =>
        tool is not { Length: > 0 } or "AskUserQuestion" ? null : summary is { Length: > 0 } ? $"{tool}: {summary}" : tool;

    private static string Quote(string text) => text.Length <= QuoteLength ? text : text[..(QuoteLength - 3)].TrimEnd() + "...";

    private static bool SamePlace(string path, string? plane)
    {
        if (plane is not { Length: > 0 })
        {
            return false;
        }
        static string Normal(string p) => p.Trim().Replace('\\', '/').TrimEnd('/');
        return string.Equals(Normal(path), Normal(plane), StringComparison.OrdinalIgnoreCase);
    }
}
