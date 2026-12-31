using Pilot.Contracts;

namespace Pilot.Node.Remote;

/// <summary>
/// The commands for the remote connections (#774), as the Settings page and <c>pilot settings</c> send them: the setting that allows them, and the steps beside it (<see cref="RemoteKeys"/>). They are given
/// at this machine alone (<see cref="Standing.IsForThisMachineOnly"/>), and what lets somebody in is given by its person alone (<see cref="LetsIn"/>).
/// </summary>
internal sealed class RemoteSettings(NodeOptions options, NodeState state, RemoteAccess access, RelayLine line, NodeSettingsCommands settings)
{
    private static string? KeyOf(CommandRequest command) => (command.Args ?? []).FirstOrDefault()?.Trim().ToLowerInvariant();

    /// <summary>Whether <paramref name="command"/> is one of them.</summary>
    public static bool Takes(CommandRequest command) => command.Verb switch
    {
        Verbs.Set => KeyOf(command) is NodeSettings.RemoteConnectionsKey or NodeSettings.RemoteInClaudeKey,
        Verbs.Setup => KeyOf(command) is RemoteKeys.Access or RemoteKeys.Allow or RemoteKeys.Block or RemoteKeys.Disconnect or RemoteKeys.Revoke,
        _ => false,
    };

    /// <summary>
    /// Whether <paramref name="command"/> would let somebody in who is not now, or has this machine known to the relay anew. What only keeps somebody out is not: an assistant may do that for its person, who may be
    /// far from the machine just then.
    /// </summary>
    public static bool LetsIn(CommandRequest command) => Takes(command) && KeyOf(command) switch
    {
        RemoteKeys.Block or RemoteKeys.Disconnect or RemoteKeys.Revoke => false,
        NodeSettings.RemoteConnectionsKey => NodeSettings.With(new NodeSettings(), NodeSettings.RemoteConnectionsKey, command.Args[1..]).Settings is not { RemoteConnections: null or false },
        NodeSettings.RemoteInClaudeKey => NodeSettings.With(new NodeSettings(), NodeSettings.RemoteInClaudeKey, command.Args[1..]).Settings is not { RemoteApproveInClaude: null or false },
        _ => true,
    };

    public async Task<CommandResult> RunAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        // Who it was, for the audit log; nobody for the person.
        var by = Standing.IsThePersons(command) && !command.InClaude ? null : command.Who;
        if (command.Verb == Verbs.Set)
        {
            return KeyOf(command) == NodeSettings.RemoteInClaudeKey ? SetInClaude(command, by) : await SetAsync(command, by, cancellationToken);
        }
        var name = string.Join(' ', command.Args.Skip(1)).Trim();
        var (why, done) = KeyOf(command) switch
        {
            RemoteKeys.Access => (await line.AskAsync(by, cancellationToken), "requested; the step on the Settings page says how it is approved"),
            RemoteKeys.Allow => (await access.AllowAsync(name, allowed: true, by, cancellationToken), $"{name} may connect remotely"),
            RemoteKeys.Block => (await access.AllowAsync(name, allowed: false, by, cancellationToken), $"{name} may not connect remotely any more; it stays paired"),
            RemoteKeys.Revoke => (await access.RevokeAsync(name, by, cancellationToken), $"{name} has to ask again; it stays connected"),
            _ => (await access.DisconnectAsync(name, by, cancellationToken), $"{name} is disconnected; it may connect again"),
        };
        return state.Complete(command, why, way: why is null ? done : null);
    }

    private CommandResult SetInClaude(CommandRequest command, string? by)
    {
        var (updated, error) = NodeSettings.With(NodeSettings.Read(options.SettingsFile), NodeSettings.RemoteInClaudeKey, command.Args[1..]);
        if (updated is null)
        {
            return state.Complete(command, error);
        }
        var on = updated.RemoteApproveInClaude ?? false;
        if (access.AskInClaude(on, by) is { } why)
        {
            return state.Complete(command, $"{why}, so approval in the Claude app stays off");
        }
        try
        {
            updated.Write(options.SettingsFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (on)
            {
                access.AskInClaude(false, by);
            }
            return state.Complete(command, on ? $"{options.SettingsFile} could not be written, so approval in the Claude app stays off: {ex.Message}"
                : $"approval in the Claude app is off now, but {options.SettingsFile} could not be written, so it is on again when pilot starts anew: {ex.Message}");
        }
        return state.Complete(command, null, setting: settings.RowOf(NodeSettings.RemoteInClaudeKey), way: on ? "what needs your approval is asked in the Claude app too" : "what needs your approval is asked at this computer only");
    }

    private async Task<CommandResult> SetAsync(CommandRequest command, string? by, CancellationToken cancellationToken)
    {
        var (updated, error) = NodeSettings.With(NodeSettings.Read(options.SettingsFile), NodeSettings.RemoteConnectionsKey, command.Args[1..]);
        if (updated is null)
        {
            return state.Complete(command, error);
        }
        var on = updated.RemoteConnections ?? false;
        if (on && line.Missing() is { } missing)
        {
            return state.Complete(command, $"{missing}; after that, remote connections can be allowed");
        }
        // Off is in force before anything else is tried, and on once it has its line in the audit log.
        if (await access.SwitchAsync(on, by, cancellationToken) is { } why)
        {
            return state.Complete(command, $"{why}, so remote connections stay off");
        }
        try
        {
            updated.Write(options.SettingsFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (on)
            {
                await access.SwitchAsync(false, by, cancellationToken);
                return state.Complete(command, $"{options.SettingsFile} could not be written, so remote connections stay off: {ex.Message}");
            }
            return state.Complete(command, $"remote connections are off now, but {options.SettingsFile} could not be written, so they are on again when pilot starts anew: {ex.Message}");
        }
        return state.Complete(command, null, setting: settings.RowOf(NodeSettings.RemoteConnectionsKey),
            way: on ? "remote connections are allowed, and in force now" : "remote connections are off, and every one that was open is ended");
    }
}
