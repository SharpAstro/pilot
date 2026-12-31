using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.Extensions.Logging;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>This machine's sign-in with GitHub, against stand-ins for GitHub and Google: the code and the wait for the person, whose login is kept and where, and when it is thrown away.</summary>
public sealed class GitHubSignInTests
{
    private const string Key = "AIza-the-key";

    // Google's own words for a key that it does not know.
    private const string NotThisKey = "API key not valid. Please pass a valid API key.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The morning in Greenwich, which is the same day on every computer that runs this.
    private readonly TimerTime _time = new(new DateTimeOffset(2026, 12, 30, 6, 0, 0, TimeSpan.Zero));
    private readonly FakeSignInServers _servers = new();
    private readonly MemoryCredentialStore _store = new();
    private readonly Lines _log = new();
    private GitHubAccount? _gh = new("4711", "ada");

    public GitHubSignInTests() => _store.Kept[GitHubSignIn.KeyEntry] = Key;

    /// <summary>What the node logs, each line as it is written.</summary>
    private sealed class Lines : ILogger<GitHubSignIn>
    {
        public ConcurrentQueue<string> Written { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Written.Enqueue($"{formatter(state, exception)} {exception}");
    }

    private GitHubSignIn New() => FakeSignIn.With(_store, _servers, _time, () => _gh, _log);

    private string? Login => _store.Kept.GetValueOrDefault(GitHubSignIn.LoginEntry);

    /// <summary>Lets <paramref name="by"/> pass, and what was waiting for it happen: the sign-in then waits again, or is over.</summary>
    private async Task<SetupCheck> AfterAsync(GitHubSignIn signIn, int seconds = 5)
    {
        await _time.WhenWaiting(1).WaitAsync(Ct);
        _time.Advance(TimeSpan.FromSeconds(seconds));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        while (signIn.Check().Code is not null && _time.Waiting == 0)
        {
            await Task.Delay(5, limit.Token);
        }
        return signIn.Check();
    }

    private async Task<GitHubSignIn> SignedInAsync()
    {
        var signIn = New();
        (await signIn.StartAsync(session: null, Ct)).ShouldBeNull();
        _servers.Person = "yes";
        (await AfterAsync(signIn)).Ok.ShouldBeTrue();
        return signIn;
    }

    [Fact]
    public async Task TheCodeIsShownUntilThePersonEnteredItAndTheirLoginIsKept()
    {
        using var signIn = New();
        signIn.Check().ShouldSatisfyAllConditions(c => c.Ok.ShouldBeFalse(), c => c.Optional.ShouldBeTrue(), c => c.Fix.ShouldBe("Sign in with GitHub"), c => c.Code.ShouldBeNull());

        (await signIn.StartAsync(session: null, Ct)).ShouldBeNull();

        var waits = await AfterAsync(signIn);
        waits.Code.ShouldBe(new SetupCode { Code = FakeSignInServers.UserCode, Address = "https://github.com/login/device" });
        waits.Line.ShouldStartWith($"enter {FakeSignInServers.UserCode} at github.com/login/device until ");
        (waits.Ok, waits.Fix, waits.Also?.Key).ShouldBe((false, null, SignInKeys.End));
        Login.ShouldBeNull();

        _servers.Person = "yes";
        var done = await AfterAsync(signIn);

        (done.Ok, done.Line, done.Code, done.Said, done.Also?.Label).ShouldBe((true, "as ada, since 30 December 2026", null, null, "Sign out"));
        Login.ShouldNotBeNull().ShouldContain(_servers.RefreshToken);
        _servers.Asked.ShouldBe(["code", "entered?", "entered?", "login"]);
    }

    [Fact]
    public async Task TheLoginOfAnotherAccountThanGhsIsNotKept()
    {
        using var signIn = New();
        await signIn.StartAsync(session: null, Ct);
        (_servers.Person, _servers.Account) = ("yes", "999");

        var over = await AfterAsync(signIn);

        over.Said.ShouldNotBeNull().ShouldStartWith("that was another account than ada, which gh uses here, so nothing was kept");
        (over.Ok, over.Fix, Login).ShouldBe((false, "Sign in with GitHub", null));
    }

    [Fact]
    public async Task NobodyIsAskedForACodeWithoutTheKeyOrWhileGhDoesNotSayWhoItIs()
    {
        _gh = null;
        using var signIn = New();
        (await signIn.StartAsync(session: null, Ct)).ShouldNotBeNull().ShouldContain("see that gh is installed and signed in");
        using var without = new GitHubSignIn(new UserSecrets(_store, name => name), null, _ => throw new Win32Exception(2), new HttpClient(_servers, disposeHandler: false), _time);
        (await without.StartAsync(session: null, Ct)).ShouldNotBeNull().ShouldContain("see that gh is installed and signed in");

        signIn.KeepKey(null).ShouldBeNull();
        _gh = new("4711", "ada");
        (await signIn.StartAsync(session: null, Ct)).ShouldNotBeNull().ShouldContain("its key is missing: enter it under Sign-in key");
        signIn.Check().ShouldSatisfyAllConditions(c => c.Fix.ShouldBeNull(), c => c.Line.ShouldStartWith("needs its key first"));

        _servers.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task AStoreThatCannotBeReadIsAsOneWithoutALogin()
    {
        _store.Kept[GitHubSignIn.LoginEntry] = """{"token":"kept-1","number":"4711","name":"ada","since":"2026-12-31T00:00:00+00:00"}""";
        using var signIn = New();
        signIn.AccountNumber.ShouldBe("4711");

        _store.Breaks = new Win32Exception(1312, "A specified logon session does not exist.");

        signIn.AccountNumber.ShouldBeNull();
        (await signIn.TokenAsync(Ct)).Refused.ShouldBe("This computer is not signed in with GitHub");
    }

    [Theory]
    [InlineData("access_denied", "it was cancelled at GitHub")]
    [InlineData("expired_token", "nobody entered the code in time")]
    [InlineData("device_flow_disabled", "it was refused (device_flow_disabled)")]
    public async Task OneThatCameToNothingSaysWhyAndCanBeStartedAgain(string word, string said)
    {
        using var signIn = New();
        await signIn.StartAsync(session: null, Ct);
        _servers.Person = word;

        var over = await AfterAsync(signIn);

        (over.Said, over.Code, over.Fix).ShouldBe((said, null, "Sign in with GitHub"));
        _servers.Person = "yes";
        (await signIn.StartAsync(session: null, Ct)).ShouldBeNull();
        signIn.Check().Said.ShouldBeNull("the new one has not come to anything yet");
        (await AfterAsync(signIn)).Ok.ShouldBeTrue();
    }

    [Theory]
    [InlineData("4711\nada\n", "4711 ada")]
    [InlineData("4711\r\nada\r\n", "4711 ada")]
    [InlineData("", null)]
    [InlineData("null\nnull\n", null)]
    [InlineData("4711\n", null)]
    public void GhsAnswerIsANumberAndAName(string answer, string? account) =>
        (GitHubAccount.Parse(answer) is { } read ? $"{read.Number} {read.Name}" : null).ShouldBe(account);

    [Fact]
    public async Task GitHubsRefusalOfACodeIsSaid()
    {
        _servers.GitHubRefuses = "unauthorized_client";
        using var signIn = New();

        (await signIn.StartAsync(session: null, Ct)).ShouldBe("GitHub refused it (unauthorized_client)");

        signIn.Check().Code.ShouldBeNull();
    }

    [Fact]
    public async Task OneThatWasStoppedKeepsNothingEvenWhenThePersonEntersTheCodeAfterwards()
    {
        using var signIn = New();
        await signIn.StartAsync(session: null, Ct);
        await _time.WhenWaiting(1).WaitAsync(Ct);

        signIn.End(session: null).ShouldBeNull();

        _servers.Person = "yes";
        _time.Advance(TimeSpan.FromMinutes(1));
        signIn.Check().ShouldSatisfyAllConditions(c => c.Code.ShouldBeNull(), c => c.Said.ShouldBeNull(), c => c.Fix.ShouldBe("Sign in with GitHub"));
        _servers.Asked.ShouldBe(["code"]);
        Login.ShouldBeNull();
    }

    [Fact]
    public async Task TwoPressesHaveOneCode()
    {
        using var signIn = New();

        (await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => signIn.StartAsync(session: null, Ct), Ct)))).ShouldAllBe(refused => refused == null);

        _servers.Times("code").ShouldBe(1);
    }

    [Fact]
    public async Task WhereGoogleDoesNotAnswerAfterThePersonsYesItIsAskedAgainAndTheyAreNot()
    {
        using var signIn = New();
        await signIn.StartAsync(session: null, Ct);
        (_servers.Person, _servers.Google) = ("yes", Task.FromException(new HttpRequestException("no route")));

        (await AfterAsync(signIn)).Code.ShouldNotBeNull("it is not over");
        _servers.Google = Task.CompletedTask;

        (await AfterAsync(signIn)).Ok.ShouldBeTrue();
        _servers.Asked.ShouldBe(["code", "entered?", "login", "login"]);
    }

    [Fact]
    public async Task OneThatBreaksDoesNotWaitForever()
    {
        using var signIn = New();
        await signIn.StartAsync(session: null, Ct);
        // Not silence, which the library reports, but something nobody thought of.
        (_servers.Person, _servers.Google) = ("yes", Task.FromException(new NotSupportedException("a broken answer")));

        var over = await AfterAsync(signIn);

        over.ShouldSatisfyAllConditions(c => c.Code.ShouldBeNull(), c => c.Said.ShouldBe("it failed: a broken answer"), c => c.Fix.ShouldBe("Sign in with GitHub"));
    }

    [Fact]
    public async Task ALoginIsThereAfterARestartAndGoogleIsAskedAboutItNowAndThen()
    {
        (await SignedInAsync()).Dispose();
        using var signIn = New();

        (await signIn.CheckAsync(Ct)).ShouldSatisfyAllConditions(c => c.Ok.ShouldBeTrue(), c => c.Line.ShouldBe("as ada, since 30 December 2026"));
        await signIn.CheckAsync(Ct);
        _servers.Times("renew").ShouldBe(1);

        _time.Advance(TimeSpan.FromMinutes(11));
        await signIn.CheckAsync(Ct);
        _servers.Times("renew").ShouldBe(2);
        (await signIn.StartAsync(session: null, Ct)).ShouldNotBeNull().ShouldContain("signed in already, as ada");
    }

    [Fact]
    public async Task ALoginThatGoogleEndedIsForgottenAndThePersonIsToldWhy()
    {
        (await SignedInAsync()).Dispose();
        _servers.GoogleRefuses = "USER_DISABLED";
        using var signIn = New();

        var over = await signIn.CheckAsync(Ct);

        (over.Ok, over.Said, over.Fix).ShouldBe((false, "Google ended the login of ada (USER_DISABLED): sign in again", "Sign in with GitHub"));
        Login.ShouldBeNull();
    }

    [Fact]
    public async Task ALoginIsKeptWhereGoogleDoesNotAnswerOrRefusesTheKey()
    {
        (await SignedInAsync()).Dispose();
        var kept = Login;
        _servers.Google = Task.FromException(new HttpRequestException("no route"));
        using var signIn = New();

        (await signIn.CheckAsync(Ct)).ShouldSatisfyAllConditions(c => c.Ok.ShouldBeTrue(), c => c.Line.ShouldEndWith("Google did not answer just now"));

        (_servers.Google, _servers.GoogleRefuses) = (Task.CompletedTask, NotThisKey);
        _time.Advance(TimeSpan.FromMinutes(2));
        (await signIn.CheckAsync(Ct)).ShouldSatisfyAllConditions(c => c.Ok.ShouldBeFalse(), c => c.Line.ShouldEndWith($"Google refuses it now ({NotThisKey}). Is the setting Sign-in key the right one?"));
        Login.ShouldBe(kept);

        // The right key is asked with at once.
        _servers.GoogleRefuses = null;
        signIn.KeepKey("AIza-another").ShouldBeNull();
        (await signIn.CheckAsync(Ct)).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task WhatGoogleSaysOfAKeyThatWasChangedMeanwhileIsDroppedAndTheNewOneIsAskedWith()
    {
        (await SignedInAsync()).Dispose();
        var google = new TaskCompletionSource();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (_servers.Google, _servers.AtGoogle, _servers.GoogleRefuses) = (google.Task, asked, "API_KEY_INVALID");
        using var signIn = New();
        var looking = signIn.CheckAsync(Ct);
        await asked.Task.WaitAsync(Ct);

        signIn.KeepKey("AIza-another").ShouldBeNull();
        _servers.GoogleRefuses = null;
        google.SetResult();

        (await looking).ShouldSatisfyAllConditions(c => c.Ok.ShouldBeTrue(), c => c.Line.ShouldBe("as ada, since 30 December 2026"));
        (await signIn.CheckAsync(Ct)).Ok.ShouldBeTrue();
        _servers.Times("renew").ShouldBe(2, "the new key is asked with at once");
    }

    [Fact]
    public async Task ABuiltInKeyIsEnoughAndOneThatThePersonEnteredGoesBeforeIt()
    {
        _store.Kept.Clear();
        using var signIn = FakeSignIn.With(_store, _servers, _time, () => _gh, _log, builtIn: "AIza-built-in");
        (signIn.KeySaid, signIn.Check().Fix).ShouldBe(("built in", "Sign in with GitHub"));

        await signIn.StartAsync(session: null, Ct);
        _servers.Person = "yes";
        (await AfterAsync(signIn)).Ok.ShouldBeTrue();
        signIn.KeepKey(Key).ShouldBeNull();
        signIn.KeySaid.ShouldBe("set");
        await signIn.CheckAsync(Ct);
        signIn.KeepKey(null).ShouldBeNull();
        signIn.KeySaid.ShouldBe("built in");
        (await signIn.CheckAsync(Ct)).Ok.ShouldBeTrue();

        _servers.Keys.ShouldBe(["AIza-built-in", Key, "AIza-built-in"]);
        _store.Kept.Keys.ShouldBe([GitHubSignIn.LoginEntry], "a key that is built in is not among the user's secrets");
    }

    [Theory]
    [InlineData(NotThisKey, ". An update of pilot may bring a newer key")]
    [InlineData("OPERATION_NOT_ALLOWED", "")]
    public async Task ABuiltInKeyThatGoogleRefusesIsNotForThePersonToPutRightAndAnyOtherRefusalSaysNothingOfTheKey(string refusal, string more)
    {
        _store.Kept.Clear();
        using var signIn = FakeSignIn.With(_store, _servers, _time, () => _gh, _log, builtIn: "AIza-built-in");
        await signIn.StartAsync(session: null, Ct);
        (_servers.Person, _servers.GoogleRefuses) = ("yes", refusal);

        (await AfterAsync(signIn)).Said.ShouldBe($"it was refused ({refusal}){more}");
    }

    [Fact]
    public async Task ANewerLoginThatGoogleHandsOutIsKeptInPlaceOfTheOldOne()
    {
        (await SignedInAsync()).Dispose();
        _servers.RefreshToken = "the-newer-refresh-token";
        using var signIn = New();

        (await signIn.CheckAsync(Ct)).Line.ShouldBe("as ada, since 30 December 2026", "it is the same sign-in");

        Login.ShouldNotBeNull().ShouldContain("the-newer-refresh-token");
    }

    [Fact]
    public async Task TheChecklistDoesNotWaitForAGoogleThatIsSlow()
    {
        (await SignedInAsync()).Dispose();
        var google = new TaskCompletionSource();
        _servers.Google = google.Task;
        using var signIn = New();

        var looking = signIn.CheckAsync(Ct);
        await _time.WhenWaiting(1).WaitAsync(Ct);
        looking.IsCompleted.ShouldBeFalse();
        _time.Advance(TimeSpan.FromSeconds(4));

        (await looking).Ok.ShouldBeTrue("as far as is known");
        google.SetResult();
    }

    [Fact]
    public async Task SigningOutForgetsTheLoginAndKeepsTheKey()
    {
        using var signIn = await SignedInAsync();

        signIn.End(session: null).ShouldBeNull();

        Login.ShouldBeNull();
        (signIn.KeySaid, signIn.Check().Fix, signIn.Check().Said).ShouldBe(("set", "Sign in with GitHub", null));
        signIn.End(session: null).ShouldBe("pilot is not signed in here");
    }

    [Fact]
    public async Task WhoSignsThisMachineInOrOutIsSaidOnceItIsDone()
    {
        using var signIn = New();
        var (said, first) = (new ConcurrentQueue<SignInChange>(), new TaskCompletionSource());
        signIn.Changed += change =>
        {
            said.Enqueue(change);
            first.TrySetResult();
        };

        // Stopped before anybody entered the code, and entered by somebody else: neither is a change.
        await signIn.StartAsync("helper", Ct);
        signIn.End(session: null).ShouldBeNull();
        await signIn.StartAsync("helper", Ct);
        (_servers.Person, _servers.Account) = ("yes", "999");
        (await AfterAsync(signIn)).Ok.ShouldBeFalse();
        said.ShouldBeEmpty();
        await signIn.StartAsync("helper", Ct);
        _servers.Account = "4711";
        (await AfterAsync(signIn)).Ok.ShouldBeTrue();
        // The row has it a moment before.
        await first.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        // Nor is what could not be done.
        _store.Refuses = new Win32Exception(5, "Access is denied.");
        signIn.End("helper").ShouldNotBeNull();
        said.ShouldBe([new SignInChange("ada", IsIn: true, "helper")]);
        _store.Refuses = null;
        signIn.End(session: null).ShouldBeNull();

        said.ShouldBe([new SignInChange("ada", IsIn: true, "helper"), new SignInChange("ada", IsIn: false)]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALoginThatGoogleEndedIsSaidToBeOverOnceItIsForgotten(bool atTheChecklist)
    {
        (await SignedInAsync()).Dispose();
        _servers.GoogleRefuses = "USER_DISABLED";
        using var signIn = New();
        var said = new List<SignInChange>();
        signIn.Changed += said.Add;

        _store.Refuses = new Win32Exception(5, "Access is denied.");
        await LookAsync();
        // It counts on until it can be.
        (signIn.AccountName, said.Count).ShouldBe(("ada", 0));
        _store.Refuses = null;
        await LookAsync();
        await LookAsync();

        said.ShouldBe([new SignInChange("ada", IsIn: false, Why: "Google ended the login: USER_DISABLED")]);

        async Task LookAsync()
        {
            _time.Advance(TimeSpan.FromMinutes(10));
            if (atTheChecklist)
            {
                await signIn.CheckAsync(Ct);
            }
            else
            {
                (await signIn.TokenAsync(Ct)).Token.ShouldBeNull();
            }
        }
    }

    [Fact]
    public async Task AStoreThatDoesNotTakeTheLoginIsSaid()
    {
        using var signIn = New();
        await signIn.StartAsync(session: null, Ct);
        (_servers.Person, _store.Refuses) = ("yes", new Win32Exception(1783, "The stub received bad data."));

        (await AfterAsync(signIn)).ShouldSatisfyAllConditions(c => c.Ok.ShouldBeFalse(), c => c.Said.ShouldBe("the test's store (sign-in) did not take it: The stub received bad data."));
    }

    [Fact]
    public async Task ALoginLongerThanWindowsTakesUnderOneNameIsKeptWholeAndForgottenWhole()
    {
        var windows = new MemoryCredentialStore { Most = LongSecrets.MostOfWindows };
        windows.Kept[GitHubSignIn.KeyEntry] = Key;
        var secrets = new LongSecrets(windows, LongSecrets.MostOfWindows);
        (_servers.RefreshToken, _servers.Person) = (new string('t', 5000), "yes");
        using (var signIn = FakeSignIn.With(secrets, _servers, _time, () => _gh, _log))
        {
            await signIn.StartAsync(session: null, Ct);
            (await AfterAsync(signIn)).Ok.ShouldBeTrue();
        }

        using var restarted = FakeSignIn.With(secrets, _servers, _time, () => _gh, _log);
        (await restarted.CheckAsync(Ct)).Ok.ShouldBeTrue();
        secrets.Get(GitHubSignIn.LoginEntry).ShouldNotBeNull().ShouldContain($"\"{_servers.RefreshToken}\"");

        restarted.End(session: null).ShouldBeNull();
        windows.Kept.Keys.ShouldBe([GitHubSignIn.KeyEntry]);
    }

    [Fact]
    public async Task WithoutItsKeyALoginIsNoGoodAndTheRowSaysSo()
    {
        using var signIn = await SignedInAsync();

        signIn.KeepKey(null).ShouldBeNull();

        signIn.Check().ShouldSatisfyAllConditions(c => c.Ok.ShouldBeFalse(), c => c.Line.ShouldContain("but its key is gone"));
    }

    [Fact]
    public async Task NothingSecretIsInARowOrInTheLog()
    {
        var said = new List<string?>();
        void Hear(GitHubSignIn signIn) => said.Add(System.Text.Json.JsonSerializer.Serialize(signIn.Check(), PilotJsonContext.Default.SetupCheck));
        var signIn = New();
        said.Add(await signIn.StartAsync(session: null, Ct));
        Hear(signIn);
        _servers.Person = "yes";
        await AfterAsync(signIn);
        Hear(signIn);
        said.Add(await signIn.StartAsync(session: null, Ct));
        _servers.GoogleRefuses = "USER_DISABLED";
        _time.Advance(TimeSpan.FromMinutes(11));
        await signIn.CheckAsync(Ct);
        Hear(signIn);
        signIn.Dispose();

        _log.Written.ShouldNotBeEmpty();
        foreach (var secret in new[] { Key, _servers.RefreshToken, FakeSignInServers.AccessToken, FakeSignInServers.DeviceCode })
        {
            said.Concat(_log.Written).ShouldAllBe(line => line == null || !line.Contains(secret));
        }
    }
}
