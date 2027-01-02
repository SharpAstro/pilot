using System.CommandLine;
using System.Globalization;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

public static partial class PilotCommand
{
    /// <summary>A command that does not go where <c>--node</c> says: the MCP server offers its tool no node and runs it on this machine's own (#2023).</summary>
    internal abstract class OwnNodeCommand(string name, string description) : Command(name, description);

    /// <summary>A command about this machine only (its LAN, what it holds, its window): <c>ThisMachine</c> makes its action, which refuses a <c>--node</c> that names another.</summary>
    internal sealed class ThisMachineCommand(string name, string description) : OwnNodeCommand(name, description);

    /// <summary>A command that names its node in an argument: <c>NamedNode</c> makes its action, which refuses a <c>--node</c> that names another.</summary>
    internal sealed class NamedNodeCommand(string name, string description) : OwnNodeCommand(name, description);

    /// <summary>
    /// What every command group of <see cref="Build"/> shares: the options every command takes, the helpers that send a command
    /// to the node and write what it says, and the invocation's own state (who is asking, where, with which request id). A
    /// group's part (<c>PilotCommand.&lt;Group&gt;.cs</c>) adds a method that makes that group's commands.
    /// </summary>
    private sealed partial class BuildContext
    {
        private readonly string cwd;
        // Where a design this node does not hold is looked for (#1502): the other nodes this CLI holds grants for; a test hands a fixed list.
        private readonly DesignPeerSource designPeers;
        // Where a person at this terminal answers a question; null when the host has none.
        private readonly TextReader? prompt;
        // Everything a command prints goes through these, which leave out what a terminal would act on: a line may hold what another machine wrote, or anybody on GitHub.
        private readonly PlainWriter output;
        private readonly PlainWriter replyOutput;
        // The host's own, for what its renderer draws.
        private readonly TextWriter drawn;
        // The other node a command targets (for ?node= in the reply lines' card links); set by the action that runs, null for this node.
        private string? replyNode;
        private readonly PlainWriter error;
        private readonly string who;
        private readonly bool bySession;
        // Whether an assistant sends the commands, as the environment or the host says it, or as this machine's node saw it (SeeWhoSpeaksAsync).
        private bool byAgent;
        private readonly string? sessionId;
        private readonly RichOutput? rich;
        // Where a command hands pictures to its host (the MCP server); null for the CLI, which prints and draws them itself.
        private readonly PictureSink? pictures;
        private readonly string requestId;
        private readonly TimeSpan deadline;
        // How long a refused connect is waited on (a node restarting); the command's own deadline counts from the attempt that is answered.
        private readonly NodeWait nodeWait;
        // The clock a command waits on: the node wait's, and a session wait's budget (#1601), so a test moves the time it waits for.
        private readonly TimeProvider clock;
        // Where the wait's "waiting for it" line goes: the error writer, unless the host keeps it apart (the MCP server does).
        private readonly Func<string, Task> waitingSaid;
        // This machine's node socket as given (--node-socket), where a command sent to another node names its sender. Set by the
        // action that runs, and read by every command group's Send, so it is held here and never copied.
        private string? hereSocket;
        internal readonly Option<string?> socket;
        internal readonly Option<string?> node;
        internal readonly Option<string> outputFormat;
        // The flight's code: the flight commands and the leg commands add this one argument to each of theirs.
        private readonly Argument<string> code = new("code") { Description = "The flight's code, as TIA1611" };

        public BuildContext(string cwd, TextWriter output, TextWriter error, string who, bool bySession, bool? agent, string? sessionId, RichOutput? rich, string? requestId, TimeSpan? commandTimeout, PictureSink? pictures = null, TimeSpan? nodeWait = null, TimeProvider? nodeClock = null, NodeWaitSink? waiting = null, bool terminalLinks = false, DesignPeerSource? designPeers = null, TextReader? prompt = null)
        {
            this.designPeers = designPeers ?? DesignPeers.Held;
            this.prompt = prompt;
            this.pictures = pictures;
            this.nodeWait = new NodeWait(nodeWait ?? NodeWait.DefaultBudget, time: nodeClock);
            clock = nodeClock ?? TimeProvider.System;
            waitingSaid = waiting is null ? line => error.WriteLineAsync(line) : line => waiting(line);
            this.cwd = cwd;
            drawn = output;
            this.output = new PlainWriter(output);
            // Where the node's reply lines go: card ids in them are OSC 8 links when the host says its terminal takes them, else the output itself. The links are pilot's own, so they are made of the plain line.
            replyOutput = terminalLinks ? new PlainWriter(new CardLinkWriter(output, () => replyNode)) : this.output;
            this.error = new PlainWriter(error);
            this.who = who;
            this.bySession = bySession;
            this.rich = rich;
            deadline = commandTimeout ?? DefaultCommandTimeout;
            // One id per invocation, so the timeout message can name it for a retry (PILOT_REQUEST_ID) that the node dedupes.
            this.requestId = requestId ?? NewRequestId();
            byAgent = IsAgent(bySession, agent);
            this.sessionId = sessionId ?? Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID");
            socket = new Option<string?>("--node-socket")
            {
                Description = "The node's socket; else PILOT_NODE_SOCKET, else this user's default",
                Recursive = true,
            };
            node = new Option<string?>("--node")
            {
                Description = "A node on the LAN: host:port, or its name (SE1) or host as pilot nodes lists them; else PILOT_NODE, else this machine's. Commands need pilot connect first. connect, nodes and gui overlaps are about this machine only and refuse another machine's",
                Recursive = true,
            };
            outputFormat = new Option<string>("--output-format")
            {
                Description = "auto (rich on a terminal that shows Sixel, else plain), rich, markdown or plain; status, cards, repos, prs and summary take it",
                Recursive = true,
                DefaultValueFactory = _ => "auto",
            };
            outputFormat.AcceptOnlyFromAmong("auto", "rich", "markdown", "md", "plain", "text");
        }

        // Every action talks to the node the same way: a refusal is exit 1, a usage problem found late 2, no node 3.
        // With worksWithoutNode, this machine's own name is this machine's even where no node runs to say so.
        Command Action(Command command, Func<ParseResult, NodeClient, CancellationToken, Task<int>> run, bool worksWithoutNode = false)
        {
            command.SetAction(async (parseResult, ct) =>
            {
                // A socket named and no node is this machine's, whatever PILOT_NODE says: how the MCP server, the GUI and the TUI
                // hand a command the node they resolved, so the variable cannot send it elsewhere.
                var (target, here, unknown) = parseResult.GetValue(node) is null && parseResult.GetValue(socket) is not null
                    ? (null, true, null)
                    : worksWithoutNode && IsOwnName(parseResult.GetValue(node)) ? (null, true, null)
                    : await NodeTargets.ResolveAsync(parseResult.GetValue(node), ct, socket: parseResult.GetValue(socket), byName: true, discover: PeerDiscoveryOverride);
                if (unknown is not null)
                {
                    await error.WriteLineAsync($"pilot: {unknown}");
                    return 2;
                }
                return await OnNodeAsync(parseResult, target, here, run, ct);
            });
            return command;
        }

        // Runs run against the node an action resolved, with what every command says when that node does not answer it.
        private async Task<int> OnNodeAsync(ParseResult parseResult, string? target, bool here, Func<ParseResult, NodeClient, CancellationToken, Task<int>> run, CancellationToken ct)
        {
            hereSocket = parseResult.GetValue(socket);
            resolvedHere = here;
            // Card ids are per node: the reply lines' links carry ?node= when --node names another node, as card open's do.
            replyNode = OtherNode(parseResult);
            using var client = await NodeTargets.ConnectAsync(target, hereSocket, ct, here: here, discover: PeerDiscoveryOverride);
            await SeeWhoSpeaksAsync(client, ct);
            try
            {
                // A refused connect is waited on with the same request id; the deadline of each attempt counts from its own start.
                return await nodeWait.RunAsync(client.SocketPath, client.IsRemote, token => run(parseResult, client, token), waitingSaid, ct);
            }
            catch (UsageException ex)
            {
                await error.WriteLineAsync($"pilot: {ex.Message}");
                return 2;
            }
            catch (CommandTimeoutException ex)
            {
                await error.WriteLineAsync($"pilot: {ex.Message} (to retry it safely, set {RequestIdVariable}={requestId})");
                return ExitTimedOut;
            }
            catch (Exception ex) when (SealedRefusedException.In(ex) is { } refused)
            {
                await error.WriteLineAsync($"pilot: {refused.Message.TrimEnd('.')}{(refused.NamesAnother ? " (pilot connect <address>)" : $". To pair again: pilot connect {refused.At ?? client.SocketPath}")}");
                return 3;
            }
            catch (Exception ex) when (NotPairedException.In(ex) is { } unpaired)
            {
                await error.WriteLineAsync($"pilot: {unpaired.Message}. To pair: pilot connect {client.SocketPath}");
                return 3;
            }
            catch (Exception ex) when (RemoteWayException.In(ex) is { } remotely)
            {
                await error.WriteLineAsync($"pilot: {remotely.Message}");
                return 3;
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Net.Sockets.SocketException or IOException or System.Net.WebSockets.WebSocketException)
            {
                await error.WriteLineAsync($"pilot: no node answers on {client.SocketPath} ({ex.Message}); start it with pilot-gui or pilot-node");
                return 3;
            }
        }

        // A command about this machine only: an explicit --node that names another is refused before anything is done, and PILOT_NODE is not looked at.
        Command ThisMachine(ThisMachineCommand command, Func<ParseResult, CancellationToken, Task<int>> run)
        {
            command.SetAction(async (parseResult, ct) =>
            {
                if (parseResult.GetValue(node) is { } named && !IsOwnName(named))
                {
                    var (target, here, unknown) = await NodeTargets.ResolveAsync(named, ct, socket: parseResult.GetValue(socket), byName: true, discover: PeerDiscoveryOverride);
                    if (unknown is not null)
                    {
                        await error.WriteLineAsync($"pilot: {unknown}");
                        return 2;
                    }
                    if (!here)
                    {
                        await error.WriteLineAsync($"pilot: pilot {PathOf(command)} is about this machine only: run it on {CalledNode(named, target)}");
                        return 2;
                    }
                }
                hereSocket = parseResult.GetValue(socket);
                return await run(parseResult, ct);
            });
            return command;
        }

        // The same, for one that talks to this machine's node.
        Command ThisMachine(ThisMachineCommand command, Func<ParseResult, NodeClient, CancellationToken, Task<int>> run) =>
            ThisMachine(command, (parseResult, ct) => OnNodeAsync(parseResult, null, true, run, ct));

        // A command that names its node in an argument (as --node takes it): a --node that names another node is refused before anything is sent.
        // It then runs on that node as every command does (OnNodeAsync), so it waits out a restart and says what every command says of a node
        // that does not answer. A node below the wire that has these verbs is refused in words.
        Command NamedNode(NamedNodeCommand command, Argument<string> argument, Func<ParseResult, NodeClient, CancellationToken, Task<int>> run)
        {
            command.SetAction(async (parseResult, ct) =>
            {
                hereSocket = parseResult.GetValue(socket);
                var named = parseResult.GetRequiredValue(argument);
                // --node first, as every command looks at it before anything else: one that is no node's address is refused with no LAN listen.
                var asked = parseResult.GetValue(node) is { } given && !string.Equals(given, named, StringComparison.OrdinalIgnoreCase) ? given : null;
                (string? Node, bool Here, string? Why) other = default;
                if (asked is not null)
                {
                    other = await NodeTargets.ResolveAsync(asked, ct, socket: hereSocket, byName: true, discover: PeerDiscoveryOverride);
                    if (other.Why is not null)
                    {
                        await error.WriteLineAsync($"pilot: {other.Why}");
                        return 2;
                    }
                }
                var (target, here, unknown) = await NodeTargets.ResolveAsync(named, ct, socket: hereSocket, byName: true, discover: PeerDiscoveryOverride);
                if (unknown is null && asked is not null && !SameNode((other.Node, other.Here), (target, here)))
                {
                    unknown = $"pilot {PathOf(command)} names {PlainText.Line(named, 80)} and --node names {PlainText.Line(asked, 80)}, which is another node: name the node once";
                }
                if (unknown is not null)
                {
                    await error.WriteLineAsync($"pilot: {unknown}");
                    return 2;
                }
                return await OnNodeAsync(parseResult, target, here, async (p, client, token) =>
                {
                    var about = await client.GetNodeAsync(token);
                    // An unpaired node answers who it is, so it is said here what a read of it says, before the write is refused.
                    if (client.IsUnpaired)
                    {
                        throw new NotPairedException($"this machine is not paired with the node at {client.SocketPath}");
                    }
                    if (NodeLabelsWire.WireProblem(about) is { } old)
                    {
                        throw new UsageException(old);
                    }
                    return await run(p, client, token);
                }, ct);
            });
            return command;
        }

        // Whether two resolved targets are one node: both this machine's, or one address, or one node's name (which a held address carries).
        private static bool SameNode((string? Node, bool Here) a, (string? Node, bool Here) b)
        {
            if (a.Here || b.Here)
            {
                return a.Here && b.Here;
            }
            if (!NodeClient.IsEndpoint(a.Node ?? "", out var first, out var firstName) || !NodeClient.IsEndpoint(b.Node ?? "", out var second, out var secondName))
            {
                return false;
            }
            var held = NodeTargets.Held();
            firstName ??= held.At(first)?.Name;
            secondName ??= held.At(second)?.Name;
            return string.Equals(first, second, StringComparison.OrdinalIgnoreCase)
                || firstName is not null && string.Equals(firstName, secondName, StringComparison.OrdinalIgnoreCase);
        }

        // What the other node is called: its name where one is known, else --node as given.
        private static string CalledNode(string named, string? target) =>
            target is not null && NodeClient.IsEndpoint(target, out _, out var name) && name is not null ? name : PlainText.Line(named, 80);

        // A command's words after pilot, as nodes add.
        private static string PathOf(Command command)
        {
            var words = new Stack<string>();
            for (Command? at = command; at is not null and not RootCommand; at = at.Parents.OfType<Command>().FirstOrDefault())
            {
                words.Push(at.Name);
            }
            return string.Join(' ', words);
        }

        // Whether the node named (--node, else PILOT_NODE) is this machine by the name it has with no node answering; a pairing held under that name comes first.
        private static bool IsOwnName(string? named)
        {
            var target = named ?? Environment.GetEnvironmentVariable(NodeTargets.EnvironmentVariable);
            return target is { Length: > 0 } && string.Equals(target, NodeTargets.OwnName(null), StringComparison.OrdinalIgnoreCase) && NodeTargets.Held().ByName(target) is null;
        }

        // Another machine's node cannot see who sends it a command, so it goes by what the command says. This machine's node can look at this very process, as it does for its own commands, and is asked. Where it does not say (none
        // answers, or an older one) the command goes out as an assistant's: an assistant can leave out what the environment says of it, and could see to it that no node answers here.
        private async Task SeeWhoSpeaksAsync(NodeClient client, CancellationToken ct)
        {
            if (!client.IsRemote || !bySession || byAgent)
            {
                return;
            }
            var seen = await NodeClient.SeesAssistantAsync(NodeSocket.Resolve(hereSocket), ct);
            (byAgent, speakerUnknown) = (seen != false, seen is null);
        }

        // Said after the first command that went out so, as its answer may be a card on the other machine where a person expected it done.
        private bool speakerUnknown;

        // Who a command is from: the Claude session running this host when it may be one, else the host; a leg's worker
        // or a flight's reviewer when the plane says so, as they are named already.
        async Task<int> Send(NodeClient client, string verb, string target, string[] args, string sender, CancellationToken ct, string? why = null, string? attachment = null, TimeSpan? deadline = null, string? settledBy = null)
        {
            var exit = await SendAsync(client, hereSocket, verb, target, args, sender, bySession && sender == who, byAgent, why, cwd, sessionId, replyOutput, requestId, deadline ?? this.deadline, ct, attachment, settledBy);
            if (speakerUnknown)
            {
                speakerUnknown = false;
                await error.WriteLineAsync("pilot: this machine's node did not say who is at this terminal, so the command went out as an assistant's, and what only a person may do is asked on a card there (start the node here: pilot-node)");
            }
            return exit;
        }

        // A dry run that runs to the end can take minutes on a large cache (PIL1114), so node maintenance waits longer than the default; a longer
        // deadline given to the whole CLI (commandTimeout) still wins.
        private TimeSpan MaintenanceDeadline => MaintenanceListing.Deadline(deadline);

        // What to print after "refused: " for a read that this CLI knows to be open to a paired machine: a node that keeps it to itself is older, which is said with
        // its name, its version and the update. Never answered from this machine instead (#2023).
        // A route that a node from before it lacks answers 404 there, which a read with nothing of its own to be missing says with routeMayBeMissing.
        async Task<string> ReadRefusalAsync<T>(ParseResult parseResult, NodeClient client, ResponseEnvelope<T> refused, CancellationToken ct, bool routeMayBeMissing = false)
        {
            if (refused.Error != NodeWire.HereOnly && !(routeMayBeMissing && refused.StatusCode == 404) || OtherNode(parseResult) is not { } other)
            {
                return refused.Error ?? "the node gave no reason";
            }
            var version = "";
            try
            {
                version = (await client.GetNodeAsync(ct)).Version;
            }
            catch (HttpRequestException)
            {
                // The version is one word more: the node's name and the update are what matter.
            }
            return $"the node {other} is older than this command{(version.Length > 0 ? $" (it runs pilot {version})" : "")} and keeps this read to itself: update it with pilot update --node {other}";
        }

        // What an assistant says it acted on, for the commands that are the person's alone (merge, land, a setting, setup, an
        // update) and a card's answer or dismissal: the node keeps it in the black box and on the card it raises
        // or the Handled line it leaves.
        private readonly Option<string?> actingOn = new Option<string?>("--why") { Description = "The message you are acting on, in your words: recorded with a command only the person may do, whose card or Handled line shows it. An override (leg finish accepted, review pass over a reviewer's changes, Pass with notes, create --anyway, merge as it is) takes it in your own words naming the evidence (a job id, a commit, a card), or the node refuses it" };

        Argument<string> Arg(string name, string description) => new(name) { Description = description };

        Argument<string[]> Words(string name, string description, bool required = true) =>
            new(name) { Description = description, Arity = required ? ArgumentArity.OneOrMore : ArgumentArity.ZeroOrMore };

        string Join(ParseResult parseResult, Argument<string[]> words) => string.Join(' ', parseResult.GetValue(words) ?? []);

        // What --output-format asks for: plain text, the Markdown source, or (auto and rich) the Markdown rendered by the
        // host's RichOutput, which says false when auto settles on plain. A host with none has no terminal: auto is plain
        // there and rich the source.
        Task WriteAsync(string? format, Func<string> plain, Func<string> markdown) => WriteAsync(format, plain, _ => markdown());

        // The same, where the Markdown builder is told whether the terminal renders links (rich output only: markdown and plain keep the bare text).
        // files is what the builder names of this machine's own files, filled as it builds (RichOutput).
        Task WriteAsync(string? format, Func<string> plain, Func<bool, string> markdown, HashSet<string>? files = null) => WriteAsync(format, plain, links => Task.FromResult(markdown(links)), files ?? []);

        // The same, for a text that takes something to make, which is done only where the text is shown.
        async Task WriteAsync(string? format, Func<string> plain, Func<bool, Task<string>> markdown, HashSet<string> files)
        {
            switch (format)
            {
                case "markdown" or "md":
                    await output.WriteAsync(await markdown(false));
                    return;
                case "auto" or null when rich is null:
                case "plain" or "text":
                    await output.WriteAsync(plain());
                    return;
                case "rich" when rich is null:
                    await output.WriteAsync(await markdown(false));
                    return;
            }
            if (rich is null || !await rich(format ?? "auto", async () => PlainText.Of(await markdown(true)), files, drawn, error))
            {
                await output.WriteAsync(plain());
            }
        }

        // A leg command names its leg with --leg, or is run from the plane and finds it.
        private readonly Option<string?> leg = new Option<string?>("--leg") { Description = "The leg, <code>/<leg>; inside a plane, its flying leg" };

        async Task<int> OnLeg(ParseResult parseResult, NodeClient client, string verb, Func<string, string[]> args, CancellationToken ct, string? why = null)
        {
            var named = parseResult.GetValue(leg);
            var (target, sender) = named is not null ? (Verbs.FlightTargetPrefix + named, who) : LegHere(await SnapshotAsync(client, ct), cwd, who, verb == Verbs.ValidateLeg);
            return await Send(client, verb, target, args(target), sender, ct, why);
        }
    }
}
