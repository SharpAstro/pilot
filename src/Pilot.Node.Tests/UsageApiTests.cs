using Microsoft.Extensions.Logging;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The live usage read (#1193): the answer parsed, the token's rules, the pacing, and the file as the fallback. No network.</summary>
public sealed class UsageApiTests : IDisposable
{
    private const string Token = "sk-ant-oat01-SECRET-TOKEN";
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private const string Answer = """{"five_hour":{"utilization":15.0,"resets_at":"2026-11-20T15:10:00+00:00"},"seven_day":{"utilization":44.5,"resets_at":"2026-11-24T10:00:00Z"}}""";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "p2ua-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ManualTime _time = new(Now);
    private readonly FakeHandler _handler = new();
    private readonly CaptureLog _log = new();

    public UsageApiTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => TestDirs.DeleteTree(_folder);

    private string Credentials => Path.Combine(_folder, ".credentials.json");

    private void WriteCredentials(DateTimeOffset expires) =>
        File.WriteAllText(Credentials, $$$"""{"claudeAiOauth":{"accessToken":"{{{Token}}}","refreshToken":"r-secret","expiresAt":{{{expires.ToUnixTimeMilliseconds()}}}}}""");

    private UsageApi Api() => new(new HttpClient(_handler), Credentials, _time, _log);

    [Theory]
    [InlineData("2026-11-29T17:20:00.424914+00:00")]
    [InlineData("2026-11-29T17:20:01.008767+00:00")]
    [InlineData("2026-11-29T17:19:59.6+00:00")]
    public void AResetThatJittersUnderASecondIsKeptToTheWholeMinute(string resetsAt)
    {
        var row = UsageApi.Parse($$$"""{"five_hour":{"utilization":15.0,"resets_at":"{{{resetsAt}}}"}}""", Now).ShouldNotBeNull();

        row.FiveHour.ShouldNotBeNull().ResetsAt.ShouldBe(new DateTimeOffset(2026, 11, 29, 17, 20, 0, TimeSpan.Zero));
    }

    [Theory]
    [InlineData("2026-11-24T10:00:00.016+00:00")]
    [InlineData("2026-11-24T10:00:01.008767+00:00")]
    [InlineData("2026-11-24T09:59:59.6+00:00")]
    public void ASevenDayResetThatJittersIsKeptToTheWholeMinuteToo(string resetsAt)
    {
        var row = UsageApi.Parse($$$"""{"seven_day":{"utilization":44.5,"resets_at":"{{{resetsAt}}}"}}""", Now).ShouldNotBeNull();

        row.SevenDay.ShouldNotBeNull().ResetsAt.ShouldBe(new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task TheAnswerIsParsedIntoBothWindowsAndTheRequestIsAsUsageMakesIt()
    {
        WriteCredentials(Now.AddHours(1));
        _handler.Reply(System.Net.HttpStatusCode.OK, Answer);

        var row = (await Api().ReadAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();

        row.FiveHour.ShouldBe(new UsageWindow { UsedPercent = 15, ResetsAt = new DateTimeOffset(2026, 11, 20, 15, 10, 0, TimeSpan.Zero) });
        row.SevenDay.ShouldBe(new UsageWindow { UsedPercent = 44.5, ResetsAt = new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero) });
        row.ReadAt.ShouldBe(Now);
        row.Source.ShouldBe("server");
        var request = _handler.Requests.ShouldHaveSingleItem();
        request.Url.ShouldBe("https://api.anthropic.com/api/oauth/usage");
        request.Beta.ShouldBe("oauth-2025-04-20");
        request.Authorization.ShouldBe("Bearer " + Token);
    }

    [Fact]
    public async Task AnExpiredTokenIsSkippedWithNoRequestAndNeverRefreshed()
    {
        WriteCredentials(Now.AddSeconds(-1));

        (await Api().ReadAsync(TestContext.Current.CancellationToken)).ShouldBeNull();

        _handler.Requests.ShouldBeEmpty();
        // Nothing was paced either: a fresh login is read at once.
        var api = Api();
        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldBeNull();
        WriteCredentials(Now.AddHours(1));
        _handler.Reply(System.Net.HttpStatusCode.OK, Answer);
        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    [Fact]
    public async Task AMissingCredentialsFileIsNoRequestAndNoFailure()
    {
        var api = Api();

        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldBeNull();

        _handler.Requests.ShouldBeEmpty();
        _log.Lines.ShouldBeEmpty();
        WriteCredentials(Now.AddHours(1));
        _handler.Reply(System.Net.HttpStatusCode.OK, Answer);
        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    [Fact]
    public async Task AtMostOneRequestPerTwoMinutes()
    {
        WriteCredentials(Now.AddHours(1));
        _handler.Reply(System.Net.HttpStatusCode.OK, Answer);
        var api = Api();

        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
        _time.Advance(TimeSpan.FromSeconds(119));
        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldBeNull();
        _handler.Requests.Count.ShouldBe(1);

        _time.Advance(TimeSpan.FromSeconds(1));
        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
        _handler.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task TenMinutesAfterAFailureAndTheFailureIsLoggedByStatusCodeOnly()
    {
        WriteCredentials(Now.AddHours(1));
        _handler.Reply(System.Net.HttpStatusCode.TooManyRequests, "rate limited for " + Token);
        var api = Api();

        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldBeNull();
        _time.Advance(TimeSpan.FromMinutes(9));
        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldBeNull();
        _handler.Requests.Count.ShouldBe(1);

        _handler.Reply(System.Net.HttpStatusCode.OK, Answer);
        _time.Advance(TimeSpan.FromMinutes(1));
        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
        _handler.Requests.Count.ShouldBe(2);
        _log.Lines.ShouldHaveSingleItem().ShouldContain("429");
    }

    [Fact]
    public async Task AnAnswerWithNeitherWindowIsPacedAsAnAnswerAndLogsNothing()
    {
        WriteCredentials(Now.AddHours(1));
        _handler.Reply(System.Net.HttpStatusCode.OK, """{"five_hour":null,"seven_day":null,"seven_day_opus":null}""");
        var api = Api();

        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldBeNull();
        _log.Lines.ShouldBeEmpty();

        // Paced by Every, not by AfterFailure: the next request goes two minutes on, and its figures are taken.
        _handler.Reply(System.Net.HttpStatusCode.OK, Answer);
        _time.Advance(UsageApi.Every - TimeSpan.FromSeconds(1));
        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldBeNull();
        _handler.Requests.Count.ShouldBe(1);
        _time.Advance(TimeSpan.FromSeconds(1));
        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull().FiveHour.ShouldNotBeNull().UsedPercent.ShouldBe(15);
        _handler.Requests.Count.ShouldBe(2);
        _log.Lines.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAnswerThatIsNoObjectIsAFailure()
    {
        WriteCredentials(Now.AddHours(1));
        _handler.Reply(System.Net.HttpStatusCode.OK, "[]");
        var api = Api();

        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldBeNull();
        _log.Lines.ShouldHaveSingleItem().ShouldContain("unknown shape");
        _time.Advance(UsageApi.Every);
        (await api.ReadAsync(TestContext.Current.CancellationToken)).ShouldBeNull();
        _handler.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheTokenIsInNoLogLineWhateverFails()
    {
        WriteCredentials(Now.AddHours(1));
        var api = Api();
        _handler.Reply(System.Net.HttpStatusCode.Unauthorized, "bad " + Token);
        await api.ReadAsync(TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromMinutes(10));
        _handler.Throw(new HttpRequestException("connect failed with " + Token));
        await api.ReadAsync(TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromMinutes(10));
        _handler.Reply(System.Net.HttpStatusCode.OK, "not json " + Token);
        await api.ReadAsync(TestContext.Current.CancellationToken);

        _log.Lines.Count.ShouldBe(3);
        _log.Lines.ShouldAllBe(l => !l.Contains(Token) && !l.Contains("SECRET"));
    }

    [Fact]
    public async Task TheTokenIsReadFromDiskForEachRequestAndHeldInNoField()
    {
        WriteCredentials(Now.AddHours(1));
        _handler.Reply(System.Net.HttpStatusCode.OK, Answer);
        var api = Api();
        await api.ReadAsync(TestContext.Current.CancellationToken);

        File.WriteAllText(Credentials, $$$"""{"claudeAiOauth":{"accessToken":"second-token","expiresAt":{{{Now.AddHours(1).ToUnixTimeMilliseconds()}}}}}""");
        _time.Advance(UsageApi.Every);
        await api.ReadAsync(TestContext.Current.CancellationToken);

        _handler.Requests[1].Authorization.ShouldBe("Bearer second-token");
        typeof(UsageApi).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            // The credentials file's path is held (a path, not a token); no other string is.
            .Where(f => f.FieldType == typeof(string) && !f.Name.Contains("credentialsFile")).ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailureFallsBackToTheStatusLinesFile()
    {
        var state = new NodeState(new InMemoryJournal(), _time);
        var file = Path.Combine(_folder, "rate-limits.json");
        File.WriteAllText(file, $$$"""{"rate_limits":{"five_hour":{"used_percentage":33,"resets_at":{{{Now.AddHours(2).ToUnixTimeSeconds()}}}}},"written_at":{{{Now.ToUnixTimeSeconds()}}}}""");
        WriteCredentials(Now.AddHours(1));
        _handler.Reply(System.Net.HttpStatusCode.InternalServerError, "");
        var api = Api();
        var reader = new UsageReader(state, file, _time) { Api = api };

        reader.Read(await api.ReadAsync(TestContext.Current.CancellationToken));

        var usage = state.Usage().ShouldNotBeNull();
        usage.FiveHour.ShouldNotBeNull().UsedPercent.ShouldBe(33);
        usage.Source.ShouldBe("status line");
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private System.Net.HttpStatusCode _status = System.Net.HttpStatusCode.OK;
        private string _body = "";
        private Exception? _throw;

        public List<(string Url, string? Beta, string? Authorization)> Requests { get; } = [];

        public void Reply(System.Net.HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
            _throw = null;
        }

        public void Throw(Exception ex) => _throw = ex;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri.ShouldNotBeNull().ToString(), request.Headers.TryGetValues("anthropic-beta", out var beta) ? beta.Single() : null, request.Headers.Authorization?.ToString()));
            if (_throw is not null)
            {
                throw _throw;
            }
            return Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_body) });
        }
    }

    private sealed class CaptureLog : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + (exception is null ? "" : " " + exception));
    }
}
