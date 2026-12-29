using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>
/// Where others have an account on this computer (<see cref="NodeOptions.Shared"/>) nothing is pointed at the node's two loopback ports, for Claude Code's
/// hooks and the MCP server. As the node starts, this points what names them from before at its socket: each session's MCP config and the designer's guard,
/// in the data folder, and the hooks, the merge guard and pilot's MCP server in the person's own settings (<see cref="NodeSetup.LeavePortsAsync"/>).
/// </summary>
/// <remarks>A session that runs already read its settings when it began. The node goes on holding both ports, and answers it there until it ends.</remarks>
public sealed class OffThePorts(NodeSetup setup, ILogger<OffThePorts> logger) : BackgroundService
{
    /// <summary>The files in the data folder: before the node starts or resumes any session, as each names the file it was started with.</summary>
    internal static void Files(NodeOptions options, HookHttp hooks, ILogger<OffThePorts> logger)
    {
        // With no port to point at it writes the designer's file, when there is one, as the command.
        NodeApp.DesignerGuardSettings(hooks, options);
        var pilot = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "pilot.exe" : "pilot");
        var (written, left) = SessionMcpConfig.OffThePort(options.DataFolder, pilot, options.SocketPath, SessionMcpConfig.BuddyBeside(AppContext.BaseDirectory));
        logger.LogInformation("hooks and mcp: others have an account on this computer, so both go by the node's socket; {Written} sessions' MCP configs were written again", written);
        foreach (var file in left)
        {
            logger.LogWarning("mcp: {File} could not be read or written: its session may still name the loopback port", file);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Registering the MCP server runs claude, which takes seconds: off the start.
        await Task.Yield();
        try
        {
            foreach (var line in await setup.LeavePortsAsync(stoppingToken))
            {
                logger.LogInformation("hooks and mcp: {Line}", line);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "hooks and mcp: the person's settings may still name a loopback port; pilot-node setup writes them again");
        }
    }
}
