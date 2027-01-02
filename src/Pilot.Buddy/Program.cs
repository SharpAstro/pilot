using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.AppShell;

namespace Pilot.Buddy;

/// <summary>
/// pilot-buddy: the desktop cat (DSN-2 v5, #1367). Run with no arguments it is the cat's window (one per desktop); <c>pilot-buddy mcp</c> is the
/// watchtower's stdio MCP server that speaks through the cat (buddy_say, buddy_point, buddy_state, buddy_sleep).
/// </summary>
internal static class Program
{
    private static readonly TimeSpan CallDeadline = TimeSpan.FromSeconds(3);

    private static int Main(string[] args)
    {
        // Whatever started the cat keeps its number while it runs (#2299).
        StarterNumber.KeepOwnParent();

        // pilot-buddy mcp: kept for a watchtower resumed on a config written before PIL1385 (it records its --mcp-config); nothing new names it. The node
        // serves the same five tools itself on /mcp/buddy and relays them to this cat over the same pipe.
        if (args.Length > 0 && args[0] == "mcp")
        {
            var server = new BuddyMcpServer(new PipeBuddyLink(BuddyPipeName.Current, CallDeadline, TimeProvider.System));
            server.RunAsync(System.Console.In, System.Console.Out, CancellationToken.None).GetAwaiter().GetResult();
            return 0;
        }

        // pilot-buddy settings: opens the settings card of the cat on this desktop, the way back to the switch while clicks pass through a sleeping cat.
        if (args.Length > 0 && args[0] == "settings")
        {
            var answer = new PipeBuddyLink(BuddyPipeName.Current, CallDeadline, TimeProvider.System).CallAsync(new BuddyCall(BuddyCall.Settings), CancellationToken.None).GetAwaiter().GetResult();
            System.Console.Out.WriteLine(answer.Text);
            return answer.Ok ? 0 : 1;
        }

        var log = new RollingLog("buddy");
        void Say(string line)
        {
            if (!log.Write(line))
            {
                System.Console.Error.WriteLine(line);
            }
        }

        if (BuddyOptions.Parse(args, out var error, out var isHelp) is not { } options)
        {
            if (isHelp)
            {
                System.Console.Out.Write(error);
                return 0;
            }
            Say(error ?? "the arguments could not be read");
            return 2;
        }

        // A bare capture name goes to the job's artifacts folder when there is one (the GUI lane's PILOT_JOB_ARTIFACTS), never into the working folder.
        if (options.Capture is { } capture && !Path.IsPathRooted(capture) && Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts)
        {
            options = options with { Capture = Path.Combine(artifacts, capture) };
        }

        // Switched off on pilot's Settings page: one that is started all the same, as at logon, leaves at once. A capture is a look, not the cat.
        if (options.Capture is null && !BuddySettings.Load().IsOn)
        {
            Say("pilot-buddy: the desktop cat is switched off (pilot's Settings page, Desktop cat).");
            return 0;
        }

        // One cat per desktop: a second launch finds the gate taken and leaves.
        var channel = InstanceGate.ChannelFor("pilot-v2-buddy", string.Empty);
        using var gate = InstanceGate.TryClaim(channel);
        if (gate is null && options.Capture is null)
        {
            Say("pilot-buddy: the cat is already on this desktop; not opening another.");
            return 0;
        }

        var nodeTarget = options.Node ?? (Environment.GetEnvironmentVariable(NodeTargets.EnvironmentVariable) is { Length: > 0 } fromEnv ? fromEnv : null);
        string? remote = null;
        // The same node as it is connected to: with a paired one's name (SE1@host:port), which the address alone would lose.
        string? remoteTarget = null;
        if (nodeTarget is not null)
        {
            var (resolved, _, unknown) = NodeTargets.ResolveAsync(nodeTarget, CancellationToken.None).GetAwaiter().GetResult();
            if (unknown is not null)
            {
                Say($"pilot-buddy: {unknown}");
                return 2;
            }
            (remote, remoteTarget) = resolved is not null && NodeClient.IsEndpoint(resolved, out var endpoint)
                ? (endpoint, NodeTargets.NamedAsync(resolved, CancellationToken.None).GetAwaiter().GetResult())
                : (null, null);
        }

        Say($"pilot-buddy: start, args [{string.Join(' ', args)}], node {remote ?? NodeSocket.Resolve(options.NodeSocket)}");
        // A command for another machine says there who this machine's node saw at this window.
        NodeClient.WindowSocket = NodeSocket.Resolve(options.NodeSocket);
        using var client = NodeTargets.Connect(remoteTarget, options.NodeSocket, here: remoteTarget is null);
        using var host = new BuddyHost(options, Say, client, new InstanceGateHandOff(remote), otherNode: remote is not null);
        using var stop = new CancellationTokenSource();
        // The watchtower's end of the pipe: calls from `pilot-buddy mcp` reach the model under the gate the window draws under.
        // A capture is a look, not the cat: it leaves the pipe to the one that is running.
        if (options.Capture is null)
        {
            _ = new BuddyPipeServer(BuddyPipeName.Current, host.Relay).RunAsync(stop.Token);
        }
        try
        {
            return host.Run(stop.Token);
        }
        finally
        {
            stop.Cancel();
        }
    }
}
