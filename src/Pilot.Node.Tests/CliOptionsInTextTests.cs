using System.CommandLine;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1913: every text the node hands a session (the watchtower's rules and brief, the worker and planner briefs, the node's override
/// refusals) names only options the CLI parses. A session handed an option that does not exist (<c>--outcome</c>) makes one up.
/// </summary>
[Trait("Category", "Invariant")]
public sealed partial class CliOptionsInTextTests
{
    private static readonly RootCommand Root = Pilot.Commands.PilotCommand.Build(Path.GetTempPath(), TextWriter.Null, TextWriter.Null);

    private static readonly Dictionary<string, (string[] Path, Command[] Chain)> Tools = Pilot.Commands.McpServer.Tools(Root);

    private static readonly FlightRow Flight = new()
    {
        Code = "PIL1", Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Branch = "flight/pil1", Worktree = "/r/pilot/.claude/worktrees/pil1",
        Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private static readonly LegRow Leg = new() { Flight = "PIL1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned };

    private static IEnumerable<(string Name, string Text)> Texts()
    {
        yield return ("WatchtowerRules", Briefs.WatchtowerRules("wt", "pilot"));
        yield return ("WatchtowerRules stream", Briefs.WatchtowerRules("wt", "pilot", stream: true));
        yield return ("WatchtowerRules autopilot", Briefs.WatchtowerRules("wt", "pilot", autopilot: true));
        yield return ("WatchtowerRules stream autopilot", Briefs.WatchtowerRules("wt", "pilot", stream: true, autopilot: true));
        yield return ("Briefs.Watchtower", Briefs.Watchtower("wt", [], [], [], "pilot", machine: "DU1"));
        yield return ("Briefs.For", Briefs.For(Flight, Leg, [Leg], cli: "pilot"));
        yield return ("Briefs.Plan", Briefs.Plan(Flight, [Leg], "pilot"));
        foreach (var command in Overrides())
        {
            yield return ($"OverrideIsThePersons {command.Verb}", DecisionSources.OverrideIsThePersons(command));
        }
    }

    private static IEnumerable<CommandRequest> Overrides()
    {
        yield return new CommandRequest { Verb = Verbs.FinishLeg, Target = Verbs.LegTarget("TIA1", "parser"), Args = ["accepted"], Who = "wt" };
        yield return new CommandRequest { Verb = Verbs.Review, Target = Verbs.FlightTarget("TIA1"), Args = ["pass", "ready anyway"], Who = "wt" };
        yield return new CommandRequest { Verb = Verbs.Merge, Target = Verbs.FlightTarget("TIA1"), Args = ["x", "y", LegCommander.MergeAsIs], Who = "wt" };
    }

    /// <summary>Text with each quoted run removed, so a quoted word is never read as an option.</summary>
    private static string WithoutQuotes(string text) => Quoted().Replace(text, " ");

    [GeneratedRegex("\"[^\"]*\"|'[^']*'")]
    private static partial Regex Quoted();

    /// <summary>What a command written in a text names: the command's chain, the text it was read from and the options after it.</summary>
    private sealed record Named(string Command, Command[] Chain, List<string> Options, bool Unknown = false);

    private static IEnumerable<Named> CommandsIn(string text)
    {
        foreach (var raw in text.Split(['\r', '\n']))
        {
            // Each backtick span is one command line; a line with no span is prose.
            var parts = raw.Split('`');
            for (var i = 1; i < parts.Length; i += 2)
            {
                var tokens = WithoutQuotes(parts[i]).Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                for (var at = 0; at < tokens.Length; at++)
                {
                    if (tokens[at].StartsWith("mcp__pilot__", StringComparison.Ordinal))
                    {
                        var tool = tokens[at]["mcp__pilot__".Length..].TrimEnd('.', ',', ';', ')');
                        if (Tools.TryGetValue(tool, out var found))
                        {
                            yield return new Named(tokens[at], found.Chain, OptionsFrom(tokens, at + 1));
                        }
                        else if (!tool.Contains('<') && !tool.Contains('*'))
                        {
                            // A tool that does not exist is as wrong as an option that does not.
                            yield return new Named(tokens[at], [], [], Unknown: true);
                        }
                    }
                    else if (tokens[at] == "pilot")
                    {
                        var chain = new List<Command>();
                        var scope = (Command)Root;
                        var next = at + 1;
                        // Options before the subcommand (--node-socket) are read with it.
                        var early = new List<string>();
                        for (; next < tokens.Length; next++)
                        {
                            if (tokens[next].StartsWith("--", StringComparison.Ordinal))
                            {
                                early.AddRange(OptionsFrom([tokens[next]], 0));
                            }
                            else if (scope.Subcommands.FirstOrDefault(c => c.Name == tokens[next]) is { } sub)
                            {
                                chain.Add(sub);
                                scope = sub;
                            }
                            else
                            {
                                break;
                            }
                        }
                        // A known group followed by a word that is none of its subcommands (and not an option, argument or the end) is no command.
                        var group = chain.Count > 0 && scope.Subcommands.Count > 0 && next < tokens.Length
                            && !tokens[next].StartsWith('-') && !tokens[next].StartsWith('<') && !tokens[next].StartsWith('[')
                            && Regex.IsMatch(tokens[next], "^[a-z][a-z-]*$") && scope.Arguments.Count == 0;
                        if (group)
                        {
                            yield return new Named($"pilot {string.Join(' ', chain.Select(c => c.Name))} {tokens[next]}", [], [], Unknown: true);
                        }
                        else if (chain.Count > 0)
                        {
                            yield return new Named($"pilot {string.Join(' ', chain.Select(c => c.Name))}", [.. chain], [.. early, .. OptionsFrom(tokens, next)]);
                        }
                    }
                }
            }
        }
    }

    /// <summary>The <c>--options</c> from a token on, up to a bare <c>--</c> or the next command.</summary>
    private static List<string> OptionsFrom(string[] tokens, int from)
    {
        var options = new List<string>();
        for (var i = from; i < tokens.Length; i++)
        {
            if (tokens[i] == "--" || tokens[i] == "pilot" || tokens[i].StartsWith("mcp__pilot__", StringComparison.Ordinal))
            {
                break;
            }
            foreach (var piece in tokens[i].Split('|'))
            {
                var word = piece.Trim('[', ']', '(', ')', ',', ';', '.');
                if (word.Length > 2 && word.StartsWith("--", StringComparison.Ordinal) && char.IsLetter(word[2]))
                {
                    var eq = word.IndexOf('=');
                    options.Add(eq > 0 ? word[..eq] : word);
                }
            }
        }
        return options;
    }

    private static bool Accepts(Command[] chain, string option)
    {
        bool Has(Option o) => o.Name == option || o.Aliases.Contains(option);
        // Root options are the globals (--node, --node-socket); an ancestor's recursive option is inherited.
        if (Root.Options.Any(Has))
        {
            return true;
        }
        for (var i = 0; i < chain.Length; i++)
        {
            var last = i == chain.Length - 1;
            if (chain[i].Options.Any(o => Has(o) && (last || o.Recursive)))
            {
                return true;
            }
        }
        return false;
    }

    [Fact]
    public void EveryOptionATextNamesIsOneOfItsCommands()
    {
        var wrong = new List<string>();
        var read = 0;
        foreach (var (name, text) in Texts())
        {
            foreach (var named in CommandsIn(text))
            {
                read++;
                if (named.Unknown)
                {
                    wrong.Add($"{name}: `{named.Command}` is no command");
                    continue;
                }
                wrong.AddRange(named.Options.Where(o => !Accepts(named.Chain, o)).Select(o => $"{name}: `{named.Command}` has no option {o}"));
            }
        }
        read.ShouldBeGreaterThan(20);
        wrong.Distinct().ShouldBeEmpty();
    }

    [Fact]
    public void TheReaderFindsAnOptionACommandLacksAndSkipsQuotesAndBareDashes()
    {
        var found = CommandsIn("run `mcp__pilot__leg_finish accepted --outcome x --why \"a --bogus word\"` and `pilot run --node X -- dotnet test --nope`").ToList();

        found.Count.ShouldBe(2);
        CommandsIn("`mcp__pilot__leg_finsh x` and `pilot leg finsh --why a`").Count(n => n.Unknown).ShouldBe(2);
        found[0].Options.ShouldBe(["--outcome", "--why"]);
        Accepts(found[0].Chain, "--why").ShouldBeTrue();
        Accepts(found[0].Chain, "--outcome").ShouldBeFalse();
        found[1].Options.ShouldBe(["--node"]);
    }

    [Fact]
    public void TheFinishLegRefusalsCommandsParseThroughTheRoot()
    {
        var refusal = DecisionSources.OverrideIsThePersons(Overrides().First());
        var spans = refusal.Split('`').Where((_, i) => i % 2 == 1).ToList();
        spans.Count.ShouldBe(2);

        foreach (var span in spans)
        {
            var args = Tokenise(span).ToList();
            if (args[0].StartsWith("mcp__pilot__", StringComparison.Ordinal))
            {
                args = [.. Tools[args[0]["mcp__pilot__".Length..]].Path, .. args.Skip(1)];
            }
            else
            {
                args.RemoveAt(0);
            }
            Root.Parse([.. args]).Errors.Select(e => e.Message).ShouldBeEmpty($"`{span}` does not parse");
        }
    }

    /// <summary>Words of a command line with a quoted run as one word, unquoted, and a <c>&lt;placeholder&gt;</c> filled with a sample.</summary>
    private static IEnumerable<string> Tokenise(string span)
        => Regex.Matches(span, "\"([^\"]*)\"|(\\S+)").Select(m => Placeholder().Replace(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, "sample"));

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Placeholder();

    [Fact]
    public void NoSourceOrDocNamesTheOptionThatDoesNotExist()
    {
        var banned = "--" + "outcome";
        var self = Path.GetFileName(nameof(CliOptionsInTextTests) + ".cs");
        var src = RepoPaths.Src();
        var hits = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".md", StringComparison.Ordinal))
            .Where(f => !f.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .Where(f => Path.GetFileName(f) != self)
            .Where(f => File.ReadAllText(f).Contains(banned, StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(src, f))
            .ToList();

        hits.ShouldBeEmpty();
    }
}
