using System.Globalization;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>How one call of a review ended.</summary>
internal enum ScriptTryEnd
{
    /// <summary>It gave a verdict the node reads.</summary>
    Answered,

    /// <summary>It failed for a reason other than time: no claude, an exit code, an unreadable answer.</summary>
    Failed,

    /// <summary>It ran to the end of the budget.</summary>
    GaveUp,

    /// <summary>The node stopped it, because the other call had answered.</summary>
    Stopped,
}

/// <summary>One call of a review (pilot #2092).</summary>
/// <param name="Took">From its start to its end.</param>
/// <param name="Said">The verdict it gave; null unless it <see cref="ScriptTryEnd.Answered"/>.</param>
/// <param name="Answer">What claude answered, readable or not; null when it gave no result object.</param>
/// <param name="Why">Why it gave no verdict, for the card; it may quote claude's own words.</param>
/// <param name="Cause">The same in the node's words only, for node.log: claude's words can quote the script, which may hold a secret.</param>
/// <param name="NotMade">Whether the call itself threw, so the reason says the review could not be made.</param>
/// <param name="Unreadable">Whether an answer was had and could not be read, which gets one more call at once (pilot #2101).</param>
internal sealed record ScriptTry(ScriptTryEnd End, TimeSpan Took, ScriptModelAnswer? Said = null, SummaryAnswer? Answer = null, string? Why = null, string? Cause = null, bool NotMade = false, bool Unreadable = false)
{
    private static readonly string[] Ordinals = ["1st", "2nd"];

    /// <summary>The tries as node.log says them: <c>1st stopped at 41.0 s, 2nd answered in 6.0 s</c>.</summary>
    public static string Log(IReadOnlyList<ScriptTry> tries) =>
        tries.Count == 0 ? "none" : string.Join(", ", tries.Select((t, i) => string.Create(CultureInfo.InvariantCulture, $"{Ordinals[i]} {t.LogWords()} {t.Took.TotalSeconds:0.0} s")));

    private string LogWords() => End switch
    {
        ScriptTryEnd.Answered => "answered in",
        ScriptTryEnd.Failed => "failed after",
        ScriptTryEnd.GaveUp => "gave up after",
        _ => "stopped at",
    };

    /// <summary>
    /// Why none of <paramref name="tries"/> gave a verdict, in one line: a single call's own words, or each call with how long it ran.
    /// <paramref name="forLog"/> gives each call's <see cref="Cause"/> instead of its <see cref="Why"/>.
    /// </summary>
    public static string WhyUnreviewed(IReadOnlyList<ScriptTry> tries, bool forLog = false)
    {
        string Words(ScriptTry t) => (forLog ? t.Cause : t.Why) ?? "no answer";
        if (tries is [var only])
        {
            return OneLine(only.NotMade ? $"the review could not be made: {Words(only)}" : Words(only));
        }
        var each = tries.Select((t, i) =>
        {
            var name = i == 0 ? "the first" : "the second";
            var seconds = t.Took.TotalSeconds.ToString("0", CultureInfo.InvariantCulture);
            // "the second after 44 s" needs no second "gave up" when the first said it.
            return t.End == ScriptTryEnd.GaveUp
                ? i > 0 && tries[i - 1].End == ScriptTryEnd.GaveUp ? $"{name} after {seconds} s" : $"{name} gave up after {seconds} s"
                : $"{name} failed after {seconds} s: {Words(t)}";
        });
        return OneLine($"the review could not be made: neither of two tries gave a verdict ({string.Join(", ", each)})");
    }

    /// <summary><paramref name="text"/> with its line breaks as spaces.</summary>
    public static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}

/// <summary>
/// The review's one claude call, made again beside itself when it runs long (pilot #2092), and once more at once when its answer cannot be read
/// (#2101). How long the model thinks varies several-fold between runs of the same prompt, so a second call is likely to answer where the first
/// ran long, and the node answers a command within 90 s, which holds no two calls one after the other when the first runs long. The first readable
/// answer wins and the other call is cancelled and awaited.
/// </summary>
/// <param name="answered">Told every result object a call gave, the losing and the unreadable ones too, so its tokens are booked.</param>
internal sealed class ScriptReviewTries(IScriptModel model, TimeProvider time, Action<SummaryAnswer> answered, bool takeDestructive = true)
{
    /// <summary>
    /// The calls made for <paramref name="prompt"/>, first then second; the one that <see cref="ScriptTryEnd.Answered"/> is the winner. Throws
    /// <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> fires, both calls ended first.
    /// </summary>
    /// <param name="deadline">When the review's <see cref="ClaudeScriptReviewer.Budget"/> ends; a call's timeout is what is left of it as it starts.</param>
    public async Task<IReadOnlyList<ScriptTry>> RunAsync(string prompt, string folder, int lineCount, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var stopWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var calls = new List<Task<ScriptTry>>(2);
        var others = new List<CancellationTokenSource>(2);
        try
        {
            Start();
            if (!calls[0].IsCompleted)
            {
                var wait = Task.Delay(ClaudeScriptReviewer.SecondTryAfter, time, stopWait.Token);
                await Task.WhenAny(calls[0], wait);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // The only other start: a call still running after the wait, or one whose answer could not be read. So there are never three.
            if ((!calls[0].IsCompleted || (await calls[0]).Unreadable) && deadline > time.GetUtcNow())
            {
                Start();
            }

            var running = calls.ToList();
            while (running.Count > 0)
            {
                var done = running.FirstOrDefault(c => c.IsCompleted) ?? await Task.WhenAny(running);
                running.Remove(done);
                if ((await done).End == ScriptTryEnd.Answered)
                {
                    break;
                }
            }

            for (var i = 0; i < calls.Count; i++)
            {
                if (!calls[i].IsCompleted)
                {
                    await others[i].CancelAsync();
                }
            }
            var tries = await Task.WhenAll(calls);
            cancellationToken.ThrowIfCancellationRequested();
            return tries;
        }
        finally
        {
            // A caller that went, or a call that threw: neither call outlives the review, and no exception goes unobserved.
            await stopWait.CancelAsync();
            await stop.CancelAsync();
            foreach (var call in calls)
            {
                await ((Task)call).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            foreach (var other in others)
            {
                other.Dispose();
            }
        }

        void Start()
        {
            var own = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            others.Add(own);
            calls.Add(TryAsync(prompt, folder, lineCount, deadline - time.GetUtcNow(), own.Token, cancellationToken));
        }
    }

    private async Task<ScriptTry> TryAsync(string prompt, string folder, int lineCount, TimeSpan timeout, CancellationToken own, CancellationToken caller)
    {
        var started = time.GetUtcNow();
        // Only a clock that jumped while the script was parsed can leave none, and a negative timeout would throw.
        if (timeout <= TimeSpan.Zero)
        {
            const string none = "the review's time was up before claude was called";
            return new ScriptTry(ScriptTryEnd.GaveUp, TimeSpan.Zero, Why: none, Cause: none, NotMade: true);
        }
        ClaudeRun run;
        try
        {
            run = await model.RunAsync(ClaudeScriptReviewer.Arguments, prompt, folder, timeout, own);
        }
        catch (Exception) when (own.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            return new ScriptTry(ScriptTryEnd.Stopped, Took());
        }
        catch (TimeoutException ex)
        {
            return new ScriptTry(ScriptTryEnd.GaveUp, Took(), Why: ex.Message, Cause: "timed out", NotMade: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException or IOException)
        {
            var cause = ex is FileNotFoundException ? "claude is not on PATH" : "claude could not be run";
            return new ScriptTry(ScriptTryEnd.Failed, Took(), Why: ex.Message, Cause: cause, NotMade: true);
        }

        SummaryAnswer answer;
        try
        {
            answer = SummaryAnswer.Parse(run.Output);
        }
        catch (InvalidOperationException ex)
        {
            // SummaryAnswer.Parse quotes claude only after a colon.
            return run.ExitCode != 0 && run.Error.Trim() is { Length: > 0 } error
                ? new ScriptTry(ScriptTryEnd.Failed, Took(), Why: $"claude exited {run.ExitCode}: {error}", Cause: $"claude exited {run.ExitCode}")
                : new ScriptTry(ScriptTryEnd.Failed, Took(), Why: ex.Message, Cause: ex.Message.Split(':')[0]);
        }
        answered(answer);
        if (run.ExitCode != 0)
        {
            return new ScriptTry(ScriptTryEnd.Failed, Took(), Answer: answer, Why: $"claude exited {run.ExitCode}: {run.Error.Trim()}", Cause: $"claude exited {run.ExitCode}");
        }
        if (ClaudeScriptReviewer.Read(answer.Text, lineCount, out var fault, takeDestructive) is { } said)
        {
            return new ScriptTry(ScriptTryEnd.Answered, Took(), said, answer);
        }
        var kind = fault?.Kind ?? ScriptReadFault.NoVerdict;
        var parser = fault?.Parser is { } message ? $" ({message})" : "";
        return new ScriptTry(ScriptTryEnd.Failed, Took(), Answer: answer,
            Why: $"the review's answer could not be read: {kind}{parser}; claude's answer began: {SummaryAnswer.Clip(answer.Text)}", Cause: kind, Unreadable: true);

        TimeSpan Took() => time.GetUtcNow() - started;
    }
}
