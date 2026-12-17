using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

public sealed partial class GhCli
{
    /// <summary>How gh is run for a merge call; null is the real gh. Tests script it.</summary>
    internal Func<IReadOnlyList<string>, string, CancellationToken, Task<(int Exit, string Output, string Error)>>? Runner { get; init; }

    /// <summary>The wait before a transient answer is retried; tests make it instant.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    private const int MergeAttempts = 4;

    private async Task<(int Exit, string Output, string Error)> GhAsync(IReadOnlyList<string> args, string repoPath, CancellationToken cancellationToken, [System.Runtime.CompilerServices.CallerMemberName] string? caller = null)
    {
        if (Runner is { } run)
        {
            return await run(args, repoPath, cancellationToken);
        }
        try
        {
            return await RunAsync(args, repoPath, cancellationToken, caller: caller);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // gh's own time budget ran out: a timeout the table treats as transient.
            return (-1, "", "gh timed out");
        }
    }

    // One merge-shaped call, sorted by MergeAnswers: a transient answer is asked again (3 retries after 1 s, 2 s, 4 s), anything
    // else comes back for the caller to act on.
    private async Task<MergeAnswer> AnswerAsync(IReadOnlyList<string> args, string repoPath, CancellationToken cancellationToken, bool leavingQueue = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            var (exit, output, error) = await GhAsync(args, repoPath, cancellationToken);
            var answer = MergeAnswers.Classify(exit, output, error, leavingQueue);
            if (answer.Kind != MergeAnswerKind.Transient || attempt >= MergeAttempts)
            {
                return answer;
            }
            await Delay(TimeSpan.FromSeconds(1 << (attempt - 1)), cancellationToken);
        }
    }

    // A rate limit is the one answer that says when to ask again: it comes back as a RateLimitedException with its reset.
    private async Task RequireAsync(MergeAnswer answer, string what, CancellationToken cancellationToken)
    {
        if (answer.Kind == MergeAnswerKind.RateLimited || (answer.Kind == MergeAnswerKind.Transient && GitHubReach.IsUnreachable(answer.Message)))
        {
            // A rate limit says when to ask again; an unreachable GitHub is asked again too (#1934): both come back as their own exception.
            throw await FailedAsync($"gh could not {what}: {answer.Message}", answer.Message, cancellationToken);
        }
        if (answer.Kind != MergeAnswerKind.Done)
        {
            throw new MergeRefusedException(answer.Kind, answer.Message, $"gh could not {what}: {answer.Message}");
        }
    }

    public async Task<bool> MergeAsync(string repoPath, int number, string head, string method, CancellationToken cancellationToken)
    {
        // gh pr merge reaches a merge queue only through auto-merge, which the repos keep off: "Auto merge is not allowed for
        // this repository" (pilot#212, 2026-10-24). The queue is joined by the API itself, as its web page's button does.
        // A base with no queue merges by REST (#1464): GraphQL's bucket stays empty for hours while REST's has room.
        try
        {
            if (await QueueOfAsync(repoPath, number, cancellationToken) is { } id)
            {
                await EnqueueAsync(repoPath, number, id, head, cancellationToken);
                return true;
            }
            var answer = await AnswerAsync(
                ["api", "-X", "PUT", $"{RestPullRequestEndpoint(number)}/merge", "-f", $"merge_method={method.ToLowerInvariant()}", "-f", $"sha={head}"], repoPath, cancellationToken);
            if (answer.Kind != MergeAnswerKind.Done && answer.Kind != MergeAnswerKind.RateLimited && await MergedOverRestAsync(repoPath, number, cancellationToken))
            {
                return false;
            }
            await RequireAsync(answer, $"merge #{number}", cancellationToken);
            return false;
        }
        finally
        {
            // The attempt has ended (merged, queued, refused or failed): its kept base goes, so a later attempt reads a retargeted base afresh.
            _prBases.TryRemove(PrBaseKey(repoPath, number), out _);
        }
    }

    // A refused merge of a PR that reads merged is the state wanted, as gh's "already merged" is.
    private async Task<bool> MergedOverRestAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, _) = await GhAsync(["api", RestPullRequestEndpoint(number)], repoPath, cancellationToken);
        try
        {
            return exit == 0 && ParseRestPullRequest(output).MergedAt is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // The base branch of a PR as REST read it, per repo folder and number, kept for one merge attempt (its queue read, then its merge):
    // MergeAsync forgets it when the attempt ends, since a PR's base can be retargeted on GitHub. A queue read with no merge after it leaves
    // its entry, so the map is cleared past PrBasesBound.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _prBases = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The most PR bases kept at once; past it the kept ones are forgotten and read again when next asked.</summary>
    internal const int PrBasesBound = 256;

    /// <summary>How many PR bases are kept now; tests read it.</summary>
    internal int KeptPrBases => _prBases.Count;

    private static string PrBaseKey(string repoPath, int number) => $"{repoPath}\n#{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    // What GraphQL (or, while it is refused, the base's rules over REST) last said of whether a base has a merge queue, per repo folder and base.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _queueBases = new(StringComparer.OrdinalIgnoreCase);

    // The PR's node id when its base has a merge queue, else null. With GraphQL refused: the kept answer for the repo and base, else
    // the base's rules over REST (no merge_queue rule is no queue). A queue base then fails as the rate limit it is: the enqueue has no REST form.
    private async Task<string?> QueueOfAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await GhAsync(
            ["api", "graphql", "-F", "owner={owner}", "-F", "name={repo}", "-F", $"number={number.ToString(System.Globalization.CultureInfo.InvariantCulture)}", "-f", $"query={QueueQuery}"],
            repoPath, cancellationToken);
        if (exit == 0 || !GhBudget.IsRefusal(error + output))
        {
            var id = exit == 0 ? QueuedPullRequest(output) : null;
            if (exit == 0 && QueueBaseOf(output) is { } baseRef)
            {
                _queueBases[$"{repoPath}\n{baseRef}"] = id is not null;
            }
            return id;
        }
        if (await QueuedWhileRefusedAsync(repoPath, number, cancellationToken) != true)
        {
            // No queue, or REST could not say: the PR is taken for a queue-less one, and the merge says what is wrong.
            return null;
        }
        throw await FailedAsync($"gh could not queue #{number} to merge: {(error.Trim().Length > 0 ? error : output).Trim()}", error + output, cancellationToken);
    }

    /// <summary>
    /// With GraphQL refused, whether PR <paramref name="number"/>'s base has a merge queue: the kept GraphQL answer for the repo and base, else the
    /// base's rules over REST (no merge_queue rule is no queue). Null when REST cannot say (the PR or the rules unread).
    /// </summary>
    private async Task<bool?> QueuedWhileRefusedAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        // One attempt asks twice (the queue read, then the merge): the PR's base is read once and kept for that attempt (MergeAsync forgets it
        // when the attempt ends), and the base's rules are kept per repo and base (GraphQL's next answer replaces them).
        var prKey = PrBaseKey(repoPath, number);
        if (!_prBases.TryGetValue(prKey, out var baseBranch))
        {
            var (prExit, pr, _) = await GhAsync(["api", RestPullRequestEndpoint(number)], repoPath, cancellationToken);
            try
            {
                baseBranch = prExit == 0 ? ParseRestPullRequest(pr).Base : null;
            }
            catch (JsonException)
            {
                // No base read: REST cannot say.
            }
            if (string.IsNullOrEmpty(baseBranch))
            {
                return null;
            }
            if (_prBases.Count >= PrBasesBound)
            {
                // Queue reads whose merge never came: forget them rather than grow without end.
                _prBases.Clear();
            }
            _prBases[prKey] = baseBranch;
        }
        if (_queueBases.TryGetValue($"{repoPath}\n{baseBranch}", out var kept))
        {
            return kept;
        }
        var (exit, rules, _) = await GhAsync(["api", $"repos/{{owner}}/{{repo}}/rules/branches/{baseBranch}"], repoPath, cancellationToken);
        // Rules that are no array are no answer either.
        if (exit != 0 || !rules.TrimStart().StartsWith('['))
        {
            return null;
        }
        var queued = ParseHasMergeQueueRule(rules);
        _queueBases[$"{repoPath}\n{baseBranch}"] = queued;
        return queued;
    }

    // By repo and branch: the queue's check timeout read and when, so it is read at most once an hour (#867).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int? Minutes, DateTimeOffset At)> _queueTimeouts = new(StringComparer.OrdinalIgnoreCase);

    public async Task<int?> QueueCheckTimeoutAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        var key = $"{repoPath}\n{branch}";
        if (_queueTimeouts.TryGetValue(key, out var kept) && DateTimeOffset.UtcNow - kept.At < TimeSpan.FromHours(1))
        {
            return kept.Minutes;
        }
        var (exit, rules, _) = await GhAsync(["api", $"repos/{{owner}}/{{repo}}/rules/branches/{branch}"], repoPath, cancellationToken);
        if (exit != 0 || !rules.TrimStart().StartsWith('['))
        {
            return null;
        }
        var minutes = ParseQueueCheckTimeout(rules);
        _queueTimeouts[key] = (minutes, DateTimeOffset.UtcNow);
        return minutes;
    }

    /// <summary>The <c>merge_queue</c> rule's <c>parameters.check_response_timeout_minutes</c> in a rules array; null when there is none.</summary>
    internal static int? ParseQueueCheckTimeout(string rulesJson)
    {
        try
        {
            using var rules = JsonDocument.Parse(rulesJson);
            return rules.RootElement is { ValueKind: JsonValueKind.Array } array
                && array.EnumerateArray().FirstOrDefault(rule => rule.ValueKind == JsonValueKind.Object && TextOf(rule, "type") == "merge_queue") is { ValueKind: JsonValueKind.Object } queue
                && queue.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object
                && parameters.TryGetProperty("check_response_timeout_minutes", out var timeout) && timeout.TryGetInt32(out var minutes) && minutes > 0
                ? minutes : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether the rules array holds a <c>merge_queue</c> rule (with or without a method).</summary>
    internal static bool ParseHasMergeQueueRule(string rulesJson)
    {
        try
        {
            using var rules = JsonDocument.Parse(rulesJson);
            return rules.RootElement is { ValueKind: JsonValueKind.Array } array
                && array.EnumerateArray().Any(rule => rule.ValueKind == JsonValueKind.Object && TextOf(rule, "type") == "merge_queue");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The PR's base branch from <see cref="QueueQuery"/>'s answer; null when it says none.</summary>
    internal static string? QueueBaseOf(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("repository", out var repo) && repo.ValueKind == JsonValueKind.Object
                && repo.TryGetProperty("pullRequest", out var pr) && pr.ValueKind == JsonValueKind.Object
                && TextOf(pr, "baseRefName") is { Length: > 0 } baseRef
                ? baseRef
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly TimeSpan AutoMergeAllowedFor = TimeSpan.FromMinutes(10);

    // Per repo folder: what GitHub said and when, so a Merge pressed twice does not ask twice.
    private readonly AutoMergeSettingCache _autoMerge = new();

    public async Task<bool> AutoMergeAllowedAsync(string repoPath, CancellationToken cancellationToken) =>
        await AutoMergeSettingAsync(repoPath, cancellationToken) == true;

    public async Task<bool?> AutoMergeSettingAsync(string repoPath, CancellationToken cancellationToken)
    {
        if (_autoMerge.TryGet(repoPath, DateTimeOffset.UtcNow, out var known))
        {
            return known;
        }
        var (exit, output, _) = await RunAsync(["api", "repos/{owner}/{repo}", "--jq", ".allow_auto_merge"], repoPath, cancellationToken);
        var setting = SettingOf(exit, output);
        _autoMerge.Put(repoPath, setting, DateTimeOffset.UtcNow);
        return setting;
    }

    /// <summary>
    /// What the repo's <c>allow_auto_merge</c> read last, per repo folder: an answer (on or off) is kept <see cref="AutoMergeAllowedFor"/>. A call
    /// that failed, or said null, is no answer and is not kept as one, but it is remembered as unknown for <see cref="UnknownFor"/>, so a repo
    /// the token cannot read is asked once a minute rather than on every guard.
    /// </summary>
    internal sealed class AutoMergeSettingCache
    {
        internal static readonly TimeSpan UnknownFor = TimeSpan.FromMinutes(1);

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (bool? Setting, DateTimeOffset At)> _read = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>True with the remembered setting (null for unknown) while it is fresh; false when GitHub must be asked.</summary>
        public bool TryGet(string repoPath, DateTimeOffset now, out bool? setting)
        {
            setting = null;
            if (!_read.TryGetValue(repoPath, out var read) || now - read.At >= (read.Setting is null ? UnknownFor : AutoMergeAllowedFor))
            {
                return false;
            }
            setting = read.Setting;
            return true;
        }

        public void Put(string repoPath, bool? setting, DateTimeOffset now) => _read[repoPath] = (setting, now);
    }

    /// <summary>The setting from the call's exit and output: a failed call is unknown whatever it printed.</summary>
    internal static bool? SettingOf(int exit, string output) => exit == 0 ? ParseAllowAutoMergeSetting(output) : null;

    /// <summary><c>gh api repos/{owner}/{repo} --jq .allow_auto_merge</c>'s output: true only for <c>true</c>; <c>false</c>, <c>null</c> (a token that cannot see the setting) and nothing are off.</summary>
    internal static bool ParseAllowAutoMerge(string output) => ParseAllowAutoMergeSetting(output) == true;

    /// <summary>The same output three ways: <c>true</c> is on, <c>false</c> is off, anything else (<c>null</c>, nothing) is unknown.</summary>
    internal static bool? ParseAllowAutoMergeSetting(string output)
    {
        var text = output.Trim();
        return text.Equals("true", StringComparison.OrdinalIgnoreCase) ? true
            : text.Equals("false", StringComparison.OrdinalIgnoreCase) ? false
            : null;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (AllowedMergeMethods Methods, DateTimeOffset At)> _methods = new(StringComparer.OrdinalIgnoreCase);

    public async Task<AllowedMergeMethods?> AllowedMergeMethodsAsync(string repoPath, CancellationToken cancellationToken)
    {
        if (_methods.TryGetValue(repoPath, out var known) && DateTimeOffset.UtcNow - known.At < AutoMergeAllowedFor)
        {
            return known.Methods;
        }
        var (exit, output, _) = await GhAsync(["api", "repos/{owner}/{repo}"], repoPath, cancellationToken);
        var methods = exit == 0 ? AllowedMergeMethods.Parse(output) : null;
        // A call that failed is no answer: not kept.
        if (methods is not null)
        {
            _methods[repoPath] = (methods, DateTimeOffset.UtcNow);
        }
        return methods;
    }

    // Not kept: it is asked only when a merge batch would form, and a rule added since must stop the next batch's push.
    public async Task<bool> BranchUnprotectedAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        var (exit, output, _) = await RunAsync(["api", $"repos/{{owner}}/{{repo}}/branches/{branch}", "--jq", ".protected"], repoPath, cancellationToken);
        if (exit != 0 || !output.Trim().Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var (rulesExit, rules, _) = await RunAsync(["api", $"repos/{{owner}}/{{repo}}/rules/branches/{branch}"], repoPath, cancellationToken);
        return rulesExit == 0 && ParseNoRules(rules);
    }

    /// <summary><c>gh api repos/{owner}/{repo}/rules/branches/{branch}</c>'s output: true only for an empty JSON array; any rule, or no JSON, is a rule.</summary>
    internal static bool ParseNoRules(string rulesJson)
    {
        try
        {
            using var rules = JsonDocument.Parse(rulesJson);
            return rules.RootElement is { ValueKind: JsonValueKind.Array } array && array.GetArrayLength() == 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (bool Rebases, DateTimeOffset At)> _rebaseBases = new(StringComparer.OrdinalIgnoreCase);

    public async Task<bool> BaseMergesByRebaseAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        var key = $"{repoPath}\n{branch}";
        if (_rebaseBases.TryGetValue(key, out var known) && DateTimeOffset.UtcNow - known.At < AutoMergeAllowedFor)
        {
            return known.Rebases;
        }
        var (rulesExit, rules, _) = await GhAsync(["api", $"repos/{{owner}}/{{repo}}/rules/branches/{branch}"], repoPath, cancellationToken);
        var allowed = await AllowedMergeMethodsAsync(repoPath, cancellationToken);
        var rebases = MergeMethods.Rebases(rulesExit == 0 ? ParseMergeQueueMethod(rules) : null, allowed);
        // An answer GitHub did not give is no answer: not kept.
        if (rulesExit == 0 && allowed is not null)
        {
            _rebaseBases[key] = (rebases, DateTimeOffset.UtcNow);
        }
        return rebases;
    }

    /// <summary>
    /// <see cref="BaseMergesByRebaseAsync"/> for a repo named <c>owner/name</c> rather than found by a clone's folder (the Pull requests
    /// search reads repos with no clone here); the same two answers, kept for the same while under the slug.
    /// </summary>
    private async Task<bool> BaseOfRepoMergesByRebaseAsync(string repo, string branch, CancellationToken cancellationToken)
    {
        var key = $"{repo}\n{branch}";
        if (_rebaseBases.TryGetValue(key, out var known) && DateTimeOffset.UtcNow - known.At < AutoMergeAllowedFor)
        {
            return known.Rebases;
        }
        var (rulesExit, rules, _) = await RunAsync(["api", $"repos/{repo}/rules/branches/{branch}"], AppContext.BaseDirectory, cancellationToken);
        var (repoExit, repoJson, _) = await RunAsync(["api", $"repos/{repo}"], AppContext.BaseDirectory, cancellationToken);
        var rebases = MergeMethods.Rebases(rulesExit == 0 ? ParseMergeQueueMethod(rules) : null, repoExit == 0 ? AllowedMergeMethods.Parse(repoJson) : null);
        // An answer GitHub did not give is no answer: not kept.
        if (rulesExit == 0 && repoExit == 0)
        {
            _rebaseBases[key] = (rebases, DateTimeOffset.UtcNow);
        }
        return rebases;
    }

    public async Task<string?> MergeQueueMethodAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        var (exit, rules, _) = await GhAsync(["api", $"repos/{{owner}}/{{repo}}/rules/branches/{branch}"], repoPath, cancellationToken);
        return exit == 0 ? ParseMergeQueueMethod(rules) : null;
    }

    /// <summary><c>gh api repos/{owner}/{repo}/rules/branches/{branch}</c>'s output: the <c>merge_queue</c> rule's <c>parameters.merge_method</c>, upper-cased; null with no such rule, no method, or no JSON.</summary>
    internal static string? ParseMergeQueueMethod(string rulesJson)
    {
        try
        {
            using var rules = JsonDocument.Parse(rulesJson);
            if (rules.RootElement is not { ValueKind: JsonValueKind.Array } array)
            {
                return null;
            }
            foreach (var rule in array.EnumerateArray())
            {
                if (rule.ValueKind == JsonValueKind.Object && TextOf(rule, "type") == "merge_queue"
                    && rule.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object
                    && TextOf(parameters, "merge_method") is { Length: > 0 } method)
                {
                    return method.ToUpperInvariant();
                }
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary><c>gh api repos/{owner}/{repo}</c>'s <c>default_branch</c>; null when it is no JSON or has none.</summary>
    internal static string? ParseDefaultBranch(string repoJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(repoJson);
            return TextOf(doc.RootElement, "default_branch");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Not `gh pr merge --auto`: gh merges at once, arming nothing, when GitHub calls the PR immediately mergeable (CLEAN, HAS_HOOKS
    // or UNSTABLE: running checks that are not required leave it so). enablePullRequestAutoMerge refuses such a PR instead, and
    // the state is read first so a refusal is said in the words GitHub uses for it.
    public async Task ArmAutoMergeAsync(string repoPath, int number, string head, string method, CancellationToken cancellationToken)
    {
        var numberText = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (exit, output, error) = await GhAsync(["pr", "view", numberText, "--json", "id,mergeStateStatus"], repoPath, cancellationToken);
        if (exit != 0)
        {
            var said = (error.Trim().Length > 0 ? error : output).Trim();
            throw await FailedAsync($"gh could not read #{number} to arm auto-merge: {said}", said, cancellationToken);
        }
        var (id, status) = ParseArmable(output);
        if (id is null)
        {
            throw new FlightException($"gh could not read #{number}'s id to arm auto-merge");
        }
        if (ImmediatelyMergeable(status))
        {
            throw new FlightException($"GitHub will not arm auto-merge on #{number}: it is in {status?.ToLowerInvariant()} status, so it has no required check to wait for");
        }
        var armed = await AnswerAsync(
            ["api", "graphql", "-f", $"query={EnableAutoMergeMutation}", "-f", $"id={id}", "-f", $"method={method.ToUpperInvariant()}", "-f", $"head={head}"], repoPath, cancellationToken);
        await RequireAsync(armed, $"arm auto-merge on #{number}", cancellationToken);
    }

    private const string EnableAutoMergeMutation =
        "mutation($id: ID!, $method: PullRequestMergeMethod!, $head: GitObjectID!) { enablePullRequestAutoMerge(input: {pullRequestId: $id, mergeMethod: $method, expectedHeadOid: $head}) { pullRequest { number } } }";

    /// <summary>Whether <c>mergeStateStatus</c> says GitHub would merge the PR this moment (what <c>gh pr merge --auto</c> then does, instead of arming).</summary>
    internal static bool ImmediatelyMergeable(string? mergeStateStatus) =>
        mergeStateStatus is not null && mergeStateStatus.ToUpperInvariant() is "CLEAN" or "HAS_HOOKS" or "UNSTABLE";

    /// <summary><c>gh pr view --json id,mergeStateStatus</c>'s answer: the PR's node id and its merge state status; nulls when it is no JSON.</summary>
    internal static (string? Id, string? Status) ParseArmable(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            string? Read(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return (Read("id"), Read("mergeStateStatus"));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    public async Task<bool?> AutoMergeArmedAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, _) = await RunAsync(["pr", "view", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json", AutoMergeArmedFields], repoPath, cancellationToken);
        return exit == 0 ? ParseAutoMergeArmed(output) : null;
    }

    /// <summary>The <c>--json</c> list of <c>gh pr view</c> for <see cref="AutoMergeArmedAsync"/>.</summary>
    internal const string AutoMergeArmedFields = "autoMergeRequest";

    /// <summary><c>gh pr view --json autoMergeRequest</c>'s answer: true with a request on the PR, false with <c>null</c>; null when it is no JSON.</summary>
    internal static bool? ParseAutoMergeArmed(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("autoMergeRequest", out var auto) ? auto.ValueKind == JsonValueKind.Object : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task DisarmAutoMergeAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["pr", "merge", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--disable-auto"], repoPath, cancellationToken);
        if (DisarmFailureSaid(exit, output, error) is { } said)
        {
            // Through FailedAsync: GitHub's rate limit (or the node's own held answer) is a RateLimitedException with its reset.
            throw await FailedAsync($"gh could not turn auto-merge off on #{number}: {said}", said, cancellationToken);
        }
    }

    /// <summary>What a failed <c>pr merge --disable-auto</c> said, or null when it did not fail: "not enabled" (not armed, merged or closed already) is the state wanted.</summary>
    internal static string? DisarmFailureSaid(int exit, string output, string error) =>
        exit == 0 || (error + output).Contains("not enabled", StringComparison.OrdinalIgnoreCase)
            ? null
            : (error.Trim().Length > 0 ? error : output).Trim();

    internal const string QueueStateQuery ="query($owner:String!,$name:String!,$number:Int!){repository(owner:$owner,name:$name){pullRequest(number:$number){"
        + "state headRefOid isMergeQueueEnabled isInMergeQueue mergeQueueEntry{position} "
        + "timelineItems(last:10,itemTypes:[ADDED_TO_MERGE_QUEUE_EVENT,REMOVED_FROM_MERGE_QUEUE_EVENT]){nodes{__typename ... on AddedToMergeQueueEvent{createdAt} ... on RemovedFromMergeQueueEvent{createdAt reason}}}}}}";

    public async Task<MergeQueueState?> MergeQueueAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, _) = await GhAsync(
            ["api", "graphql", "-F", "owner={owner}", "-F", "name={repo}", "-F", $"number={number.ToString(System.Globalization.CultureInfo.InvariantCulture)}", "-f", $"query={QueueStateQuery}"],
            repoPath, cancellationToken);
        return exit == 0 ? ParseMergeQueue(output) : null;
    }

    public async Task<MergeQueueState?> MergeQueueOrLimitAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await GhAsync(
            ["api", "graphql", "-F", "owner={owner}", "-F", "name={repo}", "-F", $"number={number.ToString(System.Globalization.CultureInfo.InvariantCulture)}", "-f", $"query={QueueStateQuery}"],
            repoPath, cancellationToken);
        // A refused read answers as the merge does (#1464): a base with no queue is null, so a hand PR goes on to merge over REST; only a queue
        // base, or REST unable to say, fails as the rate limit and waits for the reset.
        if (exit != 0 && GhBudget.IsRefusal(error + output))
        {
            if (await QueuedWhileRefusedAsync(repoPath, number, cancellationToken) == false)
            {
                return null;
            }
            // The attempt ends here, waiting for the reset: no merge follows to forget the kept base.
            _prBases.TryRemove(PrBaseKey(repoPath, number), out _);
            throw await FailedAsync($"gh could not read the merge queue of #{number}: {(error.Trim().Length > 0 ? error : output).Trim()}", error + output, cancellationToken);
        }
        return exit == 0 ? ParseMergeQueue(output) : null;
    }

    /// <summary><see cref="QueueStateQuery"/>'s answer as a <see cref="MergeQueueState"/>; null when the base has no queue or the answer says nothing.</summary>
    internal static MergeQueueState? ParseMergeQueue(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!(doc.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("repository", out var repo) && repo.ValueKind == JsonValueKind.Object
                && repo.TryGetProperty("pullRequest", out var pr) && pr.ValueKind == JsonValueKind.Object
                && pr.TryGetProperty("isMergeQueueEnabled", out var enabled) && enabled.ValueKind == JsonValueKind.True))
            {
                return null;
            }
            var queued = pr.TryGetProperty("isInMergeQueue", out var inQueue) && inQueue.ValueKind == JsonValueKind.True;
            int? position = pr.TryGetProperty("mergeQueueEntry", out var entry) && entry.ValueKind == JsonValueKind.Object
                && entry.TryGetProperty("position", out var at) && at.TryGetInt32(out var p) ? p : null;
            // The last event says whether it left the queue after it last joined; the last join is when it went in.
            DateTimeOffset? removedAt = null;
            string? reason = null;
            DateTimeOffset? joinedAt = null;
            if (pr.TryGetProperty("timelineItems", out var joins) && joins.TryGetProperty("nodes", out var events) && events.ValueKind == JsonValueKind.Array)
            {
                joinedAt = events.EnumerateArray().Where(e => TextOf(e, "__typename") == "AddedToMergeQueueEvent")
                    .Select(e => TextOf(e, "createdAt") is { } stamp && DateTimeOffset.TryParse(stamp, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at) ? at : (DateTimeOffset?)null)
                    .LastOrDefault(at => at is not null);
            }
            if (pr.TryGetProperty("timelineItems", out var items) && items.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
                && nodes.GetArrayLength() > 0 && nodes[nodes.GetArrayLength() - 1] is var last
                && TextOf(last, "__typename") == "RemovedFromMergeQueueEvent")
            {
                removedAt = TextOf(last, "createdAt") is { } stamp && DateTimeOffset.TryParse(stamp, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var when) ? when : null;
                reason = TextOf(last, "reason");
            }
            return new MergeQueueState(TextOf(pr, "state") ?? "", TextOf(pr, "headRefOid") ?? "", queued, position, removedAt, reason, joinedAt);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TextOf(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private const string QueueQuery = "query($owner:String!,$name:String!,$number:Int!){repository(owner:$owner,name:$name){pullRequest(number:$number){id baseRefName isMergeQueueEnabled}}}";

    private const string EnqueueMutation = "mutation($id:ID!,$head:GitObjectID!){enqueuePullRequest(input:{pullRequestId:$id,expectedHeadOid:$head}){mergeQueueEntry{position}}}";

    // The PR's node id when its base has a merge queue, else null; a GitHub that will not say is no queue, and gh pr merge
    // then says what is wrong.
    private async Task<string?> QueuedPullRequestAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, _) = await GhAsync(
            ["api", "graphql", "-F", "owner={owner}", "-F", "name={repo}", "-F", $"number={number.ToString(System.Globalization.CultureInfo.InvariantCulture)}", "-f", $"query={QueueQuery}"],
            repoPath, cancellationToken);
        return exit == 0 ? QueuedPullRequest(output) : null;
    }

    /// <summary>The PR's node id from <see cref="QueueQuery"/>'s answer when its base has a merge queue, else null.</summary>
    internal static string? QueuedPullRequest(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("repository", out var repo) && repo.ValueKind == JsonValueKind.Object
                && repo.TryGetProperty("pullRequest", out var pr) && pr.ValueKind == JsonValueKind.Object
                && pr.TryGetProperty("isMergeQueueEnabled", out var queue) && queue.ValueKind == JsonValueKind.True
                && pr.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } nodeId
                ? nodeId
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Joins the queue, refused by GitHub unless the PR's head is still the one reviewed (expectedHeadOid, as
    // --match-head-commit is for gh pr merge).
    private async Task EnqueueAsync(string repoPath, int number, string id, string head, CancellationToken cancellationToken) =>
        await RequireAsync(await AnswerAsync(["api", "graphql", "-f", $"id={id}", "-f", $"head={head}", "-f", $"query={EnqueueMutation}"], repoPath, cancellationToken), $"queue #{number} to merge", cancellationToken);

    private const string DequeueMutation = "mutation($id:ID!){dequeuePullRequest(input:{id:$id}){mergeQueueEntry{id}}}";

    public async Task DequeueAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        // The PR's node id is found as joining the queue finds it; a base with no queue has nothing to leave.
        if (await QueuedPullRequestAsync(repoPath, number, cancellationToken) is not { } id)
        {
            return;
        }
        // Not queued (or merged, or closed) already is the state wanted: the table's leave-the-queue row, read for this call only.
        await RequireAsync(await AnswerAsync(["api", "graphql", "-f", $"id={id}", "-f", $"query={DequeueMutation}"], repoPath, cancellationToken, leavingQueue: true), $"take #{number} out of the merge queue", cancellationToken);
    }

    public async Task SetDraftAsync(string repoPath, int number, bool draft, CancellationToken cancellationToken)
    {
        var args = new List<string> { "pr", "ready", number.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (draft)
        {
            args.Add("--undo");
        }
        var (exit, output, error) = await RunAsync(args, repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not mark #{number} {(draft ? "a draft" : "ready for review")}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
    }
}
