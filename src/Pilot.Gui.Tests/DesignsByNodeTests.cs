using DIR.Lib;
using DIR.Lib.Notifications;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1164: everything outside the Designs page that looks a design up by its id asks which node it is on, now that the window holds several nodes' designs. A DSN-1 on each of two nodes (SE1,
/// this window's, and DE1): a version published on one raises one toast naming its node and its click opens that node's design; a design listed by its maker and by a mirror raises one toast;
/// a flight of one node built from its DSN-1 is compared with that node's design only, on the Flights page and in the Designs list; a size chosen for one node's DSN-1 does not change the
/// other's, and the sizes a gui-settings.json saved before the fleet was read still apply to this node's designs. In memory, on the CPU, no process.
/// </summary>
public sealed class DesignsByNodeTests
{
    private static readonly DateTimeOffset Now = PageData.Now;
    private static readonly NodeMark Se1 = new("node.sock", "node.sock", "SE1", true);
    private static readonly NodeMark De1 = new("10.0.0.9:47731", "10.0.0.9:47731", "DE1", false);
    private static readonly string De1Dsn1 = DesignKeys.Of(De1, "DSN-1");

    private static DesignRow Row(string id, int versions, string title = "A design", string? repoId = null, string? madeOn = null) =>
        new() { Id = id, RepoId = repoId, Repo = repoId is null ? null : "SharpAstro/tianwen", Title = title, Current = versions, Versions = versions, At = Now.AddHours(-1), MadeOn = madeOn,
            IssueRepo = repoId is null ? null : "SharpAstro/tianwen", IssueNumber = repoId is null ? null : 1 };

    private static DesignsScreen Screen(params DesignLine[] lines) => new([.. lines.Where(l => l.Node is null or { Here: true }).Select(l => l.Row)], "test", Now) { Lines = lines };

    private sealed class Window : IDisposable
    {
        public RgbaImageRenderer Renderer { get; } = new(1280, 900);
        public PilotChrome<RgbaImage> Chrome { get; }

        public Window()
        {
            Chrome = new PilotChrome<RgbaImage>(Renderer, new SessionsView<RgbaImage>(Renderer)) { FontPath = SessionsCapture.FontPath };
            Chrome.Notifications.Open = false;
            Chrome.Show(PilotPage.Home);
        }

        public List<Notification> Fading() => [.. Chrome.Notifications.Toasts.Toasts.Where(t => t.Notification.Kind == NotificationKind.Fading).Select(t => t.Notification)];

        public void Dispose() => Renderer.Dispose();
    }

    [Fact]
    public void AVersionPublishedOnOneNodeRaisesOneToastNamingItAndItsClickOpensThatNodesDesign()
    {
        using var w = new Window();
        DesignsScreen At(int mine, int theirs) => Screen(new DesignLine(Row("DSN-1", theirs, "Theirs"), De1), new DesignLine(Row("DSN-1", mine, "Mine"), Se1));
        w.Chrome.ObserveEvents(null, null, At(1, 1), Now);
        w.Chrome.ObserveEvents(null, null, At(1, 2), Now.AddSeconds(1));

        var toast = w.Fading().ShouldHaveSingleItem();
        toast.Title.ShouldBe("DSN-1 v2 published");
        toast.Source.ShouldBe("DE1", "the toast names the node the version was published on");

        w.Chrome.PressNotification(new NotificationHit(NotificationPart.Toast, toast.Id)).ShouldBeTrue();
        w.Chrome.Page.ShouldBe(PilotPage.Designs);
        w.Chrome.Designs.OpenId.ShouldBe(De1Dsn1, "the click opens DE1's DSN-1, not this node's");

        // This node's DSN-1 is the bare id, so what opened it before still does.
        w.Chrome.ObserveEvents(null, null, At(2, 2), Now.AddSeconds(2));
        var mine = w.Fading().ShouldHaveSingleItem();
        mine.Source.ShouldBe("SE1");
        w.Chrome.Show(PilotPage.Home);
        w.Chrome.PressNotification(new NotificationHit(NotificationPart.Toast, mine.Id)).ShouldBeTrue();
        w.Chrome.Designs.OpenId.ShouldBe("DSN-1");
    }

    [Fact]
    public void ADesignListedByItsMakerAndByAMirrorRaisesOneToastAndANodeComingBackRaisesNone()
    {
        using var w = new Window();
        // One design with a repo, as its maker (DE1) lists it and as this node mirrors it: the merged list holds one row of it.
        DesignsScreen Maker(int versions) => Screen(new DesignLine(Row("DSN-4", versions, repoId: "TIA-DSN1"), De1));
        DesignsScreen Mirror(int versions) => Screen(new DesignLine(Row("DSN-9", versions, repoId: "TIA-DSN1", madeOn: "DE1"), Se1) { Away = true });
        var merged = DesignFleet.Merge(
        [
            (Se1, Se1, new NodeDesigns([Row("DSN-9", 3, repoId: "TIA-DSN1", madeOn: "DE1")], null, null)),
            (De1, De1, new NodeDesigns([Row("DSN-4", 3, repoId: "TIA-DSN1")], null, null)),
        ]);
        merged.ShouldHaveSingleItem("listed twice is one row");

        w.Chrome.ObserveEvents(null, null, Maker(2), Now);
        w.Chrome.ObserveEvents(null, null, Maker(3), Now.AddSeconds(1));
        w.Fading().ShouldHaveSingleItem("one design, one toast");

        // DE1 goes away: its row is the mirror's now, already at v3. Nothing was published, so nothing is said.
        w.Chrome.ObserveEvents(null, null, Mirror(3), Now.AddSeconds(2));
        w.Fading().Count.ShouldBe(1);
        // DE1 comes back with the same version: nothing again.
        w.Chrome.ObserveEvents(null, null, Maker(3), Now.AddSeconds(3));
        w.Fading().Count.ShouldBe(1);
        // DE1 publishes v4 while listed by its maker: one more toast. Then it goes away again: the mirror's row is still at v3, and that is no second v4 toast.
        w.Chrome.ObserveEvents(null, null, Maker(4), Now.AddSeconds(4));
        w.Fading().Count.ShouldBe(2);
        w.Chrome.ObserveEvents(null, null, Mirror(3), Now.AddSeconds(5));
        w.Fading().Count.ShouldBe(2, "the hidden key's old version raises nothing");
        // DE1 comes back at v4, already announced while the mirror lagged at v3: nothing. Then v5 is one more toast.
        // Told by title, not by count: the first (v3) toast fades by the time v5 is published.
        w.Chrome.ObserveEvents(null, null, Maker(4), Now.AddSeconds(5.5));
        w.Fading().Count(t => t.Title.Contains("v4")).ShouldBe(1, "a version already announced is not announced again when the maker comes back");
        w.Chrome.ObserveEvents(null, null, Maker(5), Now.AddSeconds(6));
        w.Fading().Count(t => t.Title.Contains("v4")).ShouldBe(1, "v4 is still announced once");
        w.Fading().Count(t => t.Title.Contains("v5")).ShouldBe(1);
    }

    [Fact]
    public void ANodeAnsweringForTheFirstTimeRaisesNothingByItself()
    {
        var watch = new PilotEventWatch();
        watch.Observe(null, null, Screen(new DesignLine(Row("DSN-1", 1), Se1))).ShouldBeEmpty("the first look only learns");
        watch.Observe(null, null, Screen(new DesignLine(Row("DSN-1", 1), Se1), new DesignLine(Row("DSN-1", 5), De1))).ShouldBeEmpty("DE1's DSN-1 is new to the window, not published");
        watch.Observe(null, null, Screen(new DesignLine(Row("DSN-1", 1), Se1), new DesignLine(Row("DSN-1", 6), De1))).ShouldHaveSingleItem().Node.ShouldBe("DE1");
    }

    private static FlightRow FlightBuiltFrom(string id, int version, string code = "PIL9") =>
        PageData.BehindFlight() with { Code = code, Designs = [new FlightDesignRow { Id = id, Version = version }] };

    [Fact]
    public void AFlightOfOneNodeIsComparedWithThatNodesDesignOnly()
    {
        DesignLine[] lines = [new(Row("DSN-1", 4, "Theirs"), De1), new(Row("DSN-1", 2, "Mine"), Se1)];
        var flight = FlightBuiltFrom("DSN-1", 2);

        DesignVersionNotice.For(flight, lines, Se1).ShouldBeEmpty("SE1's DSN-1 is at v2, which the flight builds; DE1's v4 is another design");
        DesignVersionNotice.For(flight, lines, null).ShouldBeEmpty("a flight of this window's node is SE1's, as one with no node mark is");
        var newer = DesignVersionNotice.For(flight, lines, De1).ShouldHaveSingleItem();
        (newer.Now, newer.Built).ShouldBe((4, 2));
    }

    [Fact]
    public void ARepoRelativeIdMayBeFoundOnAnyNode()
    {
        DesignLine[] lines = [new(Row("DSN-7", 3, repoId: "TIA-DSN3"), De1)];
        var flight = FlightBuiltFrom("TIA-DSN3", 1);
        DesignVersionNotice.For(flight, lines, Se1).ShouldHaveSingleItem().Now.ShouldBe(3);
        DesignVersionNotice.For(FlightBuiltFrom("DSN-7", 1), lines, Se1).ShouldBeEmpty("the local key of another node's design names nothing here");
    }

    [Fact]
    public void TheDesignsListSaysBuiltOnlyBesideTheDesignOfTheNodeTheFlightIsOn()
    {
        var flights = new[] { FlightBuiltFrom("DSN-1", 2) };
        var mine = new DesignLine(Row("DSN-1", 2), Se1);
        var theirs = new DesignLine(Row("DSN-1", 4), De1);
        DesignVersionNotice.BuiltText(mine, flights).ShouldBe("built in v2 (PIL9)");
        DesignVersionNotice.BuiltText(theirs, flights).ShouldBe("v4 not built yet");

        DesignReads.BuiltOf(flights, mine.Row, 2, null).Select(f => f.Code).ShouldBe(["PIL9"]);
        DesignReads.BuiltOf(flights, theirs.Row, 2, De1).ShouldBeEmpty();

        var named = new[] { FlightBuiltFrom("TIA-DSN3", 2) };
        DesignVersionNotice.BuiltText(new DesignLine(Row("DSN-7", 3, repoId: "TIA-DSN3"), De1), named).ShouldBe("built in v2 (PIL9), v3 not built yet");
    }

    [Fact]
    public void TheFlightsPageSaysNewerOnlyForTheFlightsOwnNodesDesign()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        using var w = new Window();
        w.Chrome.WithoutScrollBars();
        w.Chrome.Show(PilotPage.Flights);
        w.Chrome.Flights.DesignLines = [new DesignLine(Row("DSN-1", 4), De1), new DesignLine(Row("DSN-1", 1), Se1)];
        var screen = PageData.BehindFlights();
        var onDe1 = screen with { Lines = [.. screen.Lines.Select(l => l with { Node = De1 })] };

        Said(w, onDe1).ShouldContain("DSN-1 is now v4; this flight builds v1");
        Said(w, screen).ShouldNotContain("DSN-1 is now v4; this flight builds v1");
    }

    private static List<string> Said(Window w, FlightsScreen screen)
    {
        var flights = w.Chrome.Flights;
        flights.Tree(screen);
        flights.OpenDetail("PIL1185");
        return SentenceRuns.Texts(Layout.Engine.Arrange(flights.Tree(screen), new Rect<float>(0, 0, 1280, 900), new PixelMeasureContext<RgbaImage>(w.Renderer, SessionsCapture.FontPath, 1f)).Select(a => a.Node));
    }

    [Fact]
    public void ASizeChosenForOneNodesDesignDoesNotChangeTheOthers()
    {
        using var w = new Window();
        var designs = w.Chrome.Designs;
        designs.Open("DSN-1");
        var before = designs.Choice;
        designs.PickTarget("Phone").ShouldBeTrue();
        var phone = designs.Choice;
        phone.ShouldNotBe(before);

        designs.Open(De1Dsn1);
        designs.Choice.ShouldBe(before, "DE1's DSN-1 is another design: the size chosen for SE1's does not reach it");
        designs.PickTarget("Desktop").ShouldBeTrue();
        designs.Open("DSN-1");
        designs.Choice.ShouldBe(phone, "and its choice did not change this node's");

        designs.SnapshotTargets().Keys.Order(StringComparer.Ordinal).ShouldBe([De1Dsn1, "DSN-1"]);
    }

    [Fact]
    public void TheSizesSavedBeforeTheFleetWasReadStillApplyToThisNodesDesigns()
    {
        var folder = Directory.CreateTempSubdirectory("pilot-designs-by-node-").FullName;
        var path = Path.Combine(folder, "gui-settings.json");
        try
        {
            // As today's file keeps them: by the bare id, a target and a frame size.
            File.WriteAllText(path, """{ "designTargets": { "DSN-1": { "name": "Phone", "swapped": false } }, "frameSizes": { "DSN-1": { "0.0": { "size": "Phone", "swapped": false } } } }""");
            using var file = GuiSettingsFile.Open(path);
            using var w = new Window();
            w.Chrome.KeepColumnWidths(file, () => { });

            w.Chrome.Designs.Open("DSN-1");
            w.Chrome.Designs.Choice.Name.ShouldBe("Phone", "the bare id is this node's key");
            w.Chrome.Designs.Open(De1Dsn1);
            w.Chrome.Designs.Choice.Name.ShouldNotBe("Phone", "another node's DSN-1 has none of this node's choices");
            w.Chrome.Designs.SnapshotFrameSizes().Keys.ShouldBe(["DSN-1"]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
