using System.Diagnostics;
using System.Text;

namespace Pilot.Node.Flights;

/// <summary>GhCli's one way to run gh for text, with GitHub's budget asked first and told after (#1403).</summary>
public sealed partial class GhCli
{
    private static async Task<(int Exit, string Output, string Error)> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken, TimeSpan? timeout = null, [System.Runtime.CompilerServices.CallerMemberName] string? caller = null)
    {
        var start = new ProcessStartInfo("gh")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        AskForRepoOfOrigin(start);
        // While GitHub refuses, a call that spends points is answered as refused here, with no gh started (#1403). A background call
        // that spends points holds a slot for the whole run, so GitHub's secondary limit never sees a burst (#1503); the gate asks the
        // budget again once the slot is had, so a call that waited behind the cap never starts through a hold set meanwhile.
        using var slot = await NodeTraffic.Shared.GhGate.EnterAsync(args, NodeTraffic.Shared.GhBudget, cancellationToken);
        if (slot.Held is { } held)
        {
            NodeTraffic.Shared.GhCalls.RecordRefused(args, $"GhCli.{caller}");
            return (1, "", held);
        }
        var (process, counted) = await NodeTraffic.Shared.StartAsync("gh", start, cancellationToken: cancellationToken, caller: $"GhCli.{caller}");
        using var _ = process;
        using var __ = counted;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(timeout ?? Timeout);
        var output = process.StandardOutput.ReadToEndAsync(budget.Token);
        var error = process.StandardError.ReadToEndAsync(budget.Token);
        if (!await ProcessContainment.WaitForExitAsync(process, timeout ?? Timeout, TimeProvider.System, cancellationToken))
        {
            // gh hung with no answer: the node's own "gh timed out" is the outage's word too.
            NodeTraffic.Shared.GitHubReach.Saw(-1, "gh timed out");
            throw new OperationCanceledException(budget.Token);
        }
        var said = await error;
        NodeTraffic.Shared.GitHubReach.Saw(process.ExitCode, said);
        if (NodeTraffic.Shared.GhBudget.Saw(args, process.ExitCode, said))
        {
            // When the points come back, from GitHub: the refusal then holds until then, not a guess.
            await ReadBudgetAsync(cancellationToken);
        }
        return (process.ExitCode, await output, said);
    }

    /// <summary>
    /// Sets <c>GH_REPO</c> for a gh start to the repo that origin of its working folder (a clone or a worktree) names. In a clone with an
    /// upstream remote, gh with no terminal otherwise answers for upstream, <c>{owner}/{repo}</c> endpoints included. A call that passes
    /// <c>-R</c> or <c>--repo</c> is unaffected, since the flag wins; with no GitHub origin the environment is left as inherited.
    /// </summary>
    internal static void AskForRepoOfOrigin(ProcessStartInfo start)
    {
        if (GitLayout.Of(start.WorkingDirectory)?.CommonDir is { } common && RepoCatalog.GitHubOf(common) is { } origin)
        {
            start.Environment["GH_REPO"] = origin;
        }
    }

    /// <summary>
    /// Asks GitHub what is left of the GraphQL budget and when it resets, from the bucket it enforces: a GraphQL probe (<see cref="GhBudget.ProbeArgs"/>)
    /// whose response headers (or <c>rateLimit</c> field) are written to <see cref="NodeTraffic.GhBudget"/>; never <c>gh api rate_limit</c>, whose
    /// graphql figure is another bucket (#1305). It costs 1 point when answered, none when refused, and is never held by the budget. A refused probe
    /// with headers writes Observe(0, limit, reset); one with none on stdout leaves the hold as the refusal set it. False when gh could not say (#1403).
    /// </summary>
    internal static Task<bool> ReadBudgetAsync(CancellationToken cancellationToken) =>
        ReadBudgetAsync((args, cwd, token) => RunAsync(args, cwd, token), NodeTraffic.Shared.GhBudget, cancellationToken);

    /// <summary>The probe read through <paramref name="run"/> and written to <paramref name="budget"/>; tests give a scripted runner and a budget of their own.</summary>
    internal static async Task<bool> ReadBudgetAsync(
        Func<IReadOnlyList<string>, string, CancellationToken, Task<(int Exit, string Output, string Error)>> run, GhBudget budget, CancellationToken cancellationToken)
    {
        try
        {
            // Stdout is read whatever the exit code: a refusal carries the headers too.
            var (_, output, _) = await run(GhBudget.ProbeArgs, AppContext.BaseDirectory, cancellationToken);
            if (GhBudget.ParseProbe(output) is { } reading)
            {
                budget.Observe(reading.Remaining, reading.Limit, reading.ResetAt);
                return true;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // RunAsync's own time budget ran out: gh hung, which says nothing of the budget.
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
        return false;
    }
}
