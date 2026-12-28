using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The caller's chain (<see cref="CallerChain"/>) as the operating system tells it: a node on its real socket, and real programs at the other end, which send a command that says nothing of an assistant. The test's process is the
/// node's, so what it starts with nothing else above it has nobody there.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class CallerChainRealTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CardRow Ask(NodeHarness node) => node.State.RaiseCard(CardBin.ForYou, CardKinds.AssistantAsk, Verbs.NodeTarget, "du1-helper asks to merge #7", null,
        [new CardChoice { Label = Autopilot.AllowLabel, Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = ["allowed"] }], askedBy: "du1-helper");

    /// <summary>The line for a shell that sends the Allow of <paramref name="ask"/> to the node's socket.</summary>
    private static async Task<string> AllowLineAsync(NodeHarness node, CardRow ask)
    {
        var body = Path.Combine(node.Folder, "answer.json").Replace('\\', '/');
        await File.WriteAllTextAsync(body, JsonSerializer.Serialize(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(ask.Id), Args = ["1"], Who = "gui" }, PilotJsonContext.Default.CommandRequest), Ct);
        return $"curl -s --unix-socket \"{node.SocketPath.Replace('\\', '/')}\" -H Content-Type:application/json --data-binary \"@{body}\" http://localhost{NodeWire.CommandsRoute}";
    }

    [Fact]
    [Trait("Category", "Slow")] // it starts real shells and curl
    public async Task WhatStandsAboveARealProgramIsSeen()
    {
        ListedSession? session = null;
        await using var node = await NodeHarness.StartAsync(Ct, services: services => services.AddSingleton(new CallerChain(OsProcessTable.Instance) { Sessions = () => session is { } listed ? [listed] : [] }));
        var line = await AllowLineAsync(node, Ask(node));

        // Runs a shell with these arguments, or these words typed at it, as the session du1-helper when it is one: why the node refused what came from it, or null.
        async Task<string?> RefusalAsync(bool ofSession, string shell, string[] args, string? typed = null)
        {
            var start = new ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, WorkingDirectory = node.Folder };
            if (OperatingSystem.IsWindows() && Path.GetFileName(shell) is "cmd.exe" or "claude.exe")
            {
                // Its own rules for quotes: with /s it takes away the outermost ones and leaves the rest alone.
                start.Arguments = string.Join(' ', args);
            }
            else
            {
                args.ToList().ForEach(start.ArgumentList.Add);
            }
            session = null;
            // Its input waits for its id to be known, as the command must not be sent before.
            using var process = Process.Start(start).ShouldNotBeNull();
            session = ofSession ? new ListedSession(process.Id, "du1-helper", DateTimeOffset.UtcNow) : null;
            var said = process.StandardOutput.ReadToEndAsync(Ct);
            await process.StandardInput.WriteLineAsync(typed ?? "go");
            process.StandardInput.Close();
            await ExitWait.ForAsync(process, line, Ct);
            var output = await said;
            output.ShouldContain("{\"response\"", customMessage: "the node did not answer");
            var json = output[output.IndexOf("{\"response\"", StringComparison.Ordinal)..(output.LastIndexOf('}') + 1)];
            return JsonSerializer.Deserialize(json, PilotJsonContext.Default.ResponseEnvelopeCommandResult).ShouldNotBeNull().Response.ShouldNotBeNull().Error;
        }

        // On Linux in a session of its own, as these would else have the terminal that somebody runs the tests from.
        var (sh, args) = OperatingSystem.IsWindows() ? ("cmd.exe", new[] { "/s", "/c", $"\"set /p go= & {line}\"" }) : ("/usr/bin/setsid", ["/bin/sh", "-c", $"read go; {line}; true"]);
        // A session's process is Claude Code, so a copy of the shell that goes by that name stands in for it.
        var claude = Path.Combine(node.Folder, OperatingSystem.IsWindows() ? "claude.exe" : "claude");
        File.Copy(OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh", claude);
        var (asSession, its) = OperatingSystem.IsWindows() ? (claude, args) : (sh, [claude, .. args[1..]]);
        (await RefusalAsync(ofSession: true, asSession, its)).ShouldNotBeNull().ShouldContain("it comes from the session du1-helper");
        // A shell that has a session's id is not that session.
        (await RefusalAsync(ofSession: true, sh, args)).ShouldNotBeNull().ShouldContain("neither a window of pilot's nor a shell that somebody types in");
        (await RefusalAsync(ofSession: false, sh, args)).ShouldNotBeNull().ShouldContain("neither a window of pilot's nor a shell that somebody types in");
        if (OperatingSystem.IsWindows() && GitBash.Resolve() is { } bash)
        {
            // env's own parent has ended by the time it runs the line, and the console leads on to the shell that waits.
            var script = Path.Combine(node.Folder, "env.sh").Replace('\\', '/');
            await File.WriteAllTextAsync(script, $"env GO=1 {line}\n", Ct);
            (await RefusalAsync(ofSession: true, claude, ["/s", "/c", $"\"set /p go= & \"{bash}\" \"{script}\"\""])).ShouldNotBeNull().ShouldContain("it comes from the session du1-helper");
        }
        if (OperatingSystem.IsWindows())
        {
            // A shell that was given nothing to run gets its lines from this test, through a pipe.
            (await RefusalAsync(ofSession: false, "cmd.exe", ["/d"], typed: line)).ShouldNotBeNull().ShouldContain("no terminal is seen above cmd");
            node.State.Snapshot().Notes.ShouldBeEmpty();
            return;
        }
        node.State.Snapshot().Notes.ShouldBeEmpty();

        // Linux knows terminals: script opens one.
        (await RefusalAsync(ofSession: false, "/usr/bin/script", ["-qec", line, "/dev/null"])).ShouldBeNull();
        node.State.Snapshot().Notes.ShouldHaveSingleItem();
    }

    [Fact]
    [Trait("Category", "Slow")] // it runs a real job
    public async Task WhatAJobSendsIsTheJobs()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var ask = Ask(node);

        var run = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = [node.Folder, "60", await AllowLineAsync(node, ask)], Who = "gui" }, Ct)).Response.ShouldNotBeNull();
        run.Error.ShouldBeNull();
        var id = run.Made.ShouldNotBeNull();
        JobRow Job() => node.State.Jobs().Single(j => j.Id == id);
        await Eventually.Holds(() => Job().EndedAt is not null, () => $"job {id} is {Job().State}", Ct);

        string.Join('\n', (await node.Client.GetJobLogAsync(id, Ct)).Response.ShouldNotBeNull().Lines).ShouldContain($"it comes from job {id}");
        node.State.FindCard(ask.Id).ShouldNotBeNull().State.ShouldBe(CardState.Open);
        node.State.Snapshot().Notes.ShouldBeEmpty();
    }
}
