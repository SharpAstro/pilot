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
/// (<see cref="TokenFile"/>), over a connection that a program of this user's made (<see cref="OwnUserOnly"/>); one on the socket needs none, as the socket folder's permissions are its access control. A request on
/// the port that is not from loopback, or carries an <c>Origin</c> (a browser), is refused 403, one without the token 401, and
/// neither is applied.
/// </remarks>
public sealed class HookHttp(NodeOptions options, HookBook hooks, StopGate stopGate, PermissionGate permissions, DesignerGuard designerGuard, SessionTracker tracker, TimeProvider time, SessionAsks asks, ShellLines shellLines, ILogger<HookHttp> logger, SearchPlaces places, MergeGuard.GitQuery? gitQuery = null)
{
    /// <summary>The file in the data folder that holds the hooks token.</summary>
    public const string TokenFile = "hook-token";

    /// <summary>
    /// Whether hooks are pointed at the node's hooks port: it is bound (false when another program holds it, or on a node that serves none), and nobody else
    /// has an account on this computer (<see cref="NodeOptions.Shared"/>), where the port only answers what was pointed at it before. NodeSetup reads it.
    /// </summary>
    public bool Serving { get; set; }

    private readonly Lazy<string> _token = new(() => ReadOrCreateToken(options.DataFolder));

    /// <summary>
    /// The node's hooks token, made once: the port's check, what setup writes into Claude's settings (<see cref="NodeSetup.HooksToken"/>)
    /// and the designer's guard all read this one value, so a data folder that cannot keep <see cref="TokenFile"/> still gives them one
    /// token, not one random token each (which would answer every hook 401). Only the CLI paths that run without a node read the file.
    /// </summary>
    public string Token => _token.Value;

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

    /// <summary>On the hooks port: 403 off this machine or from a browser, 401 without the token; null when the request may go on (always, on the socket).</summary>
    private IResult? Refusal(HttpContext context)
    {
        if (OnHooksPort(context))
        {
            if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) || context.Request.Headers.Origin.Count > 0)
            {
                return Refused(context, StatusCodes.Status403Forbidden);
            }
            var authorization = context.Request.Headers.Authorization.ToString();
            if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal)
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(authorization["Bearer ".Length..].Trim()), Encoding.ASCII.GetBytes(Token)))
            {
                logger.LogWarning("hooks: refused a hook without a valid token ({Reason})", authorization.Length == 0 ? "no token" : "a wrong token");
                return Refused(context, StatusCodes.Status401Unauthorized);
            }
        }
        return null;
    }

    /// <summary>
    /// The merge guard, the search rule and the test guard for the PreToolUse of one shell call, Grep, Glob or Read, composed as <see cref="MergeGuard.RunAsync"/> does:
    /// the deny it would print, or 204. It applies nothing to the <see cref="HookBook"/>, since the <c>*</c> PreToolUse hook already
    /// reports the call. The node's own options stand for what the hook process read from its environment, and a non-empty
    /// <c>X-Pilot-Session</c> header (<c>$PILOT_SESSION</c>, sent by the HTTP hook) counts as the node-session witness the variable was.
    /// The git call runs off the request thread. A line that is let through is kept (<see cref="ShellLines"/>) before the answer, so it is there when the shell runs it.
    /// </summary>
    public async Task<IResult> GuardAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Refusal(context) is { } refused)
        {
            return refused;
        }
        string? json = null;
        try
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            json = await reader.ReadToEndAsync(cancellationToken);
            var header = context.Request.Headers["X-Pilot-Session"].ToString();
            var git = gitQuery ?? MergeGuard.RunGit;
            bool OfTheNode() => TestGuard.IsNodeSession(json, _ => header, SessionRoster.FileIn(options.DataFolder));
            var reason = await Task.Run(() => MergeGuard.Decide(json, git, options.Machine, options.WatchtowerFolder, OfTheNode, places: places) ?? TestGuard.Decide(json, OfTheNode), cancellationToken);
            if (reason is not null)
            {
                // Given up while the guards decided, which the run of them does not observe: the deny goes unread and the line runs.
                if (cancellationToken.IsCancellationRequested)
                {
                    Hear(json, shellLines.Missed);
                }
                return Results.Text(MergeGuard.Answer(reason), "application/json");
            }
        }
        catch (OperationCanceledException)
        {
            // Claude Code gave up on the answer and runs the line all the same.
            Hear(json, shellLines.Missed);
            throw;
        }
        catch (Exception)
        {
            // Fail-open, as the hook process is.
        }
        Hear(json, shellLines.Note);
        return Results.NoContent();
    }

    // Keeping a line must neither refuse the call nor hold it up.
    private void Hear(string? json, Action<string> hear)
    {
        try
        {
            // The body was never read: a line may have run that nothing here can name a session for.
            if (json is null)
            {
                shellLines.MissedUnread();
                return;
            }
            hear(json);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Only the kind: the line can hold a secret, and an exception's message can quote it.
            logger.LogDebug("hooks: a shell line was not kept ({Kind})", ex.GetType().Name);
        }
    }

    private bool OnHooksPort(HttpContext context) => options.HooksPort > 0 && context.Connection.LocalPort == options.HooksPort;

    /// <summary>
    /// Answers one hook. On the hooks port: 403 off this machine or from a browser, 401 without the token. Then the hook is
    /// taken in; only PermissionRequest, Stop and PreToolUse can be answered with a decision, and every other event is applied and
    /// answered 204 at once. A PermissionRequest that the node does not allow itself, from a session the node started that is not the
    /// watchtower, stays open (<see cref="SessionAsks"/>) until the person answers it or the prompt ends.
    /// </summary>
    public async Task<IResult> AnswerAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Refusal(context) is { } refused)
        {
            return refused;
        }
        try
        {
            using var hook = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellationToken);
            var root = hook.RootElement;
            var name = ClaudeAgentsJson.Text(root, "hook_event_name");
            // The session's own turn went on: what it asked stands no more. Before the Stop is decided, which may hold it.
            if (name is not null && ClaudeAgentsJson.Text(root, "agent_id") is null or "" && ClaudeAgentsJson.Text(root, "session_id") is { Length: > 0 } speaking)
            {
                asks.Heard(speaking, name);
            }
            string? allow = null;
            var lateAllow = false;
            string? designerDeny = null;
            if (name == "PermissionRequest")
            {
                // A permission prompt for a call that only acts inside the session's own plane is allowed here, so no one is asked for it.
                // Decided before the hook is taken in, so a session the node lets go on is told working, never waiting on a prompt it does not show.
                allow = await permissions.DecideAsync(root, cancellationToken);
                // A late Allow once (SessionAsks.Grant) lets the very same call through without asking again.
                if (allow is null && Held(context, root) && asks.TakeGrant(root) is { } granted)
                {
                    logger.LogInformation("permission allowed for {Session}: {Tool}, by a late Allow once", ClaudeAgentsJson.Text(root, "session_id"), ClaudeAgentsJson.Text(root, "tool_name"));
                    allow = granted;
                    lateAllow = true;
                }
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
            if (name == "Stop" && await stopGate.DecideWithHoldAsync(root, cancellationToken) is { Decision: { } decision, Reason: var holdReason })
            {
                if (ClaudeAgentsJson.Text(root, "session_id") is { Length: > 0 } heldSession)
                {
                    hooks.MarkStopHeld(heldSession, holdReason);
                }
                logger.LogInformation("stop held for {Session} in {Cwd}: {Reason}", ClaudeAgentsJson.Text(root, "session_id"), ClaudeAgentsJson.Text(root, "cwd"), holdReason);
                return Results.Text(decision, "application/json");
            }
            if (allow is not null)
            {
                if (!lateAllow)
                {
                    logger.LogInformation("permission allowed for {Session}: {Tool} in its plane", ClaudeAgentsJson.Text(root, "session_id"), ClaudeAgentsJson.Text(root, "tool_name"));
                }
                return Results.Text(allow, "application/json");
            }
            if (name == "PermissionRequest" && Held(context, root) && await asks.HoldAsync(root, cancellationToken) is { } answer)
            {
                return Results.Text(answer, "application/json");
            }
        }
        catch (JsonException)
        {
        }
        return Results.NoContent();
    }

    // Only a session of the node's waits for its card: a person's own answers in its terminal, and the watchtower over its stream.
    private bool Held(HttpContext context, JsonElement hook)
    {
        var header = context.Request.Headers["X-Pilot-Session"].ToString();
        return TestGuard.IsNodeSession(hook.GetRawText(), _ => header, SessionRoster.FileIn(options.DataFolder))
            && ClaudeAgentsJson.Text(hook, "session_id") is { } session && !asks.IsWatchtower(session);
    }

    /// <summary>A hook refused before it was applied, counted as one label so a local process looping on a bad token shows in the hourly line.</summary>
    private static IResult Refused(HttpContext context, int status)
    {
        context.RequestServices.GetService<CommandCallers>()?.CountLan("hooks refused");
        return Results.StatusCode(status);
    }
}
