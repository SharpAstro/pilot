using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1164: the Designs page shows the fleet, in the pixel and the terminal host from one declaration. Two fake nodes (SE1, this window's, and DE1): All nodes lists both nodes' designs
/// with their node, a pill narrows to one, another node's design opens and a message typed there goes to its node only, an away node's designs stay under a line naming it, and a node
/// with no grant says to Connect, with the button. Drawn on the CPU; a capture is written to PILOT_JOB_ARTIFACTS when a job names one.
/// </summary>
public sealed class FleetDesignsPageTests
{
    private const int Columns = 120;
    private const int Rows = 40;
    private static readonly DateTimeOffset Now = PageData.Now;
    private static readonly NodeMark Se1 = new("node.sock", "node.sock", "SE1", true);
    private static readonly NodeMark De1 = new("10.0.0.9:47731", "10.0.0.9:47731", "DE1", false);
    private const string LongTitle = "A design whose title runs on and on past the width of any narrow window so that the list has to end it with an ellipsis";
    private const string LongNode = "WORKSTATION-IN-THE-ROOM-WITH-A-VERY-LONG-NAME";

    public static TheoryData<bool> Hosts => new() { false, true };

    private sealed class Host(bool terminal, int columns = Columns, int rows = Rows) : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new(1280, 900);

        public PilotChrome<RgbaImage> Make(params NodeMark[] nodes)
        {
            PageTime.Zone = TimeZoneInfo.Utc;
            var chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath };
            chrome.WithoutScrollBars();
            chrome.Show(PilotPage.Designs);
            chrome.Nodes.Choices = nodes.Length == 0 ? [Se1, De1] : nodes;
            if (terminal)
            {
                chrome.Designs.Terminal = (columns, rows);
            }
            return chrome;
        }

        public List<Layout.Node> Nodes(PilotChrome<RgbaImage> chrome, DesignsScreen screen, float width = 1280f) =>
            terminal ? [.. Cells(chrome, screen).Select(a => a.Node)] : [.. Px(chrome, screen, width).Select(a => a.Node)];

        public System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<int>> Cells(PilotChrome<RgbaImage> chrome, DesignsScreen screen)
        {
            var rail = TerminalRail.Tree(PilotPage.Designs, GlyphMode.Emoji, null, null, Now, _ => { }, null, columns);
            return TerminalFrame.Build(rail, chrome.Designs.Tree(screen), null, columns, rows, CellMeasureContext.PixelAuthored);
        }

        public System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Px(PilotChrome<RgbaImage> chrome, DesignsScreen screen, float width = 1280f) =>
            Layout.Engine.Arrange(chrome.Designs.Tree(screen), new Rect<float>(0, 0, width, 900f), new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, 1f));

        public IEnumerable<(string Action, Action Press)> Hits(PilotChrome<RgbaImage> chrome, DesignsScreen screen)
        {
            if (terminal)
            {
                var cells = Cells(chrome, screen);
                return cells.Where(a => a.Node.Hit is HitResult.ButtonHit).Select(a => (((HitResult.ButtonHit)a.Node.Hit.ShouldNotBeNull()).Action, (Action)(() => CellLayout.HitTest(cells, a.Bounds.X + 1, a.Bounds.Y))));
            }
            chrome.Render(new SessionsScreen([], "test", Now), null, null, null, null, null, null, new RectF32(0, 0, 1280, 900), null, null, null, screen);
            var regions = new List<ClickableRegion>();
            chrome.Designs.CollectPaintedRegions(regions);
            return regions.Where(r => r.Result is HitResult.ButtonHit).Select(r => (((HitResult.ButtonHit)r.Result.ShouldNotBeNull()).Action, (Action)(() => r.OnClick.ShouldNotBeNull().Invoke(InputModifier.None))));
        }

        public void Dispose() => _renderer.Dispose();
    }

    private static List<string> Said(IEnumerable<Layout.Node> nodes) => SentenceRuns.Texts(nodes);

    private static DesignRow Row(string id, string title, int hoursAgo, string? repoId = null) =>
        new() { Id = id, RepoId = repoId, Title = title, Repo = repoId is null ? null : "SharpAstro/tianwen", Current = 2, Versions = 2, At = Now.AddHours(-hoursAgo), Why = "brief" };

    /// <summary>Both nodes' designs as the window merges them: DSN-1 on each node, and a design of SE1 with a repo-relative id.</summary>
    private static DesignsScreen TwoNodes(IReadOnlyList<DesignNodeNote>? notes = null, bool away = false, string? title = null, NodeMark? far = null, DesignPage? open = null)
    {
        far ??= De1;
        var mine = Row("DSN-1", title ?? "Mine", 3);
        var repo = Row("DSN-2", "In a repo", 2, "TIA-DSN1");
        var theirs = Row("DSN-1", title ?? "Theirs", 1);
        DesignLine[] lines = [new(theirs, far) { Away = away, AwaySince = away ? Now.AddMinutes(-7) : null }, new(repo, Se1), new(mine, Se1)];
        return new DesignsScreen([repo, mine], "test", Now, open) { Lines = lines, Notes = notes ?? [] };
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public void AllNodesListsBothNodesDesignsEachSayingItsNodeAndANodeWideIdLeadsWithIt(bool terminal)
    {
        using var host = new Host(terminal);
        var chrome = host.Make();
        var said = Said(host.Nodes(chrome, TwoNodes()));

        said.ShouldContain(t => t.Contains("DE1 DSN-1", StringComparison.Ordinal) && t.Contains("Theirs", StringComparison.Ordinal));
        said.ShouldContain(t => t.Contains("SE1 DSN-1", StringComparison.Ordinal) && t.Contains("Mine", StringComparison.Ordinal));
        said.ShouldContain(t => t.Contains("TIA-DSN1", StringComparison.Ordinal) && !t.Contains("SE1 TIA-DSN1", StringComparison.Ordinal), "a repo-relative id is unique and stays as it is");
        said.Count(t => t.Contains("on DE1", StringComparison.Ordinal)).ShouldBe(1, "the node is said once on its row, in one wording");
        said.ShouldNotContain(t => t.Contains("made on", StringComparison.Ordinal));
        said.ShouldContain("3 designs");
    }

    [Fact]
    public void WithOneNodeTheRowsAreAsTheyWere()
    {
        using var host = new Host(false);
        var chrome = host.Make(Se1);
        var said = Said(host.Nodes(chrome, PageData.DesignsFor("sample", Now)));
        said.ShouldNotContain(t => t.Contains("SE1 DSN-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APillNarrowsTheListToOneNodeAndTheCountFollows()
    {
        using var host = new Host(false);
        var chrome = host.Make();
        var fleet = new Fake();
        var reads = fleet.Reads(chrome.Nodes);
        await fleet.ReadAsync(reads);

        Said(host.Nodes(chrome, reads.Screen("test", Now, null).ShouldNotBeNull())).ShouldContain("2 designs");
        chrome.Nodes.Pick(De1.Key, InputModifier.None);
        var said = Said(host.Nodes(chrome, reads.Screen("test", Now, null).ShouldNotBeNull()));
        said.ShouldContain("1 design");
        said.ShouldContain(t => t.Contains("Theirs", StringComparison.Ordinal));
        said.ShouldNotContain(t => t.Contains("Mine", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task AnotherNodesDesignOpensPlaysAndChatsAndAMessageGoesToItsNodeOnly(bool terminal)
    {
        using var host = new Host(terminal);
        var chrome = host.Make();
        var fleet = new Fake();
        var reads = fleet.Reads(chrome.Nodes);
        reads.Follow(chrome.Designs, null, () => { });
        var key = $"{De1.Key}/DSN-1";
        var page = PageData.DesignsFor("sample", Now).Open.ShouldNotBeNull() with { Node = De1 };
        var screen = TwoNodes(open: page);
        await PageData.OpenDesignChat(chrome.Designs, key, PageData.DesignChatPage());
        chrome.Designs.OpenId.ShouldBe(key);

        var said = Said(host.Nodes(chrome, screen));
        said.ShouldContain("Chat with the designer");
        said.ShouldContain(t => t.Contains("Home", StringComparison.Ordinal), "its prototype's screens are drawn");
        said.ShouldContain(t => t.Contains("DE1 DSN-1", StringComparison.Ordinal), "the first row names the node with the id");

        chrome.Designs.Chat.OnSend = null;
        reads.Follow(chrome.Designs, null, () => { });
        (await chrome.Designs.Chat.OnSend.ShouldNotBeNull()("make it blue")).ShouldBeNull();
        fleet.Far.Select(c => c.Verb).ShouldContain(Verbs.DesignSay);
        fleet.Far.Where(c => c.Verb == Verbs.DesignSay).ShouldAllBe(c => c.Target == Verbs.DesignTarget("DSN-1"));
        fleet.Here.Where(c => c.Verb == Verbs.DesignSay).ShouldBeEmpty("nothing of DE1's design goes to this node");
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task WithTheOwnerAwayAnOpenDesignStaysAsLastReadSaysSoAndSendsNothing(bool terminal)
    {
        using var host = new Host(terminal);
        var chrome = host.Make();
        var fleet = new Fake();
        var reads = fleet.Reads(chrome.Nodes);
        reads.Follow(chrome.Designs, null, () => { });
        chrome.Nodes.Down = new Dictionary<string, DateTimeOffset?> { [De1.Key] = Now.AddMinutes(-7) };
        var key = $"{De1.Key}/DSN-1";
        var page = PageData.DesignsFor("sample", Now).Open.ShouldNotBeNull() with { Node = De1 };
        await PageData.OpenDesignChat(chrome.Designs, key, PageData.DesignChatPage());
        reads.Follow(chrome.Designs, null, () => { });

        var said = Said(host.Nodes(chrome, TwoNodes(away: true, open: page)));
        said.ShouldContain(t => t.Contains("DE1 is away since", StringComparison.Ordinal));
        said.ShouldContain(t => t.Contains("Home", StringComparison.Ordinal), "the page stays as last read");
        (await chrome.Designs.Chat.OnSend.ShouldNotBeNull()("hello")).ShouldNotBeNull().ShouldContain("DE1 is away");
        fleet.Far.ShouldBeEmpty();
        fleet.Here.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public void AnAwayNodesDesignsStayListedUnderALineNamingItAndNoDesignsYetIsNotSaid(bool terminal)
    {
        using var host = new Host(terminal);
        var chrome = host.Make();
        DesignNodeNote[] notes = [new(De1, "DE1 is not answering; its designs are as last read", Now.AddMinutes(-7))];
        var said = Said(host.Nodes(chrome, TwoNodes(notes, away: true)));
        said.ShouldContain(t => t.Contains("DE1 is not answering", StringComparison.Ordinal) && t.Contains("since " + PageTime.Text(Now.AddMinutes(-7)), StringComparison.Ordinal));
        said.ShouldContain(t => t.Contains("Theirs", StringComparison.Ordinal) || t.Contains("DE1 DSN-1", StringComparison.Ordinal));
        said.ShouldContain(t => t.Contains("as last read", StringComparison.Ordinal) && t.Contains("on DE1", StringComparison.Ordinal));
        said.ShouldNotContain(t => t.Contains("No designs yet", StringComparison.Ordinal));

        // Nothing listed and a node unread: still not 'No designs yet'; with every node answering and none, it is.
        var unread = new DesignsScreen([], "test", Now) { Lines = [], Notes = notes };
        Said(host.Nodes(chrome, unread)).ShouldNotContain(t => t.Contains("No designs yet", StringComparison.Ordinal));
        Said(host.Nodes(chrome, new DesignsScreen([], "test", Now))).ShouldContain(t => t.Contains("No designs yet", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public void WithNoGrantTheLineSaysToConnectAndHasTheButton(bool terminal)
    {
        using var host = new Host(terminal);
        var chrome = host.Make();
        NodeMark? asked = null;
        chrome.Designs.OnConnect = node =>
        {
            asked = node;
            return Task.FromResult<string?>(null);
        };
        var screen = TwoNodes([new DesignNodeNote(De1, DesignNodeReads.NoGrant(De1))]);
        Said(host.Nodes(chrome, screen)).ShouldContain(t => t.Contains("Connect to DE1", StringComparison.Ordinal));

        host.Hits(chrome, screen).Single(h => h.Action == $"designs:connect:{De1.Where}").Press();
        asked.ShouldBe(De1);
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public void ARefusedGrantOrATooOldNodeSaysWhatToDoWithoutTheButtonWhereNoneHelps(bool terminal)
    {
        using var host = new Host(terminal);
        var chrome = host.Make();
        chrome.Designs.OnConnect = _ => Task.FromResult<string?>(null);
        var refused = TwoNodes([new DesignNodeNote(De1, DesignNodeReads.Refused(De1))]);
        host.Hits(chrome, refused).ShouldContain(h => h.Action == $"designs:connect:{De1.Where}");
        var old = TwoNodes([new DesignNodeNote(De1, DesignNodeReads.TooOld(De1))]);
        Said(host.Nodes(chrome, old)).ShouldContain(t => t.Contains("has to be updated", StringComparison.Ordinal));
        host.Hits(chrome, old).ShouldNotContain(h => h.Action == $"designs:connect:{De1.Where}");
    }

    [Theory]
    [InlineData(480)]
    [InlineData(1280)]
    [InlineData(1900)]
    public void LongTitlesAndNodeNamesOverlapNothingAndAreNeverCutSilently(int width)
    {
        var far = new NodeMark("10.0.0.9:47731", "10.0.0.9:47731", LongNode, false);
        using var host = new Host(false);
        var chrome = host.Make(Se1, far);
        DesignNodeNote[] notes = [new(far, $"{LongNode} is not answering; its designs are as last read", Now.AddMinutes(-7)), new(De1, DesignNodeReads.NoGrant(De1))];
        chrome.Designs.OnConnect = _ => Task.FromResult<string?>(null);
        var arranged = host.Px(chrome, TwoNodes(notes, away: true, title: LongTitle, far: far), width);
        TextOverlap.Faults(arranged).ShouldBeEmpty();
    }

    [Fact]
    public void TheListsFrameWithManyRowsIsMeasured()
    {
        using var host = new Host(false);
        var chrome = host.Make();
        var rows = Enumerable.Range(0, 200).Select(i => Row($"DSN-{i}", $"Design {i}", i)).ToArray();
        var lines = rows.Select((r, i) => new DesignLine(r, i % 2 == 0 ? Se1 : De1)).ToArray();
        var screen = new DesignsScreen(rows, "test", Now) { Lines = lines };
        host.Px(chrome, screen);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 5; i++)
        {
            host.Px(chrome, screen);
        }
        var ms = watch.Elapsed.TotalMilliseconds / 5;
        Keep("designs-fleet-frame-ms.txt", System.Text.Encoding.UTF8.GetBytes($"{ms:F1} ms per arranged frame, 200 rows, 2 nodes\n"));
        ms.ShouldBeLessThan(1000);
    }

    // ---- Captures ----

    private static void Keep(string name, byte[] bytes)
    {
        if (Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts)
        {
            Directory.CreateDirectory(artifacts);
            File.WriteAllBytes(Path.Combine(artifacts, name), bytes);
        }
    }

    [Theory]
    [InlineData("narrow", 480, false)]
    [InlineData("wide", 1280, false)]
    [InlineData("narrow", 480, true)]
    [InlineData("wide", 1280, true)]
    public void CapturesOfTheFleetListAndAnotherNodesDesignInPilotGui(string size, int width, bool night)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var folder = Path.Combine(Path.GetTempPath(), $"pilot-fleet-designs-{Guid.NewGuid():N}");
        try
        {
            var page = PageData.DesignsFor("sample", Now).Open.ShouldNotBeNull() with { Node = De1 };
            DesignNodeNote[] notes = [new(De1, DesignNodeReads.NoGrant(De1))];
            foreach (var (name, screen, open) in new[] { ("list", TwoNodes(notes), (string?)null), ("open", TwoNodes(open: page), $"{De1.Key}/DSN-1") })
            {
                var png = Path.Combine(folder, $"{name}-{size}.png");
                SessionsCapture.Write(new SessionsScreen([], "test", Now), png, width, 900, page: PilotPage.Designs, designs: screen, openDesign: open, night: night, nodes: [Se1, De1]);
                File.Exists(png).ShouldBeTrue();
                Keep($"fleet-designs-{name}-pilot-gui-{size}-{(night ? "night" : "day")}.png", File.ReadAllBytes(png));
            }
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(100, 30)]
    [InlineData(160, 44)]
    public async Task CapturesOfTheFleetListInPilotTui(int columns, int rows)
    {
        using var host = new Host(true, columns, rows);
        var chrome = host.Make();
        var cells = host.Cells(chrome, TwoNodes([new DesignNodeNote(De1, DesignNodeReads.NoGrant(De1))]));
        var text = CellLayout.Describe(cells) + "\n" + string.Join("\n", Said(cells.Select(a => a.Node)));
        text.ShouldContain("DE1 DSN-1");
        Keep($"fleet-designs-list-pilot-tui-{columns}x{rows}.txt", System.Text.Encoding.UTF8.GetBytes(text));

        // Another node's design, open (the Done-when of the designs page): kept beside the list.
        var page = PageData.DesignsFor("sample", Now).Open.ShouldNotBeNull() with { Node = De1 };
        await PageData.OpenDesignChat(chrome.Designs, $"{De1.Key}/DSN-1", PageData.DesignChatPage());
        var openCells = host.Cells(chrome, TwoNodes(open: page));
        var openText = CellLayout.Describe(openCells) + "\n" + string.Join("\n", Said(openCells.Select(a => a.Node)));
        openText.ShouldContain("Home");
        Keep($"fleet-designs-open-pilot-tui-{columns}x{rows}.txt", System.Text.Encoding.UTF8.GetBytes(openText));
    }

    /// <summary>Two fake nodes answering through the Send seams, on the real clock, with no socket.</summary>
    private sealed class Fake
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<CommandRequest> Here = [];
        public readonly System.Collections.Concurrent.ConcurrentQueue<CommandRequest> Far = [];
        private readonly SemaphoreSlim _redrawn = new(0);

        private static CommandResult Result(CommandRequest c) => new() { Seq = 1, Verb = c.Verb, Target = c.Target, Who = c.Who ?? "", Ok = true };

        public DesignReads Reads(NodeFilter filter) => new(null, "gui", () => _redrawn.Release())
        {
            Filter = filter,
            Send = (c, _) =>
            {
                Here.Enqueue(c);
                return Task.FromResult(ResponseEnvelope<CommandResult>.Ok(Result(c) with { Designs = new DesignList { Rows = [Row("DSN-1", "Mine", 3)] } }));
            },
            SenderFor = _ => (c, _) =>
            {
                Far.Enqueue(c);
                return Task.FromResult(ResponseEnvelope<CommandResult>.Ok(Result(c) with { Designs = new DesignList { Rows = [Row("DSN-1", "Theirs", 1)] } }));
            },
        };

        public async Task ReadAsync(DesignReads reads)
        {
            reads.AskList(force: true);
            await _redrawn.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await _redrawn.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Here.Clear();
            Far.Clear();
        }
    }
}
