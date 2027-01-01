using System.Diagnostics;
using System.Text;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The merge-queue skill's mq.sh, run in bash over a fake gh: it does not queue a PR whose label says pilot still reviews or fixes it
/// (tianwen#2788 was queued by hand as its fixer started and merged without the fix), unless the person's --as-is says so.
/// </summary>
public sealed class MergeQueueScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2mq-" + Guid.NewGuid().ToString("N")[..8]);

    // gh as the script calls it, its answers in files: the PR's label (one a call, the last staying) and whether pilot/review reads pending are put in the JSON GitHub
    // would answer, and the script's own --jq filter runs over it with the real jq, so a label name mistyped in mq.sh fails here. The status line is a file too. An
    // enqueue is noted, and the PR reads merged after it.
    private const string FakeGh = """
        #!/usr/bin/env bash
        here=$(cd "$(dirname "$0")" && pwd)
        next() {
          head -n 1 "$here/$1"
          if [ "$(wc -l < "$here/$1")" -gt 1 ]; then tail -n +2 "$here/$1" > "$here/$1.rest"; mv "$here/$1.rest" "$here/$1"; fi
        }
        case "$*" in
          *"labels(first"*)
            if [ -f "$here/labels-fail" ]; then echo "gh: offline" >&2; exit 1; fi
            filter=""; prev=""
            for a in "$@"; do if [ "$prev" = "--jq" ]; then filter="$a"; fi; prev="$a"; done
            label=$(next busy)
            names='[{"name":"other"}]'
            if [ -n "$label" ]; then names="[{\"name\":\"other\"},{\"name\":\"$label\"}]"; fi
            state=null
            if [ -f "$here/pending" ]; then state='"PENDING"'; fi
            echo "{\"data\":{\"repository\":{\"pullRequest\":{\"labels\":{\"nodes\":$names},\"commits\":{\"nodes\":[{\"commit\":{\"status\":{\"context\":{\"state\":$state}}}}]}}}}}" | jq -r "$filter" ;;
          *enqueuePullRequest*) echo queued >> "$here/enqueued"; echo "MERGED at now" > "$here/status"; echo "queued at position 1" ;;
          *mergeStateStatus*) next status ;;
          *) echo "PR_id" ;;
        esac
        """;

    // A sleep that records its argument and waits for nothing: the script keeps its real interval, the test does not wait on it.
    private const string FakeSleep = """
        #!/usr/bin/env bash
        echo "$1" >> "$(dirname "$0")/slept"
        """;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            TestDirs.DeleteTree(_root);
        }
    }

    private void Put(string name, string text) => File.WriteAllText(Path.Combine(_root, name), text.Replace("\r\n", "\n") + "\n", new UTF8Encoding(false));

    private string[] Slept => File.Exists(Path.Combine(_root, "slept")) ? File.ReadAllLines(Path.Combine(_root, "slept")) : [];

    private bool Enqueued => File.Exists(Path.Combine(_root, "enqueued"));

    private (int Code, string Output, string Error) Script(params string[] args)
    {
        Directory.CreateDirectory(_root);
        Put("gh", FakeGh);
        Put("sleep", FakeSleep);
        File.WriteAllBytes(Path.Combine(_root, "mq.sh"), UserSkills.Carried().Single(s => s.Name == "merge-queue").Files["mq.sh"]);
        var bash = OperatingSystem.IsWindows() ? GitBash.Resolve() : "bash";
        bash.ShouldNotBeNull("no bash was found on this machine, so the script cannot run");
        var start = new ProcessStartInfo(bash) { WorkingDirectory = _root, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("chmod +x ./gh ./sleep && command -v jq >/dev/null && export PATH=\"$PWD:$PATH\" MQ_READY_WAIT=0 && exec bash ./mq.sh \"$@\"");
        start.ArgumentList.Add("mq");
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        using var process = TestEnvironment.Start(start).ShouldNotBeNull();
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        process.WaitForExit((int)HelperGit.WaitBudget.TotalMilliseconds).ShouldBeTrue("the script did not finish in time");
        return (process.ExitCode, output.Result.Trim(), error.Result.Trim());
    }

    /// <summary>The assertion message for a script's exit code: the code, stdout and stderr, and for -1 on Windows what that means (#1990).</summary>
    internal static string Why(int code, string output, string error, bool windows)
    {
        var message = $"exit code {code}; stdout: [{output}]; stderr: [{error}]";
        if (code == -1 && windows)
        {
            message += ". Exit code -1 is not a bash exit (bash exits 0 to 255): the bash was ended from outside the script"
                + " (TerminateProcess with exit code -1, which is what .NET's Process.Kill does), for example by a test that killed a pid it remembered.";
        }
        return message;
    }

    [Fact]
    public void WhyNamesTheOutputAndErrorAndExplainsAMinusOneOnWindows()
    {
        var plain = Why(1, "out text", "err text", windows: true);
        plain.ShouldContain("out text");
        plain.ShouldContain("err text");
        plain.ShouldNotContain("ended from outside");

        Why(-1, "", "", windows: true).ShouldContain("ended from outside the script");
        Why(-1, "", "", windows: true).ShouldContain("TerminateProcess");
        Why(-1, "", "", windows: false).ShouldNotContain("ended from outside");
    }

    private void Pr(string busy, string status = "OPEN not queued; mergeState CLEAN checks SUCCESS")
    {
        Directory.CreateDirectory(_root);
        Put("busy", busy);
        Put("status", status);
    }

    [Fact]
    [Trait("Category", "Slow")] // bash
    public void APrPilotStillFixesIsNotQueuedAndWhatSaysSoIsNamed()
    {
        Pr("pilot: fixing");

        var (code, output, error) = Script("enqueue", "7", "acme/widget");

        code.ShouldBe(5, Why(code, output, error, OperatingSystem.IsWindows()));
        error.ShouldContain("'pilot: fixing'");
        error.ShouldContain("--as-is");
        Enqueued.ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")] // bash
    public void AsIsQueuesItWhereverTheWordStands()
    {
        Pr("pilot: fixing");

        var (code, output, error) = Script("enqueue", "--as-is", "7", "acme/widget");
        code.ShouldBe(0, Why(code, output, error, OperatingSystem.IsWindows()));

        Enqueued.ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")] // bash
    public void APrPilotIsDoneWithIsQueued()
    {
        Pr("");

        var (code, output, error) = Script("enqueue", "7", "acme/widget");

        code.ShouldBe(0, Why(code, output, error, OperatingSystem.IsWindows()));
        output.ShouldContain("queued at position 1");
        Enqueued.ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")] // bash
    public void LabelsThatCannotBeReadQueueNothing()
    {
        Pr("");
        Put("labels-fail", "");

        var (code, output, error) = Script("enqueue", "7", "acme/widget");

        code.ShouldBe(3, Why(code, output, error, OperatingSystem.IsWindows()));
        error.ShouldContain("could not be read");
        Enqueued.ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")] // bash
    public void ReadyWaitsWhilePilotsReviewHoldsTheChecksRedAndQueuesOnceItIsDone()
    {
        // The red is pilot's own changes status, with a fixer on it: read twice (the red, then the enqueue). Its push is then reviewed and green.
        Pr("pilot: changes\npilot: changes\n", "OPEN not queued; mergeState BLOCKED checks FAILURE\nOPEN not queued; mergeState CLEAN checks SUCCESS");

        var (code, output, error) = Script("ready", "7", "acme/widget");

        code.ShouldBe(0, Why(code, output, error, OperatingSystem.IsWindows()));
        output.ShouldContain("queued at position 1");
        output.ShouldContain("MERGED");
        Slept.ShouldNotBeEmpty();
        Slept.ShouldAllBe(w => w == "1", "MQ_READY_WAIT=0 is floored at a second, never a loop with no wait");
    }

    [Fact]
    [Trait("Category", "Slow")] // bash
    public void ReadyStillGivesUpOnAFailedCheckOfAPrPilotIsDoneWith()
    {
        Pr("", "OPEN not queued; mergeState BLOCKED checks FAILURE");

        var (code, output, error) = Script("ready", "7", "acme/widget");

        code.ShouldBe(1, Why(code, output, error, OperatingSystem.IsWindows()));
        output.ShouldContain("a check failed");
        Enqueued.ShouldBeFalse();
    }

    [Theory]
    [InlineData("pilot: fixing")]
    [InlineData("pilot: points")]
    [InlineData("pilot: reviewing")]
    [Trait("Category", "Slow")] // bash
    public void ReadyGivesUpOnAFailedCheckUnderALabelThatDoesNotTurnPilotsOwnStatusRed(string label)
    {
        // pilot/review is green on a pass that left points and pending while reviewing: a red rollup then is a real failing check.
        Pr(label, "OPEN not queued; mergeState BLOCKED checks FAILURE");

        var (code, output, error) = Script("ready", "7", "acme/widget");

        code.ShouldBe(1, Why(code, output, error, OperatingSystem.IsWindows()));
        output.ShouldContain("a check failed");
        Enqueued.ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")] // bash
    public void APendingReviewStatusReadsAsBusyWithNoLabel()
    {
        Pr("");
        Put("pending", "");

        var (code, output, error) = Script("enqueue", "7", "acme/widget");

        code.ShouldBe(5, Why(code, output, error, OperatingSystem.IsWindows()));
        error.ShouldContain("'pilot/review: pending'");
        Enqueued.ShouldBeFalse();
    }

    [Theory]
    [InlineData(PilotMarks.Reviewing)]
    [InlineData(PilotMarks.Changes)]
    [InlineData(PilotMarks.Fixing)]
    [InlineData(PilotMarks.Points)]
    [Trait("Category", "Slow")] // bash
    public void EveryLabelThatMeansPilotIsBusyIsOneTheScriptKnows(string label)
    {
        Pr(label);

        var (code, output, error) = Script("enqueue", "7", "acme/widget");

        code.ShouldBe(5, Why(code, output, error, OperatingSystem.IsWindows()));
        error.ShouldContain($"'{label}'");
    }
}
