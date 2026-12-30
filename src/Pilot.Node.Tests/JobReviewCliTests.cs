using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary><c>pilot job &lt;id&gt;</c> prints the script review a job carries (#224): verdict and source, the line, the reason and the evidence. In memory: no process.</summary>
public sealed class JobReviewCliTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2r-" + Guid.NewGuid().ToString("N")[..8]);
    private NodeHarness? _nodeOrNull;
    private NodeHarness _node => _nodeOrNull ?? throw new InvalidOperationException("the node has not started: InitializeAsync has not run");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _nodeOrNull = await NodeHarness.StartAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _node.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder is harmless.
        }
    }

    private async Task<string> ShowAsync(string id, ScriptReviewRow? review, string command = "bash cleanup.sh")
    {
        _node.State.PutJob(new JobRow
        {
            Id = id,
            Command = command,
            Cwd = _root,
            State = JobState.Succeeded,
            ExitCode = 0,
            LogPath = Path.Combine(_root, $"{id}.log"),
            Timeout = TimeSpan.FromHours(1),
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            EndedAt = DateTimeOffset.UtcNow.AddMinutes(-4),
            Review = review,
        });
        var output = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, "job", id], _root, output, new StringWriter(), Ct);
        exit.ShouldBe(0, output.ToString());
        return output.ToString();
    }

    [Fact]
    public async Task ARefusedJobPrintsTheVerdictTheLineItsTextTheReasonAndTheEvidence()
    {
        var shown = await ShowAsync("j901", new ScriptReviewRow
        {
            Verdict = "refuse",
            Line = 3,
            LineText = "rm -rf $HOME/old",
            Reason = "deletes a folder with no evidence it is safe",
            EvidenceLines = ["# evidence: none", "cd /tmp"],
            Tokens = 812,
            Source = "model",
        });

        shown.ShouldContain("review: refused (refuse, by model)");
        shown.ShouldContain("review line 3: rm -rf $HOME/old");
        shown.ShouldContain("review reason: deletes a folder with no evidence it is safe");
        shown.ShouldContain("review evidence: # evidence: none");
        shown.ShouldContain("review evidence: cd /tmp");
        shown.ShouldContain("review tokens: 812");
    }

    [Fact]
    public async Task AnOverruledJobSaysWhoOverruledItAndARunJobSaysItMayRun()
    {
        // The overruled row as the node writes it: the refusal kept, then Run anyway pressed on it.
        var cache = new ScriptReviewCache(null);
        var hash = ScriptReviewCache.HashOf("pwsh", _root, "git status\ngit clean -fdx");
        var at = DateTimeOffset.UtcNow;
        cache.Put(new ScriptReviewResult(ScriptVerdict.Refuse, 2, "git clean -fdx", "wipes the tree", [], 300, "haiku", ReviewSource.Model, hash, at));
        var row = cache.Overrule(hash, "sebastian", at).ToRow();
        row.Verdict.ShouldBe("run");

        var overruled = await ShowAsync("j902", row);
        overruled.ShouldContain("review: overruled (refused at line 2, by runanyway), overruled by sebastian");
        overruled.ShouldContain("review line 2: git clean -fdx");
        overruled.ShouldContain("review reason: wipes the tree");

        var run = await ShowAsync("j903", new ScriptReviewRow { Verdict = "run", Source = "parser" });
        run.ShouldContain("review: reviewed (run, by parser)");
        run.ShouldNotContain("review line");
    }

    [Fact]
    public async Task ARefusedJobPrintsEveryRefusedLineWithItsReason()
    {
        var shown = await ShowAsync("j907", new ScriptReviewRow
        {
            Verdict = "refuse",
            Line = 7,
            LineText = "git checkout -- a",
            Reason = "loses changes",
            Source = "model",
            Refused =
            [
                new ScriptRefusedLine { Line = 7, LineText = "git checkout -- a", Reason = "loses changes" },
                new ScriptRefusedLine { Line = 14, LineText = "tar -czf o .", Reason = "overwrites o" },
            ],
        });

        shown.ShouldContain("review line 7: git checkout -- a");
        shown.ShouldContain("review reason: loses changes");
        shown.ShouldContain("review line 14: tar -czf o .");
        shown.ShouldContain("review reason: overwrites o");
    }

    [Fact]
    public async Task AJobWhoseReviewReadAFileNamesIt()
    {
        var shown = await ShowAsync("j906", new ScriptReviewRow
        {
            Verdict = "run",
            Source = "model",
            Files = [new ScriptReviewFile { Path = "/r/orbit/tools/cleanup.sh", Sha256 = "AB" }],
        });

        shown.ShouldContain("review read: /r/orbit/tools/cleanup.sh");
    }

    [Fact]
    public void ManyFilesOfAReviewAreNamedUpToABoundAndCounted()
    {
        var lines = ScriptReviewWords.Lines(new ScriptReviewRow
        {
            Verdict = "run",
            Files = [.. Enumerable.Range(1, 100).Select(n => new ScriptReviewFile { Path = $"/r/orbit/step{n}.sh" })],
        });

        lines.ShouldContain("  review read: /r/orbit/step1.sh");
        lines.ShouldContain("  review read: and 92 more files read");
        lines.Count.ShouldBeLessThan(15);
    }

    [Fact]
    public async Task AJobWithNoReviewPrintsNoReviewLine()
    {
        (await ShowAsync("j904", null)).ShouldNotContain("review");
    }

    [Fact]
    public async Task ABlobInTheCommandTheRefusedLineAndTheEvidenceIsPrintedByItsKindAndSize()
    {
        var bytes = new byte[19_488];
        new Random(2127).NextBytes(bytes);
        var line = $"echo {Convert.ToBase64String(bytes)} | base64 -d > job.zip; ./job.ps1";
        var shown = await ShowAsync("j905", new ScriptReviewRow
        {
            Verdict = "refuse",
            Line = 1,
            LineText = line,
            Reason = "runs what it decodes",
            EvidenceLines = [line],
            Source = "model",
        }, line);

        shown.ShouldContain("review line 1: echo ‹base64, 25,984 characters› | base64 -d > job.zip; ./job.ps1");
        shown.ShouldContain("review evidence: echo ‹base64, 25,984 characters›");
        shown.Length.ShouldBeLessThan(1_500);
    }

    [Fact]
    public void AnUnreviewedRowSaysWhyItWasNotReviewed()
    {
        ScriptReviewWords.Lines(new ScriptReviewRow { Verdict = "unreviewed", Reason = "claude timed out" })
            .ShouldContain("  review reason: claude timed out");
        ScriptReviewWords.MarkOf(new ScriptReviewRow { Verdict = "unreviewed", Reason = "claude timed out" })?.Kind.ShouldBe(ReviewKind.Unreviewed);
    }
}
