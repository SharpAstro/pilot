using System.CommandLine;
using Pilot.Contracts;

namespace Pilot.Commands;

public static partial class PilotCommand
{
    private sealed partial class BuildContext
    {
        /// <summary>
        /// <c>test</c> and <c>build</c> (pilot #265): the node composes the repo's own CI test and build command from its workflow, so a worker types
        /// one plain command and writes no dotnet line, no filter quoting and no cd. Always a job, never inline: the test guard refuses
        /// <c>dotnet test</c> in a session's own shell, and the queue is where builds run.
        /// </summary>
        internal (Command, Command, Command) PlaneCommands()
        {
            var testFailFast = new Option<bool>("--fail-fast") { Description = "End the job at its first failed test, so a run whose first failure is all you need frees the queue" };
            var testWholeSuite = new Option<string?>("--whole-suite") { Description = "Why every test of CI's test projects runs with no name (refused otherwise: the whole suite is CI's, on the PR)" };
            var testNames = new Argument<string[]>("name") { Description = "A test class or method name (matched as FullyQualifiedName~name), or a VSTest filter expression taken as written (one holding =, ~, !=, | or &); several are joined with |", Arity = ArgumentArity.ZeroOrMore };
            var test = Action(new Command("test",
                    "Run the tests of the repo's CI by name, from a folder in a flight's plane: one job per CI test project that holds a match, run as CI runs it (its folder, configuration and test filter), "
                    + "never inline, because a dotnet test is refused in your own shell. Then end your turn: the node wakes you with how each ended. Outside a plane the way is: pilot run -- <command>")
                {
                    Arguments = { testNames },
                    Options = { testFailFast, testWholeSuite },
                },
                (p, client, ct) => PlaneAsync(client, Verbs.PlaneTest,
                    [.. p.GetValue(testFailFast) ? new[] { Verbs.FailFastArg } : [], .. p.GetValue(testWholeSuite) is { Length: > 0 } why ? new[] { Verbs.WholeSuiteArg, why } : [], .. p.GetValue(testNames) ?? []], ct));

            var buildProject = new Argument<string?>("project") { Description = "One project to build, a path relative to CI's build folder or the plane; CI's own build target when left out", Arity = ArgumentArity.ZeroOrOne };
            var build = Action(new Command("build",
                    "Build the repo as its CI does, from a folder in a flight's plane: CI's build target at CI's configuration in CI's folder, or one project of the plane. "
                    + "Always a job, never inline, so it waits its turn in the queue; then end your turn: the node wakes you with how it ended. Outside a plane the way is: pilot run -- <command>")
                { Arguments = { buildProject } },
                (p, client, ct) => PlaneAsync(client, Verbs.PlaneBuild, p.GetValue(buildProject) is { Length: > 0 } project ? [project] : [], ct));

            var gitWords = new Argument<string[]>("words") { Description = "The step's own words: diff [--stat] [<path>...], log [<n>], commit \"<message>\" [<path>...]", Arity = ArgumentArity.ZeroOrMore };
            var gitStep = new Argument<string>("step") { Description = "status, diff, log, commit, fetch, merge or sync" };
            var gitCommand = Action(new Command("git",
                    "Run git in this flight's plane, on the flight's branch only, from any folder of the plane: status, diff [--stat] [<path>...], log [<n>], commit \"<message>\" [<path>...], "
                    + "fetch, merge (fetch, then merge origin/<base>; a conflict is left in place for you to resolve and commit), sync (fast-forward to origin/<branch>; refused when it would lose work). "
                    + "push and rebase are refused: the node pushes when a leg finishes, and a branch takes its base by a merge")
                { Arguments = { gitStep, gitWords }, TreatUnmatchedTokensAsErrors = false },
                (p, client, ct) => PlaneAsync(client, Verbs.PlaneGit, [p.GetValue(gitStep) ?? "", .. p.GetValue(gitWords) ?? [], .. p.UnmatchedTokens], ct));
            return (test, build, gitCommand);
        }

        private async Task<int> PlaneAsync(NodeClient client, string verb, string[] words, CancellationToken ct)
        {
            // The owner to wake, as pilot run resolves it: the Claude session running this, by its row on the node; from a terminal, none.
            var owner = sessionId is { Length: > 0 } mine
                ? (await SnapshotAsync(client, ct)).Sessions.FirstOrDefault(s => string.Equals(s.SessionId, mine, StringComparison.OrdinalIgnoreCase))
                : null;
            var sent = await SendCommandAsync(client, new CommandRequest
            {
                Verb = verb,
                Target = owner is null ? Verbs.NodeTarget : Verbs.SessionTarget(owner.Id),
                Args = [cwd, .. words],
                Who = owner?.Name ?? who,
                Agent = byAgent,
                RequestId = requestId,
            }, deadline, ct);
            var name = verb == Verbs.PlaneTest ? "test" : verb == Verbs.PlaneGit ? "git" : "build";
            if (verb == Verbs.PlaneGit && sent is { Success: true, Response: { Ok: true } done })
            {
                await output.WriteAsync(done.Output ?? "");
                return 0;
            }
            if (sent is not { Success: true, Response: { Ok: true, Made: { } first } response })
            {
                await output.WriteLineAsync($"refused: {name}: {sent.Response?.Error ?? sent.Error}");
                return 1;
            }
            var ids = response.Way is { } way && way.StartsWith(Verbs.PlaneJobsWay, StringComparison.Ordinal)
                ? way[Verbs.PlaneJobsWay.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                : [first];
            foreach (var id in ids)
            {
                await output.WriteLineAsync(owner is null
                    ? $"job {id} queued; pilot job {id} shows how it stands"
                    : $"job {id} queued. End your turn now: the node tells you how it ended, with its last lines. Do not wait for it or poll it.");
            }
            return 0;
        }
    }
}
