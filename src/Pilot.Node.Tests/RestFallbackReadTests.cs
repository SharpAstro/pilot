using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1464: while GitHub refuses GraphQL (its rate limit, or the node's own hold of #1403) the merge path still reads a PR and its CI, over
/// REST, which is a bucket of its own. A scripted gh answers every <c>pr ...</c> and <c>api graphql</c> call with the limit and the REST
/// endpoints from the recordings under Fixtures/gh; no gh runs.
/// </summary>
public sealed class RestFallbackReadTests
{
    private const string Limit = "GraphQL: API rate limit already exceeded for user ID 1.";

    private const string Held = "GraphQL: API rate limit already exceeded; pilot asks GitHub nothing more until 2026-11-30 20:00Z";

    private const string Head = "25a3feffa49762fd6ccf9fba770b2cdabe6de79c";

    private static readonly DateTimeOffset GraphQlReset = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);

    private static readonly DateTimeOffset CoreReset = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    /// <summary>A gh whose GraphQL answers <paramref name="graphQl"/> and whose REST answers come from the recordings (<paramref name="pull"/> for a PR, <paramref name="runs"/> for check runs).</summary>
    private sealed class Script(string graphQl = Limit, string pull = "open", string runs = "red", string status = "red", string? restRefused = null, string? restFails = null)
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public IEnumerable<IReadOnlyList<string>> Rest => Calls.Where(c => c is ["api", var path, ..] && (path.Contains("/pulls", StringComparison.Ordinal) || path.Contains("/commits/", StringComparison.Ordinal)));

        public GhCli Gh => new()
        {
            Runner = (args, _, _) =>
            {
                Calls.Add(args);
                return Task.FromResult(Answer(args));
            },
            Delay = (_, _) => Task.CompletedTask,
        };

        private (int, string, string) Answer(IReadOnlyList<string> args)
        {
            if (GhBudget.IsProbe(args))
            {
                return RefusedProbe.Answer();
            }
            if (args is ["pr", ..] or ["api", "graphql", ..])
            {
                return (1, "", graphQl);
            }
            if (args is ["api", "rate_limit", ..])
            {
                return RefusedProbe.CoreAnswer();
            }
            if (args is ["api", var path, ..])
            {
                if (restRefused is not null)
                {
                    return (1, "", restRefused);
                }
                if (restFails is not null)
                {
                    return (1, "", restFails);
                }
                if (path.Contains("/pulls?head=", StringComparison.Ordinal))
                {
                    return (0, GhRecordingTests.Recording("rest-pull-request-list", "merged"), "");
                }
                if (path.Contains("/pulls/", StringComparison.Ordinal))
                {
                    return (0, GhRecordingTests.Recording("rest-pull-request", pull).Replace("\"sha\":\"4613281f1bcb4967232574ed4df0a6e2773488b6\"", $"\"sha\":\"{Head}\"", StringComparison.Ordinal), "");
                }
                if (path.Contains("/check-runs", StringComparison.Ordinal))
                {
                    return (0, GhRecordingTests.Recording("rest-check-runs", runs), "");
                }
                if (path.Contains("/status", StringComparison.Ordinal))
                {
                    return (0, GhRecordingTests.Recording("rest-commit-status", status), "");
                }
            }
            if (args is ["run", "rerun", ..])
            {
                return (0, "", "");
            }
            if (args is ["run", "view", _, "--log-failed"])
            {
                return (0, "the failed log", "");
            }
            if (args is ["run", "view", _, "--json", ..])
            {
                return (0, """{"url":"https://github.com/SharpAstro/pilot/actions/runs/46160107966","jobs":[{"name":"gate","conclusion":"failure"}],"workflowName":"dotnet"}""", "");
            }
            throw new InvalidOperationException($"unscripted gh call: {string.Join(' ', args)}");
        }
    }

    [Theory]
    [InlineData(Limit)]
    [InlineData(Held)]
    [InlineData("You have exceeded a secondary rate limit")]
    public async Task TheBranchReadAnswersOverRestWhileGraphQlIsRefused(string said)
    {
        var script = new Script(said, pull: "merged");
        var pr = await script.Gh.PullRequestAsync("repo", "flight/pil1461", CancellationToken.None);
        pr.ShouldNotBeNull();
        pr.Number.ShouldBe(1496);
        pr.State.ShouldBe("MERGED");
        pr.MergeCommit.ShouldBe("957d5d4a254d57740ed2fb343d8041536237d474");
        pr.MergedAt.ShouldNotBeNull();
        pr.Base.ShouldBe("main");
        script.Calls.ShouldContain(c => c.Count == 2 && c[0] == "api" && c[1] == "repos/{owner}/{repo}/pulls?head={owner}:flight%2Fpil1461&state=all&per_page=100");
    }

    [Theory]
    [InlineData("open", "OPEN", "MERGEABLE")]
    [InlineData("merged", "MERGED", "UNKNOWN")]
    [InlineData("closed", "CLOSED", "CONFLICTING")]
    public async Task TheBranchReadSaysOpenMergedAndClosedWithItsMergeability(string recording, string state, string mergeable)
    {
        var script = new Script(pull: recording);
        var pr = (await script.Gh.PullRequestAsync("repo", "flight/pil1461", CancellationToken.None)).ShouldNotBeNull();
        pr.State.ShouldBe(state);
        pr.Mergeable.ShouldBe(mergeable);
        pr.Draft.ShouldBeFalse();
        pr.Rebaseable.ShouldBeNull();
    }

    [Theory]
    [InlineData("open", "OPEN", "MERGEABLE", "main", "pilot node: SE1")]
    [InlineData("merged", "MERGED", "UNKNOWN", "main", "pilot: queued")]
    [InlineData("closed", "CLOSED", "CONFLICTING", "main", null)]
    public async Task TheReadByNumberAnswersOverRestWithStateHeadUrlMergeabilityBaseAndLabels(string recording, string state, string mergeable, string baseRef, string? label)
    {
        var script = new Script(Held, pull: recording);
        var pr = await script.Gh.PullRequestOfAsync("SharpAstro/pilot", 1482, CancellationToken.None);
        pr.State.ShouldBe(state);
        pr.Mergeable.ShouldBe(mergeable);
        pr.Base.ShouldBe(baseRef);
        pr.Head.Length.ShouldBe(40);
        pr.Url.ShouldStartWith("https://github.com/SharpAstro/pilot/pull/");
        pr.Draft.ShouldBeFalse();
        (pr.Labels ?? []).FirstOrDefault().ShouldBe(label);
        script.Calls.ShouldContain(c => c.Count == 2 && c[1] == "repos/SharpAstro/pilot/pulls/1482");
    }

    [Fact]
    public async Task AFailedCheckRunReadsFailingWithItsNameAndNoCheckIsUnreadOverRest()
    {
        var script = new Script();
        var summary = (await script.Gh.ChecksSummaryAsync("repo", 1451, CancellationToken.None)).ShouldNotBeNull();
        summary.Status.ShouldBe(ChoiceStatus.Failing);
        summary.FailedName.ShouldBe("gate");
        summary.FailedLink.ShouldBe("https://github.com/SharpAstro/pilot/actions/runs/46160107966/job/141028731948");
        summary.Total.ShouldBe(12);
        summary.Done.ShouldBe(12);
        (await script.Gh.ChecksAsync("repo", 1451, CancellationToken.None)).ShouldBe(ChoiceStatus.Failing);
        script.Calls.ShouldContain(c => c.Count == 2 && c[1] == $"repos/{{owner}}/{{repo}}/commits/{Head}/check-runs?per_page=100");
        script.Calls.ShouldContain(c => c.Count == 2 && c[1] == $"repos/{{owner}}/{{repo}}/commits/{Head}/status?per_page=100");
    }

    /// <summary>
    /// #885: gh lists the latest run of each name, and DIR.Lib's label events skipped its build on a head whose build had failed, so gh read
    /// the PR green. A green answer with a skip in it is confirmed over REST, which reads every run, once while gh's answer stays the same.
    /// </summary>
    [Fact]
    public async Task AGreenAnswerWithASkipIsConfirmedOnceOverRestWhereAnEarlierFailedRunIsSeen()
    {
        const string skippedBuild = """[{"bucket":"pass","name":"gate","link":"https://github.com/o/r/actions/runs/9/job/1"},{"bucket":"skipping","name":"build","link":"https://github.com/o/r/actions/runs/9/job/2"}]""";
        const string runs = """{"total_count":3,"check_runs":[{"id":1,"name":"gate","status":"completed","conclusion":"success","html_url":"https://github.com/o/r/actions/runs/9/job/1"},{"id":2,"name":"build","status":"completed","conclusion":"skipped","html_url":"https://github.com/o/r/actions/runs/9/job/2"},{"id":3,"name":"build","status":"completed","conclusion":"failure","html_url":"https://github.com/o/r/actions/runs/4/job/3"}]}""";
        var rest = new Script(runs: "green", status: "green").Gh;
        var calls = new List<IReadOnlyList<string>>();
        var gh = new GhCli
        {
            Runner = async (args, cwd, token) =>
            {
                calls.Add(args);
                return args is ["pr", "checks", ..] ? (0, skippedBuild, "")
                    : args is ["api", var path, ..] && path.Contains("/check-runs", StringComparison.Ordinal) ? (0, runs, "")
                    : args is ["api", var statusPath, ..] && statusPath.Contains("/status", StringComparison.Ordinal) ? (0, """{"total_count":0,"statuses":[]}""", "")
                    : await rest.Runner.ShouldNotBeNull()(args, cwd, token);
            },
            Delay = (_, _) => Task.CompletedTask,
        };

        var summary = (await gh.ChecksSummaryAsync("repo", 1496, CancellationToken.None)).ShouldNotBeNull();
        summary.Status.ShouldBe(ChoiceStatus.Failing);
        summary.FailedName.ShouldBe("build");
        summary.FailedLink.ShouldBe("https://github.com/o/r/actions/runs/4/job/3");

        // The same answer from gh again: REST is not asked a second time.
        var restReads = calls.Count(c => c is ["api", var path, ..] && path.Contains("/check-runs", StringComparison.Ordinal));
        (await gh.ChecksSummaryAsync("repo", 1496, CancellationToken.None)).ShouldNotBeNull().Status.ShouldBe(ChoiceStatus.Failing);
        calls.Count(c => c is ["api", var path, ..] && path.Contains("/check-runs", StringComparison.Ordinal)).ShouldBe(restReads);
    }

    [Fact]
    public async Task AGreenAnswerWithNoSkipIsNeverReadOverRest()
    {
        var calls = new List<IReadOnlyList<string>>();
        var gh = new GhCli
        {
            Runner = (args, _, _) =>
            {
                calls.Add(args);
                return Task.FromResult((0, """[{"bucket":"pass","name":"build","link":"https://github.com/o/r/actions/runs/9/job/2"}]""", ""));
            },
            Delay = (_, _) => Task.CompletedTask,
        };

        (await gh.ChecksSummaryAsync("repo", 1496, CancellationToken.None)).ShouldNotBeNull().Status.ShouldBe(ChoiceStatus.Passing);
        calls.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AGreenHeadReadsPassingAndARunNotCompletedReadsPending()
    {
        (await new Script(runs: "green", status: "green").Gh.ChecksAsync("repo", 1496, CancellationToken.None)).ShouldBe(ChoiceStatus.Passing);
        var pending = new Script(runs: "green", status: "green").Gh;
        var running = new GhCli
        {
            Runner = async (args, cwd, token) => args is ["api", var path, ..] && path.Contains("/check-runs", StringComparison.Ordinal)
                ? (0, (await pending.Runner.ShouldNotBeNull()(args, cwd, token)).Output.Replace("\"status\":\"completed\",\"conclusion\":\"success\"", "\"status\":\"in_progress\",\"conclusion\":null", StringComparison.Ordinal), "")
                : await pending.Runner.ShouldNotBeNull()(args, cwd, token),
        };
        (await running.ChecksAsync("repo", 1496, CancellationToken.None)).ShouldBe(ChoiceStatus.Pending);
    }

    [Theory]
    [InlineData("runs")]
    [InlineData("statuses")]
    public async Task AListLongerThanItsPageIsNoAnswerSoARedCheckOnALaterPageIsNeverReadAsGreen(string cut)
    {
        var green = new Script(runs: "green", status: "green").Gh;
        var paged = new GhCli
        {
            Runner = async (args, cwd, token) =>
            {
                var answer = await green.Runner.ShouldNotBeNull()(args, cwd, token);
                if (args is ["api", var path, ..] && (cut == "runs" ? path.Contains("/check-runs", StringComparison.Ordinal) : path.Contains("/status", StringComparison.Ordinal)))
                {
                    // GitHub says there are more than the page holds.
                    return (0, System.Text.RegularExpressions.Regex.Replace(answer.Output, "\"total_count\":\\d+", "\"total_count\":250"), "");
                }
                return answer;
            },
        };
        (await paged.ChecksSummaryAsync("repo", 1496, CancellationToken.None)).ShouldBe(ChecksSummary.Unread);
        (await paged.ChecksAsync("repo", 1496, CancellationToken.None)).ShouldNotBe(ChoiceStatus.Passing);
        // The whole list on its page reads as before.
        (await new Script(runs: "green", status: "green").Gh.ChecksAsync("repo", 1496, CancellationToken.None)).ShouldBe(ChoiceStatus.Passing);
    }

    [Fact]
    public async Task AHeadWithMoreThanAPageOfCheckRunsIsReadPageByPageAndAFailureOnALaterPageIsSeen()
    {
        // 150 runs, the one failure on the last; page 1 is the first 100.
        static string Run(int id, string conclusion) => $"{{\"id\":{id},\"name\":\"job{id}\",\"status\":\"completed\",\"conclusion\":\"{conclusion}\",\"html_url\":\"https://github.com/o/r/actions/runs/1/job/{id}\"}}";
        var all = Enumerable.Range(1, 150).Select(i => Run(i, i == 150 ? "failure" : "success")).ToArray();
        var calls = new List<string>();
        var green = new Script(runs: "green", status: "green").Gh;
        var paged = new GhCli
        {
            Runner = (args, cwd, token) =>
            {
                if (args is ["api", var path, ..] && path.Contains("/check-runs", StringComparison.Ordinal))
                {
                    calls.Add(path);
                    var page = path.Contains("&page=2", StringComparison.Ordinal) ? all.Skip(100) : all.Take(100);
                    return Task.FromResult((0, $"{{\"total_count\":150,\"check_runs\":[{string.Join(',', page)}]}}", ""));
                }
                return green.Runner.ShouldNotBeNull()(args, cwd, token);
            },
        };
        var summary = (await paged.ChecksSummaryAsync("repo", 1496, CancellationToken.None)).ShouldNotBeNull();
        summary.Status.ShouldBe(ChoiceStatus.Failing);
        calls.ShouldContain(c => c.EndsWith("check-runs?per_page=100", StringComparison.Ordinal));
        calls.ShouldContain(c => c.EndsWith("check-runs?per_page=100&page=2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AHeadWithMoreThanAPageOfCommitStatusesIsReadPageByPageAndAFailureOnALaterPageIsSeen()
    {
        // 150 statuses, the one failure on the last; page 1 is the first 100.
        static string Status(int id, string state) => $"{{\"context\":\"ctx{id}\",\"state\":\"{state}\",\"target_url\":\"https://example.test/{id}\"}}";
        var all = Enumerable.Range(1, 150).Select(i => Status(i, i == 150 ? "failure" : "success")).ToArray();
        var calls = new List<string>();
        var green = new Script(runs: "green", status: "green").Gh;
        var paged = new GhCli
        {
            Runner = (args, cwd, token) =>
            {
                if (args is ["api", var path, ..] && path.Contains("/status?", StringComparison.Ordinal))
                {
                    calls.Add(path);
                    var page = path.Contains("&page=2", StringComparison.Ordinal) ? all.Skip(100) : all.Take(100);
                    return Task.FromResult((0, $"{{\"total_count\":150,\"statuses\":[{string.Join(',', page)}]}}", ""));
                }
                return green.Runner.ShouldNotBeNull()(args, cwd, token);
            },
        };
        var summary = (await paged.ChecksSummaryAsync("repo", 1496, CancellationToken.None)).ShouldNotBeNull();
        summary.Status.ShouldBe(ChoiceStatus.Failing);
        calls.ShouldContain(c => c.EndsWith("status?per_page=100", StringComparison.Ordinal));
        calls.ShouldContain(c => c.EndsWith("status?per_page=100&page=2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("runs")]
    [InlineData("statuses")]
    public async Task AListStillShortAtThePageCapIsReadNoFurtherAndIsNoAnswer(string cut)
    {
        // Every page holds 100 green entries and GitHub says there are far more: the read stops at the cap and reads as no answer.
        static string Run(int id) => $"{{\"id\":{id},\"name\":\"job{id}\",\"status\":\"completed\",\"conclusion\":\"success\",\"html_url\":\"https://github.com/o/r/actions/runs/1/job/{id}\"}}";
        static string Status(int id) => $"{{\"context\":\"ctx{id}\",\"state\":\"success\",\"target_url\":\"https://example.test/{id}\"}}";
        var (marker, key, entry) = cut == "runs" ? ("/check-runs", "check_runs", (Func<int, string>)Run) : ("/status?", "statuses", Status);
        var page = string.Join(',', Enumerable.Range(1, 100).Select(entry));
        var calls = new List<string>();
        var green = new Script(runs: "green", status: "green").Gh;
        var capped = new GhCli
        {
            Runner = (args, cwd, token) =>
            {
                if (args is ["api", var path, ..] && path.Contains(marker, StringComparison.Ordinal))
                {
                    calls.Add(path);
                    return Task.FromResult((0, $"{{\"total_count\":5000,\"{key}\":[{page}]}}", ""));
                }
                return green.Runner.ShouldNotBeNull()(args, cwd, token);
            },
        };
        (await capped.ChecksSummaryAsync("repo", 1496, CancellationToken.None)).ShouldBe(ChecksSummary.Unread);
        calls.Count.ShouldBe(GhCli.RestMaxPages);
        calls.ShouldContain(c => c.EndsWith($"&page={GhCli.RestMaxPages}", StringComparison.Ordinal));
        calls.ShouldNotContain(c => c.EndsWith($"&page={GhCli.RestMaxPages + 1}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheFailedChecksAreListedWithTheirRunAndJobIdsOverRest()
    {
        var failed = await new Script().Gh.FailedChecksAsync("repo", 1451, CancellationToken.None);
        failed.Select(f => (f.Name, f.RunId, f.JobId)).ShouldBe(
        [
            ("gate", 46160107966L, 141028731948L),
            ("slow (ubuntu-latest, all)", 46160107966L, 141025377391L),
        ]);
    }

    [Fact]
    public async Task TheRerunAndTheFailedRunReadTheFailedChecksOverRestToo()
    {
        var script = new Script();
        (await script.Gh.RerunFailedChecksAsync("repo", 1451, CancellationToken.None)).ShouldBe(1);
        script.Calls.ShouldContain(c => c.SequenceEqual(new[] { "run", "rerun", "46160107966", "--failed" }));
        var run = (await new Script().Gh.FailedRunAsync("repo", 1451, mergeGroup: false, CancellationToken.None)).ShouldNotBeNull();
        run.Id.ShouldBe(46160107966L);
        run.Log.ShouldBe("the failed log");
    }

    [Fact]
    public async Task AGhAnsweringGraphQlIsAskedNothingOverRest()
    {
        var calls = new List<IReadOnlyList<string>>();
        var gh = new GhCli
        {
            Runner = (args, _, _) =>
            {
                calls.Add(args);
                return Task.FromResult(args switch
                {
                    ["pr", "view", ..] => (0, GhRecordingTests.Recording("pull-request-by-branch", "merged"), ""),
                    ["pr", "checks", ..] => (0, GhRecordingTests.Recording("checks", "failed"), ""),
                    _ => throw new InvalidOperationException($"unscripted gh call: {string.Join(' ', args)}"),
                });
            },
        };
        (await gh.PullRequestAsync("repo", "flight/x", CancellationToken.None)).ShouldNotBeNull().State.ShouldBe("MERGED");
        (await gh.ChecksAsync("repo", 1, CancellationToken.None)).ShouldBe(ChoiceStatus.Failing);
        (await gh.FailedChecksAsync("repo", 1, CancellationToken.None)).ShouldNotBeEmpty();
        calls.ShouldAllBe(c => c[0] == "pr");
    }

    [Fact]
    public async Task AnotherGraphQlFailureIsNotAskedOverRest()
    {
        var script = new Script("HTTP 404: Not Found");
        var ex = await Should.ThrowAsync<FlightException>(() => script.Gh.PullRequestOfAsync("o/r", 5, CancellationToken.None));
        ex.ShouldNotBeOfType<RateLimitedException>();
        script.Rest.ShouldBeEmpty();
        (await script.Gh.ChecksSummaryAsync("repo", 5, CancellationToken.None)).ShouldBe(ChecksSummary.Unread);
        script.Rest.ShouldBeEmpty();
    }

    [Fact]
    public async Task AHeldAnswersResetIsReadFromItsTextAndNoProbeIsStarted()
    {
        var script = new Script(Held, restRefused: Held);
        var ex = await Should.ThrowAsync<RateLimitedException>(() => script.Gh.PullRequestOfAsync("o/r", 5, CancellationToken.None));
        // The held time (2026-11-30 20:00Z) is earlier than core's reset, so it wins; the GraphQL bucket is never asked.
        ex.ResetAt.ShouldBe(new DateTimeOffset(2026, 11, 30, 20, 0, 0, TimeSpan.Zero));
        script.Calls.ShouldNotContain(c => GhBudget.IsProbe(c));
        script.Calls.ShouldNotContain(c => c.Contains("rate_limit") && !c.Contains(".resources.core.reset"));
    }

    [Fact]
    public async Task AGitHubRefusalCarriesTheProbesHeaderResetNotRateLimitsGraphQlOne()
    {
        var script = new Script(Limit, restRefused: Limit);
        var ex = await Should.ThrowAsync<RateLimitedException>(() => script.Gh.PullRequestOfAsync("o/r", 5, CancellationToken.None));
        // Both REST and GraphQL refuse here, so the earlier of the probe's reset and core's: the probe's is the enforced bucket's.
        script.Calls.ShouldContain(c => GhBudget.IsProbe(c));
        script.Calls.ShouldNotContain(c => c.Contains("rate_limit") && !c.Contains(".resources.core.reset"));
        GraphQlReset.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(RefusedProbe.Reset));
        ex.ResetAt.ShouldBe(CoreReset);
    }

    [Theory]
    [InlineData(Limit)]
    [InlineData("You have exceeded a secondary rate limit")]
    public async Task RestRefusedTooFailsAsTheReadersFailTodayWithTheEarlierReset(string restSaid)
    {
        var script = new Script(restRefused: restSaid);
        var byBranch = await Should.ThrowAsync<RateLimitedException>(() => script.Gh.PullRequestAsync("repo", "flight/x", CancellationToken.None));
        byBranch.Message.ShouldBe($"gh could not read flight/x's PR: {Limit}");
        var byNumber = await Should.ThrowAsync<RateLimitedException>(() => script.Gh.PullRequestOfAsync("o/r", 5, CancellationToken.None));
        byNumber.Message.ShouldBe($"gh could not read o/r#5: {Limit}");
        // GraphQL comes back at 1_900_000_000 and core at 1_800_000_000: either route answers again at the earlier.
        CoreReset.ShouldBeLessThan(GraphQlReset);
        byNumber.ResetAt.ShouldBe(CoreReset);
        byBranch.ResetAt.ShouldBe(CoreReset);
        (await script.Gh.ChecksSummaryAsync("repo", 5, CancellationToken.None)).ShouldBe(ChecksSummary.Unread);
        (await script.Gh.FailedChecksAsync("repo", 5, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task RestFailingForAnotherReasonSaysWhatItSaid()
    {
        var script = new Script(restFails: "HTTP 404: Not Found");
        var ex = await Should.ThrowAsync<FlightException>(() => script.Gh.PullRequestOfAsync("o/r", 5, CancellationToken.None));
        ex.ShouldNotBeOfType<RateLimitedException>();
        ex.Message.ShouldContain("HTTP 404");
    }

    [Fact]
    public async Task ReadBudgetAsyncWritesTheRefusedProbesHeadersIntoTheBudget()
    {
        var budget = new GhBudget(TimeProvider.System);
        var calls = new List<IReadOnlyList<string>>();
        var read = await GhCli.ReadBudgetAsync((args, _, _) =>
        {
            calls.Add(args);
            return Task.FromResult(RefusedProbe.Answer());
        }, budget, CancellationToken.None);
        read.ShouldBeTrue();
        calls.ShouldHaveSingleItem().ShouldBe(GhBudget.ProbeArgs);
        var seen = budget.Current;
        seen.Remaining.ShouldBe(0);
        seen.Limit.ShouldBe(5000);
        seen.ResetAt.ShouldBe(GraphQlReset);
        seen.RefusedUntil.ShouldBe(GraphQlReset);
    }

    [Fact]
    public async Task ReadBudgetAsyncLeavesTheBudgetAloneWhenTheProbeSaysNothing()
    {
        var budget = new GhBudget(TimeProvider.System);
        (await GhCli.ReadBudgetAsync((_, _, _) => Task.FromResult((1, "", "boom")), budget, CancellationToken.None)).ShouldBeFalse();
        budget.Current.Remaining.ShouldBeNull();
    }
}
