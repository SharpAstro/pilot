using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DIR.Lib.Html;

namespace Pilot.Contracts;

/// <summary>
/// One screen frame of a cell (PIL1171): a fenced block <c>screen id=&lt;screen id&gt; size=&lt;size&gt;</c> whose body may hold a caption. <see cref="Size"/> is
/// null when the block names none, else a <see cref="DesignTargets"/> built-in name or a terminal size <c>&lt;cols&gt;x&lt;rows&gt;</c>, kept as written.
/// </summary>
public sealed record DesignFrame(string Id, string? Size = null, string? Caption = null);

/// <summary>One cell of a design document: <c>## heading</c>, its objective, its frames and its notes (any other prose of the cell).</summary>
public sealed record DesignCell(string Heading, string? Objective, IReadOnlyList<DesignFrame> Frames, string Notes = "");

/// <summary>A design's document, DESIGN.md (PIL1171): a title, the design's objective and notes, then one cell per screen.</summary>
public sealed record DesignDocument(string Title, string? Objective, IReadOnlyList<DesignCell> Cells, string Notes = "")
{
    private const string ObjectiveLead = "**Objective:**";
    private const string NotesLead = "**Notes:**";
    private const string Fence = "```";
    private const string ScreenFence = "```screen";

    /// <summary>The file a design's version holds the document in.</summary>
    public const string FileName = "DESIGN.md";

    /// <summary>The text a cell with no objective is refused with.</summary>
    public const string NoObjectiveMessage = "This screen has no objective. Say in one or two lines what it shows.";

    private sealed class Scope(string heading)
    {
        public readonly string Heading = heading;
        public string? Objective;
        public readonly List<DesignFrame> Frames = [];
        public readonly List<string> Prose = [];
    }

    /// <summary>Reads <paramref name="text"/>. Never throws: prose it does not know is kept as notes, so <see cref="Format"/> of the result reads back as the same document.</summary>
    public static DesignDocument Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        string? title = null;
        var head = new Scope("");
        var scopes = new List<Scope>();
        Scope? current = null;
        var inOther = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var target = current ?? head;
            if (inOther)
            {
                target.Prose.Add(line);
                inOther = !line.StartsWith(Fence, StringComparison.Ordinal);
                continue;
            }
            if (line.StartsWith(ScreenFence, StringComparison.Ordinal) && (line.Length == ScreenFence.Length || line[ScreenFence.Length] == ' ') && current is not null)
            {
                var body = new List<string>();
                var j = i + 1;
                while (j < lines.Length && !lines[j].StartsWith(Fence, StringComparison.Ordinal))
                {
                    body.Add(lines[j++]);
                }
                current.Frames.Add(ParseFrame(line[ScreenFence.Length..], body));
                i = j;
                continue;
            }
            if (line.StartsWith(Fence, StringComparison.Ordinal))
            {
                target.Prose.Add(line);
                inOther = true;
                continue;
            }
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                current = new Scope(line[3..].Trim());
                scopes.Add(current);
                continue;
            }
            if (title is null && current is null && line.StartsWith("# ", StringComparison.Ordinal))
            {
                title = line[2..].Trim();
                continue;
            }
            if (target.Objective is null && line.StartsWith(ObjectiveLead, StringComparison.Ordinal))
            {
                var paragraph = new List<string> { line[ObjectiveLead.Length..].Trim() };
                while (i + 1 < lines.Length && lines[i + 1].Length > 0 && !lines[i + 1].StartsWith(Fence, StringComparison.Ordinal) && !lines[i + 1].StartsWith('#'))
                {
                    paragraph.Add(lines[++i].Trim());
                }
                target.Objective = string.Join('\n', paragraph).Trim();
                continue;
            }
            target.Prose.Add(line);
        }
        return new DesignDocument(
            title ?? "",
            head.Objective,
            [.. scopes.Select(s => new DesignCell(s.Heading, s.Objective, [.. s.Frames], NotesOf(s.Prose)))],
            NotesOf(head.Prose));
    }

    private static string NotesOf(List<string> prose)
    {
        var lines = prose.SkipWhile(string.IsNullOrWhiteSpace).Reverse().SkipWhile(string.IsNullOrWhiteSpace).Reverse().ToList();
        if (lines.Count > 0 && lines[0].StartsWith(NotesLead, StringComparison.Ordinal))
        {
            lines[0] = lines[0][NotesLead.Length..].TrimStart();
        }
        return string.Join('\n', lines).TrimEnd();
    }

    private static DesignFrame ParseFrame(string header, List<string> body)
    {
        var id = "";
        string? size = null;
        foreach (var token in header.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.StartsWith("id=", StringComparison.Ordinal))
            {
                id = token[3..];
            }
            else if (token.StartsWith("size=", StringComparison.Ordinal))
            {
                size = token[5..];
            }
        }
        var caption = string.Join('\n', body).Trim();
        return new DesignFrame(id, size, caption.Length > 0 ? caption : null);
    }

    /// <summary>The document as text, the shape <see cref="Parse"/> reads: a document in this shape parses and formats unchanged.</summary>
    public string Format()
    {
        var blocks = new List<string> { "# " + Title };
        AddScope(blocks, Objective, null, Notes);
        foreach (var cell in Cells)
        {
            blocks.Add("## " + cell.Heading);
            AddScope(blocks, cell.Objective, cell.Frames, cell.Notes);
        }
        return string.Join("\n\n", blocks) + "\n";
    }

    private static void AddScope(List<string> blocks, string? objective, IReadOnlyList<DesignFrame>? frames, string notes)
    {
        if (objective is not null)
        {
            blocks.Add((ObjectiveLead + " " + objective).TrimEnd());
        }
        foreach (var frame in frames ?? [])
        {
            var open = ScreenFence + " id=" + frame.Id + (frame.Size is { Length: > 0 } size ? " size=" + size : "");
            blocks.Add(frame.Caption is { Length: > 0 } caption ? $"{open}\n{caption}\n{Fence}" : $"{open}\n{Fence}");
        }
        if (notes.Length > 0)
        {
            blocks.Add(NotesLead + " " + notes);
        }
    }

    /// <summary>True for a frame size a document may name: a built-in target, or <c>&lt;cols&gt;x&lt;rows&gt;</c>.</summary>
    public static bool IsValidSize(string size) => DesignTargets.Named(size) is not null || DesignTerminals.TryParse(size, out _, out _);

    /// <summary>The starter document of a design with no version: one cell, an empty objective and the starter screen.</summary>
    public static DesignDocument Starter(string title = "New design", string screenId = "home", string notes = "") =>
        new(title, "", [new DesignCell("Home", "", [new DesignFrame(screenId)], notes)]);
}

/// <summary>
/// A design version's prototype as files (PIL1171): <c>prototype.json</c> holds the header (width, height, entry, targets; its <c>screens</c> may be empty or absent)
/// and <c>screens/&lt;id&gt;.json</c> one screen object each. A <c>prototype.json</c> that carries its screens, with no <c>screens/</c> folder, is the older shape and reads as it is.
/// </summary>
public static class DesignFiles
{
    public const string ScreensFolder = "screens";

    private static string FolderOf(string prototypeFile) => PathFolder.Of(Path.GetFullPath(prototypeFile));

    /// <summary>The one stylesheet the HTML screens share, <c>screens/style.css</c>.</summary>
    public const string StyleFile = "style.css";

    /// <summary>The prototype JSON DIR.Lib's loader takes: the header with the screens of <c>screens/</c> (JSON and HTML) added after any it carries, in the document's frame order when DESIGN.md is beside, else by file name. Null with <paramref name="problem"/> (a line each) when a file cannot be read or translated.</summary>
    public static string? AssembledJson(string prototypeFile, out string problem)
    {
        var assembled = Assemble(prototypeFile);
        problem = string.Join('\n', assembled.Problems);
        return assembled.Json;
    }

    /// <summary>The assembled prototype of <paramref name="prototypeFile"/>: see <see cref="AssembledDesign"/>.</summary>
    public static AssembledDesign Assemble(string prototypeFile)
    {
        string json;
        try
        {
            json = File.ReadAllText(prototypeFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new AssembledDesign(null, [$"$: {Path.GetFileName(prototypeFile)} cannot be read: {ex.Message}"], new Dictionary<int, (string, HtmlTranslation)>());
        }
        var none = new Dictionary<int, (string, HtmlTranslation)>();
        var folder = Path.Combine(FolderOf(prototypeFile), ScreensFolder);
        if (!Directory.Exists(folder))
        {
            return new AssembledDesign(json, [], none);
        }
        JsonObject? header;
        try
        {
            header = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return new AssembledDesign(json, [], none); // The loader says what is wrong with it.
        }
        if (header is null)
        {
            return new AssembledDesign(json, [], none);
        }
        var screens = new JsonArray();
        var have = new HashSet<string?>();
        if (header["screens"] is JsonArray own)
        {
            foreach (var screen in own.ToArray())
            {
                own.Remove(screen);
                have.Add((screen as JsonObject)?["id"]?.GetValue<string>());
                screens.Add(screen);
            }
        }
        var order = FrameOrder(prototypeFile);
        var files = ScreenFiles(folder)
            .OrderBy(f => { var i = order.IndexOf(Path.GetFileNameWithoutExtension(f)); return i < 0 ? int.MaxValue : i; })
            .ThenBy(f => Path.GetFileName(f), StringComparer.Ordinal)
            .ToList();
        var clashes = files.GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.Ordinal).Where(g => g.Count() > 1).ToList();
        if (clashes.Count > 0)
        {
            return new AssembledDesign(null, [.. clashes.Select(g =>
                $"{ScreensFolder}/{Path.GetFileName(g.First())}: screen '{g.Key}' is defined by both {string.Join(" and ", g.Select(f => ScreensFolder + "/" + Path.GetFileName(f)))}; keep one")], none);
        }
        string? styleText = null;
        var styleRead = false;
        var htmlScreens = new Dictionary<int, (string File, HtmlTranslation Translation)>();
        var problems = new List<string>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            try
            {
                var text = File.ReadAllText(file);
                if (name.EndsWith(".html", StringComparison.Ordinal))
                {
                    var id = Path.GetFileNameWithoutExtension(file);
                    if (!styleRead)
                    {
                        styleRead = true;
                        var css = Path.Combine(folder, StyleFile);
                        styleText = File.Exists(css) ? File.ReadAllText(css) : null;
                    }
                    var translation = HtmlPrototype.TranslateScreen(text, id, href => href == StyleFile ? styleText : null);
                    if (translation.Json is null || translation.Problems.Count > 0)
                    {
                        problems.AddRange(translation.Problems.Select(q => $"{ScreensFolder}/{q.File ?? name}:{q.Line}:{q.Column}: {q.Message}"));
                        continue;
                    }
                    if (JsonNode.Parse(translation.Json) is JsonObject translated)
                    {
                        if (have.Add(translated["id"]?.GetValue<string>()))
                        {
                            htmlScreens[screens.Count] = (name, translation);
                            screens.Add((JsonNode?)translated);
                        }
                    }
                    else
                    {
                        problems.Add($"{ScreensFolder}/{name}: a screen is one JSON object");
                    }
                }
                else if (JsonNode.Parse(text) is JsonObject screen)
                {
                    if (have.Add(screen["id"]?.GetValue<string>()))
                    {
                        screens.Add((JsonNode?)screen);
                    }
                }
                else
                {
                    problems.Add($"{ScreensFolder}/{name}: a screen is one JSON object");
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                problems.Add($"{ScreensFolder}/{name}: {ex.Message}");
            }
        }
        if (problems.Count > 0)
        {
            return new AssembledDesign(null, [.. problems], none);
        }
        header["screens"] = screens;
        return new AssembledDesign(header.ToJsonString(), [], htmlScreens);
    }

    private static IEnumerable<string> ScreenFiles(string folder) =>
        Directory.EnumerateFiles(folder).Where(f => f.EndsWith(".json", StringComparison.Ordinal) || f.EndsWith(".html", StringComparison.Ordinal));

    /// <summary>Every file of a <c>screens/</c> folder that is part of a design: the <c>.json</c> and <c>.html</c> screens and the shared <c>style.css</c>. The store, the hash and the assembly all read the folder through this.</summary>
    public static IEnumerable<string> DesignScreenFiles(string screensFolder) =>
        Directory.Exists(screensFolder) ? ScreenFiles(screensFolder).Concat(Directory.EnumerateFiles(screensFolder, StyleFile)) : [];

    /// <summary>Whether <paramref name="relativePath"/> (forward slashes, from a version's folder) is a screen file of a design: <c>screens/&lt;name&gt;.json</c>, <c>screens/&lt;name&gt;.html</c> or exactly <c>screens/style.css</c>, no subfolder.</summary>
    public static bool IsScreenPath(string relativePath)
    {
        var prefix = ScreensFolder + "/";
        if (!relativePath.StartsWith(prefix, StringComparison.Ordinal) || relativePath.IndexOf('/', prefix.Length) >= 0)
        {
            return false;
        }
        var name = relativePath[prefix.Length..];
        return name == StyleFile || name.EndsWith(".json", StringComparison.Ordinal) || name.EndsWith(".html", StringComparison.Ordinal);
    }

    /// <summary>A prototype JSON of <paramref name="headerJson"/> with <paramref name="screenJsons"/> as its screens, for showing a draft's parts as the one document the loader reads.</summary>
    public static string Join(string headerJson, IEnumerable<string> screenJsons)
    {
        var header = JsonNode.Parse(headerJson) as JsonObject ?? [];
        var screens = new JsonArray();
        foreach (var screen in screenJsons)
        {
            screens.Add(JsonNode.Parse(screen));
        }
        header["screens"] = screens;
        return header.ToJsonString();
    }

    private static List<string> FrameOrder(string prototypeFile)
    {
        var doc = Path.Combine(FolderOf(prototypeFile), DesignDocument.FileName);
        try
        {
            return File.Exists(doc) ? [.. DesignDocument.Parse(File.ReadAllText(doc)).Cells.SelectMany(c => c.Frames).Select(f => f.Id)] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The ids of the screen files (<c>.json</c> and <c>.html</c>) under <c>screens/</c> beside <paramref name="prototypeFile"/>, by file name.</summary>
    public static string[] ScreenFileIds(string prototypeFile)
    {
        var folder = Path.Combine(FolderOf(prototypeFile), ScreensFolder);
        return Directory.Exists(folder) ? [.. ScreenFiles(folder).Select(f => Path.GetFileNameWithoutExtension(f)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)] : [];
    }

    /// <summary>A design's pictures folder, <c>art/</c>, beside <c>screens/</c>: a screen's image source is relative to the folder that holds both.</summary>
    public const string ArtFolder = "art";

    /// <summary>Whether <paramref name="relativePath"/> (forward slashes, from a version's or the draft's folder) is an art file: <c>art/...</c> with subfolders allowed, no empty, <c>.</c> or <c>..</c> segment, no backslash, and extension <c>.svg</c> or <c>.png</c> in either case.</summary>
    public static bool IsArtPath(string relativePath)
    {
        var prefix = ArtFolder + "/";
        if (!relativePath.StartsWith(prefix, StringComparison.Ordinal) || relativePath.Contains('\\'))
        {
            return false;
        }
        var rest = relativePath[prefix.Length..];
        foreach (var segment in rest.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }
        }
        return rest.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) || rest.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Every art file under <c>&lt;folder&gt;/art/</c>, recursive, as (relative path with forward slashes from <paramref name="folder"/>, full path), in ordinal order of the relative path.</summary>
    public static IReadOnlyList<(string Relative, string Full)> DesignArtFiles(string folder)
    {
        var art = Path.Combine(folder, ArtFolder);
        if (!Directory.Exists(art))
        {
            return [];
        }
        return [.. Directory.EnumerateFiles(art, "*", SearchOption.AllDirectories)
            .Select(f => (Relative: Path.GetRelativePath(folder, f).Replace('\\', '/'), Full: f))
            .Where(f => IsArtPath(f.Relative))
            .OrderBy(f => f.Relative, StringComparer.Ordinal)];
    }

    /// <summary>The hex SHA-256 of a prototype: its file's bytes, with a <c>screens/</c> folder each screen file's (<c>.json</c>, <c>.html</c> and the shared <c>style.css</c>) name and bytes in ordinal name order, then, only when <c>art/</c> holds any, each art file's relative path and bytes.</summary>
    public static string Sha256Of(string prototypeFile)
    {
        var bytes = File.ReadAllBytes(prototypeFile);
        var designFolder = FolderOf(prototypeFile);
        var folder = Path.Combine(designFolder, ScreensFolder);
        var art = DesignArtFiles(designFolder);
        if (!Directory.Exists(folder) && art.Count == 0)
        {
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(bytes);
        foreach (var file in DesignScreenFiles(folder).OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes("\n" + Path.GetFileName(file) + "\n"));
            hash.AppendData(File.ReadAllBytes(file));
        }
        foreach (var (relative, full) in art)
        {
            hash.AppendData(Encoding.UTF8.GetBytes("\n" + relative + "\n"));
            hash.AppendData(File.ReadAllBytes(full));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Splits a prototype JSON that carries its screens into the header (with an empty <c>screens</c>) and one JSON text per screen id; null when it is not an object with screens.</summary>
    public static (string Header, (string Id, string Json)[] Screens)? Split(string prototypeJson)
    {
        try
        {
            if (JsonNode.Parse(prototypeJson) is not JsonObject header || header["screens"] is not JsonArray screens)
            {
                return null;
            }
            var options = new JsonSerializerOptions { WriteIndented = true };
            var parts = screens.OfType<JsonObject>().Select(s => (Id: s["id"]?.GetValue<string>() ?? "", Json: s.ToJsonString(options))).Where(s => s.Id.Length > 0).ToArray();
            header["screens"] = new JsonArray();
            return (header.ToJsonString(options), parts);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// A design version's prototype assembled from its files: <see cref="Json"/> (null when <see cref="Problems"/> says why, a line each, already placed at their files),
/// and for each HTML screen the file it came from and its translation, so a problem the loader reports at <c>$.screens[i]...</c> can be placed back at the HTML.
/// </summary>
public sealed record AssembledDesign(string? Json, string[] Problems, IReadOnlyDictionary<int, (string File, HtmlTranslation Translation)> HtmlScreens)
{
    /// <summary>
    /// A loader problem as a line: <c>screens/&lt;id&gt;.html:&lt;line&gt;:&lt;col&gt;: &lt;message&gt;</c> when <paramref name="path"/> lies under an HTML screen,
    /// else <c>&lt;path&gt;: &lt;message&gt;</c> as the loader says it.
    /// </summary>
    public string Place(string path, string message)
    {
        if (path.StartsWith("$.screens[", StringComparison.Ordinal))
        {
            var close = path.IndexOf(']', 10);
            if (close > 10 && int.TryParse(path.AsSpan(10, close - 10), out var index) && HtmlScreens.TryGetValue(index, out var html))
            {
                var rest = "$" + path[(close + 1)..];
                if (html.Translation.TryGetSource(rest, out var at))
                {
                    return $"{DesignFiles.ScreensFolder}/{at.File ?? html.File}:{at.Line}:{at.Column}: {message}";
                }
                return $"{DesignFiles.ScreensFolder}/{html.File}: {rest}: {message}";
            }
        }
        return $"{path}: {message}";
    }
}
