using Pilot.Contracts;
using Pilot.Node.Sessions;
using Pilot.Node.Updates;

namespace Pilot.Node;

/// <summary>
/// <c>pilot-node setup</c>: one command for a machine joining the fleet, in place of a runbook. It saves the LAN on (and
/// the prefix, repo roots and channel given) in the settings file, installs the hooks, installs the logon entry (which
/// carries no options now, the settings file has them) and starts the node, installs the user skills (<see cref="UserSkills"/>) unless
/// <c>user-skills</c> is off, asks for the firewall rule, and prints the
/// checklist: what is left is a person's, and says so.
/// </summary>
public static class NodeSetupCommand
{
    /// <summary>
    /// The last line setup prints. The chords are the GUI rail's, which counts down it: Fleet is Ctrl+7 and Settings Ctrl+8
    /// (PilotChrome.Pages in Pilot.Ui, which this project does not reference, so they are written here too).
    /// </summary>
    internal static string ClosingLine(int left) => left == 0
        ? "\nsetup: done. Ask another machine for control from its row on the Fleet page (Ctrl+7)."
        : $"\nsetup: {left} left for you, above; the Settings page (Ctrl+8) has a button for those the node can fix.";

    /// <summary>
    /// Runs setup, or with <paramref name="checkOnly"/> only prints the checklist. <paramref name="setupFor"/> (given the options and the endpoint the running node serves) makes the
    /// <see cref="NodeSetup"/> over the settings' options; null makes the real one, whose checks run netsh, pwsh, gh and dotnet.
    /// A test gives its own, on fakes, so it starts no process, and says itself whether others have an account on the computer (<paramref name="shared"/>).
    /// </summary>
    public static async Task<int> RunAsync(string socketPath, string dataFolder, string? machine, string[]? repoRoots, string? channel, bool firewall,
        string nodePath, TextWriter output, TextWriter error, CancellationToken cancellationToken, bool checkOnly = false, Func<NodeOptions, Func<(string Url, string Token)?>, NodeSetup>? setupFor = null,
        Func<string, string, CancellationToken, Task<bool>>? servesEndpoint = null, bool? shared = null)
    {
        var others = shared ?? SharedComputer.HasOthers;
        // The node's endpoint as the user-level entry names it: asked of the running node once (below), so the checklist and the fix agree with the node's own check.
        (string Url, string Token)? endpoint = null;
        setupFor ??= (options, mcpEndpoint) => new NodeSetup(options, nodePath, SessionTrackerOptions.FromEnvironment().Profile.Root) { McpEndpoint = mcpEndpoint };
        servesEndpoint ??= ServesAsync;
        if (checkOnly)
        {
            var saved = NodeSettings.Read(NodeSettings.PathIn(dataFolder));
            endpoint = others ? null : await EndpointAsync(saved, dataFolder, servesEndpoint, cancellationToken);
            return await CheckAsync(socketPath, dataFolder, others, setupFor, () => endpoint, output);
        }
        var file = NodeSettings.PathIn(dataFolder);
        var settings = NodeSettings.Read(file) with { Lan = true };
        foreach (var (key, values) in new (string, string[]?)[]
        {
            (NodeSettings.MachineKey, machine is null ? null : [machine]),
            (NodeSettings.RepoRootsKey, repoRoots is { Length: > 0 } ? repoRoots : null),
            (NodeSettings.UpdateChannelKey, channel is null ? null : [channel]),
        })
        {
            if (values is null)
            {
                continue;
            }
            var (updated, problem) = NodeSettings.With(settings, key, values);
            if (updated is null)
            {
                await error.WriteLineAsync($"setup: {problem}");
                return NodeExitCodes.InvalidArguments;
            }
            settings = updated;
        }
        settings.Write(file);
        await output.WriteLineAsync($"setup: saved {file}: {string.Join(", ", NodeSettings.Keys.Select(k => settings.Get(k) is { } value ? $"{k} {(NodeSettings.IsSecret(k) ? "set" : string.Join(' ', value))}" : null).OfType<string>())}");

        var options = settings.Over(new NodeOptions(socketPath, dataFolder, UpdatePolicy: UpdatePolicy.Auto, HooksPort: NodeWire.DefaultHooksPort, Shared: others), new HashSet<string>());
        var setup = setupFor(options, () => endpoint);

        await Step(NodeSetup.HooksKey, "hooks installed");
        await Step(NodeSetup.MergeGuardKey, "merge guard installed");
        if (settings.UserSkills ?? true)
        {
            var (lines, problem) = setup.ApplyUserSkills(on: true);
            await output.WriteLineAsync(problem is not null ? $"setup: {NodeSetup.UserSkillsKey}: {problem}"
                : lines.Count == 0 ? "setup: user skills current" : string.Join('\n', lines.Select(l => $"setup: skill {l}")));
        }
        // A node already running started before these settings: ask it to restart with them (a set it runs already is a no-op).
        var running = await NodeSocket.IsListeningAsync(socketPath, cancellationToken);
        await Step(NodeSetup.AutostartKey, running ? "starts at logon" : "starts at logon, and started now");
        if (running)
        {
            using var client = new NodeClient(socketPath);
            var envelope = await client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [NodeSettings.LanKey, "on"], Who = "setup" }, cancellationToken);
            await output.WriteLineAsync($"setup: the running node: {envelope.Response?.Way ?? envelope.Response?.Error ?? envelope.Error}");
        }
        // After the node is up: the user-level Claude Code entry goes to http while it serves the endpoint (stdio otherwise), and a session the person
        // starts then has no pilot mcp process of its own.
        endpoint = others ? null : await EndpointAsync(settings, dataFolder, servesEndpoint, cancellationToken);
        await Step(NodeSetup.McpKey, endpoint is null ? $"Claude Code's pilot entry is the stdio one ({(others ? "others have an account on this computer" : "the node serves no endpoint, or mcp-transport is stdio")})" : "Claude Code's pilot entry reaches the node over http");
        if (firewall && OperatingSystem.IsWindows())
        {
            if (setup.FirewallScript() is not { } script)
            {
                await output.WriteLineAsync($"setup: firewall: {setup.FirewallWhyNone()}");
            }
            else if (setup.FirewallAllows() is (false, _))
            {
                await output.WriteLineAsync($"setup: asking Windows for elevation, to allow the node's ports (Private and Domain networks only, no program). The elevated script:\n{script}");
                await Step(NodeSetup.FirewallKey, "firewall rules made");
            }
            if (setup.FirewallLeftoverPrograms().Count is > 0 and var old)
            {
                await output.WriteLineAsync($"setup: {old} firewall rules for programs that no longer exist (worktree builds); remove them with the Settings page's Old firewall rules fix (Remove), or 'pilot-node setup --check' to see the count; setup never removes them unasked");
            }
        }
        Directory.CreateDirectory(options.WatchtowerFolder);

        await output.WriteLineAsync();
        await output.WriteLineAsync(ClosingLine(await PrintChecklistAsync(setup, output)));
        return 0;

        async Task Step(string key, string done)
        {
            var problem = await setup.FixAsync(key, cancellationToken);
            await output.WriteLineAsync(problem is null ? $"setup: {done}" : $"setup: {key}: {problem}");
        }
    }

    /// <summary>
    /// The endpoint the user-level entry should name: its URL and the person's token, or null when <c>mcp-transport</c> is stdio, the node has kept no
    /// secret in <paramref name="dataFolder"/>, or <paramref name="serves"/> says the node does not answer there (<c>--local-only</c>, port taken, node down).
    /// </summary>
    internal static async Task<(string Url, string Token)?> EndpointAsync(NodeSettings settings, string dataFolder, Func<string, string, CancellationToken, Task<bool>> serves, CancellationToken cancellationToken)
    {
        if (settings.McpTransport is { } transport && !transport.Equals("http", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (McpHttp.PersonTokenIn(dataFolder) is not { } token)
        {
            return null;
        }
        var url = McpHttp.UrlFor(NodeWire.DefaultMcpPort);
        return await serves(url, token, cancellationToken) ? (url, token) : null;
    }

    /// <summary>
    /// Whether the node answers on <paramref name="url"/> to the person's token: a GET that does not ask for an event stream gets 405 only after the
    /// token passed the gate (401 or 403 before), and opens no connection on the node.
    /// </summary>
    private static async Task<bool> ServesAsync(string url, string token, CancellationToken cancellationToken)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.StatusCode == System.Net.HttpStatusCode.MethodNotAllowed;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>The checklist, one line each; how many are left for a person.</summary>
    private static async Task<int> PrintChecklistAsync(NodeSetup setup, TextWriter output)
    {
        var left = 0;
        foreach (var check in setup.Checks())
        {
            await output.WriteLineAsync($"  {(check.Ok ? "ok  " : check.Optional ? "--  " : "TODO")} {check.Title}: {check.Line}");
            left += check.Ok || check.Optional ? 0 : 1;
        }
        return left;
    }

    /// <summary><c>setup --check</c>: the checklist over the saved settings, changing nothing and asking for no elevation.</summary>
    private static async Task<int> CheckAsync(string socketPath, string dataFolder, bool shared, Func<NodeOptions, Func<(string Url, string Token)?>, NodeSetup> setupFor, Func<(string Url, string Token)?> endpoint, TextWriter output)
    {
        var settings = NodeSettings.Read(NodeSettings.PathIn(dataFolder));
        var options = settings.Over(new NodeOptions(socketPath, dataFolder, UpdatePolicy: UpdatePolicy.Auto, HooksPort: NodeWire.DefaultHooksPort, Shared: shared), new HashSet<string>());
        var setup = setupFor(options, endpoint);
        await output.WriteLineAsync($"setup --check: the checklist as it stands, nothing changed ({NodeSettings.PathIn(dataFolder)})");
        await PrintChecklistAsync(setup, output);
        return 0;
    }
}
