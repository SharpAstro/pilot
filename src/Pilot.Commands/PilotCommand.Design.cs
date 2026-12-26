using System.CommandLine;
using System.Globalization;
using System.Text;
using Pilot.Contracts;

namespace Pilot.Commands;

public static partial class PilotCommand
{
    /// <summary>What every design argument says of the id it takes (#1502): the repo-relative id, or the node-wide one.</summary>
    internal const string DesignIdHelp = "The design's id: TIA-DSN<n> (its repo's prefix, DSN and the number), or DSN-<n> for a design with no repo; an old DSN-<n> still answers on the node that holds it";

    /// <summary>A design as <c>pilot designs</c> lists it: id, version, repo, when, title.</summary>
    internal static string DesignLine(DesignRow row) =>
        $"{row.ShownId}  {(row.Current is { } v ? "v" + v.ToString(CultureInfo.InvariantCulture) : "no version")}  {row.Repo ?? "-"}  {(row.At is { } at ? at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "-")}  {row.Title}";

    /// <summary>Every design, newest first, a line each.</summary>
    internal static string Designs(DesignList list)
    {
        if (list.Rows.Length == 0)
        {
            return "No designs. pilot design new -- <brief> makes one.\n";
        }
        var text = new StringBuilder();
        foreach (var row in list.Rows)
        {
            text.AppendLine(DesignLine(row));
        }
        return text.ToString();
    }

    /// <summary>A design's chat: each entry as <c>[index] time who: text</c>, then the designer's status.</summary>
    internal static string DesignChatText(ChatPage page)
    {
        var text = new StringBuilder();
        foreach (var entry in page.Entries)
        {
            var who = entry.Kind switch { TranscriptKind.User => "you", TranscriptKind.Divider => "version", _ => "designer" };
            var at = entry.At is { } t ? t.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "-";
            text.AppendLine($"[{entry.Index}] {at} {who}: {entry.Text}");
        }
        text.AppendLine($"{page.Total} entries; designer: {page.Status ?? "idle"}");
        return text.ToString();
    }

    /// <summary>The line that names a picture: design, version or draft, screen, size, the prototype hash it was drawn from, a scaling note and its path on the node.</summary>
    internal static string DesignRenderLine(DesignRenders renders, DesignRenderPicture picture) =>
        $"{renders.Design} {(renders.Version is { } v ? "v" + v.ToString(CultureInfo.InvariantCulture) : "draft")} screen {picture.Screen} size {picture.Size} sha256 {picture.PrototypeSha256 ?? "none"}"
        + (picture.ScaledFrom is { } from ? $" (scaled from {from} to {picture.Width}x{picture.Height})" : $" ({picture.Width}x{picture.Height})")
        + (picture.Path is { Length: > 0 } path ? $" {path}" : "");

    /// <summary>The words after the pictures: the screens not sent and what a person should know.</summary>
    internal static string DesignRendersTail(DesignRenders renders)
    {
        var text = new StringBuilder();
        if (renders.NotSent.Length > 0)
        {
            text.AppendLine($"other screens: {string.Join(", ", renders.NotSent)}");
        }
        if (renders.Stale)
        {
            text.AppendLine("stale: the draft's renders are older than its prototype (or there are none)");
        }
        if (renders.Note is { Length: > 0 } note)
        {
            text.AppendLine(note);
        }
        if (renders.Pictures.Length == 0 && renders.Note is null)
        {
            text.AppendLine("no pictures");
        }
        return text.ToString();
    }

    /// <summary>
    /// A string the node sent, made fit to be one path segment: only letters, digits, '-', '_' and '.', never '.' or '..' alone, never ending in '.', and never a
    /// Windows device name (CON, NUL, COM1 ...), which Windows will not make a file of whatever its extension. A name that had to change carries the start of a
    /// hash of what it was, so two names that change into the same text ("a b", "a_b") stay two files (#1202 N2.3).
    /// </summary>
    internal static string SafeName(string name)
    {
        var safe = string.Concat(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));
        if (safe.Trim('.').Length == 0)
        {
            safe = "_";
        }
        safe = safe.TrimEnd('.');
        if (WindowsDevice(safe.Split('.')[0]))
        {
            safe = "_" + safe;
        }
        if (safe == name)
        {
            return safe;
        }
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..8];
        return $"{safe}-{hash}";
    }

    private static bool WindowsDevice(string stem) =>
        stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL"
        || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && stem[3] is >= '1' and <= '9';

    /// <summary>Plain output: a line per picture, then the tail.</summary>
    internal static string DesignRendersPlain(DesignRenders renders)
    {
        var text = new StringBuilder();
        foreach (var picture in renders.Pictures)
        {
            text.AppendLine(DesignRenderLine(renders, picture));
        }
        return text.Append(DesignRendersTail(renders)).ToString();
    }

    /// <summary>
    /// Markdown output: each picture's bytes are written to a folder of this user's own (<see cref="ScratchFolder"/>; the node may be another machine's, so its path is no help here) and
    /// shown as <c>![line](path)</c>, then the tail.
    /// </summary>
    /// <param name="files">Gets the path of each picture, as it stands in the text (<see cref="RichOutput"/>).</param>
    internal static string DesignRendersMarkdown(DesignRenders renders, ISet<string>? files = null)
    {
        var folder = Path.Combine(ScratchFolder.Of("pilot-renders"), SafeName(renders.Design), renders.Version is { } v ? "v" + v.ToString(CultureInfo.InvariantCulture) : "draft");
        Directory.CreateDirectory(folder);
        var text = new StringBuilder();
        foreach (var picture in renders.Pictures)
        {
            var file = Path.Combine(folder, $"{SafeName(picture.Screen)}.{SafeName(picture.Size)}.{(picture.PrototypeSha256 is { Length: >= 8 } h && h.All(char.IsAsciiHexDigit) ? h[..8] : "nostamp")}.png");
            File.WriteAllBytes(file, picture.Png);
            var label = DesignRenderLine(renders, picture).Replace('[', '(').Replace(']', ')');
            var shown = file.Replace('\\', '/');
            files?.Add(shown);
            text.AppendLine($"![{label}](<{shown}>)").AppendLine();
        }
        return text.Append(DesignRendersTail(renders)).ToString();
    }

    /// <summary>One design whole: its record, its brief as written and where its folders are.</summary>
    /// <summary>
    /// design-build's args as the node reads them (DesignBuilds): the version, the repo, the milestone, in that order, each empty when not given. One place,
    /// so a swapped position is caught by its test (#1180 R1.6).
    /// </summary>
    internal static string[] DesignBuildArgs(int? version, string? repo, string? milestone) =>
        [version?.ToString(CultureInfo.InvariantCulture) ?? "", repo ?? "", milestone ?? ""];

    internal static string DesignShown(DesignDetail design, string? node = null, bool foreign = false)
    {
        var row = design.Row;
        var text = new StringBuilder();
        // The id a person reads first; the local key beside it where it differs ("TIA-DSN3 (DSN-1 on SE1)"), the node named when it is known.
        var key = row.RepoId is null ? "" : $" ({row.Id}{(node is { Length: > 0 } ? " on " + node : "")})";
        text.AppendLine($"{row.ShownId}{key}  {row.Title}");
        if (foreign && node is { Length: > 0 })
        {
            text.AppendLine($"node: {node} (this node does not hold the design)");
        }
        text.AppendLine($"repo: {row.Repo ?? "-"}");
        text.AppendLine($"made: {(row.At is { } at ? at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) : "-")}");
        text.AppendLine($"current version: {(row.Current is { } v ? "v" + v.ToString(CultureInfo.InvariantCulture) : "none")} of {row.Versions ?? 0}");
        if (row.Why is { Length: > 0 } why)
        {
            text.AppendLine($"why: {why}");
        }
        if (row.PrototypeSha256 is { Length: > 0 } sha)
        {
            text.AppendLine($"prototype sha256: {sha}");
        }
        if (row.Terminals.Length > 0)
        {
            text.AppendLine($"terminals: {string.Join(' ', row.Terminals)}");
        }
        if (DesignSyncText.BuiltPlace(row) is { } built)
        {
            text.AppendLine($"built: {built}");
        }
        text.AppendLine($"folder: {design.Folder}");
        text.AppendLine($"draft: {design.DraftFolder}");
        text.AppendLine($"pictures: pilot design renders {row.ShownId} (the design_renders tool over MCP) gives the renders as images, for a session that cannot open these paths");
        if (design.CurrentFolder is { Length: > 0 } current)
        {
            text.AppendLine($"current: {current}");
        }
        text.AppendLine();
        text.AppendLine("brief:");
        text.AppendLine(design.Brief?.TrimEnd() ?? "(none)");
        return text.ToString();
    }

    private sealed partial class BuildContext
    {
        /// <summary>The name of the node <paramref name="client"/> talks to (its machine prefix, <c>SE1</c>), or null when it does not say.</summary>
        private static async Task<string?> NodeNameAsync(NodeClient client, CancellationToken ct)
        {
            try
            {
                var info = await client.GetNodeAsync(ct);
                return info.MachinePrefix is { Length: > 0 } prefix ? prefix : info.MachineName;
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Net.Sockets.SocketException or IOException or System.Net.WebSockets.WebSocketException or InvalidOperationException or System.Text.Json.JsonException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return null;
            }
        }

        /// <summary>The line that names the nodes that did not answer, so "no design" is never read from silence.</summary>
        private static string PeersNotAnswering(string[] names) => $"{string.Join(", ", names)} did not answer, so the design may be there";

        /// <summary>
        /// Asks every other node this CLI can reach, at the same time, for design <paramref name="id"/>: the first with it, with its name, and the names of those that did not answer
        /// (a refusal of another kind counts as not answering: it says nothing of the design).
        /// </summary>
        private async Task<(DesignDetail? Found, string? Node, string[] Silent)> AskPeersAsync(string id, CancellationToken ct)
        {
            var peers = await designPeers(ct);
            var asked = await Task.WhenAll(peers.Select(async peer =>
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(DesignPeers.AskTimeout);
                try
                {
                    using var peerClient = peer.Connect();
                    var reply = await peerClient.SendAsync(new CommandRequest { Verb = Verbs.DesignShow, Target = Verbs.DesignTarget(id), Who = who, Agent = byAgent }, limit.Token);
                    if (reply is { Success: true, Response: { Ok: true, Design: { } found } })
                    {
                        return (Peer: peer, Found: found, Answered: true);
                    }
                    return (Peer: peer, Found: (DesignDetail?)null, Answered: reply.Response is { Ok: false } && DesignPeers.IsNotHeld(reply.Response.Error));
                }
                catch (Exception ex) when (ex is HttpRequestException or System.Net.Sockets.SocketException or IOException or System.Net.WebSockets.WebSocketException or OperationCanceledException && !ct.IsCancellationRequested)
                {
                    return (Peer: peer, Found: (DesignDetail?)null, Answered: false);
                }
            }));
            var hit = asked.FirstOrDefault(a => a.Found is not null);
            return (hit.Found, hit.Found is null ? null : hit.Peer.Name, [.. asked.Where(a => !a.Answered).Select(a => a.Peer.Name)]);
        }

        /// <summary>Makes design and designs (PIL1096): a prototype of screens, briefed by the owner and kept in versions on the node.</summary>
        internal (Command, Command) DesignCommands()
        {
            var newBrief = Words("brief", "The owner's words, kept verbatim as the first piece of the design's brief (after --)");
            var newRepo = new Option<string?>("--repo") { Description = "The repo the design is for, as its name" };
            var newTitle = new Option<string?>("--title") { Description = $"The design's title, at most {DesignTitle.MaxLength} characters; when left out the design has none until the designer's DESIGN.md gives it one" };
            var newTerminal = new Option<string[]>("--terminal") { Description = "A terminal size the design is also checked and rendered at in cells, <cols>x<rows> (80x24, 100x30, 160x44, 250x60 are the standard ones); give it once per size", AllowMultipleArgumentsPerToken = false };
            var designNew = Action(new Command("new", "Make a design from a brief and print its id: TIA-DSN<n> once its repo's design issues have given it one, DSN-<n> for a design with no repo") { Arguments = { newBrief }, Options = { newRepo, newTitle, newTerminal } },
                (p, client, ct) => Send(client, Verbs.DesignNew, Verbs.NodeTarget, [p.GetValue(newRepo) ?? "", p.GetValue(newTitle) ?? "", Join(p, newBrief), .. p.GetValue(newTerminal) ?? []], who, ct));

            var terminalsId = Arg("design", DesignIdHelp);
            var terminalsSizes = new Argument<string[]>("sizes") { Description = "The terminal sizes, <cols>x<rows> each; none clears the design's terminal targets", Arity = ArgumentArity.ZeroOrMore };
            var designTerminals = Action(new Command("terminals", "Set the terminal sizes a design is checked and rendered at in cells (the cell rules of Console.Lib; <screen>.<cols>x<rows>.txt and .png renders); none clears them") { Arguments = { terminalsId, terminalsSizes } },
                (p, client, ct) => Send(client, Verbs.DesignTerminals, Verbs.DesignTarget(p.GetRequiredValue(terminalsId)), p.GetValue(terminalsSizes) ?? [], who, ct));

            var briefId = Arg("design", DesignIdHelp);
            var briefText = Words("text", "The owner's words to add, verbatim, under their time (after --)");
            var designBrief = Action(new Command("brief", "Append the owner's words to a design's brief, verbatim, under their time") { Arguments = { briefId, briefText } },
                (p, client, ct) => Send(client, Verbs.DesignBrief, Verbs.DesignTarget(p.GetRequiredValue(briefId)), [Join(p, briefText)], who, ct));

            var sayId = Arg("design", DesignIdHelp);
            var sayText = Words("text", "The owner's words, verbatim (after --)");
            var sayPicture = new Option<string?>("--picture") { Description = "A picture to send with the words: a file, kept in the design's folder and named to the designer" };
            var designSay = Action(new Command("say", "Say something in a design's chat: the words are appended to its brief under their time and sent to the designer") { Arguments = { sayId, sayText }, Options = { sayPicture } },
                (p, client, ct) =>
                {
                    var file = p.GetValue(sayPicture) is { } named ? Path.GetFullPath(named, cwd) : null;
                    string[] args = file is null ? [Join(p, sayText)] : [Join(p, sayText), Path.GetFileName(file), Convert.ToBase64String(File.ReadAllBytes(file))];
                    return Send(client, Verbs.DesignSay, Verbs.DesignTarget(p.GetRequiredValue(sayId)), args, who, ct);
                });

            var chatId = Arg("design", DesignIdHelp);
            var chatAfter = new Option<int?>("--after") { Description = "Only the entries after this index" };
            var designChat = Action(new Command("chat", "Read a design's chat: the owner's messages, the designer's replies, a line per published version, and what the designer is doing") { Arguments = { chatId }, Options = { chatAfter } },
                async (p, client, ct) =>
                {
                    var answer = await client.SendAsync(new CommandRequest { Verb = Verbs.DesignChat, Target = Verbs.DesignTarget(p.GetRequiredValue(chatId)), Args = p.GetValue(chatAfter) is { } a ? [a.ToString(CultureInfo.InvariantCulture)] : [], Who = who, Agent = byAgent }, ct);
                    if (answer is { Success: true, Response: { Ok: true, DesignChat: { } page } })
                    {
                        await output.WriteAsync(DesignChatText(page));
                        return 0;
                    }
                    await output.WriteLineAsync($"refused: design chat {p.GetValue(chatId)}: {answer.Response?.Error ?? answer.Error}");
                    return 1;
                });

            var draftId = Arg("design", DesignIdHelp);
            var draftReplace = new Option<bool>("--replace") { Description = "Make the draft again over an existing one" };
            var designDraft = Action(new Command("draft", "Make the design's draft/ folder: the current version's DESIGN.md, prototype.json and screens/ (screens/<id>.html, screens/style.css and screens/<id>.json), or a starter when there is no version; refused over an existing draft unless --replace") { Arguments = { draftId }, Options = { draftReplace } },
                (p, client, ct) => Send(client, Verbs.DesignDraft, Verbs.DesignTarget(p.GetRequiredValue(draftId)), p.GetValue(draftReplace) ? ["replace"] : [], who, ct));

            var checkId = Arg("design", DesignIdHelp);
            var designCheck = Action(new Command("check", "Check the draft's prototype.json with DIR.Lib: every loader problem with its JSON path and every finding at the sweep's sizes, one a line; 'clean' when there are none, and a non-zero exit when there are") { Arguments = { checkId } },
                (p, client, ct) => Send(client, Verbs.DesignCheck, Verbs.DesignTarget(p.GetRequiredValue(checkId)), [], who, ct));

            var renderId = Arg("design", DesignIdHelp);
            var designRender = Action(new Command("render", "Write draft/renders/<screen id>.png for every screen at the design size, stamped with the hash of the prototype drawn") { Arguments = { renderId } },
                (p, client, ct) => Send(client, Verbs.DesignRender, Verbs.DesignTarget(p.GetRequiredValue(renderId)), [], who, ct));

            var publishId = Arg("design", DesignIdHelp);
            var publishWhy = new Option<string>("--why") { Description = "Why this version was made: a short reason, one line, at most 120 characters, saying what changed (the chat shows it as \"published v<n>: <why>\")", Required = true };
            var publishOwner = new Option<bool>("--owner") { Description = "The owner's own typed version: the why is stored as 'owner: <why>'" };
            var designPublish = Action(new Command("publish", "Make the next read-only version from the draft, when the check is clean and the renders are of the draft as it stands (a draft whose prototype and screens are the current version's takes its renders); prints the version. Only DESIGN.md, prototype.json, screens/ (the .html screens, style.css and the .json screens), NOTES.md (optional) and renders/ are copied; other files in draft/ are ignored") { Arguments = { publishId }, Options = { publishWhy, publishOwner } },
                (p, client, ct) => Send(client, Verbs.DesignPublish, Verbs.DesignTarget(p.GetRequiredValue(publishId)), p.GetValue(publishOwner) ? [p.GetRequiredValue(publishWhy), "owner"] : [p.GetRequiredValue(publishWhy)], who, ct));

            var editId = Arg("design", DesignIdHelp);
            var editPart = Arg("part", "objective, heading or notes");
            var editCell = new Option<string>("--cell") { Description = "The cell: its heading, the id of a screen it shows, or its number; left out for the design itself (objective and notes)", DefaultValueFactory = _ => "" };
            var editText = Words("text", "The new text of the part (after --)");
            var designEdit = Action(new Command("edit", "Type into the draft's DESIGN.md as the owner does: the design's objective or notes, or a cell's heading, objective or notes. Makes the draft from the current version when there is none; the designer is told at its next turn, not woken") { Arguments = { editId, editPart, editText }, Options = { editCell } },
                (p, client, ct) => Send(client, Verbs.DesignEdit, Verbs.DesignTarget(p.GetRequiredValue(editId)), [p.GetRequiredValue(editPart), p.GetValue(editCell) ?? "", Join(p, editText)], who, ct));

            var titleId = Arg("design", DesignIdHelp);
            var titleText = Words("title", $"The design's new title, a short name of at most {DesignTitle.MaxLength} characters (after --)");
            var designTitle = Action(new Command("title", $"Set a design's title: a short name, at most {DesignTitle.MaxLength} characters, kept on the design and as the heading of the draft's DESIGN.md (the next version's title is that heading)") { Arguments = { titleId, titleText } },
                (p, client, ct) => Send(client, Verbs.DesignSetTitle, Verbs.DesignTarget(p.GetRequiredValue(titleId)), [Join(p, titleText)], who, ct));

            var discardId = Arg("design", DesignIdHelp);
            var designDiscard = Action(new Command("discard", "Remove the design's draft: what was typed or designed there and not published is gone") { Arguments = { discardId } },
                (p, client, ct) => Send(client, Verbs.DesignDiscard, Verbs.DesignTarget(p.GetRequiredValue(discardId)), [], who, ct));

            var linkId = Arg("design", DesignIdHelp);
            var linkIdea = Arg("idea", "The idea: I<n> in the design's repo, or the repo and the id in quotes (\"tianwen I1829\")");
            var designLink = Action(new Command("link", "Link the design to an idea it is for; designs and ideas are linked many to many. The design's issue lists the idea, and the idea's issue is told once") { Arguments = { linkId, linkIdea } },
                (p, client, ct) => Send(client, Verbs.DesignLink, Verbs.DesignTarget(p.GetRequiredValue(linkId)), [p.GetRequiredValue(linkIdea)], who, ct));
            var unlinkId = Arg("design", DesignIdHelp);
            var unlinkIdea = Arg("idea", "The idea: I<n> in the design's repo, or the repo and the id in quotes (\"tianwen I1829\")");
            var designUnlink = Action(new Command("unlink", "Take the link of the design to an idea away, on the design and on its issue") { Arguments = { unlinkId, unlinkIdea } },
                (p, client, ct) => Send(client, Verbs.DesignUnlink, Verbs.DesignTarget(p.GetRequiredValue(unlinkId)), [p.GetRequiredValue(unlinkIdea)], who, ct));

            var issueId = Arg("design", DesignIdHelp);
            var issueRef = Arg("issue", "The issue to keep the design in, <repo>#<n>: a repo name the node lists, or owner/name");
            var designIssue = Action(new Command("issue", "Link the design to an existing GitHub issue (it gets the 'pilot: design' label): each published version is written there, its DESIGN.md, prototype and renders as one commit of docs/designs/<n>/ on the branch designs/<n>, whose PR into the default branch the first version opens, and the document in the issue's body. A design with no link gets an issue of its own in its repo at its first publish") { Arguments = { issueId, issueRef } },
                (p, client, ct) => Send(client, Verbs.DesignIssue, Verbs.DesignTarget(p.GetRequiredValue(issueId)), [p.GetRequiredValue(issueRef)], who, ct));

            var buildId = Arg("design", DesignIdHelp);
            var buildVersion = new Option<int?>("--version") { Description = "The version to build; the current one when left out" };
            var buildRepo = new Option<string?>("--repo") { Description = "The repo to file the issue and fly the flight in; the design's own when left out" };
            var buildMilestone = new Option<string?>("--milestone") { Description = "For a design that came from an idea: the open milestone to plan the idea into" };
            var designBuild = Action(new Command("build", "Build a version: file one issue holding its brief, notes, renders and prototype hash, and make one flight on it that remembers the design and version (a design from an idea plans that idea instead); refused while a flight of that version is in the air") { Arguments = { buildId }, Options = { buildVersion, buildRepo, buildMilestone } },
                (p, client, ct) => Send(client, Verbs.DesignBuild, Verbs.DesignTarget(p.GetRequiredValue(buildId)),
                    DesignBuildArgs(p.GetValue(buildVersion), p.GetValue(buildRepo), p.GetValue(buildMilestone)), who, ct));

            var showId = Arg("design", DesignIdHelp);
            var designShow = Action(new Command("show", "Show a design: its record, its brief and the paths of its folders. A TIA-DSN<n> id this node does not hold is asked of the other nodes this machine holds grants for, and the node that has it is named") { Arguments = { showId } },
                async (p, client, ct) =>
                {
                    var given = p.GetRequiredValue(showId);
                    var answer = await client.SendAsync(new CommandRequest { Verb = Verbs.DesignShow, Target = Verbs.DesignTarget(given), Who = who, Agent = byAgent }, ct);
                    if (answer is { Success: true, Response: { Ok: true, Design: { } design } })
                    {
                        await output.WriteAsync(DesignShown(design, await NodeNameAsync(client, ct)));
                        return 0;
                    }
                    var refusal = answer.Response?.Error ?? answer.Error;
                    // Only a repo-relative id travels: a DSN-<n> is this node's own key and means another design on another node.
                    // A refused command comes as a failed envelope that still carries its result, so the refusal is read from the result, not from Success.
                    if (answer.Response is { Ok: false } && DesignPeers.IsNotHeld(refusal) && DesignIdText.TryParse(given, out var shape, out _, out _) && shape == DesignIdShape.RepoRelative)
                    {
                        var (found, node, silent) = await AskPeersAsync(given, ct);
                        if (found is not null)
                        {
                            await output.WriteAsync(DesignShown(found, node, foreign: true));
                            return 0;
                        }
                        await output.WriteLineAsync($"refused: design show {given}: {refusal}{(silent.Length == 0 ? "" : $" ({PeersNotAnswering(silent)})")}");
                        return 1;
                    }
                    await output.WriteLineAsync($"refused: design show {given}: {refusal}");
                    return 1;
                });

            var rendersId = Arg("design", DesignIdHelp);
            var rendersVersion = new Option<int?>("--version") { Description = "The version; the current one when left out" };
            var rendersDraft = new Option<bool>("--draft") { Description = "The draft's renders; the answer says when they are older than the draft's prototype" };
            var rendersScreen = new Option<string?>("--screen") { Description = "The screen's id; the entry screen when left out, naming the others" };
            var rendersSize = new Option<string?>("--size") { Description = "One size: design, a target's name or <cols>x<rows>; every size of the screen when left out" };
            var designRenders = Action(new Command("renders", $"Show a design's render pictures: a line each (design, version, screen, size, prototype hash, path) and, with --output-format rich, the pictures drawn. At most {DesignRenderCaps.Pictures} pictures, {DesignRenderCaps.Bytes / 1024 / 1024} MB and {DesignRenderCaps.LongestSide} px on the longest side per call; a larger one is scaled down and says so") { Arguments = { rendersId }, Options = { rendersVersion, rendersDraft, rendersScreen, rendersSize } },
                async (p, client, ct) =>
                {
                    string[] args = [p.GetValue(rendersVersion)?.ToString(CultureInfo.InvariantCulture) ?? "", p.GetValue(rendersDraft) ? "draft" : "", p.GetValue(rendersScreen) ?? "", p.GetValue(rendersSize) ?? ""];
                    var answer = await client.SendAsync(new CommandRequest { Verb = Verbs.DesignRenders, Target = Verbs.DesignTarget(p.GetRequiredValue(rendersId)), Args = args, Who = who, Agent = byAgent }, ct);
                    if (answer is { Success: true, Response: { Ok: true, DesignRenders: { } renders } })
                    {
                        if (pictures is not null)
                        {
                            foreach (var picture in renders.Pictures)
                            {
                                await pictures("image/png", picture.Png, DesignRenderLine(renders, picture));
                            }
                        }
                        var files = new HashSet<string>();
                        await WriteAsync(p.GetValue(outputFormat), () => DesignRendersPlain(renders), _ => DesignRendersMarkdown(renders, files), files);
                        return 0;
                    }
                    await output.WriteLineAsync($"refused: design renders {p.GetValue(rendersId)}: {answer.Response?.Error ?? answer.Error}");
                    return 1;
                });

            var design = new Command("design", "Designs: a prototype of DIR.Lib screens, briefed by the owner and kept in versions on the node. A design is named TIA-DSN<n> (its repo's prefix) or DSN-<n> (no repo; an old id too). new, brief, say, chat, draft, check, render, edit, title, discard, link, unlink, publish, issue, build, show, renders, terminals") { Subcommands = { designNew, designTerminals, designBrief, designSay, designChat, designDraft, designEdit, designTitle, designDiscard, designLink, designUnlink, designCheck, designRender, designPublish, designIssue, designBuild, designShow, designRenders } };

            var designs = Action(new Command("designs", "Every design, newest first"),
                async (p, client, ct) =>
                {
                    var answer = await client.SendAsync(new CommandRequest { Verb = Verbs.Designs, Target = Verbs.NodeTarget, Who = who, Agent = byAgent }, ct);
                    if (answer is { Success: true, Response: { Ok: true, Designs: { } list } })
                    {
                        await output.WriteAsync(Designs(list));
                        return 0;
                    }
                    await output.WriteLineAsync($"refused: designs: {answer.Response?.Error ?? answer.Error}");
                    return 1;
                });
            return (design, designs);
        }
    }
}
