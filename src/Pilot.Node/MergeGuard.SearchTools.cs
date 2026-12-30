using System.Text.Json.Nodes;

namespace Pilot.Node;

// The search rule (#2256) for Claude Code's own tools: Grep and Glob always go into every folder below their start, and Read opens one file.
public static partial class MergeGuard
{
    // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS: opening the file's data downloads it. Not the offline bit, which some of these files lack.
    private const FileAttributes OnlineOnly = (FileAttributes)0x400000;

    // Why a Grep, Glob or Read is refused; null for any other tool's call, and on an error of the rule's own. None of these reasons speaks of a command line.
    private static string? SearchToolReason(string hookJson, SearchPlaces places)
    {
        if (JsonNode.Parse(hookJson) is not JsonObject root || root["tool_input"] is not JsonObject input || Text(root["tool_name"]) is not (Grep or Glob or Read))
        {
            return null;
        }
        try
        {
            var folder = Text(root["cwd"]) is { Length: > 0 } cwd ? cwd : Environment.CurrentDirectory;
            var path = Text(input["path"]) is { Length: > 0 } given ? given : null;
            return Text(root["tool_name"]) switch
            {
                Grep => GrepToolReason(places.Resolve(folder, path ?? "."), places),
                Glob => Text(input["pattern"]) is { Length: > 0 } pattern ? GlobToolReason(folder, path, pattern, places) : null,
                _ => Text(input["file_path"]) is { Length: > 0 } file ? ReadToolReason(places.Resolve(folder, file), places) : null,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? GrepToolReason(string start, SearchPlaces places)
    {
        const string listFirst = "List the names with Glob (give the closest subfolder as `path` and name the extension), then Read only the files you mean, one by one. ";
        var under = places.UnderOneDrive(start);
        if (places.Wide(start) is { } kind)
        {
            return ToolWideReason(Grep, start, kind, under ? listFirst : "Give the closest subfolder that can hold the thing as `path`, and name the extension as `glob`. ");
        }
        return under ? $"`Grep` reads files under OneDrive (`{start}`), and reading any part of a file that is online only downloads it. {listFirst}{AskFirst}".TrimEnd() : null;
    }

    private static string? GlobToolReason(string folder, string? path, string pattern, SearchPlaces places)
    {
        const string closer = "Give the closest subfolder that can hold the thing as `path`, and name the extension in the pattern (`*.cr3`, `*.{cr3,jpg}`). ";
        // An absolute pattern starts at its own folders, those before the first wildcard, whatever the path says.
        if (pattern is ['/' or '\\', ..] || pattern is [_, ':', '/' or '\\', ..])
        {
            var wild = pattern.IndexOfAny(['*', '?', '[', '{']);
            path = pattern[..(pattern.LastIndexOfAny(['/', '\\'], wild < 0 ? pattern.Length - 1 : wild) + 1)];
        }
        var start = places.Resolve(folder, path ?? ".");
        if (places.Wide(start) is { } kind)
        {
            return ToolWideReason(Glob, start, kind, closer);
        }
        return places.UnderOneDrive(start) && !NamesExtension(pattern)
            ? $"`Glob` lists everything under a OneDrive folder (`{start}`) without naming a file extension. {closer}{AskFirst}".TrimEnd()
            : null;
    }

    private static string ToolWideReason(string tool, string start, string kind, string way) =>
        $"`{tool}` starts at {kind} (`{start}`): a search that wide takes very long, and under OneDrive it downloads files that are online only. {way}{AskFirst}".TrimEnd();

    // A network path is not asked about: another machine's share would hold the answer up.
    private static string? ReadToolReason(string file, SearchPlaces places) =>
        !file.StartsWith(@"\\", StringComparison.Ordinal) && places.Attributes(file) is { } attributes && attributes.HasFlag(OnlineOnly)
            ? $"`{file}` is online only: it is not kept on this device, and reading it would download it. Ask the person: they can have it kept on the device (Always keep on this device), after which the same Read goes through."
            : null;
}
