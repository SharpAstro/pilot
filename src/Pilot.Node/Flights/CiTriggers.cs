using System.Text.RegularExpressions;

namespace Pilot.Node.Flights;

/// <summary>
/// PIL987: what makes a workflow run, read from one workflow file's <c>on:</c> as plain text (no YAML dependency, as <see cref="CiShape"/>): its events
/// and, for <c>push</c> and <c>pull_request</c>, their <c>branches</c> and <c>branches-ignore</c> filters. Read are the scalar (<c>on: push</c>), the inline list
/// (<c>on: [push, pull_request]</c>), the list and the map forms, each filter inline (<c>[main, 'release/**']</c>) or as a list. A flow map
/// (<c>on: { push: ... }</c>) is not read: it names no event here.
/// </summary>
public static partial class CiTriggers
{
    /// <summary>One event of <c>on:</c>. <paramref name="Branches"/> and <paramref name="BranchesIgnore"/> are null when the file names no such filter.</summary>
    public sealed record Trigger(string Event, IReadOnlyList<string>? Branches = null, IReadOnlyList<string>? BranchesIgnore = null);

    /// <summary>The events of <paramref name="workflow"/>'s <c>on:</c>, in file order; empty when it has none or none is readable.</summary>
    public static IReadOnlyList<Trigger> Read(string workflow)
    {
        var lines = workflow.Split('\n').Select(l => (Text: StripComment(l.TrimEnd('\r')), Raw: l)).Select(l => (l.Text, Indent: l.Text.Length - l.Text.TrimStart().Length)).ToList();
        var at = lines.FindIndex(l => l.Indent == 0 && OnKey().IsMatch(l.Text));
        if (at < 0)
        {
            return [];
        }
        var rest = OnKey().Match(lines[at].Text).Groups["rest"].Value.Trim();
        if (rest.Length > 0)
        {
            return [.. Items(rest).Select(e => new Trigger(e))];
        }
        var block = new List<(string Text, int Indent)>();
        for (var i = at + 1; i < lines.Count; i++)
        {
            if (lines[i].Text.Trim().Length == 0)
            {
                continue;
            }
            if (lines[i].Indent == 0)
            {
                break;
            }
            block.Add(lines[i]);
        }
        if (block.Count == 0)
        {
            return [];
        }
        var top = block[0].Indent;
        if (block[0].Text.TrimStart().StartsWith('-'))
        {
            return [.. block.Where(l => l.Indent == top && l.Text.TrimStart().StartsWith('-')).Select(l => new Trigger(Unquote(l.Text.TrimStart()[1..].Trim())))];
        }
        var triggers = new List<Trigger>();
        for (var i = 0; i < block.Count; i++)
        {
            if (block[i].Indent != top || KeyLine().Match(block[i].Text) is not { Success: true } key)
            {
                continue;
            }
            var end = i + 1;
            while (end < block.Count && block[end].Indent > top)
            {
                end++;
            }
            triggers.Add(WithFilters(Unquote(key.Groups["key"].Value), block.Skip(i + 1).Take(end - i - 1).ToList()));
        }
        return triggers;
    }

    private static Trigger WithFilters(string name, List<(string Text, int Indent)> config)
    {
        IReadOnlyList<string>? branches = null, ignore = null;
        if (config.Count > 0)
        {
            var level = config[0].Indent;
            for (var i = 0; i < config.Count; i++)
            {
                if (config[i].Indent != level || KeyLine().Match(config[i].Text) is not { Success: true } key || Unquote(key.Groups["key"].Value) is not ("branches" or "branches-ignore"))
                {
                    continue;
                }
                var filter = Unquote(key.Groups["key"].Value);
                List<string> values = key.Groups["rest"].Value.Trim() is { Length: > 0 } inline
                    ? Items(inline)
                    : [.. config.Skip(i + 1).TakeWhile(l => l.Indent > level).Where(l => l.Text.TrimStart().StartsWith('-')).Select(l => Unquote(l.Text.TrimStart()[1..].Trim()))];
                if (filter == "branches")
                {
                    branches = values;
                }
                else
                {
                    ignore = values;
                }
            }
        }
        return new Trigger(name, branches, ignore);
    }

    /// <summary>
    /// Whether <paramref name="workflow"/> runs on a push to <paramref name="branch"/> or on a pull request from it into <paramref name="baseBranch"/>: a <c>push</c>
    /// whose filters let <paramref name="branch"/> through, or a <c>pull_request</c> whose filters (which name the pull request's base) let
    /// <paramref name="baseBranch"/> through. With <paramref name="baseBranch"/> null a <c>pull_request</c> filter is taken to let it through.
    /// </summary>
    public static bool TriggersOn(string workflow, string branch, string? baseBranch = null) =>
        Read(workflow).Any(t => t.Event switch
        {
            "push" => Passes(t, branch),
            "pull_request" => baseBranch is null || Passes(t, baseBranch),
            _ => false,
        });

    /// <summary>Whether the trigger's <c>branches</c> and <c>branches-ignore</c> let <paramref name="branch"/> through; a <c>!pattern</c> in <c>branches</c> takes it out again.</summary>
    public static bool Passes(Trigger trigger, string branch)
    {
        if (trigger.BranchesIgnore is { } ignore && ignore.Any(p => Glob(p, branch)))
        {
            return false;
        }
        if (trigger.Branches is not { } branches)
        {
            return true;
        }
        var passes = false;
        foreach (var pattern in branches)
        {
            if (pattern.StartsWith('!'))
            {
                passes &= !Glob(pattern[1..], branch);
            }
            else if (Glob(pattern, branch))
            {
                passes = true;
            }
        }
        return passes;
    }

    // GitHub's filter patterns: * is any run of characters but /, ** any run, ? one character but /; the rest is literal.
    private static bool Glob(string pattern, string name) =>
        Regex.IsMatch(name, "^" + Regex.Escape(pattern).Replace(@"\*\*", "\u0001", StringComparison.Ordinal).Replace(@"\*", "[^/]*", StringComparison.Ordinal).Replace(@"\?", "[^/]", StringComparison.Ordinal).Replace("\u0001", ".*", StringComparison.Ordinal) + "$", RegexOptions.CultureInvariant);

    // "push", "[push, pull_request]" or "[main, 'release/**']": its items, unquoted.
    private static List<string> Items(string text) =>
        [.. text.Trim().TrimStart('[').TrimEnd(']').Split(',').Select(i => Unquote(i.Trim())).Where(i => i.Length > 0)];

    private static string Unquote(string text) => text.Length >= 2 && text[0] is '\'' or '"' && text[^1] == text[0] ? text[1..^1] : text.Trim('\'', '"');

    // A comment starts at a # that is at the line's start or follows a space, outside quotes.
    private static string StripComment(string line)
    {
        char? quote = null;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote is { } q)
            {
                quote = c == q ? null : q;
            }
            else if (c is '\'' or '"')
            {
                quote = c;
            }
            else if (c == '#' && (i == 0 || line[i - 1] == ' '))
            {
                return line[..i].TrimEnd();
            }
        }
        return line.TrimEnd();
    }

    [GeneratedRegex(@"^(?:on|""on""|'on')\s*:(?<rest>.*)$")]
    private static partial Regex OnKey();

    [GeneratedRegex(@"^\s*(?<key>""[^""]+""|'[^']+'|[A-Za-z0-9_.-]+)\s*:(?<rest>.*)$")]
    private static partial Regex KeyLine();
}
