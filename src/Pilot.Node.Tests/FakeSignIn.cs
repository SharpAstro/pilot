using System.Buffers.Text;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Text;
using Pilot.Contracts;
using Pilot.Node.Flights;
using SharpAstro.AppShell;

namespace Pilot.Node.Tests;

/// <summary>A credential store in memory, which can be told to refuse.</summary>
internal sealed class MemoryCredentialStore : ICredentialStore
{
    public ConcurrentDictionary<string, string> Kept { get; } = [];

    /// <summary>How many characters it takes under one name, as Windows' store has a limit; none unless set.</summary>
    public int Most { get; init; } = int.MaxValue;

    /// <summary>What it throws at the next change, or after as many as <see cref="StillTakes"/> says.</summary>
    public Exception? Refuses { get; set; }

    /// <summary>How many changes it takes before it refuses.</summary>
    public int StillTakes { get; set; }

    /// <summary>What it throws as long as it cannot be read; null while it can.</summary>
    public Exception? Breaks { get; set; }

    public string? Get(string key) => Breaks is { } why ? throw why : Kept.GetValueOrDefault(key);

    public void Set(string key, string? value)
    {
        if (Refuses is { } refusal && StillTakes-- <= 0)
        {
            throw refusal;
        }
        if (value is null)
        {
            Kept.TryRemove(key, out _);
        }
        else
        {
            if (value.Length > Most)
            {
                throw new Win32Exception(1783, "The stub received bad data.");
            }
            // As Windows' store writes it: half a character comes back as another one.
            Kept[key] = Encoding.Unicode.GetString(Encoding.Unicode.GetBytes(value));
        }
    }
}

/// <summary>GitHub's and Google's part of a sign-in, as they answer it: a code, whether the person has entered it, the login for that, and a new token for the login.</summary>
internal sealed class FakeSignInServers : HttpMessageHandler
{
    public const string UserCode = "WDJB-MJHT";
    public const string DeviceCode = "the-device-code";
    public const string AccessToken = "gho_the-token-of-github";

    /// <summary>What the person did with the code: nothing yet (null), entered it (<c>yes</c>), or GitHub's word for how it ended (<c>access_denied</c>).</summary>
    public string? Person { get; set; }

    /// <summary>The number of the account they are signed in as at GitHub.</summary>
    public string Account { get; set; } = "4711";

    /// <summary>The login that Google gives.</summary>
    public string RefreshToken { get; set; } = "the-refresh-token";

    /// <summary>What Google signs, for a test in which somebody looks at the signature (<see cref="Remote.FakeLogins"/>).</summary>
    public Func<string>? Signed { get; set; }

    /// <summary>Google's word for a refusal; null when it agrees.</summary>
    public string? GoogleRefuses { get; set; }

    /// <summary>What Google's answer waits for; one that failed is no answer at all.</summary>
    public Task Google { get; set; } = Task.CompletedTask;

    /// <summary>Completed when Google is next asked, once what it will answer is settled.</summary>
    public TaskCompletionSource? AtGoogle { get; set; }

    /// <summary>GitHub's word for why it gives no code; null when it gives one.</summary>
    public string? GitHubRefuses { get; set; }

    /// <summary>What was asked for, in order: <c>code</c>, <c>entered?</c>, <c>login</c> and <c>renew</c>.</summary>
    public ConcurrentQueue<string> Asked { get; } = [];

    public int Times(string what) => Asked.Count(a => a == what);

    /// <summary>The keys that Google was asked with, in order.</summary>
    public ConcurrentQueue<string> Keys { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var (what, answer) = request.RequestUri?.GetLeftPart(UriPartial.Path) switch
        {
            "https://github.com/login/device/code" => ("code", GitHubRefuses is { } no
                ? Json($$"""{"error":"{{no}}"}""")
                : Json($$"""{"device_code":"{{DeviceCode}}","user_code":"{{UserCode}}","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""")),
            "https://github.com/login/oauth/access_token" => ("entered?", Person == "yes"
                ? Json($$"""{"access_token":"{{AccessToken}}","token_type":"bearer","scope":""}""")
                : Json($$"""{"error":"{{Person ?? "authorization_pending"}}"}""")),
            "https://identitytoolkit.googleapis.com/v1/accounts:signInWithIdp" => ("login", FromGoogle("localId", "idToken", "refreshToken", "expiresIn")),
            "https://securetoken.googleapis.com/v1/token" => ("renew", FromGoogle("user_id", "id_token", "refresh_token", "expires_in")),
            var other => throw new InvalidOperationException($"nobody is asked at {other} in a sign-in"),
        };
        Asked.Enqueue(what);
        if (what is "login" or "renew")
        {
            Keys.Enqueue((request.RequestUri?.Query ?? "").Replace("?key=", ""));
            AtGoogle?.TrySetResult();
            await Google.WaitAsync(cancellationToken);
        }
        return answer;
    }

    private HttpResponseMessage FromGoogle(string uid, string idToken, string refreshToken, string expiresIn) => GoogleRefuses is { } no
        ? Json($$"""{ "error": { "code": 400, "message": "{{no}}" } }""", HttpStatusCode.BadRequest)
        : Json($$"""{ "{{uid}}": "uid-1", "{{idToken}}": "{{IdToken()}}", "{{refreshToken}}": "{{RefreshToken}}", "{{expiresIn}}": "3600" }""");

    // What Google signs: whose account at GitHub it is. Nobody here looks at the signature.
    private string IdToken()
    {
        if (Signed is { } signed)
        {
            return signed();
        }
        var claims = $$$"""{"firebase":{"identities":{"github.com":["{{{Account}}}"]},"sign_in_provider":"github.com"} }""";
        return $"header.{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims))}.signature";
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

/// <summary>The sign-ins that tests make.</summary>
internal static class FakeSignIn
{
    /// <summary>One for a test that is about something else: it has no key, and so asks nobody anything.</summary>
    public static GitHubSignIn None => With(new MemoryCredentialStore(), new FakeSignInServers(), TimeProvider.System);

    public static GitHubSignIn With(ICredentialStore store, FakeSignInServers servers, TimeProvider time, Func<GitHubAccount?>? gh = null, Microsoft.Extensions.Logging.ILogger<GitHubSignIn>? logger = null, string? builtIn = null) =>
        new(new UserSecrets(store, static name => $"the test's store ({name})"), builtIn, _ => Task.FromResult(gh is null ? new GitHubAccount("4711", "ada") : gh()),
            new HttpClient(servers, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan }, time, logger);
}
