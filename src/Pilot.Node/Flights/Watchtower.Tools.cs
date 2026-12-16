using System.Text.Json;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// What the watchtower really has (PIL1862). Claude Code drops a tool that a <c>permissions.deny</c> rule of the user's settings names from every
/// session, the watchtower's too: its <c>mcp__pilot__answer</c> calls failed with "No such tool available" 12 times between 2026-11-24 and
/// 2026-12-02, while its rules tell it to press every card with that tool, and nothing told the person. The init line of its stream lists the tools
/// it was given and each MCP server's status; this compares them with the tools its rules text names and says so on one card. Lifting the deny is the
/// person's: the node only says so.
/// </summary>
public sealed partial class Watchtower
{
    /// <summary>The server name of pilot's MCP tools in a session's init line.</summary>
    public const string PilotServer = "pilot";

    /// <summary>The title of the card for a pilot MCP server that did not connect; <see cref="CardSummaries"/> keys its own summary on it.</summary>
    public const string ServerFailedTitle = "The watchtower's pilot tools did not connect";

    private const string ToolPrefix = "mcp__pilot__";

    /// <summary>The one card's subject: one per node.</summary>
    private static readonly string ToolsSubject = $"{Verbs.WatchtowerTarget}/tools";

    // mcp__pilot__flight_allow-round, mcp__pilot__answer: lower-case words joined by _ and -, so a placeholder (mcp__pilot__<verb>) names none.
    [GeneratedRegex(@"mcp__pilot__[a-z][a-z0-9]*(?:[_-][a-z0-9]+)*")]
    private static partial Regex PilotToolName();

    /// <summary>The <c>mcp__pilot__</c> tool names <paramref name="rulesText"/> names, each once, in the order it first does.</summary>
    internal static IReadOnlyList<string> ToolsNamedBy(string rulesText) =>
        [.. PilotToolName().Matches(rulesText).Select(m => m.Value).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The tools <paramref name="rulesText"/> names that <paramref name="tools"/> (an init line's list) lacks; empty when it lists none (null or
    /// empty: nothing is known, so nothing is judged).
    /// </summary>
    internal static IReadOnlyList<string> MissingTools(string rulesText, IReadOnlyList<string>? tools) =>
        tools is not { Count: > 0 } ? [] : [.. ToolsNamedBy(rulesText).Where(n => !tools.Contains(n, StringComparer.Ordinal))];

    /// <summary>Pilot's own server in an init line; null when it did not name one.</summary>
    private static McpServerStatus? PilotServerOf(IReadOnlyList<McpServerStatus>? servers) =>
        servers?.FirstOrDefault(s => string.Equals(s.Name, PilotServer, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Run on each init of a stream: with pilot's server connected and tools listed, raises or updates the one card naming each missing tool, and
    /// closes it when none is; a failed server says it did not connect. A pending or unnamed server, or no tools listed, says nothing and
    /// changes nothing, since nothing is known yet.
    /// </summary>
    private void CheckTools(StreamEntry e)
    {
        if (e.Session is not { } session || !ReferenceEquals(session, CurrentStream()))
        {
            return;
        }
        var server = PilotServerOf(session.McpServers);
        if (server is null)
        {
            return;
        }
        if (string.Equals(server.Status, "failed", StringComparison.OrdinalIgnoreCase))
        {
            RaiseToolsCard(ServerFailedTitle,
                "Claude Code could not connect the pilot MCP server to the watchtower's session, so it has none of pilot's tools (mcp__pilot__answer and the rest) "
                + "and cannot press a card. Its server did not connect: check the node is up and that pilot's MCP server starts (pilot-node setup shows the mcp check). "
                + "Until it does, press the cards yourself. This card closes once a start of the watchtower lists every tool.");
            return;
        }
        if (!string.Equals(server.Status, "connected", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var missing = MissingTools(Briefs.WatchtowerRules(Name, Pilot, options.Machine, stream: Streams is not null, autopilot: Models.Autopilot), session.Tools);
        if (missing.Count == 0)
        {
            if (session.Tools is { Count: > 0 })
            {
                state.CloseCardsAbout(ToolsSubject, "a start of the watchtower lists every tool its rules name", CardKinds.WatchtowerToolsMissing);
            }
            return;
        }
        var shown = string.Join(", ", missing.Select(m => $"`{m}`"));
        var denies = DenyRulesNaming(missing);
        var it = missing.Count == 1 ? "it" : "them";
        // A deny may explain only some of the missing tools; the card then says which it removed and that none was found for the rest.
        var unexplained = missing.Where(m => denies?.Any(d => ClaudePermissions.RemovesTool(d, m)) != true).ToList();
        var removed = unexplained.Count == 0 ? it : string.Join(", ", missing.Except(unexplained).Select(m => $"`{m}`"));
        var cause = denies switch
        {
            { Count: > 0 } => $"Claude Code removed {removed} because of a deny rule in your Claude Code settings: permissions.deny holds {string.Join(", ", denies.Select(d => $"`{d}`"))}."
                + (unexplained.Count == 0 ? "" : $" No deny rule there covers {string.Join(", ", unexplained.Select(m => $"`{m}`"))}."),
            null => $"The node could not read your Claude Code settings file, so it cannot say why {it} {(missing.Count == 1 ? "is" : "are")} missing. A permissions.deny rule there is the usual cause.",
            _ => $"No deny rule naming {it} was found in your user settings file (~/.claude/settings.json). Look for one in the project's .claude/settings.json or settings.local.json or in managed settings, or the installed pilot may not have {it}.",
        };
        RaiseToolsCard(
            missing.Count == 1 ? $"The watchtower lacks its {ShortName(missing[0])} tool" : $"The watchtower lacks {missing.Count} of its tools",
            $"The watchtower's rules tell it to use {shown}, and its session does not have {(missing.Count == 1 ? "it" : "them")}, so it cannot press a card with {(missing.Count == 1 ? "it" : "them")}. "
            + $"{cause} "
            + $"Your choice: remove {(denies is { Count: > 0 } ? "that deny" : "the cause")} so the watchtower can press, or keep it and press those cards yourself (dismissing this card brings it back after a day). The node never removes a deny. "
            + "This card closes once a start of the watchtower lists every tool.");
    }

    private static string ShortName(string tool) => tool.StartsWith(ToolPrefix, StringComparison.Ordinal) ? tool[ToolPrefix.Length..].Replace('_', ' ') : tool;

    // The deny rules of the user's settings that remove one of the missing tools (by name, by glob or with the whole server); empty when the file was read and holds none;
    // null when it could not be read, so the card says that in general words.
    private IReadOnlyList<string>? DenyRulesNaming(IReadOnlyList<string> missing)
    {
        if (Profile is not { } profile)
        {
            return null;
        }
        try
        {
            var file = Path.Combine(profile.Root, "settings.json");
            var text = File.Exists(file) ? File.ReadAllText(file) : "";
            return [.. ClaudePermissions.Shadowed(text).Where(r => missing.Any(m => ClaudePermissions.RemovesTool(r, m)))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // One open card per node, updated in place when its words change (a tool added or lifted), never a new one per restart.
    private void RaiseToolsCard(string title, string detail)
    {
        var card = state.RaiseCard(CardBin.ForYou, CardKinds.WatchtowerToolsMissing, ToolsSubject, title, detail,
            [new CardChoice { Label = "Press them myself", Verb = Verbs.Dismiss, Target = "" }]);
        if (card.State == CardState.Open && (card.Title != title || card.Detail != detail))
        {
            state.UpdateCard(card.Id, title, detail, card.Choices, card.Link);
        }
        LogStream($"the watchtower's tools: {title}");
    }
}
