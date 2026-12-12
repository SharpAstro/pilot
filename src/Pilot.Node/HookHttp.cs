using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Designs;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;

namespace Pilot.Node;

/// <summary>
/// Claude Code's hooks, taken by the node itself over loopback HTTP (#1811), so a hook starts no <c>pilot-node hook</c> process:
/// one to two process starts a tool call, and a Bash call waited for one. The same route answers the socket, which keeps working.
/// </summary>
/// <remarks>
/// A request on the hooks port must carry <c>Authorization: Bearer &lt;token&gt;</c>, the token kept in the data folder
/// (<see cref="TokenFile"/>); one on the socket needs none, as the socket folder's permissions are its access control. A request on
/// the port that is not from loopback, or carries an <c>Origin</c> (a browser), is refused 403, one without the token 401, and
/// neither is applied.
/// </remarks>
public sealed class HookHttp(NodeOptions options, HookBook hooks, StopGate stopGate, PermissionGate permissions, DesignerGuard designerGuard, SessionTracker tracker, TimeProvider time, ILogger<HookHttp> logger)
{
    /// <summary>The file in the data folder that holds the hooks token.</summary>
    public const string TokenFile = "hook-token";

    /// <summary>The routes the hooks port opens (leg 2 adds the guard route here).</summary>
    internal static readonly HashSet<string> Routes = [NodeWire.HooksRoute];

    private readonly Lazy<byte[]> _token = new(() => Encoding.ASCII.GetBytes(ReadOrCreateToken(options.DataFolder)));

    /// <summary>
    /// The hooks token of the node whose data folder is <paramref name="dataFolder"/>: read from <see cref="TokenFile"/>, or made
    /// (random, owner-only on Unix) and written on first use, and the same after a restart.
    /// </summary>
    public static string ReadOrCreateToken(string dataFolder)
    {
        var path = Path.Combine(dataFolder, TokenFile);
        try
        {
            if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: >= 32 } kept)
            {
                return kept;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        var made = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        try
        {
            Directory.CreateDirectory(dataFolder);
            OwnerOnlyFile.WriteAllText(path, made);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory only: it holds until the node restarts.
        }
        return made;
    }

    private bool OnHooksPort(HttpContext context) => options.HooksPort > 0 && context.Connection.LocalPort == options.HooksPort;

    /// <summary>
    /// Answers one hook. On the hooks port: 403 off this machine or from a browser, 401 without the token. Then the hook is
    /// taken in; only PermissionRequest, Stop and PreToolUse can be answered with a decision, and every other event is applied and
    /// answered 204 at once.
    /// </summary>
    public async Task<IResult> AnswerAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (OnHooksPort(context))
        {
            if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) || context.Request.Headers.Origin.Count > 0)
            {
                return Refused(context, StatusCodes.Status403Forbidden);
            }
            var authorization = context.Request.Headers.Authorization.ToString();
            if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal)
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(authorization["Bearer ".Length..].Trim()), _token.Value))
            {
                logger.LogWarning("hooks: refused a hook without a valid token ({Reason})", authorization.Length == 0 ? "no token" : "a wrong token");
                return Refused(context, StatusCodes.Status401Unauthorized);
            }
        }
        try
        {
            using var hook = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellationToken);
            var root = hook.RootElement;
            var name = ClaudeAgentsJson.Text(root, "hook_event_name");
            string? allow = null;
            string? designerDeny = null;
            if (name == "PermissionRequest")
            {
                // A permission prompt for a call that only acts inside the session's own plane is allowed here, so no one is asked for it.
                // Decided before the hook is taken in, so a session the node lets go on is told working, never waiting on a prompt it does not show.
                allow = await permissions.DecideAsync(root, cancellationToken);
            }
            else if (name == "PreToolUse")
            {
                designerDeny = designerGuard.Decide(root);
            }
            // Applied inside the request, and before any answer: HookBook.Apply is in memory, and HTTP hooks arrive in order, so
            // answering first and applying later would let the same session's next hook overtake this one.
            if (hooks.Apply(root, time.GetUtcNow(), allowed: allow is not null) is { } session)
            {
                // Debug only: PreToolUse fires on every tool call. Logging__LogLevel__Pilot.Node=Debug shows them.
                logger.LogDebug("hook {Event} for {Session}", name, session[..Math.Min(8, session.Length)]);
                tracker.Kick();
            }
            // A designer's file write outside its design's draft/, or a shell line that is not a design verb or a read, is denied (PIL1151).
            // Answered after the hook is taken in, so the refused call is recorded for the session.
            if (designerDeny is { } deny)
            {
                logger.LogInformation("call refused for designer {Session}: {Tool}", ClaudeAgentsJson.Text(root, "session_id"), ClaudeAgentsJson.Text(root, "tool_name"));
                return Results.Text(deny, "application/json");
            }
            if (name == "Stop" && await stopGate.DecideAsync(root, cancellationToken) is { } decision)
            {
                if (ClaudeAgentsJson.Text(root, "session_id") is { Length: > 0 } heldSession)
                {
                    hooks.MarkStopHeld(heldSession);
                }
                logger.LogInformation("stop held for {Session} in {Cwd}: files not committed", ClaudeAgentsJson.Text(root, "session_id"), ClaudeAgentsJson.Text(root, "cwd"));
                return Results.Text(decision, "application/json");
            }
            if (allow is not null)
            {
                logger.LogInformation("permission allowed for {Session}: {Tool} in its plane", ClaudeAgentsJson.Text(root, "session_id"), ClaudeAgentsJson.Text(root, "tool_name"));
                return Results.Text(allow, "application/json");
            }
        }
        catch (JsonException)
        {
        }
        return Results.NoContent();
    }

    /// <summary>A hook refused before it was applied, counted as one label so a local process looping on a bad token shows in the hourly line.</summary>
    private static IResult Refused(HttpContext context, int status)
    {
        context.RequestServices.GetService<CommandCallers>()?.CountLan("hooks refused");
        return Results.StatusCode(status);
    }
}
