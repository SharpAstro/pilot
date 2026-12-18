using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A gh or git failure that only means GitHub cannot be reached (#1934) is its own way on the command's result, sorted in one reader
/// (<see cref="GitHubReach.IsUnreachable"/>), and the node knows since when. HTTP answers, a rate limit and a missing PR are not it.
/// In memory, no process.
/// </summary>
public sealed class GitHubUnreachableTests : LegCommanderTestsBase
{
    private const string PrHead = "cafe0000aaaabbbbccccdddd";
    private const string PrUrl = "https://github.com/x/tianwen/pull/63";

    private readonly GitHubReach _reach;

    public GitHubUnreachableTests()
    {
        _legs.Models = new RoleModels(null);
        _legs.GhBudget = new GhBudget(_clock);
        _reach = new GitHubReach(_clock);
        _legs.GitHubReach = _reach;
    }

    private async Task PrOpenNextLegPlanned()
    {
        await FlightWithTwoLegs();
        _state.PutLeg(L("parser") with { State = LegState.Done });
        _state.PutFlight(_state.Flights().Single() with
        {
            PullRequest = 63, PullRequestUrl = PrUrl,
            Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", ReviewedHead = PrHead, StartedAt = DateTimeOffset.UtcNow },
        });
        _github.Pr = GhAnswers.PullRequestByBranch(number: 63, head: PrHead, url: PrUrl);
    }

    private static readonly GitHubUnreachableException Down = new("gh could not take #63 out of the queue: error connecting to api.github.com");

    [Theory]
    [InlineData("error connecting to api.github.com\ncheck your internet connection or https://githubstatus.com")]
    [InlineData("Post \"https://api.github.com/graphql\": dial tcp: lookup api.github.com: no such host")]
    [InlineData("Get \"https://api.github.com/repos/x/y\": dial tcp 140.82.121.6:443: connectex: No connection could be made because the target machine actively refused it.")]
    [InlineData("read tcp 10.0.0.2:51234->140.82.121.6:443: wsarecv: An existing connection was forcibly closed by the remote host.")]
    [InlineData("fatal: unable to access 'https://github.com/x/y.git/': Could not resolve host: github.com")]
    [InlineData("fatal: unable to access 'https://github.com/x/y.git/': Failed to connect to github.com port 443 after 21050 ms: Could not connect to server")]
    [InlineData("ssh: connect to host github.com port 22: Connection timed out")]
    [InlineData("ssh: Could not resolve hostname github.com: No such host is known.")]
    [InlineData("dial tcp 140.82.121.6:443: i/o timeout")]
    [InlineData("net/http: TLS handshake timeout")]
    [InlineData("connect: network is unreachable")]
    [InlineData("read: connection reset by peer")]
    [InlineData("dial tcp 140.82.121.6:443: connect: connection refused")]
    [InlineData("gh timed out")]
    public void TheReaderTakesEveryTextOfAnUnreachableGitHub(string said) => GitHubReach.IsUnreachable(said).ShouldBeTrue();

    [Theory]
    [InlineData("")]
    [InlineData("HTTP 500: Internal Server Error (https://api.github.com/graphql)")]
    [InlineData("HTTP 502: Bad Gateway")]
    [InlineData("HTTP 404: Not Found (https://api.github.com/repos/x/y/pulls/9)")]
    [InlineData("HTTP 403: API rate limit exceeded for user ID 1. error connecting to nothing")]
    [InlineData("GraphQL: API rate limit already exceeded")]
    [InlineData("You have exceeded a secondary rate limit")]
    [InlineData("no pull requests found for branch \"flight/x\"")]
    [InlineData("Required status check \"build\" is expected.")]
    [InlineData("1 failing: the test said dial tcp is slow, HTTP 500 from the stub")]
    public void TheReaderTakesNoAnswerOfGitHub(string said) => GitHubReach.IsUnreachable(said).ShouldBeFalse();

    [Fact]
    public void DownSinceIsTheFirstFailureWithNoAnswerAfterIt()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 17, 4, 0, 0, TimeSpan.Zero));
        var reach = new GitHubReach(clock);
        reach.DownSince.ShouldBeNull();
        reach.AnsweredAt.ShouldBeNull();

        reach.Saw(0, "");
        var answered = clock.GetUtcNow();
        reach.AnsweredAt.ShouldBe(answered);
        reach.DownSince.ShouldBeNull();

        clock.Advance(TimeSpan.FromMinutes(1));
        var first = clock.GetUtcNow();
        reach.Saw(1, "error connecting to api.github.com");
        clock.Advance(TimeSpan.FromMinutes(2));
        reach.Saw(1, "dial tcp: i/o timeout");
        reach.DownSince.ShouldBe(first);
        reach.AnsweredAt.ShouldBe(answered);
        reach.IsDown.ShouldBeTrue();

        // A refusal with an HTTP answer is GitHub answering: the outage ends, though the call did not end well.
        reach.Saw(1, "HTTP 404: Not Found");
        reach.DownSince.ShouldBeNull();
        reach.AnsweredAt.ShouldBe(answered);

        reach.Saw(1, "gh timed out");
        reach.DownSince.ShouldNotBeNull();
        clock.Advance(TimeSpan.FromMinutes(3));
        reach.Saw(0, "");
        reach.DownSince.ShouldBeNull();
        reach.AnsweredAt.ShouldBe(clock.GetUtcNow());
    }

    [Fact]
    public void ACallThatSaidNothingChangesNothing()
    {
        var reach = new GitHubReach(_clock);
        reach.Saw(1, "error connecting to api.github.com");
        var since = reach.DownSince;
        reach.Saw(1, "");
        reach.DownSince.ShouldBe(since);
    }

    private static GhCli Gh(string said) => new()
    {
        Runner = (args, _, _) => Task.FromResult(GhBudget.IsProbe(args) ? RefusedProbe.Answer() : args.Contains("rate_limit") ? RefusedProbe.CoreAnswer() : (1, "", said)),
        Delay = (_, _) => Task.CompletedTask,
    };

    [Fact]
    public async Task GhCliThrowsTheUnreachableExceptionForAPrReadThatHadNoAnswer()
    {
        var ex = await Should.ThrowAsync<GitHubUnreachableException>(() => Gh("error connecting to api.github.com").PullRequestAsync("repo", "flight/x", CancellationToken.None));
        ex.Message.ShouldContain("error connecting to api.github.com");
        ex.Refusal.ShouldBe(MergeRefusals.Passing);
    }

    [Fact]
    public async Task GhCliKeepsAnHttpAnswerAndARateLimitAsTheyWere()
    {
        var http = await Should.ThrowAsync<FlightException>(() => Gh("HTTP 500: Internal Server Error").PullRequestOfAsync("o/r", 5, CancellationToken.None));
        http.ShouldNotBeOfType<GitHubUnreachableException>();
        var limited = await Should.ThrowAsync<FlightException>(() => Gh("GraphQL: API rate limit already exceeded").PullRequestOfAsync("o/r", 5, CancellationToken.None));
        limited.ShouldBeOfType<RateLimitedException>();
    }

    [Fact]
    public async Task AStartMetByTheOutageDuringTheDequeueAnswersWayUnreachableInItsOwnWords()
    {
        await PrOpenNextLegPlanned();
        _github.Queue = GhAnswers.MergeQueue("queued", PrHead, 1);
        _github.DequeueFailure = Down;

        var result = await Leg(Verbs.StartLeg, "flight/TIA1/render");

        result.Ok.ShouldBeFalse();
        result.Way.ShouldBe(RefusalWays.Unreachable);
        var said = result.Error.ShouldNotBeNull();
        said.ShouldContain("GitHub cannot be reached");
        said.ShouldContain("could not be taken out of the merge queue");
        said.ShouldContain("asks again");
        said.ShouldNotContain("on the PR page");
        L("render").State.ShouldBe(LegState.Planned);
        _state.Cards().ShouldBeEmpty();
    }

    [Fact]
    public async Task AStartMetByTheOutageDuringTheDisarmNeverSaysMayBeArmed()
    {
        await PrOpenNextLegPlanned();
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));
        _github.DisarmFailure = Down;

        var result = await Leg(Verbs.StartLeg, "flight/TIA1/render");

        result.Way.ShouldBe(RefusalWays.Unreachable);
        var said = result.Error.ShouldNotBeNull();
        said.ShouldContain("auto-merge on #63 could not be turned off");
        said.ShouldNotContain("may be armed");
        said.ShouldNotContain("switch it off");
    }

    [Fact]
    public async Task AQueueReadThatCameBackEmptyWhileGitHubIsDownIsRefusedNotReadAsNotQueued()
    {
        await PrOpenNextLegPlanned();
        _github.Queue = null;
        _reach.Saw(1, "error connecting to api.github.com");

        var result = await Leg(Verbs.StartLeg, "flight/TIA1/render");

        result.Way.ShouldBe(RefusalWays.Unreachable);
        result.Error.ShouldNotBeNull().ShouldContain("GitHub cannot be reached");
        L("render").State.ShouldBe(LegState.Planned);
        _github.Dequeued.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnEmptyQueueReadWithGitHubReachableIsAskedLikeBeforeAndNeverRefusedForTheOutage()
    {
        await PrOpenNextLegPlanned();
        _github.Queue = null;

        var result = await Leg(Verbs.StartLeg, "flight/TIA1/render");

        result.Way.ShouldNotBe(RefusalWays.Unreachable);
    }

    [Fact]
    public async Task APushMetByTheOutageAtTheDequeueAnswersWayUnreachableAndPushesNothing()
    {
        await PrOpenNextLegPlanned();
        _state.PutLeg(L("render") with { State = LegState.Done });
        _github.Queue = GhAnswers.MergeQueue("queued", PrHead, 1);
        _github.DequeueFailure = Down;

        var result = await Leg(Verbs.OpenPr, Verbs.FlightTarget(_state.Flights().Single().Code));

        result.Ok.ShouldBeFalse();
        result.Way.ShouldBe(RefusalWays.Unreachable);
        var said = result.Error.ShouldNotBeNull();
        said.ShouldContain("is not pushed");
        said.ShouldContain("GitHub cannot be reached");
        said.ShouldNotContain("remove it from the queue on the PR page");
        _github.Dequeued.ShouldBeEmpty();
    }

    private async Task<FlightRow> OpenPrReadyToPush()
    {
        await PrOpenNextLegPlanned();
        _state.PutLeg(L("render") with { State = LegState.Done });
        return _state.Flights().Single();
    }

    // The pushes the node's git was asked for, each answered by <paramref name="answer"/> (null: the model answers).
    private List<string> Pushes(Func<GitRun>? answer = null)
    {
        var pushes = new List<string>();
        ((TestGit)_git).Intercept = (args, _) =>
        {
            if (args is ["push", ..])
            {
                pushes.Add(string.Join(' ', args));
                return answer?.Invoke();
            }
            return null;
        };
        return pushes;
    }

    private async Task<CommandResult> OpenPrOfTheFlight(FlightRow flight) => await Leg(Verbs.OpenPr, Verbs.FlightTarget(flight.Code));

    [Fact]
    public async Task APushWhoseDisarmMeetsTheOutageAnswersWayUnreachableNeverMayBeArmedAndPushesNothing()
    {
        var flight = await OpenPrReadyToPush();
        var pushes = Pushes();
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));
        _github.DisarmFailure = Down;

        var result = await OpenPrOfTheFlight(flight);

        result.Way.ShouldBe(RefusalWays.Unreachable);
        var said = result.Error.ShouldNotBeNull();
        said.ShouldContain("is not pushed");
        said.ShouldContain("auto-merge on #63 could not be turned off");
        said.ShouldContain("GitHub cannot be reached");
        said.ShouldNotContain("may be armed");
        said.ShouldNotContain("switch it off");
        pushes.ShouldBeEmpty();
    }

    [Fact]
    public async Task APushWhosePrReadCameBackEmptyWhileGitHubIsDownIsRefusedAndPushesNothing()
    {
        var flight = await OpenPrReadyToPush();
        var pushes = Pushes();
        _github.Pr = null;
        _reach.Saw(1, "error connecting to api.github.com");

        var result = await OpenPrOfTheFlight(flight);

        result.Way.ShouldBe(RefusalWays.Unreachable);
        result.Error.ShouldNotBeNull().ShouldContain("GitHub cannot be reached");
        pushes.ShouldBeEmpty();
    }

    [Fact]
    public async Task APushWhoseQueueReadCameBackEmptyWhileGitHubIsDownIsRefusedNotReadAsNotQueuedAndPushesNothing()
    {
        var flight = await OpenPrReadyToPush();
        var pushes = Pushes();
        _github.Queue = null;
        _reach.Saw(1, "error connecting to api.github.com");

        var result = await OpenPrOfTheFlight(flight);

        result.Way.ShouldBe(RefusalWays.Unreachable);
        result.Error.ShouldNotBeNull().ShouldContain("could not be read");
        _github.Dequeued.ShouldBeEmpty();
        pushes.ShouldBeEmpty();
    }

    [Fact]
    public async Task APushWhoseArmedReadCameBackUnknownWhileGitHubIsDownIsRefusedAndPushesNothing()
    {
        var flight = await OpenPrReadyToPush();
        var pushes = Pushes();
        _github.ArmedUnknown = true;
        _reach.Saw(1, "error connecting to api.github.com");

        var result = await OpenPrOfTheFlight(flight);

        result.Way.ShouldBe(RefusalWays.Unreachable);
        result.Error.ShouldNotBeNull().ShouldContain("GitHub cannot be reached");
        pushes.ShouldBeEmpty();
    }

    [Fact]
    public async Task APushThatGitCouldNotSendForWantOfGitHubAnswersWayUnreachableInWordsOfItsOwn()
    {
        var flight = await OpenPrReadyToPush();
        var pushes = Pushes(() => new GitRun(128, "", "fatal: unable to access 'https://github.com/x/tianwen.git/': Could not resolve host: github.com"));

        var result = await OpenPrOfTheFlight(flight);

        result.Way.ShouldBe(RefusalWays.Unreachable);
        var said = result.Error.ShouldNotBeNull();
        said.ShouldContain("git could not push");
        said.ShouldContain("GitHub cannot be reached");
        said.ShouldContain("asks again");
        pushes.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task APushWhoseRemoteHookOutputMerelyQuotesAnUnreachableWordIsAPlainRefusalNeverTheOutage()
    {
        var flight = await OpenPrReadyToPush();
        Pushes(() => new GitRun(1, "", "remote: error: the hook's test said dial tcp 127.0.0.1:5000: connection refused\n ! [remote rejected] HEAD -> flight/x (pre-receive hook declined)\nerror: failed to push some refs"));

        var result = await OpenPrOfTheFlight(flight);

        result.Ok.ShouldBeFalse();
        result.Way.ShouldNotBe(RefusalWays.Unreachable);
        result.Error.ShouldNotBeNull().ShouldNotContain("GitHub cannot be reached");
    }

    [Fact]
    public async Task ACheckTailThatSaysAnUnreachableWordWithNoGhPrefixIsRefusedAsBeforeNeverAsTheOutage()
    {
        await PrOpenNextLegPlanned();
        _state.PutLeg(L("render") with { State = LegState.Done });
        var flight = _state.Flights().Single() with { PullRequest = null, PullRequestUrl = null };
        _state.PutFlight(flight);
        _github.CreateThrows = new FlightException("the check failed: Failed ClientTests.Connects: dial tcp 127.0.0.1:5000: connectex: connection refused");

        var result = await OpenPrOfTheFlight(flight);

        result.Ok.ShouldBeFalse();
        result.Way.ShouldNotBe(RefusalWays.Unreachable);
    }

    [Fact]
    public async Task AGhFailureWithNoAnswerSaysGitHubCannotBeReachedAndTheNodeAsksAgainKeepingGhsWords()
    {
        var ex = await Should.ThrowAsync<GitHubUnreachableException>(() => Gh("error connecting to api.github.com").PullRequestAsync("repo", "flight/x", CancellationToken.None));
        ex.Message.ShouldContain("error connecting to api.github.com");
        ex.Message.ShouldContain("GitHub cannot be reached");
        ex.Message.ShouldContain("asks again");
        new GitHubUnreachableException("a: GitHub cannot be reached since 04:00Z, and the node asks again").Message.ShouldBe("a: GitHub cannot be reached since 04:00Z, and the node asks again");
    }

    [Theory]
    [InlineData("dial tcp 10.0.0.1:443: connect: no route to host")]
    [InlineData("Post \"https://api.github.com/graphql\": context deadline exceeded")]
    [InlineData("error: unexpected EOF")]
    public void TheReaderTakesTheOtherCommonWordsForAnUnreachableGitHub(string said) => GitHubReach.IsUnreachable(said).ShouldBeTrue();

    [Fact]
    public void TheWayIsOneTheNodeKeepsOnACommandResult() => RefusalWays.Is(RefusalWays.Unreachable).ShouldBeTrue();

    private sealed class FixedClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
