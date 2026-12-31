using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Pilot.Node.Remote;

namespace Pilot.Node.Tests.Remote;

/// <summary>Google's part of a login that a device shows: the key that signs it, and the page where everybody reads that key.</summary>
internal sealed class FakeLogins(TimeProvider time) : HttpMessageHandler
{
    private readonly RSA _key = RSA.Create(2048);

    /// <summary>What the key is called that signs from now on.</summary>
    public string KeyId { get; set; } = "key-1";

    /// <summary>How often the keys were read.</summary>
    public int Read { get; private set; }

    /// <summary>Whether the page with the keys cannot be reached.</summary>
    public bool Away { get; set; }

    /// <summary>Google's page as the node reads it.</summary>
    public LoginCheck Check() => new(new HttpClient(this, disposeHandler: false), time);

    /// <summary>A login of the person who has the number <paramref name="account"/> at GitHub.</summary>
    /// <param name="change">Turns the claims into others, in place of the ones that Google would write.</param>
    /// <param name="by">Another key than Google's.</param>
    /// <param name="head">Another beginning than Google's.</param>
    public string Of(string account = "4711", TimeSpan? goodFor = null, Func<string, string>? change = null, RSA? by = null, string? head = null)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var until = now + (long)(goodFor ?? TimeSpan.FromHours(1)).TotalSeconds;
        var claims = $$"""
            {"iss":"https://securetoken.google.com/sharpastro-pilot","aud":"sharpastro-pilot","auth_time":{{now}},"user_id":"uid-1","sub":"uid-1","iat":{{now}},"exp":{{until}},
             "firebase":{"identities":{"github.com":["{{account}}"]},"sign_in_provider":"github.com"} }
            """;
        var signed = $"{Text(head ?? $$"""{"alg":"RS256","kid":"{{KeyId}}","typ":"JWT"}""")}.{Text(change?.Invoke(claims) ?? claims)}";
        return $"{signed}.{Base64Url.EncodeToString((by ?? _key).SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
    }

    private static string Text(string json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri?.ToString() != LoginCheck.KeysAt)
        {
            throw new InvalidOperationException($"nobody is asked at {request.RequestUri} to check a login");
        }
        Read++;
        if (Away)
        {
            throw new HttpRequestException("No such host is known.");
        }
        var key = _key.ExportParameters(includePrivateParameters: false);
        var answer = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"keys":[{"kty":"RSA","alg":"RS256","use":"sig","kid":"{{KeyId}}","n":"{{Base64Url.EncodeToString(key.Modulus)}}","e":"{{Base64Url.EncodeToString(key.Exponent)}}"}]}""", Encoding.UTF8, "application/json"),
        };
        answer.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { Public = true, MaxAge = TimeSpan.FromHours(6) };
        return Task.FromResult(answer);
    }

    protected override void Dispose(bool disposing)
    {
        _key.Dispose();
        base.Dispose(disposing);
    }
}
