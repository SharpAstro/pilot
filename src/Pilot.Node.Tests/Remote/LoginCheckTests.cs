using System.Security.Cryptography;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>The node's own look at the login that a device shows: whoever signed it, for what, and until when.</summary>
public sealed class LoginCheckTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RemoteTime _time = new(new DateTimeOffset(2026, 12, 31, 14, 20, 0, TimeSpan.Zero));
    private readonly FakeLogins _google;

    public LoginCheckTests() => _google = new FakeLogins(_time);

    public void Dispose() => _google.Dispose();

    [Fact]
    public async Task ALoginSaysWhoseItIsAndUntilWhen()
    {
        var login = await _google.Check().ReadAsync(_google.Of("4711", TimeSpan.FromMinutes(20)), Ct);

        login.ShouldBe(new CheckedLogin("4711", _time.GetUtcNow() + TimeSpan.FromMinutes(20)));
    }

    public static TheoryData<string, string, string> NotForPilot => new()
    {
        { "another project's", "\"aud\":\"sharpastro-pilot\"", "\"aud\":\"some-other\"" },
        { "another issuer's", "securetoken.google.com/sharpastro-pilot", "securetoken.google.com/some-other" },
        { "nobody's", "\"sub\":\"uid-1\"", "\"sub\":\"\"" },
        { "of another way to sign in", "\"sign_in_provider\":\"github.com\"", "\"sign_in_provider\":\"anonymous\"" },
        { "without an account", "\"github.com\":[\"4711\"]", "\"google.com\":[\"4711\"]" },
        { "with an empty account", "[\"4711\"]", "[\"\"]" },
        { "with a number for the account", "[\"4711\"]", "[4711]" },
        { "without the time it was given", "\"iat\":", "\"was\":" },
        { "without the time of the sign-in", "\"auth_time\":", "\"was\":" },
    };

    [Theory]
    [MemberData(nameof(NotForPilot))]
    public async Task ALoginThatIsNotForPilotDoesNotCount(string whose, string part, string other)
    {
        var login = _google.Of(change: claims => claims.Contains(part) ? claims.Replace(part, other) : throw new InvalidOperationException($"no {part} in it"));

        (await _google.Check().ReadAsync(login, Ct)).Why.ShouldBe("its login is not one with GitHub for pilot", whose);
    }

    [Fact]
    public async Task ALoginThatIsOverDoesNotCount()
    {
        var login = _google.Of(goodFor: TimeSpan.FromMinutes(20));
        var check = _google.Check();
        _time.Pass(TimeSpan.FromMinutes(20) - TimeSpan.FromSeconds(1));
        (await check.ReadAsync(login, Ct)).Why.ShouldBeNull();
        _time.Pass(TimeSpan.FromSeconds(1));

        (await check.ReadAsync(login, Ct)).Why.ShouldBe("its login is over");
        // Nor one that does not say until when.
        (await check.ReadAsync(_google.Of(change: claims => claims.Replace("\"exp\":", "\"ends\":")), Ct)).Why.ShouldBe("its login is over");
    }

    [Fact]
    public async Task ALoginOfTomorrowDoesNotCount()
    {
        _time.Pass(TimeSpan.FromMinutes(2));
        var login = _google.Of();
        _time.SetBack(TimeSpan.FromMinutes(2));

        (await _google.Check().ReadAsync(login, Ct)).Why.ShouldBe("its login is not one with GitHub for pilot");
        // Google's clock may be a little ahead.
        _time.Pass(TimeSpan.FromMinutes(1));
        (await _google.Check().ReadAsync(login, Ct)).Why.ShouldBeNull();
    }

    [Fact]
    public async Task ALoginThatSomebodyElseSignedDoesNotCount()
    {
        using var other = RSA.Create(2048);
        var check = _google.Check();

        (await check.ReadAsync(_google.Of(by: other), Ct)).Why.ShouldBe("its login is not signed by Google");
        // Nor one with a name of a key that Google does not have, or that says it has no signature.
        (await check.ReadAsync(_google.Of(head: """{"alg":"RS256","kid":"key-9"}"""), Ct)).Why.ShouldBe("its login is not signed by Google");
        (await check.ReadAsync(_google.Of(head: """{"alg":"RS256"}"""), Ct)).Why.ShouldBe("its login is not signed by Google");
        (await check.ReadAsync(_google.Of(head: """{"alg":"none","kid":"key-1"}"""), Ct)).Why.ShouldBe("what it showed is no login");
        (await check.ReadAsync(_google.Of(head: """{"alg":"HS256","kid":"key-1"}"""), Ct)).Why.ShouldBe("what it showed is no login");
        // Nor one whose words were changed after it was signed.
        var parts = _google.Of("4711").Split('.');
        (await check.ReadAsync($"{parts[0]}.{_google.Of("4712").Split('.')[1]}.{parts[2]}", Ct)).Why.ShouldBe("its login is not signed by Google");
    }

    [Theory]
    [InlineData("")]
    [InlineData("no login")]
    [InlineData("a.b.c")]
    [InlineData("...")]
    [InlineData("e30.e30.")]
    [InlineData("%%%.%%%.%%%")]
    [InlineData("WzFd.WzFd.WzFd")]
    public async Task WhatIsNoLoginIsSaidToBeNone(string what) => (await _google.Check().ReadAsync(what, Ct)).Why.ShouldBe("what it showed is no login");

    [Fact]
    public async Task GooglesKeysAreReadWhenTheyAreNeededAndNotForEveryLogin()
    {
        var check = _google.Check();
        (await check.ReadAsync(_google.Of(), Ct)).Why.ShouldBeNull();
        (await check.ReadAsync(_google.Of(), Ct)).Why.ShouldBeNull();
        _google.Read.ShouldBe(1);

        // Google has a new one: an unknown name is asked for, once a minute at most.
        _google.KeyId = "key-2";
        (await check.ReadAsync(_google.Of(), Ct)).Why.ShouldBe("its login is not signed by Google");
        _google.Read.ShouldBe(1);
        _time.Pass(TimeSpan.FromMinutes(1));
        (await check.ReadAsync(_google.Of(), Ct)).Why.ShouldBeNull();
        _google.Read.ShouldBe(2);

        // And they are read again when Google said to.
        _time.Pass(TimeSpan.FromHours(6));
        (await check.ReadAsync(_google.Of(), Ct)).Why.ShouldBeNull();
        _google.Read.ShouldBe(3);
    }

    [Fact]
    public async Task WithoutGooglesKeysNobodyGetsIn()
    {
        _google.Away = true;
        var check = _google.Check();
        (await check.ReadAsync(_google.Of(), Ct)).Why.ShouldBe("its login could not be checked, as Google's keys could not be read");

        _google.Away = false;
        (await check.ReadAsync(_google.Of(), Ct)).Why.ShouldBeNull();

        // Those of before do not go on for ever when Google cannot be asked.
        _google.Away = true;
        _time.Pass(TimeSpan.FromHours(6));
        (await check.ReadAsync(_google.Of(), Ct)).Why.ShouldBe("its login could not be checked, as Google's keys could not be read");
    }
}
