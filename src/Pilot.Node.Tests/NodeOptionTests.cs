using System.CommandLine;
using System.CommandLine.Completions;
using System.Text.RegularExpressions;
using Pilot.Commands;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// No command takes <c>--node</c> and ignores it (#2023). Every command of the tree is run with a node that is no node's address, which is refused at once with no socket opened and
/// no LAN listened to; a command that does not look at <c>--node</c> does not say so and fails here. What the walk cannot see is held by the sources and by the list of the commands
/// that are about this machine only.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed partial class NodeOptionTests
{
    private const string NoAddress = "DE1:nonsense";

    // It passes --node on to the server it starts, which resolves it per call.
    private static readonly string[] PassesItOn = ["mcp"];

    private static readonly string[] ThisMachineOnly = ["connect", "gui overlaps", "nodes", "nodes add", "nodes remove"];

    private static readonly string[] NamesItsNode = ["node label", "node taint"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RootCommand Tree() => PilotCommand.Build(Path.GetTempPath(), TextWriter.Null, TextWriter.Null, agent: false);

    // Every command with an action, hidden ones too, with the chain that leads to it.
    private static IEnumerable<Command[]> Commands(Command command, Command[] chain)
    {
        foreach (var sub in command.Subcommands)
        {
            Command[] at = [.. chain, sub];
            if (sub.Action is not null)
            {
                yield return at;
            }
            foreach (var below in Commands(sub, at))
            {
                yield return below;
            }
        }
    }

    private static string PathOf(Command[] chain) => string.Join(' ', chain.Select(c => c.Name));

    private static string Sample(Type type, IEnumerable<CompletionItem> completions) =>
        completions.Select(c => c.Label).FirstOrDefault() ?? (type == typeof(int) || type == typeof(int?) || type == typeof(double?) ? "1" : "x");

    // The command's words, each command's required options and arguments after its name.
    private static string[] Words(Command[] chain)
    {
        var words = new List<string>();
        foreach (var command in chain)
        {
            words.Add(command.Name);
            foreach (var option in command.Options.Where(o => o.Required))
            {
                words.Add(option.Name);
                words.Add(Sample(option.ValueType, option.GetCompletions(CompletionContext.Empty)));
            }
            words.AddRange(command.Arguments.Where(a => a.Arity.MinimumNumberOfValues > 0)
                .Select(a => Sample(a.ValueType, a.GetCompletions(CompletionContext.Empty))));
        }
        return [.. words];
    }

    [Fact]
    public async Task EveryCommandRefusesANodeThatIsNoAddress()
    {
        var socket = Path.Combine(Path.GetTempPath(), $"pilot-none-{Guid.NewGuid():N}.sock");
        var walked = Commands(Tree(), []).Where(chain => !PassesItOn.Contains(PathOf(chain))).ToList();
        walked.Count.ShouldBeGreaterThan(50);
        var ignored = new List<string>();
        foreach (var chain in walked)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var exit = await PilotCommand.RunAsync(["--node-socket", socket, "--node", NoAddress, .. Words(chain)], Path.GetTempPath(), output, error, Ct, agent: false);
            if (exit != 2 || !error.ToString().Contains("is no node's address", StringComparison.Ordinal) || output.ToString().Length > 0)
            {
                ignored.Add($"{PathOf(chain)}: exit {exit}: {error}{output}");
            }
        }
        ignored.ShouldBeEmpty("these commands did not look at --node before anything else");
    }

    [Fact]
    public void TheCommandsThatDoNotGoWhereNodeSaysAreTheseAndComeOnTheListByHand()
    {
        var commands = Commands(Tree(), []).ToList();

        commands.Where(c => c[^1] is PilotCommand.ThisMachineCommand).Select(PathOf).Order(StringComparer.Ordinal).ShouldBe(ThisMachineOnly);
        commands.Where(c => c[^1] is PilotCommand.NamedNodeCommand).Select(PathOf).Order(StringComparer.Ordinal).ShouldBe(NamesItsNode);
    }

    [Fact]
    public void OnlyTheHelpersSetACommandsActionAndNoActionThrowsItsClientAway()
    {
        var folder = Path.Combine(Src(), "Pilot.Commands");
        var sources = Directory.EnumerateFiles(folder, "*.cs").ToDictionary(f => Path.GetFileName(f), File.ReadAllText);

        // mcp passes --node on; the helpers of PilotCommand.Context.cs resolve it (Action, ThisMachine, NamedNode).
        var setting = sources.SelectMany(file => SetsAction().Matches(file.Value).Select(m => $"{file.Key}: {m.Groups[1].Value}")).Order(StringComparer.Ordinal);
        setting.ShouldBe(["PilotCommand.Context.cs: command", "PilotCommand.Context.cs: command", "PilotCommand.Context.cs: command", "PilotCommand.Node.cs: mcp"]);
        sources.Where(file => DiscardsItsClient().IsMatch(file.Value)).Select(file => file.Key)
            .ShouldBeEmpty("an action that throws away the node's client runs somewhere else than --node says");
    }

    private static string Src()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Pilot.slnx")))
            {
                return Path.Combine(dir.FullName, "src");
            }
        }
        throw new InvalidOperationException("no folder holding src/Pilot.slnx above the test's directory");
    }

    [GeneratedRegex(@"(\w+)\.SetAction\(")]
    private static partial Regex SetsAction();

    // An action's callback: what it parsed, the node's client, and the token it is given last.
    [GeneratedRegex(@"\(\s*\w+\s*,\s*_\s*,\s*(?:ct|cancellationToken)\s*\)\s*=>")]
    private static partial Regex DiscardsItsClient();
}
