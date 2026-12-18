using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The budget probe (#1305): the GraphQL bucket GitHub enforces is read from a GraphQL response's own headers (or its rateLimit field), never from
/// <c>gh api rate_limit</c>. The parser over the recorded fixtures, the probe never held, and a refusal's hold when points seem left. In memory, no process.
/// </summary>
public sealed class GhBudgetProbeTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 3, 0, 0, TimeSpan.Zero);

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RateLimit", name));

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void AnAnsweredProbeIsReadFromItsHeaders(string newline)
    {
        var reading = GhBudget.ParseProbe(Fixture("probe-answered.txt").Replace("\r\n", "\n").Replace("\n", newline)).ShouldNotBeNull();

        reading.Remaining.ShouldBe(3944);
        reading.Limit.ShouldBe(5000);
        reading.Used.ShouldBe(1056);
        reading.ResetAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1797564261));
        reading.ResetAt.ShouldBe(new DateTimeOffset(2026, 12, 18, 3, 24, 21, TimeSpan.Zero));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void ARefusedProbeIsReadFromItsHeadersWhateverGhsExitCode(string newline)
    {
        var reading = GhBudget.ParseProbe(Fixture("probe-refused.txt").Replace("\r\n", "\n").Replace("\n", newline)).ShouldNotBeNull();

        reading.Remaining.ShouldBe(0);
        reading.Used.ShouldBe(5000);
        reading.ResetAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1797564261));
    }

    [Fact]
    public void HeaderNamesAreReadInAnyCaseAndHeadersWinOverABodyThatDiffers()
    {
        var text = "HTTP/2.0 200 OK\nx-ratelimit-limit: 5000\nX-RATELIMIT-REMAINING: 10\nx-ratelimit-reset: 1797564261\nx-ratelimit-resource: GraphQL\n\n"
            + "{\"data\":{\"rateLimit\":{\"limit\":5000,\"remaining\":4000,\"used\":1000,\"resetAt\":\"2026-12-18T03:38:40Z\"}}}";

        var reading = GhBudget.ParseProbe(text).ShouldNotBeNull();

        reading.Remaining.ShouldBe(10);
        reading.ResetAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1797564261));
    }

    [Fact]
    public void WithNoRateLimitHeadersTheBodysRateLimitFieldIsTheFallback()
    {
        var text = "HTTP/2.0 200 OK\nContent-Type: application/json\n\n{\"data\":{\"rateLimit\":{\"limit\":5000,\"remaining\":3944,\"used\":1056,\"resetAt\":\"2026-12-18T03:24:21Z\"}}}";

        var reading = GhBudget.ParseProbe(text).ShouldNotBeNull();

        reading.Remaining.ShouldBe(3944);
        reading.Used.ShouldBe(1056);
        reading.ResetAt.ShouldBe(new DateTimeOffset(2026, 12, 18, 3, 24, 21, TimeSpan.Zero));
        GhBudget.ParseProbe("{\"data\":{\"rateLimit\":{\"limit\":5000,\"remaining\":7,\"used\":4993,\"resetAt\":\"2026-12-18T03:24:21Z\"}}}").ShouldNotBeNull().Remaining.ShouldBe(7);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n")]
    [InlineData("HTTP/2.0 200 OK\nX-Ratelimit-Limit: 5000\nX-Ratelimit-Remaining: 4000\nX-Ratelimit-Reset: 1797564261\nX-Ratelimit-Resource: core\n\n{}")]
    [InlineData("HTTP/2.0 502 Bad Gateway\n\nnot json")]
    [InlineData("HTTP/2.0 200 OK\n\n{\"errors\":[]}")]
    public void NothingGraphqlSaysIsNull(string stdout) => GhBudget.ParseProbe(stdout).ShouldBeNull();

    [Fact]
    public void TheProbeIsNeverHeldWhileEveryOtherPointSpendingCallIs()
    {
        var budget = new GhBudget(new Clock(T0));
        budget.Saw(["pr", "view", "1"], 1, "GraphQL: API rate limit already exceeded for user ID 1.").ShouldBeTrue();

        budget.Holds(GhBudget.ProbeArgs).ShouldBeNull();
        budget.Holds(["api", "graphql", "-f", "query=x"]).ShouldNotBeNull();
        budget.Holds(["pr", "list"]).ShouldNotBeNull();
        budget.Holds(["issue", "view", "3"]).ShouldNotBeNull();
        GhBudget.ProbeArgs[1].ShouldBe("graphql", "GhCallCounter counts it as api graphql");
    }

    [Fact]
    public void TheProbesOwnRefusalIsNotReadThroughSawSoItNeverRecurses()
    {
        var budget = new GhBudget(new Clock(T0));

        budget.Saw(GhBudget.ProbeArgs, 1, "GraphQL: API rate limit already exceeded for user ID 1.").ShouldBeFalse();

        budget.HeldUntil().ShouldBeNull("only its headers say, through Observe");
    }

    [Fact]
    public void ARefusedReadingHoldsToItsHeaderReset()
    {
        var clock = new Clock(T0);
        var budget = new GhBudget(clock);
        var reading = GhBudget.ParseProbe(Fixture("probe-refused.txt")).ShouldNotBeNull();

        budget.Observe(reading.Remaining, reading.Limit, reading.ResetAt);

        budget.HeldUntil().ShouldBe(new DateTimeOffset(2026, 12, 18, 3, 24, 21, TimeSpan.Zero));
        budget.Holds(["pr", "view", "1"]).ShouldNotBeNull().ShouldContain("03:24Z");
    }

    [Fact]
    public void APrimaryRefusalFollowedByPointsLeftHoldsUntilTheRefusalPlusUnknownResetAndThenLifts()
    {
        var clock = new Clock(T0);
        var budget = new GhBudget(clock);
        budget.Saw(["pr", "view", "1"], 1, "GraphQL: API rate limit already exceeded for user ID 1.").ShouldBeTrue();

        clock.Now = T0.AddSeconds(2);
        budget.Observe(3944, 5000, T0.AddMinutes(24));

        budget.HeldUntil().ShouldBe(T0 + GhBudget.UnknownReset, "GitHub enforces a limit the reading does not show");
        budget.Holds(["pr", "view", "1"]).ShouldNotBeNull();
        budget.FreedSince(T0).ShouldBeFalse();

        clock.Now = T0 + GhBudget.UnknownReset + TimeSpan.FromSeconds(1);
        budget.Observe(3900, 5000, T0.AddMinutes(24));

        budget.HeldUntil().ShouldBeNull();
        budget.Holds(["pr", "view", "1"]).ShouldBeNull();
        budget.FreedSince(T0).ShouldBeTrue();
    }

    [Fact]
    public void ASecondaryRefusalIsLeftAsItWas()
    {
        var clock = new Clock(T0);
        var budget = new GhBudget(clock);
        budget.Saw(["pr", "view", "1"], 1, "You have exceeded a secondary rate limit").ShouldBeTrue();

        budget.Observe(4000, 5000, T0.AddMinutes(30));

        budget.HeldUntil().ShouldBe(T0 + GhBudget.UnknownReset);
    }
}
