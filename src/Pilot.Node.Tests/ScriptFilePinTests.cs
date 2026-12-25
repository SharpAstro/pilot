using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A job runs exactly the text that was reviewed (#2128): the reviewed files go to the job's start, its scripts check them, and a queued job is
/// taken over only when it read the same ones. On a <see cref="FakeJobLauncher"/> and temp files: no process starts (the real shell is
/// <see cref="JobShellTests"/>).
/// </summary>
public sealed class ScriptFilePinTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Assistant = "pilot-33";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2pin-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeJobLauncher _launcher = new(TimeProvider.System);
    private NodeHarness? _node;

    private NodeHarness Node => _node ?? throw new InvalidOperationException("the node is started by InitializeAsync");

    private JobRunner Jobs => Node.App.Services.GetRequiredService<JobRunner>();

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _node = await NodeHarness.StartAsync(Ct);
        Jobs.Launcher = _launcher;
        await Jobs.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_node is { } node)
        {
            await node.DisposeAsync();
        }
        TestDirs.DeleteTree(_root);
    }

    private ScriptReviewFile Script(string name, string text = "Write-Output 1\n")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return new ScriptReviewFile { Path = path, Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) };
    }

    private Task<CommandResult> Send(string verb, string target, string who, bool agent, params string[] args) =>
        Node.App.Services.GetRequiredService<NodeCommands>().RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = who, Agent = agent }, Ct);

    private async Task<JobRow> Until(string id, Func<JobRow, bool> condition)
    {
        var (changes, feed) = StateChanges.Watch(Node.State);
        using var subscription = feed;
        JobRow? job = null;
        await changes.UntilAsync(() => condition(job = Node.State.Jobs().Single(j => j.Id == id)), TimeSpan.FromSeconds(20), Ct, $"job {id} never came to the state awaited");
        return job.ShouldNotBeNull();
    }

    private static void Carries(JobLaunch launch, params ScriptReviewFile[] files) => launch.Files.ShouldNotBeNull().ShouldBe(files, ignoreOrder: true);

    [Fact]
    public async Task ARunsLaunchCarriesTheReviewedFile()
    {
        var file = Script("job.ps1");

        var result = await Send(Verbs.Run, Verbs.NodeTarget, "helper", true, _root, "0", "pwsh -File job.ps1");

        result.Ok.ShouldBeTrue(result.Error);
        await Until(result.Made.ShouldNotBeNull(), j => j.State == JobState.Running);
        Carries(_launcher.Starts.ShouldHaveSingleItem(), file);
    }

    [Fact]
    public async Task AKeptRunsLaunchCarriesTheLinesFileAndTheRestartIfsFile()
    {
        var line = Script("night.ps1");
        var condition = Script("more.ps1", "exit 0\n");

        var result = await Send(Verbs.Run, Verbs.NodeTarget, "helper", true,
            Verbs.KeepArg, Verbs.RestartIfArg, "pwsh -File more.ps1", Verbs.RestartsArg, "1", _root, "0", "pwsh -File night.ps1");

        result.Ok.ShouldBeTrue(result.Error);
        await Until(result.Made.ShouldNotBeNull(), j => j.State == JobState.Running);
        Carries(_launcher.Starts.ShouldHaveSingleItem(), line, condition);
    }

    [Fact]
    public async Task AChecksLaunchCarriesTheReviewedFileAndItsRowKeepsTheReview()
    {
        var file = Script("check.ps1");
        _launcher.On(c => c.Contains("check.ps1", StringComparison.Ordinal), FakeScript.Prints(0, "all green"));
        var runner = new ReviewedCheckRunner(new JobCheckRunner(Jobs), Node.App.Services.GetRequiredService<ScriptGate>());

        var run = await runner.RunAsync("pwsh -File check.ps1", _root, Ct, "PIL1", "leg");

        run.Passed.ShouldBeTrue(run.Tail);
        Carries(_launcher.Starts.ShouldHaveSingleItem(), file);
        Node.State.Jobs().ShouldHaveSingleItem().Review.ShouldNotBeNull().Files.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(file);
    }

    [Fact]
    public async Task AnOverruledRunsLaunchCarriesTheReviewedFile()
    {
        var file = Script("wipe.ps1", "Remove-Item -Recurse bin\n");
        Node.Reviewer.Decide = r => FakeScriptReviewer.Refuse(r, 1, "no evidence");
        Node.State.PutSession(Session("aa000000", Assistant, SessionKind.Interactive, SessionRole.Pilot, DateTimeOffset.UnixEpoch));
        (await Send(Verbs.Run, Verbs.NodeTarget, Assistant, true, _root, "0", "pwsh -File wipe.ps1")).Ok.ShouldBeFalse();
        var card = Node.State.Cards(openOnly: true).ShouldHaveSingleItem();

        var pressed = await Send(Verbs.RunAnyway, Verbs.CardTarget(card.Id), "gui", false);

        pressed.Ok.ShouldBeTrue(pressed.Error);
        await Until(pressed.Made.ShouldNotBeNull(), j => j.State == JobState.Running);
        Carries(_launcher.Starts.ShouldHaveSingleItem(), file);
    }

    private SessionRow Session(string id, string name, SessionKind kind, SessionRole role, DateTimeOffset started) => new()
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = kind, Role = role, Cwd = _root,
        ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = started,
    };

    [Fact]
    public async Task AReplacementAdoptsTheQueuedJobOnlyWhenItsReviewReadTheSameFiles()
    {
        var file = Script("job.ps1");
        var old = new ScriptReviewRow { Verdict = "run", Files = [file] };
        Node.State.PutSession(Session("a1", "se1-tia1-parser", SessionKind.Background, SessionRole.Worker, DateTimeOffset.UtcNow.AddMinutes(-5)));
        CommandResult Queue(string target, ScriptReviewRow? review, params string[] args) =>
            Jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = target, Args = args, Who = "test" }, review);
        // The benchmark has the node to itself, so the runs behind it stay queued.
        var holder = Queue(Verbs.NodeTarget, null, Verbs.AloneArg, Verbs.LocalArg, _root, "0", "sleep 60; echo slept").Made.ShouldNotBeNull();
        await Until(holder, j => j.State == JobState.Running);
        var queued = Queue(Verbs.SessionTarget("a1"), old, _root, "0", "pwsh -File job.ps1").Made.ShouldNotBeNull();
        Node.State.PutSession(Session("b2", "se1-tia1-parser", SessionKind.Background, SessionRole.Worker, DateTimeOffset.UtcNow));

        var same = Queue(Verbs.SessionTarget("b2"), old, _root, "0", "pwsh -File job.ps1");
        var changed = Queue(Verbs.SessionTarget("b2"), new ScriptReviewRow { Verdict = "run", Files = [file with { Sha256 = "AB" }] }, _root, "0", "pwsh -File job.ps1");

        same.Made.ShouldBe(queued);
        changed.Made.ShouldNotBe(queued);
        changed.Ok.ShouldBeTrue(changed.Error);
    }

    [Fact]
    public async Task AJobThatRanNothingForAChangedFileHasTheLineAsItsError()
    {
        var file = Script("job.ps1");
        const string Said = "pilot: C:\\x\\job.ps1 is not the text the script review read, so nothing ran. Run it again to have it reviewed as it is now.";
        _launcher.On(c => c.Contains("job.ps1", StringComparison.Ordinal), FakeScript.Prints(ScriptPin.ChangedExitCode, Said));

        var made = Jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = [_root, "0", "pwsh -File job.ps1"], Who = "test" },
            new ScriptReviewRow { Verdict = "run", Files = [file] }).Made.ShouldNotBeNull();

        var job = await Until(made, j => j.EndedAt is not null);
        (job.State, job.ExitCode, job.Error).ShouldBe((JobState.Failed, ScriptPin.ChangedExitCode, Said));
    }

    [Fact]
    public async Task AnInProcessCheckOfAChangedFileStartsNothingAndSaysSo()
    {
        var file = Script("check.ps1");
        File.WriteAllText(Path.Combine(_root, "check.ps1"), "Write-Output 2\n");

        var run = await new ShellCheckRunner().RunAsync("pwsh -File check.ps1", _root, Ct, review: new ScriptReviewRow { Files = [file] });

        run.ExitCode.ShouldBe(ScriptPin.ChangedExitCode);
        run.Tail.ShouldBe($"pilot: {file.Path} is not the text the script review read, so nothing ran. Run it again to have it reviewed as it is now.");
    }

    [Fact]
    public void TheWindowsScriptsCheckTheFileBeforeTheLineAndBeforeTheCondition()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var file = Script("it's Sam’s.ps1");
        var log = Path.Combine(_root, "j1.log");
        var loop = new KeptLoop("echo again", 1, log + ".stop", null, TimeSpan.FromSeconds(1));

        using var shell = DetachedShell.For("j1", "echo hi", _root, log, log + ".exit", loop: loop, reviewed: [file]);

        foreach (var (script, line) in new[] { (".ps1", "echo hi"), (".cond.ps1", "echo again") })
        {
            var text = File.ReadAllText(Path.ChangeExtension(log, script));
            var check = text.IndexOf("ComputeHash", StringComparison.Ordinal);
            check.ShouldBeGreaterThan(0, text);
            check.ShouldBeLessThan(text.IndexOf(line, StringComparison.Ordinal), text);
            text.ShouldContain("[System.IO.FileShare]::Read");
            text.ShouldContain("it''s Sam’’s.ps1");
            text.ShouldContain(file.Sha256.ShouldNotBeNull());
            text.ShouldContain($"exit {ScriptPin.ChangedExitCode}");
        }
        File.ReadAllText(Path.ChangeExtension(log, ".run.ps1")).ShouldContain($"if ($LASTEXITCODE -eq {ScriptPin.ChangedExitCode}) {{ $code = $LASTEXITCODE }}");
    }

    [Fact]
    public void TheUnixScriptChecksTheFileBeforeTheLineAndBeforeTheCondition()
    {
        var file = Script("job.sh");
        var loop = new KeptLoop("echo again", 1, "/tmp/stop", null, TimeSpan.FromSeconds(1));

        var wrapper = DetachedShell.UnixStart("echo hi", _root, "j1.log", "j1.exit", loop: loop, reviewed: [file]).ArgumentList[1];

        var check = $"case $pilot_hash in {file.Sha256.ShouldNotBeNull().ToLowerInvariant()}\\ *)";
        var first = wrapper.IndexOf(check, StringComparison.Ordinal);
        var second = wrapper.IndexOf(check, first + 1, StringComparison.Ordinal);
        first.ShouldBeGreaterThan(0, wrapper);
        first.ShouldBeLessThan(wrapper.IndexOf("echo hi", StringComparison.Ordinal), wrapper);
        second.ShouldBeGreaterThan(first, wrapper);
        second.ShouldBeLessThan(wrapper.IndexOf("echo again", StringComparison.Ordinal), wrapper);
        wrapper.ShouldContain("sha256sum <");
        wrapper.ShouldContain("shasum -a 256 <");
        wrapper.ShouldContain($"code={ScriptPin.ChangedExitCode}; break;");
    }

    [Fact]
    public void AJobWithNoReviewedFileHasTheScriptsItHadBefore()
    {
        var loop = new KeptLoop("echo again", 1, "stop.marker", null, TimeSpan.FromSeconds(1));
        var shell = DetachedShell.UnixShell();

        var wrapper = DetachedShell.UnixStart("echo hi", _root, "j1.log", "j1.exit", reviewed: []).ArgumentList[1];
        var kept = DetachedShell.UnixStart("echo hi", _root, "j1.log", "j1.exit", loop: loop, reviewed: null).ArgumentList[1];

        wrapper.ShouldBe($"( printf '%s\\n' 'shell: {shell}'\necho hi\n) </dev/null\ncode=$?\necho \"$code\" > 'j1.exit.tmp' && mv -f 'j1.exit.tmp' 'j1.exit'\nexit $code\n");
        kept.ShouldContain("( echo again\n) </dev/null || break\n");
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var log = Path.Combine(_root, "j2.log");
        using var windows = DetachedShell.For("j2", "echo hi", _root, log, log + ".exit", loop: loop, reviewed: []);
        const string Utf8 = "try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch { }\n";
        File.ReadAllText(Path.ChangeExtension(log, ".ps1")).ShouldBe(Utf8 + "Write-Output 'shell: pwsh'\n" + ShellScript.Body("echo hi"));
        File.ReadAllText(Path.ChangeExtension(log, ".cond.ps1")).ShouldBe(Utf8 + ShellScript.Body("echo again"));
        File.ReadAllText(Path.ChangeExtension(log, ".run.ps1")).ShouldNotContain($"-eq {ScriptPin.ChangedExitCode}");
    }
}
