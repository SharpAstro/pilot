namespace Pilot.Contracts;

/// <summary>
/// One plain-words phrasing of a tool call (PIL1856), built from what a transcript keeps of it: the tool's name, the line of its input
/// (<see cref="TranscriptEntry.Text"/>: the command, path, pattern, address) and Claude Code's own description of it. The node's
/// <c>Doing</c> line and the chat's tool line both read it, so a call is worded once.
/// </summary>
public static class ToolCallWords
{
    private const string PilotTool = "mcp__pilot__";
    private const string McpPrefix = "mcp__";

    /// <summary>The longest a command is worded in <see cref="Doing"/> before it ends in an ellipsis.</summary>
    public const int DoingCommandMax = 60;

    /// <summary>
    /// A short name that fits the chat's tool column whole: the tool's own name, and for an MCP tool its server (<c>pilot</c>, never
    /// <c>mcp__pilot__flight_create</c> cut to <c>mcp__pil...</c>).
    /// </summary>
    public static string Name(string tool)
    {
        if (tool.StartsWith(McpPrefix, StringComparison.Ordinal))
        {
            var rest = tool[McpPrefix.Length..];
            var cut = rest.IndexOf("__", StringComparison.Ordinal);
            return cut > 0 ? rest[..cut] : rest;
        }
        return tool.Length == 0 ? "tool" : tool;
    }

    /// <summary>
    /// What the call runs, in plain words: Claude Code's description where there is one, else, for a pilot tool, the pilot command and its
    /// line (<c>flight create 1856</c>), for another MCP tool its name and line, for a shell tool the command, for a file tool the file's
    /// name, for a search its pattern or address, and for anything else the line, or the tool's name when there is none.
    /// </summary>
    /// <param name="tool">The tool's name as Claude Code gives it (<c>Bash</c>, <c>mcp__pilot__flight_create</c>).</param>
    /// <param name="line">The line the transcript keeps of the call's input; may be empty.</param>
    /// <param name="description">Claude Code's own description of the call (the input's <c>description</c>); may be null.</param>
    public static string Does(string tool, string? line, string? description)
    {
        // An MCP tool's own `description` argument is its data (a ticket's body), not Claude Code's account of the call.
        if (!tool.StartsWith(McpPrefix, StringComparison.Ordinal) && Clean(description) is { Length: > 0 } described)
        {
            return described;
        }
        var text = FirstLine(line);
        if (tool.StartsWith(McpPrefix, StringComparison.Ordinal))
        {
            var command = ToolPath(tool).Replace('_', ' ');
            return text.Length == 0 ? command : $"{command} {text}";
        }
        switch (tool)
        {
            case "Read" or "Edit" or "Write" or "MultiEdit" or "NotebookEdit":
                return FileName(text) is { Length: > 0 } file ? file : "a file";
            case "Task" or "Agent":
                return text.Length > 0 ? text : "a helper";
            default:
                return text.Length > 0 ? text : tool;
        }
    }

    /// <summary>
    /// The one line of what a tool is doing now: <c>running pilot status</c>, <c>reading Program.cs</c>, <c>editing b.md</c>,
    /// <c>searching the repo</c>, <c>searching the web</c>, <c>asking a helper</c>, <c>using Whatever</c>. Claude Code's description, where
    /// there is one, is the line as it is. A command is cut to <see cref="DoingCommandMax"/> characters of its first line.
    /// </summary>
    public static string Doing(string tool, string? line, string? description)
    {
        if (!tool.StartsWith(McpPrefix, StringComparison.Ordinal) && Clean(description) is { Length: > 0 } described)
        {
            return described;
        }
        if (tool.StartsWith(PilotTool, StringComparison.Ordinal))
        {
            return "running pilot " + tool[PilotTool.Length..].Replace('_', ' ').Replace('-', ' ');
        }
        if (tool.StartsWith(McpPrefix, StringComparison.Ordinal))
        {
            return "using " + tool[McpPrefix.Length..].Replace("__", " ").Replace('_', ' ');
        }
        switch (tool)
        {
            case "Bash" or "PowerShell":
                var first = FirstLine(line);
                var words = first.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length > 0 && Path.GetFileNameWithoutExtension(words[0].Trim('"')).Equals("pilot", StringComparison.OrdinalIgnoreCase))
                {
                    return "running pilot " + string.Join(' ', words.Skip(1).Take(1));
                }
                return first.Length == 0 ? "running a command" : $"running {(first.Length > DoingCommandMax ? first[..DoingCommandMax] + "…" : first)}";
            case "Read":
                return "reading " + (FileName(FirstLine(line)) is { Length: > 0 } read ? read : "a file");
            case "Edit" or "Write" or "MultiEdit" or "NotebookEdit":
                return "editing " + (FileName(FirstLine(line)) is { Length: > 0 } edited ? edited : "a file");
            case "Grep" or "Glob":
                return "searching the repo";
            case "WebFetch" or "WebSearch":
                return "searching the web";
            case "Task" or "Agent":
                return "asking a helper";
            default:
                return "using " + tool;
        }
    }

    // The tool's own command path after its server: flight_create for mcp__pilot__flight_create (the rest of the name after the server).
    private static string ToolPath(string tool)
    {
        var rest = tool[McpPrefix.Length..];
        var cut = rest.IndexOf("__", StringComparison.Ordinal);
        return cut >= 0 ? rest[(cut + 2)..] : rest;
    }

    private static string Clean(string? text) => text is null ? "" : text.ReplaceLineEndings(" ").Trim();

    private static string FirstLine(string? text) => text is null ? "" : text.Trim().Split('\n', 2)[0].Trim();

    private static string FileName(string path) => path.Length == 0 ? "" : Path.GetFileName(path.Replace('\\', '/'));
}
