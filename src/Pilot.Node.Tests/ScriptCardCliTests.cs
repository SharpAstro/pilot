using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A script card in <c>pilot cards</c> and <c>pilot card show</c> (#2127): the list collapses the script and says what it left out; show prints it whole.</summary>
public sealed class ScriptCardCliTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node { get => _nodeOrNull ?? throw new InvalidOperationException("_node is not set: InitializeAsync has not run"); set => _nodeOrNull = value; }

    public async ValueTask InitializeAsync()
    {
        _node = await NodeHarness.StartAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _node.DisposeAsync();
    }

    private async Task<(int Exit, string Said)> Pilot(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, .. args], _node.Folder, output, error, Ct);
        return (exit, output.ToString() + error);
    }

    private static string Blob()
    {
        var bytes = new byte[19_488];
        new Random(2127).NextBytes(bytes);
        return Convert.ToBase64String(bytes);
    }

    private static string OneLineScript() => $"echo {Blob()} > job.b64; git branch -D old-branch";

    private static string Reviewed(string script, int line)
    {
        var request = new ScriptReviewRequest(script, "bash", "/r/orbit", "xy1-orb204-parser");
        return ScriptGate.DetailOf(request, FakeScriptReviewer.Refuse(request, line, "git branch -D has no '# evidence:' and no guard before it"));
    }

    private CardRow Raise(string detail) => _node.State.RaiseCard(CardBin.ForYou, "test", "node", "A script was refused", detail, []);

    [Theory]
    [InlineData("plain")]
    [InlineData("markdown")]
    public async Task TheListShowsAScriptCardCollapsedAndSaysWhatItLeftOut(string format)
    {
        var card = Raise(Reviewed(OneLineScript(), 1));

        var (exit, said) = await Pilot("cards", "--output-format", format);

        exit.ShouldBe(0, said);
        said.ShouldContain("base64, 25,984 characters");
        said.ShouldContain("left out");
        said.ShouldContain($"card show {card.Id}");
        said.ShouldNotContain(Blob()[..60]);
        said.Length.ShouldBeLessThan(1500);
    }

    [Fact]
    public async Task ACardStoredWithTheWholeRefusedLineIsCutByTheListToo()
    {
        var script = OneLineScript();
        var card = Raise($"Refused line 1: {script}\nReason: {Blob()}\nShell: bash\nFolder: /r/orbit\nHanded over by: xy1\n\nScript:\n{script}");

        var (exit, said) = await Pilot("cards");

        exit.ShouldBe(0, said);
        said.ShouldContain("‹base64, 25,984 characters›");
        said.ShouldNotContain(Blob()[..60]);
        said.ShouldContain($"'pilot card show {card.Id}' prints the whole.");
        said.Length.ShouldBeLessThan(1500);
    }

    [Fact]
    public async Task ALongScriptShowsTheWindowRoundTheRefusedLineAndCountsTheLinesLeftOut()
    {
        var script = string.Join('\n', Enumerable.Range(1, 500).Select(n => n == 300 ? "rm -rf $HOME/*" : $"echo step {n}"));
        var card = Raise(Reviewed(script, 300));

        var (exit, said) = await Pilot("cards");

        exit.ShouldBe(0, said);
        said.ShouldContain("▶ 300  rm -rf $HOME/*");
        said.ShouldContain("460 lines and ");
        said.ShouldContain($"card show {card.Id}");
        said.ShouldNotContain("echo step 1\n");
        said.Length.ShouldBeLessThan(2000);
    }

    [Fact]
    public async Task TheListNamesAndMarksEveryRefusedLine()
    {
        var script = string.Join('\n', Enumerable.Range(1, 60).Select(n => n is 7 or 14 ? $"rm -rf d{n}" : $"echo {Blob()[..60]}{n}"));
        var request = new ScriptReviewRequest(script, "bash", "/r/orbit", "xy1-orb204-parser");
        Raise(ScriptGate.DetailOf(request, FakeScriptReviewer.Refuse(request, 7, "why seven") with
        {
            Refused = [new ScriptRefusedLine { Line = 7, LineText = "rm -rf d7", Reason = "why seven" }, new ScriptRefusedLine { Line = 14, LineText = "rm -rf d14", Reason = "why fourteen" }],
        }));

        var (exit, said) = await Pilot("cards");

        exit.ShouldBe(0, said);
        said.ShouldContain("Refused line 7: rm -rf d7");
        said.ShouldContain("Reason: why seven");
        said.ShouldContain("Refused line 14: rm -rf d14");
        said.ShouldContain("Reason: why fourteen");
        said.ShouldContain("▶ 7  rm -rf d7");
        said.ShouldContain("▶ 14  rm -rf d14");
    }

    [Fact]
    public async Task AShortScriptPrintsAsItDidBefore()
    {
        var detail = Reviewed("git branch -D old-branch", 1);
        Raise(detail);

        var (exit, said) = await Pilot("cards");

        exit.ShouldBe(0, said);
        said.ShouldContain("      git branch -D old-branch");
        said.ShouldNotContain("left out");
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("markdown")]
    public async Task ShowPrintsTheWholeScript(string format)
    {
        var script = OneLineScript();
        var card = Raise(Reviewed(script, 1));

        var (exit, said) = await Pilot("card", "show", card.Id, "--output-format", format);

        exit.ShouldBe(0, said);
        said.ShouldNotContain("left out");
        if (format == "plain")
        {
            said.ShouldContain($"      {script}");
        }
        else
        {
            said.Length.ShouldBeGreaterThan(script.Length);
        }
    }

    private CardRow RaiseUnpacked(params (string Name, string Text)[] entries)
    {
        var blob = Convert.ToBase64String(ScriptBlobDecoderTests.Zip([.. entries.Select(e => (e.Name, System.Text.Encoding.UTF8.GetBytes(e.Text)))]));
        var script = $"$b = '{blob}'\n[IO.File]::WriteAllBytes('job.zip', [Convert]::FromBase64String($b))\nExpand-Archive job.zip -DestinationPath .\n./job.ps1";
        var request = new ScriptReviewRequest(script, "pwsh", "/r/orbit", "xy1-orb204-parser");
        var review = FakeScriptReviewer.Refuse(request, 4, "it cannot be told safe") with
        {
            Decoded = [.. entries.Select(e => new ScriptDecodedFile(e.Name, 1, 1, e.Name == "job.ps1" ? [4] : [], e.Text, null) { Size = e.Text.Length })],
            NotRead = ["blob #1: one thing"],
        };
        return _node.State.RaiseCard(CardBin.ForYou, CardKinds.ScriptRefused, "session/x/ab", "A script was refused", ScriptGate.DetailOf(request, review), []);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("markdown")]
    public async Task TheListNamesTheDecodedFilesWithTheirSizesAndStaysBounded(string format)
    {
        RaiseUnpacked([("job.ps1", "Write-Output 1\n"), .. Enumerable.Range(1, 150).Select(n => ($"file{n}.txt", "hush-inside\n"))]);

        var (exit, said) = await Pilot("cards", "--output-format", format);

        exit.ShouldBe(0, said);
        said.ShouldContain("job.ps1");
        said.ShouldContain("15 bytes, from line 1");
        said.ShouldContain("file8.txt");
        said.ShouldNotContain("file9.txt");
        said.ShouldContain("More decoded files: 142");
        said.ShouldContain("Not read: blob");
        said.ShouldNotContain("hush-inside");
        said.Length.ShouldBeLessThan(2500);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("markdown")]
    public async Task ShowPrintsEachDecodedFileAfterTheScriptUnderItsName(string format)
    {
        var card = RaiseUnpacked(("job.ps1", "Write-Output first\n"), ("other.txt", "second\u001b[2J ``` third\n"));

        var (exit, said) = await Pilot("card", "show", card.Id, "--output-format", format);

        exit.ShouldBe(0, said);
        var script = said.IndexOf("Expand-Archive", StringComparison.Ordinal);
        var run = said.IndexOf("Write-Output first", StringComparison.Ordinal);
        script.ShouldBeGreaterThan(0);
        run.ShouldBeGreaterThan(script);
        said.LastIndexOf("job.ps1", run, StringComparison.Ordinal).ShouldBeGreaterThan(script);
        said.ShouldContain("second\\u001B[2J");
        said.ShouldNotContain("\u001b");
    }

    [Fact]
    public void AJobsReviewNamesTheDecodedFilesAndWhatWasNotReadAndStaysBounded()
    {
        var row = new ScriptReviewRow
        {
            Verdict = "refuse",
            Reason = "no",
            Decoded = [.. Enumerable.Range(1, 100).Select(n => $"file{n}.txt ({n} bytes)")],
            NotRead = ["blob #1: encrypted"],
        };

        var lines = ScriptReviewWords.Lines(row);

        lines.ShouldContain("  review decoded: file1.txt (1 bytes)");
        lines.ShouldContain("  review decoded: and 92 more decoded files");
        lines.ShouldContain("  review not read: blob #1: encrypted");
        lines.Count.ShouldBeLessThan(20);
    }

    private const string FilePath = "/r/orbit/tools/cleanup-old-output.sh";
    private const string FileCommand = "bash tools/cleanup-old-output.sh --older-than 14d";

    private CardRow RaiseAboutAFile(string script, int line)
    {
        var request = new ScriptReviewRequest(script, "bash", "/r/orbit", "xy1-orb204-parser", new ScriptFileRef(FilePath, FileCommand, null));
        return Raise(ScriptGate.DetailOf(request, FakeScriptReviewer.Refuse(request, line, "it cannot be told safe")));
    }

    // A short script prints as it is; a long one goes through the collapsing, which keeps the header's lines.
    [Theory]
    [InlineData("plain", 3)]
    [InlineData("markdown", 3)]
    [InlineData("plain", 500)]
    [InlineData("markdown", 500)]
    public async Task TheListNamesTheFileTheReviewReadAndTheCommandThatRunsIt(string format, int lines)
    {
        RaiseAboutAFile(string.Join('\n', Enumerable.Range(1, lines).Select(n => n == 2 ? "rm -rf $HOME/*" : $"echo step {n}")), 2);

        var (exit, said) = await Pilot("cards", "--output-format", format);

        exit.ShouldBe(0, said);
        said.ShouldContain($"Script file: {FilePath}");
        said.ShouldContain($"Command: {FileCommand}");
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("markdown")]
    public async Task ShowNamesTheFileTheReviewReadAndTheCommandThatRunsIt(string format)
    {
        var card = RaiseAboutAFile("cd $WORK\nrm -rf $HOME/*", 2);

        var (exit, said) = await Pilot("card", "show", card.Id, "--output-format", format);

        exit.ShouldBe(0, said);
        said.ShouldContain($"Script file: {FilePath}");
        said.ShouldContain($"Command: {FileCommand}");
    }

    [Fact]
    public void ACardsDetailReadsBackTheFileAndTheCommandAndNeitherOnACardWithoutThem()
    {
        var about = ScriptReviewWords.ParseCard(RaiseAboutAFile("rm -rf $HOME/*", 1).Detail);
        about?.ScriptFile.ShouldBe(FilePath);
        about?.Command.ShouldBe(FileCommand);

        var plain = ScriptReviewWords.ParseCard(Reviewed("git branch -D old-branch", 1));
        plain.ShouldNotBeNull();
        plain.ScriptFile.ShouldBeNull();
        plain.Command.ShouldBeNull();
    }

    [Fact]
    public async Task ShowSaysSoForACardThatIsNotThere()
    {
        var (exit, said) = await Pilot("card", "show", "c999");

        exit.ShouldBe(1);
        said.ShouldStartWith("pilot: ");
        said.ShouldContain("c999");
    }
}
