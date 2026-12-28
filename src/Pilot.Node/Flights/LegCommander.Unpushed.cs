using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The plane's commits not pushed (#1570): a rerun of a PR's checks or a go-around of its leg is for the head on GitHub, so a fix
/// still only in the plane would be run against, or sent round over, a head that does not hold it.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>The card kind of a flight whose plane holds commits not on origin's copy of its branch, raised instead of a rerun or a round.</summary>
    public const string UnpushedHeadKind = "unpushed-head";

    // The plane head a card was raised for, by flight: one card per head, not one per sweep that meets it again.
    private readonly ConcurrentDictionary<string, string> _unpushedRaised = new(StringComparer.OrdinalIgnoreCase);

    // The plane head and time of the last fetch of origin's copy of a flight's branch, so a sweep inside the grace does not fetch again.
    private readonly ConcurrentDictionary<string, (string Head, DateTimeOffset At)> _unpushedFetched = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan UnpushedFetchGrace = TimeSpan.FromSeconds(30);

    /// <summary>The node pushed the flight's branch: its unpushed-head card is closed and the next unpushed head raises a fresh one.</summary>
    private void UnpushedHeadPushed(FlightRow flight)
    {
        _unpushedRaised.TryRemove(flight.Code, out _);
        _unpushedFetched.TryRemove(flight.Code, out _);
        // A stopped-unpushed ring (StopGate) is about the flight or one of its legs: the push it asked for is done, whoever's session it rang for (#2024).
        state.CloseCardsThatWentThrough(Verbs.FlightTarget(flight.Code), "pushed", UnpushedHeadKind, StopGate.UnpushedKind);
    }

    /// <summary>
    /// What still pushes flight <paramref name="code"/>'s branch, in a few words: a leg that finishes, a push under way, the node opening its PR or
    /// starting a review at the new head. Null when nothing does (#2220).
    /// </summary>
    public string? PushStillDue(string code)
    {
        if (state.Flights().FirstOrDefault(f => f.Code == code) is not { } flight)
        {
            return null;
        }
        var legs = state.Legs(code);
        if (legs.Any(l => l.State == LegState.Flying))
        {
            return "the leg's finish pushes the branch";
        }
        if (IsCalling(code, "being pushed") || IsCalling(code, OpeningPr) || legs.Any(l => IsCalling(code, $"having {l.Name}'s branch pushed")))
        {
            return "a push of the branch is under way";
        }
        if (OpensPrItself(code))
        {
            return "the node opens its PR, which pushes the branch";
        }
        return ReviewStartDue(flight, legs) ? "the node pushes the branch as it starts the review of the new head" : null;
    }

    /// <summary>
    /// What still gets flight <paramref name="code"/> merged after its merge queue let it go: queued or armed again, a leg sent round for it, or a
    /// review of a newer head. Null when nothing does (#2220).
    /// </summary>
    public string? MergeStillTried(string code)
    {
        if (state.Flights().FirstOrDefault(f => f.Code == code) is not { State: FlightState.Flying, OnHold: null } flight)
        {
            return null;
        }
        if (flight.MergeWhenGreen is not null || flight.MergeQueue?.StartsWith("in the merge queue", StringComparison.Ordinal) == true)
        {
            return "the PR is queued or armed again";
        }
        if (state.Legs(code).Any(l => l.State is LegState.Planned or LegState.Flying))
        {
            return "a leg is sent round for it";
        }
        return flight.Review?.State == ReviewState.Reviewing ? "a review of a newer head runs" : null;
    }

    // Whether the sweep starts a review at a head the last one did not read, which pushes it (ReviewUnreadHeadAsync): not once that start was latched.
    private bool ReviewStartDue(FlightRow flight, LegRow[] legs) =>
        flight.PullRequest is not null && SweepAdvances(flight) && !Models.Maintenance && legs.Length > 0 && legs.All(l => l.State == LegState.Done && l.Hold is null)
        && flight.Review is { State: not ReviewState.Reviewing, ReviewedHead: { Length: > 0 } }
        && !(_rung.TryGetValue(flight.Code, out var latched) && latched == $"failed {Verbs.FlightTarget(flight.Code)} {UnreadHeadArg}");

    /// <summary>
    /// The minute sweep's look at the flights holding an open stopped-unpushed or unpushed-head card (only those, so a quiet node asks git nothing):
    /// the card closes once its flight landed or is gone, its plane is gone, or its plane holds no commit past origin's copy of the branch, so a push
    /// by hand or from another clone closes it too (#2024). A plane that still holds them lets a held card be shown once nothing pushes (#2220). It
    /// raises nothing and nudges nobody; a plane git cannot read keeps its card.
    /// </summary>
    private async Task CloseUnpushedRingsAsync(CancellationToken cancellationToken)
    {
        var cards = state.Cards(openOnly: true).Where(c => c.Kind is StopGate.UnpushedKind or UnpushedHeadKind).ToList();
        foreach (var group in cards.GroupBy(c => Verbs.FlightCodeOf(c.Subject)?.Split('/')[0] ?? "").Where(g => g.Key.Length > 0))
        {
            var code = group.Key;
            var subject = Verbs.FlightTarget(code);
            if (state.Flights().FirstOrDefault(f => f.Code == code) is not { } flight || flight.State is FlightState.Landed || !Directory.Exists(flight.Worktree))
            {
                PushedOrGone(code, subject);
                continue;
            }
            try
            {
                await FetchOriginCopyAsync(flight, cancellationToken);
                if (await planes.UnpushedAsync(flight.Worktree, flight.Branch, cancellationToken) is { Count: 0 })
                {
                    PushedOrGone(code, subject);
                    continue;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A plane git cannot read keeps its card, and shows a held one: nothing says the commits are gone.
            }
            foreach (var card in group)
            {
                state.Retries?.Confirm(card.Id);
            }
        }
    }

    private void PushedOrGone(string code, string subject)
    {
        _unpushedRaised.TryRemove(code, out _);
        state.CloseCardsThatWentThrough(subject, "pushed", StopGate.UnpushedKind, UnpushedHeadKind);
    }

    // A sweep meets the same head again and again: the fetch is for the head and the minute, not for every call.
    private async Task FetchOriginCopyAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var planeHead = (await git.RunAsync(["rev-parse", "HEAD"], flight.Worktree, cancellationToken)).Output.Trim();
        if (!_unpushedFetched.TryGetValue(flight.Code, out var fetched) || fetched.Head != planeHead || now - fetched.At >= UnpushedFetchGrace)
        {
            await git.RunAsync(["fetch", "--quiet", "origin", $"+refs/heads/{flight.Branch}:refs/remotes/origin/{flight.Branch}"], flight.Worktree, cancellationToken);
            _unpushedFetched[flight.Code] = (planeHead, now);
        }
    }

    /// <summary>
    /// Null when the plane's HEAD is on origin's copy of the flight's branch (or the branch was never pushed, or the plane cannot be read), so a
    /// rerun or a round may go. Otherwise the words that refuse it ("the plane has N commits not pushed"), with one card of kind
    /// <see cref="UnpushedHeadKind"/> per plane head that names the commits and offers the push (open the PR again). It fetches the
    /// branch: call it with the lock let go (<c>OffLockAsync</c> in a verb, never under the lock).
    /// </summary>
    public async Task<string?> UnpushedHeadAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        var subject = Verbs.FlightTarget(flight.Code);
        if (!Directory.Exists(flight.Worktree))
        {
            return null;
        }
        await FetchOriginCopyAsync(flight, cancellationToken);
        var unpushed = await planes.UnpushedAsync(flight.Worktree, flight.Branch, cancellationToken);
        if (unpushed is null)
        {
            return null;
        }
        if (unpushed.Count == 0)
        {
            _unpushedRaised.TryRemove(flight.Code, out _);
            state.CloseCardsThatWentThrough(subject, "pushed", UnpushedHeadKind, StopGate.UnpushedKind);
            return null;
        }
        var count = $"{unpushed.Count} commit{(unpushed.Count == 1 ? "" : "s")}";
        var words = $"{flight.Code}: the plane has {count} not pushed";
        var head = unpushed[0];
        // A flying leg's commits go up when it finishes: its refusal stands, but a card asking for a push would be noise.
        if (state.Legs(flight.Code).Any(l => l.State == LegState.Flying))
        {
            return words;
        }
        if (!_unpushedRaised.TryGetValue(flight.Code, out var raised) || raised != head)
        {
            _unpushedRaised[flight.Code] = head;
            state.RaiseCard(CardBin.ForYou, UnpushedHeadKind, subject, words,
                $"{string.Join("; ", unpushed.Take(5))}{(unpushed.Count > 5 ? "; ..." : "")}. The checks of its PR are not run again, and its leg is not sent round by the node, while the fix is not on origin/{flight.Branch}: they would run on a head that lacks it. Once it is up there the node goes on.",
                [new CardChoice { Label = "Push the branch", Verb = Verbs.OpenPr, Target = subject }],
                summary: $"{flight.Code}'s plane holds {count} that origin/{flight.Branch} lacks, so the node reruns nothing and sends no round until they are pushed.");
        }
        return words;
    }

    /// <summary>
    /// <c>rerun-checks &lt;head&gt; [method]</c>: the PR's failed runs run again, and the merge waits for them as a merge pressed
    /// while checks run does. What a merge that is not merged returns. Here beside the unpushed check it makes (#1570).
    /// </summary>
    private async Task<(string? Made, string? Way)> RerunChecksAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var (flight, head, method) = Mergeable(command);
        using var call = Calling(flight.Code, "re-running its checks");
        var (pr, runs, unpushed) = await OffLockAsync(flight, async () =>
        {
            var pr = await LookAtPrAsync(flight, head, cancellationToken);
            // A fix only in the plane is not in the head being rerun (#1570): nothing is rerun, and the card offers the push.
            if (await UnpushedHeadAsync(flight, cancellationToken) is { } words)
            {
                return (pr, 0, words);
            }
            return (pr, await github.RerunFailedChecksAsync(flight.RepoPath, pr.Number, cancellationToken), (string?)null);
        });
        if (unpushed is not null)
        {
            // With a leg flying, the open-PR verb is refused until it finishes and no card offers it: the leg's finish is what pushes.
            var pushWay = state.Legs(flight.Code).Any(l => l.State == LegState.Flying)
                ? "The flying leg's finish pushes the branch; then rerun"
                : "Push the branch (open the PR again), then rerun";
            throw new FlightException($"{unpushed}: the checks are not run again on a head without them. {pushWay}");
        }
        var (_, made, way) = await ArmAsync(flight, pr, method, null, $"merging when checks pass: {runs} failed {(runs == 1 ? "run" : "runs")} running again", false, cancellationToken);
        return (made, way);
    }
}
