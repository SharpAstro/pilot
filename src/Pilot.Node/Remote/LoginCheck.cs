using System.Buffers.Text;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SharpAstro.Firebase;

namespace Pilot.Node.Remote;

/// <summary>Whose a login is that a device showed: the number of the account at GitHub, and until when it is good; or why it is not.</summary>
internal readonly record struct CheckedLogin(string Account, DateTimeOffset Until, string? Why = null)
{
    public static CheckedLogin No(string why) => new("", default, why);
}

/// <summary>
/// Checks the login that a device shows, as the relay does before it, whose word a node does not take for it: a token that Firebase signed, checked the way its documentation says
/// (https://firebase.google.com/docs/auth/admin/verify-id-tokens), for pilot's project, of a sign-in with GitHub, and not over.
/// <para>It says who the person is, and never which device it is: that is proved by the key the device was paired with.</para>
/// </summary>
/// <param name="http">Asks Google for its keys.</param>
internal sealed class LoginCheck(HttpClient http, TimeProvider time)
{
    /// <summary>Google's keys for these tokens. They change every few days, and each answer says how long it is good for.</summary>
    internal const string KeysAt = "https://www.googleapis.com/service_accounts/v1/jwk/securetoken@system.gserviceaccount.com";

    // Google's clock may be a little ahead of this one.
    private static readonly TimeSpan Ahead = TimeSpan.FromMinutes(1);

    // A key that nobody has heard of is asked for once a minute at most, and no answer is waited for longer than this.
    private static readonly TimeSpan AskAgain = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AskLimit = TimeSpan.FromSeconds(8);

    private sealed record Keys(ImmutableDictionary<string, RSAParameters> ById, DateTimeOffset Asked, DateTimeOffset Until);

    private readonly SemaphoreSlim _asking = new(1, 1);
    private Keys _keys = new(ImmutableDictionary<string, RSAParameters>.Empty, DateTimeOffset.MinValue, DateTimeOffset.MinValue);

    /// <summary>Whose <paramref name="token"/> is, or why it is no login that counts.</summary>
    public async Task<CheckedLogin> ReadAsync(string token, CancellationToken cancellationToken)
    {
        if (token.Split('.') is not [var head, var body, var signature] || Bytes(signature) is not { } signed)
        {
            return CheckedLogin.No("what it showed is no login");
        }
        using var how = Json(head);
        using var says = Json(body);
        if (how is null || says is null || CloudJson.StringOr(how.RootElement, "alg") != "RS256")
        {
            return CheckedLogin.No("what it showed is no login");
        }
        RSAParameters? key;
        try
        {
            key = await KeyAsync(CloudJson.StringOr(how.RootElement, "kid"), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return CheckedLogin.No("its login could not be checked, as Google's keys could not be read");
        }
        if (key is not { } googles || !IsSigned($"{head}.{body}", signed, googles))
        {
            return CheckedLogin.No("its login is not signed by Google");
        }
        var now = time.GetUtcNow();
        var until = Time(says.RootElement, "exp");
        if (until <= now)
        {
            return CheckedLogin.No("its login is over");
        }
        var firebase = CloudJson.Child(says.RootElement, "firebase");
        var accounts = CloudJson.Child(CloudJson.Child(firebase, "identities"), "github.com");
        var account = accounts.ValueKind == JsonValueKind.Array && accounts.GetArrayLength() > 0 && accounts[0].ValueKind == JsonValueKind.String ? accounts[0].GetString() : null;
        return CloudJson.StringOr(says.RootElement, "aud") == GitHubSignIn.Project
            && CloudJson.StringOr(says.RootElement, "iss") == $"https://securetoken.google.com/{GitHubSignIn.Project}"
            && CloudJson.StringOr(says.RootElement, "sub").Length > 0
            && Time(says.RootElement, "iat") <= now + Ahead
            && Time(says.RootElement, "auth_time") <= now + Ahead
            && CloudJson.StringOr(firebase, "sign_in_provider") == "github.com"
            && account is { Length: > 0 }
            ? new CheckedLogin(account, until)
            : CheckedLogin.No("its login is not one with GitHub for pilot");
    }

    /// <summary>When <paramref name="token"/> is over, by what it says itself: for one of this machine's own, and no proof of anything. Null when it says nothing of it.</summary>
    public static DateTimeOffset? EndOf(string token)
    {
        using var says = token.Split('.') is [_, var body, _] ? Json(body) : null;
        return says is not null && Time(says.RootElement, "exp") is var end && end != DateTimeOffset.MinValue ? end : null;
    }

    // A time that is not there is in no way good: the end of a login long ago, and its beginning far ahead.
    private static DateTimeOffset Time(JsonElement says, string name) =>
        CloudJson.Child(says, name) is { ValueKind: JsonValueKind.Number } given && given.TryGetInt64(out var seconds) && seconds is > 0 and < 253402300800
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : name == "exp" ? DateTimeOffset.MinValue : DateTimeOffset.MaxValue;

    private static bool IsSigned(string what, byte[] signature, RSAParameters key)
    {
        using var rsa = RSA.Create(key);
        return rsa.KeySize >= 2048 && rsa.VerifyData(Encoding.ASCII.GetBytes(what), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private async Task<RSAParameters?> KeyAsync(string id, CancellationToken cancellationToken)
    {
        if (id.Length == 0)
        {
            return null;
        }
        await _asking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = time.GetUtcNow();
            if (now >= _keys.Until || !_keys.ById.ContainsKey(id) && now >= _keys.Asked + AskAgain)
            {
                _keys = await AskAsync(now, cancellationToken).ConfigureAwait(false);
            }
            return _keys.ById.TryGetValue(id, out var key) ? key : null;
        }
        finally
        {
            _asking.Release();
        }
    }

    private async Task<Keys> AskAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(AskLimit);
        using var answer = await http.GetAsync(KeysAt, limit.Token).ConfigureAwait(false);
        answer.EnsureSuccessStatusCode();
        using var said = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false));
        var keys = ImmutableDictionary.CreateBuilder<string, RSAParameters>();
        var given = CloudJson.Child(said.RootElement, "keys");
        foreach (var key in given.ValueKind == JsonValueKind.Array ? given.EnumerateArray() : default)
        {
            var (id, modulus, exponent) = (CloudJson.StringOr(key, "kid"), CloudJson.StringOr(key, "n"), CloudJson.StringOr(key, "e"));
            if (CloudJson.StringOr(key, "kty") == "RSA" && id.Length > 0 && modulus.Length > 0 && exponent.Length > 0)
            {
                keys[id] = new RSAParameters { Modulus = Base64Url.DecodeFromChars(modulus), Exponent = Base64Url.DecodeFromChars(exponent) };
            }
        }
        return new Keys(keys.ToImmutable(), now, now + (answer.Headers.CacheControl?.MaxAge ?? TimeSpan.Zero));
    }

    private static JsonDocument? Json(string part) => Bytes(part) is { } bytes ? CloudJson.TryParse(Encoding.UTF8.GetString(bytes)) : null;

    private static byte[]? Bytes(string part)
    {
        try
        {
            return Base64Url.DecodeFromChars(part);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
