// The wire half of the cat's channel: what the node (for the watchtower's MCP tools over HTTP) and `pilot-buddy mcp` (for a config written before) share with the
// cat. It lives in Pilot.Commands, which Pilot.Node and Pilot.Buddy both reference, and keeps the namespace Pilot.Buddy it was written in. Hand-written JSON, no
// reflection: Pilot.Buddy is Native AOT.
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Pilot.Buddy;

/// <summary>One call the watchtower's MCP server relays to the running buddy: the tool (<c>say</c>, <c>point</c>, <c>state</c>, <c>sleep</c>) and its arguments.</summary>
public sealed record BuddyCall(string Tool, string? Text = null, string? Urgency = null, string? Card = null)
{
    public const string Say = "say";
    public const string Point = "point";
    public const string State = "state";
    public const string Sleep = "sleep";

    /// <summary>The memory report (managed heap, private bytes, atlas, swapchain, mirror): offered as <c>buddy_memory</c>.</summary>
    public const string Memory = "memory";

    /// <summary>Opens the settings card: sent by <c>pilot-buddy settings</c>, not offered to the watchtower.</summary>
    public const string Settings = "settings";
}

/// <summary>What the buddy answers a call with; <paramref name="Ok"/> false is a refusal the tool reports as an error.</summary>
public sealed record BuddyAnswer(bool Ok, string Text)
{
    /// <summary>What every tool answers when no buddy listens on this desktop.</summary>
    public const string NoBuddyText = "no buddy on this desktop";

    /// <summary>The answer when no buddy listens: said at once, nothing waits.</summary>
    public static BuddyAnswer NoBuddy { get; } = new(true, NoBuddyText);
}

/// <summary>The road from the MCP server to the buddy: a named pipe in production, the relay itself in a test.</summary>
public interface IBuddyLink
{
    /// <summary>Relays <paramref name="call"/> and returns the buddy's answer, or <see cref="BuddyAnswer.NoBuddy"/> when none listens.</summary>
    Task<BuddyAnswer> CallAsync(BuddyCall call, CancellationToken cancellationToken);
}

/// <summary>
/// The wire of the local channel: one JSON line a call, one JSON line an answer, written and read by hand (no reflection, so it is AOT-clean).
/// </summary>
public static class BuddyWire
{
    public static string Write(BuddyCall call)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("tool", call.Tool);
            writer.WriteString("text", call.Text);
            writer.WriteString("urgency", call.Urgency);
            writer.WriteString("card", call.Card);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static string Write(BuddyAnswer answer)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("ok", answer.Ok);
            writer.WriteString("text", answer.Text);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static BuddyCall? ReadCall(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            return root.TryGetProperty("tool", out var tool) && tool.GetString() is { Length: > 0 } name
                ? new BuddyCall(name, Str(root, "text"), Str(root, "urgency"), Str(root, "card"))
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static BuddyAnswer? ReadAnswer(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            return new BuddyAnswer(root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True, Str(root, "text") ?? string.Empty);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement root, string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>Where the running buddy listens: one named pipe per user.</summary>
public static class BuddyPipeName
{
    public static string ForUser(string user)
    {
        var safe = new string([.. user.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-')]);
        return "pilot-buddy-" + safe;
    }

    public static string Current => ForUser(Environment.UserName);

    /// <summary>True when something listens on the pipe, asked of the file system so a missing buddy is known at once and nothing waits on a connect.</summary>
    public static bool Listening(string name) =>
        File.Exists(OperatingSystem.IsWindows() ? @"\\.\pipe\" + name : Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + name));
}

/// <summary>
/// The MCP server's end: connects to the buddy's pipe with a short deadline. With no buddy listening it answers <see cref="BuddyAnswer.NoBuddy"/>
/// without a connect; a buddy that listens but does not answer in time gets a refusal, never a wait without end.
/// </summary>
public sealed class PipeBuddyLink(string pipeName, TimeSpan deadline, TimeProvider time) : IBuddyLink
{
    public async Task<BuddyAnswer> CallAsync(BuddyCall call, CancellationToken cancellationToken)
    {
        if (!BuddyPipeName.Listening(pipeName))
        {
            return BuddyAnswer.NoBuddy;
        }
        using var limit = new CancellationTokenSource(deadline, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(linked.Token).ConfigureAwait(false);
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(BuddyWire.Write(call).AsMemory(), linked.Token).ConfigureAwait(false);
            var line = await reader.ReadLineAsync(linked.Token).ConfigureAwait(false);
            return line is null ? BuddyAnswer.NoBuddy : BuddyWire.ReadAnswer(line) ?? new BuddyAnswer(false, "the buddy answered something this server cannot read");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new BuddyAnswer(false, "the buddy did not answer in time");
        }
        catch (IOException)
        {
            return BuddyAnswer.NoBuddy;
        }
    }
}
