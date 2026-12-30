using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The API key is left out of what the node starts where the profile holds a claude.ai login (#2242), and kept where it does not. Every test
/// gives its own credentials file, time and key, so none reads this machine's login.
/// </summary>
public sealed class ClaudeLoginTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 9, 0, 0, TimeSpan.Zero);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pilot-login-" + Guid.NewGuid().ToString("N"));

    private string Credentials => Path.Combine(_folder, ".credentials.json");

    public ClaudeLoginTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            TestDirs.DeleteTree(_folder);
        }
    }

    private static long Ms(TimeSpan from) => (Now + from).ToUnixTimeMilliseconds();

    private bool KeyStays() =>
        ClaudeCli.StartInfo("claude", ["agents"], null, probe: new ApiKeyProbe(Credentials, Now, "sk-test-key")).Environment.ContainsKey(ClaudeLogin.ApiKeyVariable);

    private void Write(string json) => File.WriteAllText(Credentials, json);

    [Fact]
    public void ARefreshTokenIsALoginAndTheKeyIsLeftOut()
    {
        Write($$$"""{"claudeAiOauth":{"accessToken":"a","refreshToken":"r","expiresAt":{{{Ms(TimeSpan.FromHours(-1))}}}}}""");

        KeyStays().ShouldBeFalse();
    }

    [Fact]
    public void AnAccessTokenNotPastItsExpiryIsALogin()
    {
        Write($$$"""{"claudeAiOauth":{"accessToken":"a","expiresAt":{{{Ms(TimeSpan.FromHours(1))}}}}}""");

        KeyStays().ShouldBeFalse();
    }

    [Fact]
    public void AnExpiredAccessTokenWithNoRefreshTokenIsNoLogin()
    {
        Write($$$"""{"claudeAiOauth":{"accessToken":"a","expiresAt":{{{Ms(TimeSpan.FromHours(-1))}}}}}""");

        KeyStays().ShouldBeTrue();
    }

    [Fact]
    public void ALoginPastItsRefreshTokensExpiryIsNoLogin()
    {
        Write($$$"""{"claudeAiOauth":{"accessToken":"a","refreshToken":"r","expiresAt":{{{Ms(TimeSpan.FromHours(1))}}},"refreshTokenExpiresAt":{{{Ms(TimeSpan.FromMinutes(-1))}}}}}""");

        KeyStays().ShouldBeTrue();
    }

    [Fact]
    public void WithNoFileTheKeyStays() => KeyStays().ShouldBeTrue();

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"claudeAiOauth":"x"}""")]
    [InlineData("""{"claudeAiOauth":{}}""")]
    public void AFileWithNoLoginLeavesTheKey(string json)
    {
        Write(json);

        KeyStays().ShouldBeTrue();
    }

    [Fact]
    public void AFileThatCannotBeReadLeavesTheKey()
    {
        // A folder where the file should be: opening it fails.
        Directory.CreateDirectory(Credentials);

        KeyStays().ShouldBeTrue();
    }

    [Fact]
    public void AFileClaudeCodeHasOpenForWritingIsStillRead()
    {
        Write("""{"claudeAiOauth":{"refreshToken":"r"}}""");
        using var writer = new FileStream(Credentials, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

        KeyStays().ShouldBeFalse();
    }
}
