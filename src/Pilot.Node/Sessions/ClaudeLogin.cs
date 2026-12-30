using System.Text.Json;

namespace Pilot.Node.Sessions;

/// <summary>
/// Whether a profile's <c>.credentials.json</c> holds a claude.ai login (#2242). With <c>ANTHROPIC_API_KEY</c> set Claude Code uses the key,
/// and a key session is refused Remote Control, so the node leaves the key out of what it starts where there is such a login.
/// <c>claude auth status</c> cannot say: with the key set it answers <c>api_key</c> and does not name the stored login (probed on 2.1.358).
/// No token is ever kept or logged.
/// </summary>
public static class ClaudeLogin
{
    /// <summary>The variable that makes Claude Code use an API key instead of the stored login.</summary>
    public const string ApiKeyVariable = "ANTHROPIC_API_KEY";

    /// <summary>
    /// True when <paramref name="credentialsFile"/> has a <c>claudeAiOauth</c> object with a refresh token, or an access token not past
    /// <c>expiresAt</c>, and no <c>refreshTokenExpiresAt</c> in the past (both in ms). No file, a read error or bad JSON is no login.
    /// </summary>
    public static bool IsStored(string credentialsFile, DateTimeOffset now)
    {
        try
        {
            // Shared: Claude Code rewrites the file when it refreshes the token.
            using var stream = new FileStream(credentialsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) || oauth.ValueKind != JsonValueKind.Object
                || Past(oauth, "refreshTokenExpiresAt", now))
            {
                return false;
            }
            return Held(oauth, "refreshToken") || Held(oauth, "accessToken") && !Past(oauth, "expiresAt", now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool Held(JsonElement oauth, string name) =>
        oauth.TryGetProperty(name, out var token) && token.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(token.GetString());

    private static bool Past(JsonElement oauth, string name, DateTimeOffset now) =>
        oauth.TryGetProperty(name, out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt64(out var ms) && ms <= now.ToUnixTimeMilliseconds();
}

/// <summary>
/// What a test gives <see cref="ClaudeCli.StartInfo"/> instead of the machine's own: the credentials file, the time and the API key the
/// environment holds. The key is a parameter, so a test sets no variable of the test process.
/// </summary>
internal sealed record ApiKeyProbe(string CredentialsFile, DateTimeOffset Now, string? ApiKey);
