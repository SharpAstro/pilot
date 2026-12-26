using System.CommandLine;
using System.Globalization;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

public static partial class PilotCommand
{
    /// <summary>What <c>pilot nodes</c> hears the LAN with in place of the real beacon listen: a test's fixed list that opens no socket.</summary>
    internal static NodeTargets.PeerDiscovery? PeerDiscoveryOverride { get; set; }

    /// <summary>A text file's lines, read alongside a writer that still has it open (the log is being appended to).</summary>
    private static async Task<List<string>> ReadLinesAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var lines = new List<string>();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            lines.Add(line);
        }
        return lines;
    }
    private sealed partial class BuildContext
    {
        // How long this machine's own node has to say what it is. Where none runs the connection fails at once, so this is only for a node that is slow, as one on a busy machine is: that one
        // is not to be taken for none, which refuses a node added over SSH and makes a pairing one way.
        private static readonly TimeSpan ThisNodeLimit = TimeSpan.FromSeconds(15);

        // This machine's own node over its socket, for pilot nodes when the LAN beacon does not carry it; null when none answers.
        private async Task<NodeInfo?> ThisNodeAsync(CancellationToken ct)
        {
            try
            {
                using var client = new NodeClient(NodeSocket.Resolve(hereSocket));
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(ThisNodeLimit);
                return await client.GetNodeAsync(limit.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException or System.Text.Json.JsonException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return null;
            }
        }

        // Runs run on the node a named argument names (as --node takes it), refusing in words one below the wire that has the verbs.
        private async Task<int> OnNamedNode(string named, CancellationToken ct, Func<NodeClient, Task<int>> run)
        {
            var (target, here, unknown) = await NodeTargets.ResolveAsync(named, ct);
            if (unknown is not null)
            {
                throw new UsageException(unknown);
            }
            using var client = await NodeTargets.ConnectAsync(target, hereSocket, ct, here: here);
            if (NodeLabelsWire.WireProblem(await client.GetNodeAsync(ct)) is { } old)
            {
                throw new UsageException(old);
            }
            return await run(client);
        }

        /// <summary>
        /// Pairs this machine with the node at <paramref name="target"/>, as pilot connect does: this machine's own node asks (<see cref="Verbs.Pair"/>). The code to type over there is said here, and the one that the other
        /// machine then shows is taken at the terminal the command runs in, else in the pairing's window on this machine; the command waits for that.
        /// </summary>
        /// <param name="sshTarget">What ssh is given for that machine, when <paramref name="target"/> is a forward to it: nobody may be there, so how to type the code there from here is said as well.</param>
        private async Task<int> PairAsync(string target, CancellationToken ct, string? sshTarget = null)
        {
            using var here = new NodeClient(NodeSocket.Resolve(hereSocket));
            try
            {
                var sender = await SenderAsync(here, hereSocket, who, bySession, byAgent, cwd, sessionId, ct);
                var asked = await here.SendAsync(new CommandRequest { Verb = Verbs.Pair, Target = Verbs.NodeTarget, Args = [target], Who = sender, Agent = byAgent }, ct);
                if (asked is not { Success: true, Response.Way: { } id } || (await here.ShowCardAsync(id, ct)).Card is not { Pairing: { Show: { } code } pairing } card)
                {
                    await output.WriteLineAsync($"refused: {asked.Error ?? "this machine's node did not show the pairing it began"}");
                    return 1;
                }
                await output.WriteLineAsync($"asked {pairing.Name} at {target}: type {code} there, where it says that this machine wants to pair");
                if (pairing.Warning is { } warning)
                {
                    await output.WriteLineAsync(warning);
                }
                if (sshTarget is not null)
                {
                    await output.WriteLineAsync($"to type it from here: ssh {sshTarget} pilot connect --code {code.Replace(" ", "", StringComparison.Ordinal)}");
                }
                if (!byAgent && prompt is { } terminal)
                {
                    return await TypeReplyAsync(here, sender, terminal, card, pairing.Name, ct);
                }
                await output.WriteLineAsync($"{pairing.Name} then shows a code of its own, which its person types in pilot's window on this machine");
                while ((await here.ShowCardAsync(id, ct)).Card is { } now)
                {
                    if (now.State == CardState.Closed)
                    {
                        return await SayHowItEndedAsync(now.Outcome);
                    }
                    await Task.Delay(LanAsk.DefaultInterval, clock, ct);
                }
                await output.WriteLineAsync("not paired: this machine's node no longer knows of it");
                return 1;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException or System.Net.WebSockets.WebSocketException)
            {
                await output.WriteLineAsync($"refused: no node answers on this machine, and it is the one that pairs: start it, then ask again ({ex.Message})");
                return 1;
            }
        }

        private const string Paired = "paired";

        private async Task<int> SayHowItEndedAsync(string? outcome)
        {
            var paired = outcome?.StartsWith(Paired, StringComparison.Ordinal) == true;
            await output.WriteLineAsync(paired ? outcome : $"not paired: {outcome}");
            return paired ? 0 : 1;
        }

        // Takes the other machine's code at the terminal until it is right, or the pairing is over; Enter alone stops it.
        private async Task<int> TypeReplyAsync(NodeClient here, string sender, TextReader terminal, CardRow card, string name, CancellationToken ct)
        {
            var id = card.Choices[0].Args[0];
            async Task<ResponseEnvelope<CommandResult>> AnswerAsync(params string[] args) =>
                await here.SendAsync(new CommandRequest { Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [id, .. args], Who = sender, Agent = byAgent }, ct);
            while (true)
            {
                await error.WriteAsync($"Then type the code that {name} shows (Enter alone stops): ");
                await error.FlushAsync(ct);
                // A terminal's read cannot be ended: when the pairing is over first it is left behind, and goes with the program.
                var reading = Task.Run(terminal.ReadLine, CancellationToken.None);
                while (!reading.IsCompleted)
                {
                    if ((await here.ShowCardAsync(card.Id, ct)).Card is { State: CardState.Closed } over)
                    {
                        await error.WriteLineAsync();
                        return await SayHowItEndedAsync(over.Outcome);
                    }
                    await Task.WhenAny(reading, Task.Delay(LanAsk.DefaultInterval, clock, ct));
                    ct.ThrowIfCancellationRequested();
                }
                if ((await reading)?.Trim() is not { Length: > 0 } typed)
                {
                    await AnswerAsync("deny");
                    return await SayHowItEndedAsync("stopped here, and nothing was let in");
                }
                var said = await AnswerAsync("code", typed);
                if (said.Success)
                {
                    return await SayHowItEndedAsync(said.Response?.Way);
                }
                if (said.Response?.Way == RefusalWays.Over)
                {
                    return await SayHowItEndedAsync(said.Error);
                }
                await output.WriteLineAsync(said.Error);
            }
        }

        /// <summary><c>pilot connect --code</c>, on the machine that was asked: types the code of the pairing that waits here, and says the one to type over there.</summary>
        private async Task<int> TypeCodeAsync(string typed, CancellationToken ct)
        {
            using var here = new NodeClient(NodeSocket.Resolve(hereSocket));
            try
            {
                var sender = await SenderAsync(here, hereSocket, who, bySession, byAgent, cwd, sessionId, ct);
                var said = await here.SendAsync(new CommandRequest { Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [Verbs.WaitingAsk, "code", typed], Who = sender, Agent = byAgent }, ct);
                await output.WriteLineAsync(said.Success ? said.Response?.Way : $"refused: {said.Error}");
                return said.Success ? 0 : 1;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException or System.Net.WebSockets.WebSocketException)
            {
                await output.WriteLineAsync($"refused: no node answers on this machine ({ex.Message})");
                return 1;
            }
        }

        /// <summary>
        /// Asks the node behind <paramref name="remote"/> (called <paramref name="name"/>, at <paramref name="target"/>, the forward's end on this machine) for a grant with a token,
        /// as pilot nodes add does: its person allows it on a card there, and the token is kept under <paramref name="name"/> with <paramref name="target"/> as its address.
        /// The card's Allow is also said as the ssh line that answers it from here.
        /// </summary>
        private async Task<int> AskForGrantAsync(NodeClient remote, string target, string name, string sshTarget, HeldGrants held, CancellationToken ct)
        {
            var ownName = NodeTargets.OwnName(await ThisNodeAsync(ct));
            string? answerLine = null;
            var result = await LanAsk.RunAsync(
                target,
                async token =>
                {
                    var asked = await remote.AskGrantAsync(ownName, token);
                    if (asked is not { Success: true, Response: { } ticket })
                    {
                        return new LanAskOffer(null, asked.Error);
                    }
                    // The first choice of the card is its Allow. An older node does not say which card it is.
                    answerLine = "to allow it from here: " + (ticket.Card is { } card
                        ? $"ssh {sshTarget} pilot answer {card} 1"
                        : $"ssh {sshTarget} pilot cards shows which card it is, and ssh {sshTarget} pilot answer <card> 1 allows it");
                    return new LanAskOffer(ticket.Id);
                },
                async (id, token) =>
                {
                    var read = await remote.GrantTicketAsync(id, token);
                    var outcome = read.Response?.Outcome switch
                    {
                        "accepted" => LanInviteOutcome.Accepted,
                        "declined" => LanInviteOutcome.Declined,
                        "withdrawn" => LanInviteOutcome.Withdrawn,
                        "unknown" => LanInviteOutcome.Unknown,
                        _ => LanInviteOutcome.Pending,
                    };
                    return new LanAskReading(outcome, read.Response?.Token);
                },
                held.Named(name),
                clock,
                asked: () =>
                {
                    output.WriteLine($"asked {target} as {ownName}: a card rings there for its person to Allow or Deny");
                    if (answerLine is not null)
                    {
                        output.WriteLine(answerLine);
                    }
                },
                cancellationToken: ct);
            switch (result.Outcome)
            {
                case LanAskOutcome.Accepted:
                    await output.WriteLineAsync($"allowed: commands go to {name} ({target}) with --node {name} (or PILOT_NODE={name}), over SSH");
                    return 0;
                case LanAskOutcome.Declined:
                    await output.WriteLineAsync($"denied by {target}'s person");
                    return 1;
                case LanAskOutcome.Lapsed:
                    await output.WriteLineAsync($"the ask lapsed on {target}; ask again");
                    return 1;
                case LanAskOutcome.Refused:
                    await output.WriteLineAsync($"refused: {result.Error}");
                    return 1;
                default:
                    await output.WriteLineAsync($"no answer from {target} within 5 minutes; ask again when its person is there");
                    return 1;
            }
        }

        // The announcement says only whether the machine has an interactive desktop: the node's own GUI lane (gui-slots) is live
        // and not announced, so the line does not say the node will run them; its pilot status does (the review of #1084).
        private async Task WriteDesktopAsync(LanPeer peer)
        {
            if (peer.Properties.TryGetValue("gui", out var gui))
            {
                await output.WriteLineAsync($"  desktop: {(gui == "yes" ? "an interactive one, for GUI jobs (its pilot status says whether its GUI lane is on)" : "none interactive (no GUI jobs)")}");
            }
        }

        /// <summary>
        /// What <c>nodes</c> says of the machine <paramref name="paired"/>, of which <paramref name="asIt"/> are the announcements under its name: where it proved its key now, or that it was not reached. Others of that name, and all of them
        /// when it was not reached, are told of as such, a few of them, since anybody can announce any number.
        /// </summary>
        private async Task WritePairedAsync(HeldGrant paired, Whereabouts whereabouts, LanPeer[] asIt, CancellationToken ct)
        {
            const int Most = 3;
            using var client = whereabouts.Connect(paired);
            var info = await NodeTargets.InfoAsync(client, TimeSpan.FromSeconds(3), ct);
            if (info is null)
            {
                await output.WriteLineAsync($"{paired.Name}  not reached{(paired.Address.Length > 0 ? $", last at {paired.Address}" : "")}");
            }
            else
            {
                await output.WriteLineAsync($"{client.SocketPath}  {paired.Name} {info.MachineName}  ({paired.Name})");
                if (asIt.FirstOrDefault(p => p.EndPoint.ToString() == client.SocketPath) is { } itself)
                {
                    await WriteDesktopAsync(itself);
                }
                foreach (var line in NodeTargets.InfoLines(info, $"pilot connect {client.SocketPath}", DateTimeOffset.UtcNow))
                {
                    await output.WriteLineAsync("  " + line);
                }
            }
            LanPeer[] others = [.. asIt.Where(p => info is null || !string.Equals(p.MachineName, info.MachineName, StringComparison.OrdinalIgnoreCase))];
            foreach (var other in others.Take(Most))
            {
                await output.WriteLineAsync($"  {other.EndPoint} announces itself as {paired.Name} ({NodeTargets.ShownAs(other)}) and did not prove to be it: when {paired.Name} was set up anew, pilot connect {other.EndPoint} pairs the two again");
            }
            if (others.Length > Most)
            {
                await output.WriteLineAsync($"  and so do {others.Length - Most} more");
            }
        }

        /// <summary>How long <c>nodes add</c> waits for this machine's node to say the tunnel is up.</summary>
        private static readonly TimeSpan TunnelWait = TimeSpan.FromSeconds(30);

        private async Task<int> NodesAddAsync(string named, string sshTarget, int? remotePort, int? localPort, CancellationToken ct)
        {
            if (MachinePrefixes.Normalise(named) is not { } name)
            {
                await output.WriteLineAsync($"refused: a machine is called by {MachinePrefixes.Form}");
                return 1;
            }
            if (SshNodeFile.RefusalOf(sshTarget) is { } refusal)
            {
                await output.WriteLineAsync($"refused: {refusal}");
                return 1;
            }
            foreach (var port in new[] { remotePort, localPort }.OfType<int>())
            {
                if (port is < 1 or > 65535)
                {
                    await output.WriteLineAsync($"refused: {port} is not a port");
                    return 1;
                }
            }
            var file = NodeTargets.SshFile;
            var entries = file.Read();
            if (entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) is { } already)
            {
                await output.WriteLineAsync($"refused: {already.Name} is already added (via ssh {already.Target}); pilot nodes remove {already.Name} first");
                return 1;
            }
            if (localPort is { } wanted && entries.FirstOrDefault(e => e.LocalPort == wanted) is { } clash)
            {
                await output.WriteLineAsync($"refused: local port {wanted} is the forward of {clash.Name}");
                return 1;
            }
            var local = localPort ?? NodeTargets.FreeLocalPort(entries);
            if (local is null)
            {
                await output.WriteLineAsync("refused: no free loopback port from 47741 up");
                return 1;
            }
            // The tunnel is this machine's node's to keep: without one answering there is nothing to keep it.
            if (await ThisNodeAsync(ct) is null)
            {
                await output.WriteLineAsync($"refused: no node answers on this machine, and the node keeps the tunnel: start it, then pilot nodes add {name} --ssh {sshTarget}");
                return 1;
            }
            var entry = new SshNode(name, sshTarget, remotePort ?? NodeWire.DefaultLanPort, local.Value);
            file.Update(list =>
            {
                list.Add(entry);
                return true;
            });
            // Reads the tunnel's row once a second until it is up, 30 s at most, on the command's clock.
            var until = clock.GetUtcNow() + TunnelWait;
            TunnelRow? row = null;
            while (true)
            {
                if (await ThisNodeAsync(ct) is not { } here)
                {
                    file.Update(list => list.RemoveAll(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) > 0);
                    await output.WriteLineAsync($"refused: the node on this machine stopped answering, and it keeps the tunnel; {name} is not added");
                    return 1;
                }
                row = here.Tunnels?.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
                if (row is { State: TunnelStates.Up } || clock.GetUtcNow() >= until)
                {
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), clock, ct);
            }
            if (row is not { State: TunnelStates.Up })
            {
                var why = row is null ? "the node did not say the tunnel's state" : $"tunnel {row.State}{(row.Error is { Length: > 0 } error ? ": " + error : "")}";
                await output.WriteLineAsync($"the tunnel to {sshTarget} is not up after {TunnelWait.TotalSeconds:0} s ({why}); the entry is kept; once a node that keeps tunnels (the one started at logon) runs here it keeps trying; pilot nodes remove {name} drops it");
                return 1;
            }
            var forward = entry.Local;
            var far = await NodeTargets.InfoAsync(forward, TimeSpan.FromSeconds(5), ct);
            var given = far is null ? null : HeldGrants.NameOf(far) ?? "nothing that is a name";
            if (given is null || !string.Equals(given, name, StringComparison.OrdinalIgnoreCase))
            {
                file.Update(list => list.RemoveAll(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) > 0);
                await output.WriteLineAsync(given is null
                    ? $"refused: no node answered through {forward}; {name} is not added"
                    : $"refused: the node behind ssh {sshTarget} is called {given}, not {name}; {name} is not added (pilot nodes add {given} --ssh {sshTarget})");
                return 1;
            }
            var held = new HeldGrants(NodeTargets.TokenFile);
            var paired = held.ByName(name) is { Paired: true };
            if (!paired && !(far?.WireVersion >= (far?.GivesTokens == false ? NodeWire.PairsByTyping : NodeWire.AsksByName)))
            {
                file.Update(list => list.RemoveAll(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) > 0);
                await output.WriteLineAsync($"refused: the pilot on {name} is older than this one's way of asking: update it there (ssh {sshTarget} pilot update) and ask again; {name} is not added");
                return 1;
            }
            await output.WriteLineAsync($"{name} added: ssh {sshTarget}, forward {forward}");
            if (paired)
            {
                await output.WriteLineAsync($"this machine is paired with {name} already: commands go there with --node {name}, encrypted");
                return 0;
            }
            // One that is on a network of its own as well gives no tokens: the two pair, through the forward.
            if (far is { GivesTokens: false })
            {
                return await PairAsync(forward, ct, sshTarget);
            }
            using var remote = NodeClient.Remote(forward);
            return await AskForGrantAsync(remote, forward, name, sshTarget, held, ct);
        }

        private async Task<int> NodesRemoveAsync(string name, CancellationToken ct)
        {
            var file = NodeTargets.SshFile;
            var removed = false;
            file.Update(list =>
            {
                removed = list.RemoveAll(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) > 0;
                return removed;
            });
            if (!removed)
            {
                var names = file.Read().Select(e => e.Name).ToArray();
                await output.WriteLineAsync($"refused: {name} was not added over SSH; {(names.Length == 0 ? "none is" : "those are: " + string.Join(", ", names))}");
                return 1;
            }
            using var here = new NodeClient(NodeSocket.Resolve(hereSocket));
            var kept = await NodeTargets.FleetGrantAsync(name, here, ct) is { } grant
                ? $"it stays in the fleet, which pilot grants revoke {grant.Id} takes it out of" : NodeTargets.Forget(name) ? "the grant held under that name is forgotten" : "no grant was held under that name";
            await output.WriteLineAsync($"removed {name}: the node ends its tunnel; {kept}");
            return 0;
        }

        /// <summary>Makes the update, node, nodes, connect, grants, settings and logs: this node and the LAN.</summary>
        internal (Command, Command, Command, Command, Command, Command, Command) NodeCommands()
        {
            // update: the node installs the latest release of pilot over the folder it runs from, and restarts.
            var updateCheck = new Option<bool>("--check") { Description = "Only say whether a newer release is out" };
            var updateAdopt = new Option<bool>("--adopt") { Description = "Install the latest release over a build of one's own, which then updates itself" };
            var update = Action(new Command("update", "Install the latest release of pilot where the node runs from, and restart the node; its flights and sessions carry on")
                { Options = { updateCheck, updateAdopt, actingOn } },
                (p, client, ct) => Send(client, Verbs.Update, Verbs.NodeTarget,
                    [p.GetValue(updateCheck) ? "check" : "install", .. p.GetValue(updateAdopt) ? new[] { "--adopt" } : []], who, ct, p.GetValue(actingOn)));
            // node restart: the node starts its successor and stops, as for a setting or an update, so a session never kills the process.
            var nodeRestartWhy = Words("reason", "Why, for its Handled line", required: false);
            var nodeRestart = Action(new Command("restart", "Restart the node in place: its flights, sessions and jobs carry on (jobs are not waited for; the answer says how many)")
                { Arguments = { nodeRestartWhy }, Options = { actingOn } },
                (p, client, ct) => Send(client, Verbs.RestartNode, Verbs.NodeTarget, p.GetValue(nodeRestartWhy) ?? [], who, ct, p.GetValue(actingOn)));
            // node reboot: the machine made ready to reboot (#916), never rebooted by the node itself.
            var rebootWhy = Words("reason", "Why, for its Handled line", required: false);
            var rebootRequest = Action(new Command("request", "Make the machine ready to reboot: maintenance mode, and every live session told to commit, push and write its state to a file; the node collects them and says when it can reboot")
                { Arguments = { rebootWhy }, Options = { actingOn } },
                (p, client, ct) => Send(client, Verbs.Reboot, Verbs.NodeTarget, ["request", .. p.GetValue(rebootWhy) ?? []], who, ct, p.GetValue(actingOn)));
            var rebootStatus = Action(new Command("status", "How many sessions have saved their state, and whether the machine can reboot"),
                (p, client, ct) => Send(client, Verbs.Reboot, Verbs.NodeTarget, ["status"], who, ct));
            var rebootCancel = Action(new Command("cancel", "Drop the reboot request before the reboot and leave maintenance mode") { Options = { actingOn } },
                (p, client, ct) => Send(client, Verbs.Reboot, Verbs.NodeTarget, ["cancel"], who, ct, p.GetValue(actingOn)));
            var rebootDone = Action(new Command("done", "After the reboot: leave maintenance mode, each flight resuming from its saved state") { Options = { actingOn } },
                (p, client, ct) => Send(client, Verbs.Reboot, Verbs.NodeTarget, ["done"], who, ct, p.GetValue(actingOn)));
            var reboot = new Command("reboot", "Make the machine ready to reboot, and resume after it") { Subcommands = { rebootRequest, rebootStatus, rebootCancel, rebootDone } };
            // node maintenance: the idle-time disk sweep, now (PIL1102); not the reboot mode.
            var maintenanceDry = new Option<bool>("--dry-run") { Description = "Measure what each step would remove and remove nothing; it runs to the end whatever work is going, at the job priority" };
            var maintenanceAll = new Option<bool>("--all") { Description = "Print every item of each step, not the first 50" };
            var maintenanceOut = new Option<string?>("--out") { Description = "Write every item to this file as tab-separated lines (step, item, bytes, reason)" };
            var maintenance = Action(new Command("maintenance", "Run the idle-time disk sweep now (git, LFS, old packages, job folders) and print what each step freed and the free space before and after; a real run is refused while a leg flies or a job runs and stops when work arrives (saying what), a --dry-run is neither; waits up to 30 minutes for the node's answer")
                { Options = { maintenanceDry, maintenanceAll, maintenanceOut, actingOn } },
                (p, client, ct) =>
                {
                    var flags = new List<string>();
                    if (p.GetValue(maintenanceDry))
                    {
                        flags.Add("--dry-run");
                    }
                    if (p.GetValue(maintenanceAll))
                    {
                        flags.Add("--all");
                    }
                    if (p.GetValue(maintenanceOut) is { Length: > 0 } outFile)
                    {
                        flags.AddRange(["--out", outFile]);
                    }
                    return Send(client, Verbs.Maintenance, Verbs.NodeTarget, [.. flags], who, ct, p.GetValue(actingOn), deadline: MaintenanceDeadline);
                });
            // node lift-limit: a usage limit that is another login's (#1123). The card has the same choice; this is for a card marked read.
            var liftWhy = Words("reason", "Why the limit does not hold, for the record", required: false);
            var liftLimit = Action(new Command("lift-limit", "End the usage limit the node holds its starts for, when the limit is not this login's (you logged in again and sessions take turns): the node starts sessions again, and a limit of a session that began before now no longer counts")
                { Arguments = { liftWhy }, Options = { actingOn } },
                (p, client, ct) => Send(client, Verbs.LiftLimit, Verbs.NodeTarget, p.GetValue(liftWhy) ?? [], who, ct, p.GetValue(actingOn)));
            // node allow-investigations: what the investigator bound card's button does (PIL1480), for a card marked read.
            var allowMore = new Argument<int>("more") { Description = "How many more investigator runs to allow, a positive whole number" };
            var allowDay = new Argument<string?>("day") { Description = "The local day, yyyy-MM-dd; today when left out. Only today records anything", Arity = ArgumentArity.ZeroOrOne };
            var allowInvestigations = Action(new Command("allow-investigations", "Let the node start more investigator runs for the rest of this local day only: it lapses at local midnight, survives a restart and leaves the autopilot-investigations setting as it is")
                { Arguments = { allowMore, allowDay }, Options = { actingOn } },
                (p, client, ct) => Send(client, Verbs.AllowInvestigations, Verbs.NodeTarget,
                    p.GetValue(allowDay) is { Length: > 0 } day ? [p.GetValue(allowMore).ToString(System.Globalization.CultureInfo.InvariantCulture), day] : [p.GetValue(allowMore).ToString(System.Globalization.CultureInfo.InvariantCulture)],
                    who, ct, p.GetValue(actingOn)));
            // node label / node taint (#255): the node named first, as --node takes it (SE1, a host, host:port; this machine's own name for this node).
            var labelNode = Arg("target", "The node to label: its name (SE1), a host, or host:port");
            var labelTexts = Words("label", "key=value to set a label (data/star-removal=C:/temp/e2), key- to remove one");
            var label = Action(new Command("label", "Set and remove a node's labels (gpu=rtx4090, os=windows); in force at once, kept in its settings file, and said to every client and peer; pilot nodes lists them")
                { Arguments = { labelNode, labelTexts }, Options = { actingOn } },
                (p, _, ct) => OnNamedNode(p.GetRequiredValue(labelNode), ct, client => Send(client, Verbs.LabelNode, Verbs.NodeTarget, p.GetValue(labelTexts) ?? [], who, ct, p.GetValue(actingOn))));
            var taintNode = Arg("target", "The node to taint: its name (SE1), a host, or host:port");
            var taintTexts = Words("taint", "key[=value]:NoSchedule to set a taint (gpu-training=true:NoSchedule), key- to remove one");
            var taint = Action(new Command("taint", "Set and remove a node's taints: a taint keeps away every flight that does not need its key; in force at once, kept in its settings file; pilot nodes lists them")
                { Arguments = { taintNode, taintTexts }, Options = { actingOn } },
                (p, _, ct) => OnNamedNode(p.GetRequiredValue(taintNode), ct, client => Send(client, Verbs.TaintNode, Verbs.NodeTarget, p.GetValue(taintTexts) ?? [], who, ct, p.GetValue(actingOn))));
            var nodeCommand = new Command("node", "This machine's pilot node") { Subcommands = { nodeRestart, reboot, maintenance, liftLimit, allowInvestigations, label, taint } };

            // the LAN: find nodes, ask one for control, and see or take back what this node has granted
            var nodes = new Command("nodes", "The pilot nodes on the LAN and over SSH (nodes add <name> --ssh <target> adds one that is not on the LAN, nodes remove <name> drops it)");
            nodes.SetAction(async (parse, ct) =>
            {
                hereSocket = parse.GetValue(socket);
                var peers = PeerDiscoveryOverride is { } heard
                    ? await heard(TimeSpan.FromSeconds(3), ct, null)
                    : await NodeTargets.DiscoverAsync(TimeSpan.FromSeconds(3), ct);
                var sshNodesFile = NodeTargets.SshFile;
                var sshNodes = sshNodesFile.Read();
                // This node, when discovery does not hear itself (no --lan): its own socket says what it is.
                var mine = await ThisNodeAsync(ct);
                // By both names: a node in WSL has its Windows machine's.
                bool IsMine(LanPeer peer) => mine is not null && string.Equals(peer.MachineName, mine.MachineName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(NodeTargets.AnnouncedName(peer), mine.MachinePrefix, StringComparison.OrdinalIgnoreCase);
                if (mine is not null && !peers.Any(IsMine))
                {
                    await output.WriteLineAsync($"this machine  {mine.MachinePrefix}  ({mine.MachineName})");
                    await output.WriteLineAsync("  " + NodeTargets.WatchtowerLine(mine.Watchtower, DateTimeOffset.UtcNow));
                    foreach (var line in NodeTargets.LabelLines(mine))
                    {
                        await output.WriteLineAsync("  " + line);
                    }
                }
                else if (peers.Count == 0)
                {
                    await output.WriteLineAsync("no pilot node announced itself on the LAN within 3 s (a node announces with pilot-node --lan)");
                }
                // Each paired machine once and first, whatever else is announced under its name.
                var held = NodeTargets.Held();
                var whereabouts = new Whereabouts(held, (_, _, _) => Task.FromResult(peers), sshNodesFile);
                var others = peers;
                foreach (var paired in held.Entries.Where(e => e.Paired))
                {
                    LanPeer[] asIt = [.. others.Where(p => !IsMine(p) && string.Equals(NodeTargets.AnnouncedName(p), paired.Name, StringComparison.OrdinalIgnoreCase))];
                    if (asIt.Length > 0)
                    {
                        await WritePairedAsync(paired, whereabouts, asIt, ct);
                        others = [.. others.Except(asIt)];
                    }
                }
                foreach (var peer in others)
                {
                    await output.WriteLineAsync($"{peer.EndPoint}  {NodeTargets.ShownAs(peer)}{(NodeTargets.AnnouncedName(peer) is { } called ? $"  ({called})" : "")}");
                    await WriteDesktopAsync(peer);
                    // This machine's own node, when it hears itself, is asked over its socket: on the network it knows its own machine no better than any other.
                    var info = IsMine(peer) ? mine
                        : await NodeTargets.InfoAsync(NodeTargets.AsNamed($"{peer.EndPoint}", NodeTargets.AnnouncedName(peer)), TimeSpan.FromSeconds(2), ct);
                    foreach (var line in NodeTargets.InfoLines(info, $"pilot connect {peer.EndPoint}", DateTimeOffset.UtcNow))
                    {
                        await output.WriteLineAsync("  " + line);
                    }
                }
                // The nodes reached over SSH, each through the forward this machine's node keeps: its tunnel's state, then what the node says of itself.
                foreach (var ssh in sshNodes)
                {
                    var row = mine?.Tunnels?.FirstOrDefault(t => string.Equals(t.Name, ssh.Name, StringComparison.OrdinalIgnoreCase));
                    var tunnel = row is null
                        ? (mine is null ? "tunnel not kept (no node answers on this machine to keep it)"
                            : mine.Tunnels is null ? "tunnel not kept (the node answering here keeps no tunnels: it is local-only or older; the node started at logon keeps them)"
                            : "tunnel not yet kept (this machine's node has not taken up the entry)")
                        : $"tunnel {row.State} since {row.Since.ToLocalTime():HH:mm}{(row.State != TunnelStates.Up && row.Error is { Length: > 0 } why ? ": " + why : "")}";
                    await output.WriteLineAsync($"{ssh.Name}  via ssh {ssh.Target} ({ssh.Local})  {tunnel}");
                    var info = await NodeTargets.InfoAsync(NodeTargets.AsNamed(ssh.Local, ssh.Name), TimeSpan.FromSeconds(2), ct);
                    foreach (var line in NodeTargets.InfoLines(info, $"pilot connect {ssh.Local}", DateTimeOffset.UtcNow))
                    {
                        await output.WriteLineAsync("  " + line);
                    }
                }
                return 0;
            });

            var addName = Arg("name", "The node's machine name, as pilot nodes and --node call it");
            var addSsh = new Option<string>("--ssh") { Description = "What ssh is given: user@host, or a host name from your ssh config", Required = true };
            var addRemotePort = new Option<int?>("--remote-port") { Description = "The port the node serves its LAN API on over there (default 47731)" };
            var addLocalPort = new Option<int?>("--local-port") { Description = "The loopback port here the forward listens on (default: the first free one from 47741)" };
            var nodesAdd = new Command("add", "Add a node reached over SSH: this machine's node keeps an ssh port forward to it, and it is asked for a grant as pilot connect does")
                { Arguments = { addName }, Options = { addSsh, addRemotePort, addLocalPort } };
            nodesAdd.SetAction((p, ct) =>
            {
                hereSocket = p.GetValue(socket);
                return NodesAddAsync(p.GetRequiredValue(addName), p.GetRequiredValue(addSsh), p.GetValue(addRemotePort), p.GetValue(addLocalPort), ct);
            });
            var removeName = Arg("name", "The node's name, from pilot nodes");
            var nodesRemove = new Command("remove", "Drop a node added over SSH: its tunnel ends and the grant held for it is forgotten") { Arguments = { removeName } };
            nodesRemove.SetAction((p, ct) => NodesRemoveAsync(p.GetRequiredValue(removeName), ct));
            nodes.Subcommands.Add(nodesAdd);
            nodes.Subcommands.Add(nodesRemove);

            var endpoint = new Argument<string?>("node") { Description = "The node to pair with, host:port", Arity = ArgumentArity.ZeroOrOne };
            var typedCode = new Option<string?>("--code") { Description = "On the machine that was asked: the six digits that the asking machine shows. This one then shows the code to type over there" };
            var connectNode = new Command("connect", "Pair this machine with a node on the LAN, for each to control the other. Each of the two machines shows a code, and a person types it on the other one, which compares it; from then on everything between the two is encrypted")
                { Arguments = { endpoint }, Options = { typedCode } };
            connectNode.SetAction(async (p, ct) =>
            {
                hereSocket = p.GetValue(socket);
                var (node, code) = (p.GetValue(endpoint), p.GetValue(typedCode));
                if (code is not null && node is null)
                {
                    return await TypeCodeAsync(code, ct);
                }
                if (node is null || code is not null || !NodeClient.IsEndpoint(node, out var target))
                {
                    await error.WriteLineAsync($"pilot: connect takes the node to pair with as host:port{(node is null ? "" : $", not {node}")}; or, on the machine that was asked, --code with the six digits that the other one shows");
                    return 2;
                }
                return await PairAsync(target, ct);
            });

            var grants = Action(new Command("grants", "The control this node has granted to machines on the LAN"), async (_, client, ct) =>
            {
                var given = await client.GrantsAsync(ct);
                if (given is not { Success: true, Response: { } list })
                {
                    await output.WriteLineAsync($"refused: {given.Error}");
                    return 1;
                }
                await output.WriteLineAsync(list.Length == 0 ? "no grants" : string.Join(Environment.NewLine, list.Select(g => $"{g.Id}  {g.Name}  since {g.GrantedAt.ToLocalTime():yyyy-MM-dd HH:mm}{g switch { { Fleet: { } by } => $"  in the fleet, paired on {by}, encrypted", { Paired: true } => "  paired one way, encrypted", { Paired: false } => "  a token, for SSH only", _ => "" }}")));
                return 0;
            });
            var grantId = Arg("grant", "The grant's id, from pilot grants");
            var revoke = Action(new Command("revoke", "Take a grant back: that machine sees nothing here any more and commands nothing. One of the fleet is taken out of it: no machine of the fleet lets it command any more, nor commands it, until it is paired again") { Arguments = { grantId } },
                (p, client, ct) => Send(client, Verbs.RevokeGrant, Verbs.NodeTarget, [p.GetRequiredValue(grantId)], who, ct));
            grants.Subcommands.Add(revoke);

            // The Settings page's, for a terminal and an agent: this machine's node only.
            var settingsAll = new Option<bool>("--all") { Description = "Print every setting, the ones that do not apply too, each with why; without it a setting that does not apply is left out, and a saved value among them is counted" };
            var settings = Action(new Command("settings", "This node's setup checklist and settings by group, and where each setting's value comes from; settings that do not apply are left out (--all for every one)") { Options = { settingsAll } }, async (p, client, ct) =>
            {
                // The settings and the checklist are two routes: the checks run programs, so the page does not wait on them.
                var page = await client.GetSettingsWithChecksAsync(ct);
                if (page is not { Success: true, Response: { } shown })
                {
                    await output.WriteLineAsync($"refused: {page.Error}");
                    return 1;
                }
                foreach (var check in shown.Checks)
                {
                    await output.WriteLineAsync($"{(check.Ok ? "ok  " : check.Optional ? "--  " : "TODO")} {check.Title}: {check.Line}{(check.Fix is null ? "" : $"  (pilot settings setup {check.Key})")}");
                }
                await output.WriteLineAsync();
                foreach (var line in SettingsListing.Lines(shown, p.GetValue(settingsAll)))
                {
                    await output.WriteLineAsync(line);
                }
                if (shown.Restart is { } restart)
                {
                    await output.WriteLineAsync();
                    await output.WriteLineAsync(restart);
                }
                return 0;
            });
            var settingKey = Arg("setting", "any key pilot settings lists (bench-cloud, lan, machine, max-jobs ...); a key that does not apply now is taken as ever");
            var settingValue = Words("value", "Its value (every folder, for repo-roots); none, or default, takes it out", required: false);
            var setFleet = new Option<bool>("--fleet") { Description = "For a role range (worker-range, planner-range, reviewer-range, designer-range, investigator-range, watchtower-range): set the fleet's range, pushed to every node, not only this node's own; written after the value" };
            var set = Action(new Command("set", "Save a setting; the node restarts to run with it at once, jobs carry on. A role range (worker-range, planner-range, reviewer-range, designer-range, investigator-range, watchtower-range) takes --fleet after the value to set the fleet's layer") { Arguments = { settingKey, settingValue }, Options = { actingOn, setFleet } },
                (p, client, ct) => Send(client, Verbs.Set, Verbs.NodeTarget, [p.GetRequiredValue(settingKey), .. p.GetValue(settingValue) ?? [], .. p.GetValue(setFleet) ? new[] { "--fleet" } : []], who, ct, p.GetValue(actingOn)));
            var checkKey = Arg("check", "autostart, no-autostart, hooks, merge-guard, claude-permissions, mcp, lan, firewall, defender or trust");
            var defenderProcesses = new Option<bool>("--processes") { Description = "With defender: exclude pilot-node, dotnet, MSBuild, VBCSCompiler, testhost, git, git-lfs, git-remote-https and every *Tests*.exe runner built under the repo roots as processes too, not only the folders" };
            var trustFolder = new Argument<string?>("folder") { Description = "With trust: the folder to trust (a tracked repo's checkout, the watchtower folder or the PR-review clone cache); none is the watchtower folder", Arity = ArgumentArity.ZeroOrOne };
            var setupCommand = Action(new Command("setup", "Make a setup check's fix: the logon entry, the hooks, the merge guard, Claude Code's allow rules for pilot's commands (claude-permissions), pilot's MCP server registered with Claude Code at user scope (mcp), the LAN, the firewall rule and the Defender exclusions (each asks for elevation), the trust prompt (setup node trust [folder])") { Arguments = { checkKey, trustFolder }, Options = { defenderProcesses, actingOn } },
                (p, client, ct) => Send(client, Verbs.Setup, Verbs.NodeTarget, [p.GetRequiredValue(checkKey), .. p.GetValue(trustFolder) is { Length: > 0 } folder ? new[] { folder } : [], .. p.GetValue(defenderProcesses) ? new[] { "--processes" } : []], who, ct, p.GetValue(actingOn)));
            settings.Subcommands.Add(set);
            settings.Subcommands.Add(setupCommand);

            // logs: the GUI's and the node's rolling logs, read from this machine's folder; no node needed, as neither writes to stderr
            var logWhich = new Argument<string?>("which") { Description = "gui or node; both when left out", Arity = ArgumentArity.ZeroOrOne };
            logWhich.AcceptOnlyFromAmong("gui", "node");
            var logTail = new Option<int>("--tail") { Description = "How many of the last lines to print", DefaultValueFactory = _ => 50 };
            var logs = new Command("logs", "The last lines of logs/gui.log and logs/node.log in this machine's pilot2 folder, each under its path") { Arguments = { logWhich }, Options = { logTail } };
            logs.SetAction(async (p, ct) =>
            {
                var tail = p.GetValue(logTail);
                if (tail < 1)
                {
                    await error.WriteLineAsync("pilot: --tail takes a number of lines, 1 or more");
                    return 2;
                }
                var names = p.GetValue(logWhich) is { } one ? new[] { one } : ["gui", "node"];
                var first = true;
                foreach (var name in names)
                {
                    var log = new RollingLog(name);
                    if (!first)
                    {
                        await output.WriteLineAsync();
                    }
                    first = false;
                    if (!File.Exists(log.Path))
                    {
                        await output.WriteLineAsync($"no {name} log yet at {log.Path}");
                        continue;
                    }
                    await output.WriteLineAsync($"== {name}: {log.Path} ==");
                    var lines = await ReadLinesAsync(log.Path, ct);
                    if (lines.Count < tail && File.Exists(log.RolledPath))
                    {
                        var rolled = await ReadLinesAsync(log.RolledPath, ct);
                        lines.InsertRange(0, rolled.Skip(Math.Max(0, rolled.Count - (tail - lines.Count))));
                    }
                    foreach (var line in lines.Skip(Math.Max(0, lines.Count - tail)))
                    {
                        await output.WriteLineAsync(line);
                    }
                }
                return 0;
            });

            return (update, nodeCommand, nodes, connectNode, grants, settings, logs);
        }

        /// <summary>Makes the mcp command: these same commands as an MCP server's tools, over this process's standard streams.</summary>
        internal Command McpCommand()
        {
            var mcp = new Command("mcp", "Serve these commands as MCP tools, and the node's flights, legs, cards and sessions as resources, over stdio. A client that speaks HTTP uses the node's own endpoint instead (pilot-node setup registers it); stdio is for a client that cannot, and for another node on the LAN: claude mcp add pilot -- pilot mcp");
            var handedOver = new Option<bool>("--handed-over") { Hidden = true, Description = "Started by another pilot mcp's hand-over: never hands over itself" };
            mcp.Options.Add(handedOver);
            mcp.SetAction(async (parseResult, ct) =>
            {
                var utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                using var input = new StreamReader(Console.OpenStandardInput(), utf8);
                await using var stdout = new StreamWriter(Console.OpenStandardOutput(), utf8);
                await new McpServer(cwd, parseResult.GetValue(node), parseResult.GetValue(socket), handedOver: parseResult.GetValue(handedOver)).RunAsync(input, stdout, ct);
                return 0;
            });

            return mcp;
        }
    }
}
