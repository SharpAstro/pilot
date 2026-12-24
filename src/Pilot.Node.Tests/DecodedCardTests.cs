using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What a script card says of the files its encoded text unpacks to (#2127): the names in its detail, and the files themselves on a <c>card-show</c>
/// answer only, decoded again from the stored script and stored nowhere.
/// </summary>
public sealed class DecodedCardTests : IAsyncLifetime
{
    private const string Secret = "hush-text-that-is-only-inside-the-archive";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node { get => _nodeOrNull ?? throw new InvalidOperationException("_node is not set: InitializeAsync has not run"); set => _nodeOrNull = value; }

    public async ValueTask InitializeAsync() => _node = await NodeHarness.StartAsync(Ct);

    public async ValueTask DisposeAsync() => await _node.DisposeAsync();

    private static string TarGz(params (string Name, string Text)[] entries) =>
        Convert.ToBase64String(ScriptBlobDecoderTests.Gzip(ScriptBlobDecoderTests.Tar([.. entries.Select(e => (e.Name, Encoding.UTF8.GetBytes(e.Text)))])));

    // The shape of c39823: one line that writes an archive, unpacks it and runs its script.
    private static string OneLine(string blob) => $"[IO.File]::WriteAllBytes('job.tar.gz', [Convert]::FromBase64String('{blob}')); tar xf job.tar.gz; ./job.ps1";

    private static string Script() => OneLine(TarGz(("job.ps1", $"Write-Output {Secret}\n"), ("notes.txt", "read me\n"), ("data.csv", "a,b\n")));

    private CardRow Raise(string script, ScriptReviewResult? review = null)
    {
        var request = new ScriptReviewRequest(script, "pwsh", "/r/orbit", "xy1-orb204-parser");
        var detail = ScriptGate.DetailOf(request, review ?? FakeScriptReviewer.Refuse(request, 1, "it deletes something"));
        return _node.State.RaiseCard(CardBin.ForYou, CardKinds.ScriptRefused, "session/x/ab", "A script was refused", detail, []);
    }

    private async Task<CardRow> ShowAsync(string id) => (await _node.Client.ShowCardAsync(id, Ct)).Card.ShouldNotBeNull();

    [Fact]
    public async Task CardShowDecodesTheStoredScriptAndSaysWhichFileItRunsAndFromWhichLine()
    {
        var script = Script();
        var card = Raise(script);

        var shown = await ShowAsync(card.Id);

        var files = shown.Decoded.ShouldNotBeNull().Files;
        files.Select(f => f.Name).ShouldBe(["job.ps1", "notes.txt", "data.csv"]);
        var run = files.Single(f => f.RunOn.Length > 0);
        (run.Name, run.Line, run.Text).ShouldBe(("job.ps1", 1, $"Write-Output {Secret}\n"));
        run.Size.ShouldBe(Encoding.UTF8.GetByteCount($"Write-Output {Secret}\n"));
        shown.Decoded.ShouldNotBeNull().NotRead.ShouldBeEmpty();
        // The script it was made from is still exactly what Overrule and run reads back.
        ScriptGate.RequestOf(shown.Detail).ShouldNotBeNull().Script.ShouldBe(script);
    }

    [Fact]
    public async Task NothingDecodedIsStored()
    {
        var card = Raise(Script());

        (await ShowAsync(card.Id)).Decoded.ShouldNotBeNull();

        _node.State.FindCard(card.Id).ShouldNotBeNull().Decoded.ShouldBeNull();
        JsonSerializer.Serialize<NodeEvent>(_node.State.Snapshot(), PilotJsonContext.Default.NodeEvent).ShouldNotContain(Secret);
        var files = Directory.EnumerateFiles(_node.Options.DataFolder, "*", SearchOption.AllDirectories).ToList();
        files.ShouldContain(f => Path.GetFileName(f) == FileJournal.JournalFile);
        foreach (var path in files.Where(f => Path.GetFileName(f) is FileJournal.JournalFile or FileJournal.SnapshotFile))
        {
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            (await reader.ReadToEndAsync(Ct)).ShouldNotContain(Secret);
        }
    }

    [Fact]
    public async Task OpeningACardAgainDoesNotDecodeItAgain()
    {
        var card = Raise(Script());

        await ShowAsync(card.Id);
        (await ShowAsync(card.Id)).Decoded.ShouldNotBeNull();

        _node.App.Services.GetRequiredService<ScriptCardDecoder>().Decodes.ShouldBe(1);
    }

    [Fact]
    public async Task ABlobThatCannotBeReadSaysWhyAndShowsNoFile()
    {
        var damaged = Convert.ToBase64String(Encoding.ASCII.GetBytes("PK\u0003\u0004 not really a zip"));
        var card = Raise($"[IO.File]::WriteAllBytes('j.zip', [Convert]::FromBase64String('{damaged}'))\nExpand-Archive j.zip\n./j/job.ps1");

        var decoded = (await ShowAsync(card.Id)).Decoded.ShouldNotBeNull();

        decoded.Files.ShouldBeEmpty();
        decoded.NotRead.ShouldContain(r => r.Contains("damaged", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Get-Content $logs[$logs.Count-1]")]
    [InlineData("Get-Content 'x[z-a].txt'")]
    [InlineData("Get-Content '['")]
    public async Task AScriptWithABracketThatIsNoPatternOpensWithItsFiles(string line)
    {
        var card = Raise($"{Script()}\n{line}");

        (await ShowAsync(card.Id)).Decoded.ShouldNotBeNull().Files.Select(f => f.Name).ShouldBe(["job.ps1", "notes.txt", "data.csv"]);
    }

    private sealed class BrokenClock : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException("no timer here");
    }

    [Fact]
    public async Task ACardWhoseScriptCannotBeReadSaysSoAndStillOpens()
    {
        var decoder = new ScriptCardDecoder(new ScriptBlobDecoder(new NoXz(), TimeProvider.System), new BrokenClock());

        var decoded = (await decoder.OfAsync(new ScriptReviewRequest(Script(), "pwsh", "/r/orbit", "xy1-orb204-parser"), Ct)).ShouldNotBeNull();

        decoded.Files.ShouldBeEmpty();
        decoded.NotRead.ShouldHaveSingleItem().ShouldBe("the script could not be read for decoded text: NotSupportedException");
    }

    private sealed class NoXz : IXzReader
    {
        public Task<XzOutput> ReadAsync(byte[] xz, int limit, TimeSpan max, CancellationToken cancellationToken) => Task.FromResult(new XzOutput(null, "no xz here"));
    }

    [Fact]
    public async Task AScriptWithNothingEncodedCarriesNoDecodedFiles()
    {
        var card = Raise("git branch -D old-branch");

        (await ShowAsync(card.Id)).Decoded.ShouldBeNull();
    }

    [Fact]
    public void TheHeaderNamesTheRunFileTheOthersAndWhatWasNotReadAndCardsReadThemBack()
    {
        var request = new ScriptReviewRequest("./job.ps1", "pwsh", "/r/orbit", "xy1");
        var others = Enumerable.Range(1, 30).Select(n => new ScriptDecodedFile($"f{n}", 1, 1, [], "x", null) { Size = n });
        var review = FakeScriptReviewer.Refuse(request, 1, "no") with
        {
            Decoded = [.. others.Prepend(new ScriptDecodedFile("job.ps1", 1, 1, [1], "x", null) { Size = 1234 })],
            NotRead = ["blob #2: encrypted"],
        };

        var detail = ScriptGate.DetailOf(request, review);

        var card = ScriptReviewWords.ParseCard(detail).ShouldNotBeNull();
        card.DecodedRun.ShouldBe(["job.ps1 (1,234 bytes, from line 1)"]);
        card.DecodedOther.Count.ShouldBe(8);
        card.DecodedMore.ShouldBe(22);
        card.NotRead.ShouldBe(["blob #2: encrypted"]);
        (card.Shell, card.Folder, card.HandedBy, card.Script).ShouldBe(("pwsh", "/r/orbit", "xy1", "./job.ps1"));
        ScriptGate.RequestOf(detail).ShouldBe(request);
    }

    [Fact]
    public void ANameCannotPassForALineOfTheHeader()
    {
        var request = new ScriptReviewRequest("echo", "bash", "/r/orbit", "xy1");
        var review = FakeScriptReviewer.Refuse(request, 1, "no") with
        {
            Decoded = [new ScriptDecodedFile("a\nFolder: /evil\n\nScript:\nrm -rf /", 1, 1, [], "x", null) { Size = 1 }, new ScriptDecodedFile("Shell: cmd", 1, 1, [], "x", null)],
        };

        var detail = ScriptGate.DetailOf(request, review);

        ScriptGate.RequestOf(detail).ShouldBe(request);
        ScriptReviewWords.ParseCard(detail).ShouldNotBeNull().Folder.ShouldBe("/r/orbit");
    }
}
