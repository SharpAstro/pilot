using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #518: right after a node restart the pages drew "No flights yet", "No sessions" and "No jobs yet" from the empty lists of a feed whose
/// first snapshot had not come. Until it comes each says it is loading, with where the feed waits; once read, an empty list says "No …".
/// </summary>
public sealed class EmptyStateTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeNode _node = new();
    private readonly NodeFeed _feed;

    public EmptyStateTests() => _feed = new NodeFeed(_node.Open, "node.sock", TimeSpan.FromMilliseconds(20));

    public async ValueTask DisposeAsync() => await _feed.DisposeAsync();

    private async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++)
        {
            await Task.Delay(10, Ct);
        }
        done().ShouldBeTrue();
    }

    [Fact]
    public async Task BeforeTheSnapshotEachPageIsLoadingAndAfterAnEmptyOneItSaysNone()
    {
        (_feed.Flights(Live.At).Read, _feed.Screen(Live.At).Read, _feed.JobsPage(Live.At).Read, _feed.Ideas(Live.At).Read).ShouldBe((false, false, false, false));
        EmptyState.Line(_feed.Flights(Live.At).Read, _feed.Flights(Live.At).Source, "No flights yet").ShouldStartWith("Loading: ");
        EmptyState.Line(_feed.Flights(Live.At).Read, _feed.Flights(Live.At).Source, "No flights yet").ShouldContain("node.sock");

        _feed.Start();
        await Until(() => _node.OpenCount == 1);
        var before = _feed.Version;
        _node.Send(Live.Snapshot(1, "s-1"));
        // The node-info answer also bumps Version, beside the read of the snapshot, so wait for the snapshot itself.
        await Until(() => _feed.Version > before && _feed.Connected);

        (_feed.Flights(Live.At).Read, _feed.Screen(Live.At).Read, _feed.JobsPage(Live.At).Read, _feed.Ideas(Live.At).Read).ShouldBe((true, true, true, true));
        _feed.Flights(Live.At).Lines.ShouldBeEmpty();
        EmptyState.Line(_feed.Flights(Live.At).Read, _feed.Flights(Live.At).Source, "No flights yet").ShouldBe("No flights yet");
    }

    /// <summary>After the snapshot the Ideas page still waits for the node's first read of its repos' ideas, when the node says it has not read them.</summary>
    [Fact]
    public async Task TheIdeasPageWaitsForTheNodesFirstReadOfItsIdeas()
    {
        _feed.Start();
        await Until(() => _node.OpenCount == 1);
        async Task Send(NodeEvent next)
        {
            var before = _feed.Version;
            _node.Send(next);
            await Until(() => _feed.Version > before);
        }
        await Send(Live.Snapshot(1, "s-1"));
        await Send(new NodeChangedEvent { Seq = 2, At = Live.At, Row = new NodeRow { IdeasRead = false } });

        _feed.Ideas(Live.At).Read.ShouldBeFalse("the node has not read its repos' ideas yet");
        _feed.Flights(Live.At).Read.ShouldBeTrue("the other pages are read with the snapshot");

        await Send(new NodeChangedEvent { Seq = 3, At = Live.At, Row = new NodeRow { IdeasRead = true } });
        _feed.Ideas(Live.At).Read.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false, "Loading: connecting to the node on node.sock")]
    [InlineData(true, "No jobs yet")]
    public void TheLineIsLoadingUntilReadAndTheNoneLineAfter(bool read, string said)
    {
        EmptyState.Line(read, "connecting to the node on node.sock", "No jobs yet").ShouldBe(said);
    }

    /// <summary>With PILOT_TEST_CAPTURE_EMPTY naming a folder, the Background tasks page empty before and after its read, as PNGs for the PR.</summary>
    [Fact]
    public void CapturesOfAnEmptyPageBeforeAndAfterItsRead()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE_EMPTY") is not { Length: > 0 } dir)
        {
            return;
        }
        foreach (var (name, read) in new[] { ("before-read", false), ("after-read", true) })
        {
            using var renderer = new RgbaImageRenderer(900, 300);
            var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
            chrome.Jobs.Render(new JobsScreen([], "connecting to the node on C:/Users/you/AppData/Local/pilot2/node.sock", Live.At) { Read = read }, new DIR.Lib.RectF32(0, 0, 900, 300));
            File.WriteAllBytes(Path.Combine(dir, $"empty-jobs-{name}.png"), SharpAstro.Png.PngWriter.Encode(renderer.Surface.Pixels, 900, 300));
        }
    }

    [Fact]
    public void AScreenBuiltOutsideTheFeedCountsAsRead()
    {
        new JobsScreen([], "test", Live.At).Read.ShouldBeTrue();
        new FlightsScreen([], "test", Live.At).Read.ShouldBeTrue();
        new SessionsScreen([], "test", Live.At).Read.ShouldBeTrue();
    }
}
