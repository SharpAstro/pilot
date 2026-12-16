using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// pilot-gui --capture --page designs: the Designs page drawn from the designs a capture is given (read from the live node, or the sample's), the list and an
/// open design with its chat, on the CPU with no display. The text overlap check runs over both frames.
/// </summary>
public sealed class DesignsCaptureTests
{
    private static readonly DateTimeOffset Now = PageData.Now;

    private static string Capture(string name, int width, int height, string? open, ChatPage? chat, out string dump, DesignsScreen? screen = null)
    {
        // Captures read the same on DE1 and CI: times in UTC.
        PageTime.Zone = TimeZoneInfo.Utc;
        var folder = Path.Combine(Path.GetTempPath(), $"pilot-designs-capture-{Guid.NewGuid():N}");
        var png = Path.Combine(folder, name + ".png");
        var rows = SessionsCapture.Write(new SessionsScreen([], "test", Now), png, width, height, page: PilotPage.Designs, designs: screen ?? PageData.DesignsFor("sample", Now), openDesign: open, designChat: chat);
        dump = File.ReadAllText(rows);
        File.Exists(png).ShouldBeTrue();
        // The CPU capture is left for the PR when a pilot run job gives a place for it.
        if (Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts)
        {
            Directory.CreateDirectory(artifacts);
            File.Copy(png, Path.Combine(artifacts, $"{Environment.GetEnvironmentVariable("PILOT_CAPTURE_TAG") ?? "after"}-{name}.png"), overwrite: true);
        }
        return folder;
    }

    [Fact]
    public void ACaptureOfTheDesignsPageListsTheDesignsItIsGiven()
    {
        var folder = Capture("designs-list", 1600, 900, null, null, out var dump);
        try
        {
            dump.ShouldContain("DSN-1 | Design 0 | v2");
            dump.ShouldContain("DSN-3 | Design 2 | v2");
            dump.ShouldNotContain("no designs read");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // Named for what it proves: the dump's design lines and a page that renders. That the chat's entries are drawn is
    // TheChatOfAnOpenCaptureIsTheFeedsEntriesAndThePageHasNoTextOverlap's (the review of #1161).
    [Fact]
    public void ACaptureOfAnOpenDesignNamesItsDesignAndVersionAndRenders()
    {
        var chat = PageData.DesignChatPage();
        var folder = Capture("design-open", 1600, 900, "DSN-1", chat, out var dump);
        try
        {
            dump.ShouldContain("DSN-1 Design 0");
            dump.ShouldContain("version v2");

            using var renderer = new RgbaImageRenderer(1600, 900);
            var view = SessionsCapture.Render(renderer, new SessionsScreen([], "test", Now), page: PilotPage.Designs, designs: PageData.DesignsFor("sample", Now), openDesign: "DSN-1", designChat: chat);
            view.ShouldNotBeNull();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void TheChatOfAnOpenCaptureIsTheFeedsEntriesAndThePageHasNoTextOverlap()
    {
        var chat = PageData.DesignChatPage();
        using var renderer = new RgbaImageRenderer(1600, 900);
        using var accent = Pilot.Ui.Palette.StandardForCapture(null);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Show(PilotPage.Designs);
        var screen = PageData.DesignsFor("sample", Now);
        foreach (var open in new string?[] { null, "DSN-1" })
        {
            if (open is not null)
            {
                chrome.Designs.Chat.Hold(chat);
                chrome.Designs.Open(open);
                chrome.Designs.Chat.Close();
                chrome.Designs.Chat.Hold(chat);
                chrome.Designs.Chat.Entries.Count.ShouldBe(chat.Entries.Length);
            }
            var arranged = Layout.Engine.Arrange(chrome.Designs.Tree(screen), new Rect<float>(0, 0, 1600, 900), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
            TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        }
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(2880, 1620)]
    public void AFrameIsFittedInsideItsWellAndTheWholePageIsCapturedOnABigWindow(int width, int height)
    {
        var screen = PageData.TargetsDesigns(Now, doc =>
        {
            doc.Remove("targets");
            doc["width"] = 720;
            doc["height"] = 480;
        });
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        using var accent = Pilot.Ui.Palette.StandardForCapture(null);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.Show(PilotPage.Designs);
        chrome.Designs.Open("DSN-7");
        var data = PageData.For("sample");
        chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, height), data.Machines, null, data.Spend, screen);

        chrome.Designs.Surface.Width.ShouldBe(720);
        var arranged = Layout.Engine.Arrange(chrome.Designs.Tree(screen), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        var rect = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Fill { Key: "design-frame:0:0" } }).Bounds;
        var size = chrome.Designs.PlayerOf().ShouldNotBeNull().DesignSize;
        size.Width.ShouldBe(720f);
        // The frame is the design's size scaled to its well, never wider than the well's rectangle and never taller.
        var frame = chrome.Designs.FrameRectOf().ShouldNotBeNull();
        frame.Width.ShouldBeLessThanOrEqualTo(rect.Width);
        frame.Height.ShouldBeLessThanOrEqualTo(rect.Height);
        (frame.Width / frame.Height).ShouldBe(720f / 480f, 0.02f);
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();

        var folder = Path.Combine(Path.GetTempPath(), $"pilot-design-own-{Guid.NewGuid():N}");
        // Captures read the same on DE1 and CI: times in UTC, as Capture draws them.
        PageTime.Zone = TimeZoneInfo.Utc;
        try
        {
            var png = Path.Combine(folder, "own.png");
            SessionsCapture.Write(new SessionsScreen([], "test", Now), png, width, height, page: PilotPage.Designs, designs: screen, openDesign: "DSN-7");
            File.Exists(png).ShouldBeTrue();
            // Kept for the PR: in the job's artifacts when a pilot run job gives a place for them, else beside the test build.
            var artifacts = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } given ? given : Path.Combine(AppContext.BaseDirectory, "design-own-size");
            Directory.CreateDirectory(artifacts);
            File.Copy(png, Path.Combine(artifacts, $"{Environment.GetEnvironmentVariable("PILOT_CAPTURE_TAG") ?? "after"}-design-own-size-{width}.png"), overwrite: true);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// PIL1166: the 1920 x 1080 fixture design at Phone and Tablet on the owner's two window sizes. Each frame is written as a PNG (to PILOT_JOB_ARTIFACTS when a job gives
    /// one, else a temp folder that is deleted), the player paints no pixel outside its frame, and the page holds pilot's own size readout once.
    /// </summary>
    [Theory]
    [InlineData("Phone", 1920, 1080)]
    [InlineData("Tablet", 1920, 1080)]
    [InlineData("Phone", 2880, 1620)]
    [InlineData("Tablet", 2880, 1620)]
    public void ThePlayedPrototypeStaysInsideItsFrameAndThePageHoldsOneSizeReadout(string target, int width, int height)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var screen = PageData.WideDesigns(Now);
        var blankScreen = PageData.WideDesigns(Now, blank: true);
        var data = PageData.For("sample");

        byte[] Paint(bool blank, out PilotChrome<RgbaImage> chromeOut, out Layout.Node.Leaf[] leaves, out RgbaImageRenderer rendererOut)
        {
            var renderer = new RgbaImageRenderer((uint)width, (uint)height);
            using var accent = Pilot.Ui.Palette.StandardForCapture(null);
            var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
            chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
            chrome.Show(PilotPage.Designs);
            chrome.Designs.Open("DSN-7");
            chrome.Designs.PickTarget(target).ShouldBeTrue();
            chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, height), data.Machines, null, data.Spend, blank ? blankScreen : screen);
            var arranged = Layout.Engine.Arrange(chrome.Designs.Tree(screen), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
            leaves = [.. arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>()];
            chromeOut = chrome;
            rendererOut = renderer;
            return [.. renderer.Surface.Pixels];
        }

        var with = Paint(false, out var chrome, out var leaves, out var renderer);
        using (renderer)
        {
            var frame = chrome.Designs.FrameClipOf() ?? throw new InvalidOperationException("no frame was painted");
            var surface = chrome.Designs.Surface;

            // The capture, kept for the PR.
            var folder = Path.Combine(Path.GetTempPath(), $"pilot-design-clip-{Guid.NewGuid():N}");
            var kept = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } given ? given : folder;
            Directory.CreateDirectory(kept);
            try
            {
                File.WriteAllBytes(Path.Combine(kept, $"{Environment.GetEnvironmentVariable("PILOT_CAPTURE_TAG") ?? "after"}-design-clip-{target.ToLowerInvariant()}-{width}.png"), SharpAstro.Png.PngWriter.Encode(with, width, height));
            }
            finally
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }

            // The well's caption names the screen and the size it is played at, once.
            leaves.Select(l => l.Content).OfType<Layout.Content.Text>().Count(t => t.Value == $"Proposed design · Home · {surface.Name} {surface.Width} x {surface.Height}").ShouldBe(1);

            // The fixture's own label ('640 x 240 at 2x') is the player's: no pixel it paints lies outside the frame, so it is inside the frame or clipped away.
            var without = Paint(true, out _, out _, out var otherRenderer);
            using (otherRenderer)
            {
                var (escaped, _) = DesignPlayerClipTests.PixelsDifferingOutside(with, without, width, height, frame);
                escaped.ShouldBe(0, $"{target} at {width}: {escaped} pixels outside the frame {frame} are painted by the player");
            }
        }
    }

    // ---- Build this version (PIL1153) ----

    private static void Keep(string name, byte[] png)
    {
        // In the job's artifacts when a pilot run job gives a place for them, else beside the test build (kept for the PR).
        var artifacts = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } given ? given : Path.Combine(AppContext.BaseDirectory, "captures");
        Directory.CreateDirectory(artifacts);
        File.WriteAllBytes(Path.Combine(artifacts, name), png);
    }

    /// <summary>The page of a built version with its flight and PR, and of a design with no repo asking for one, in pilot-gui at a narrow, a wide and a big window: PNGs for the PR, and the text overlap check passing.</summary>
    [Theory]
    [InlineData("built", 480, 900)]
    [InlineData("built", 1280, 900)]
    [InlineData("built", 1920, 1080)]
    [InlineData("ask-repo", 480, 900)]
    [InlineData("ask-repo", 1280, 900)]
    [InlineData("ask-milestone", 1280, 900)]
    public void ABuiltVersionAndTheBuildQuestionAreCapturedInPilotGuiWithNoTextOverlap(string state, int width, int height)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var screen = state == "built"
            ? PageData.BuildableDesigns(Now, repo: true, idea: false, flight: FlightState.Flying, longNames: true)
            : PageData.BuildableDesigns(Now, repo: state == "ask-milestone", idea: state == "ask-milestone", flight: null, longNames: true);
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        using var accent = Pilot.Ui.Palette.StandardForCapture(null);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.Show(PilotPage.Designs);
        chrome.Designs.OnBuild = (_, _, _, _) => { };
        chrome.Designs.Open("DSN-1");
        var data = PageData.For("sample");
        var bounds = new RectF32(0, 0, width, height);
        chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, bounds, data.Machines, null, data.Spend, screen);
        if (state != "built")
        {
            chrome.Designs.Build().ShouldBeFalse("the question is asked before anything is sent");
            chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, bounds, data.Machines, null, data.Spend, screen);
        }
        var arranged = Layout.Engine.Arrange(chrome.Designs.Tree(screen), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty($"{state} at {width}");
        Keep($"after-design-build-{state}-pilot-gui-{width}.png", SharpAstro.Png.PngWriter.Encode([.. renderer.Surface.Pixels], width, height));
    }

    /// <summary>The same states in pilot-tui at the terminal sizes of the sweep, as pictures of the cells.</summary>
    [Theory]
    [InlineData("built", 80, 24)]
    [InlineData("built", 100, 30)]
    [InlineData("built", 160, 44)]
    [InlineData("ask-repo", 80, 24)]
    [InlineData("ask-repo", 100, 30)]
    [InlineData("ask-milestone", 100, 30)]
    public void ABuiltVersionAndTheBuildQuestionAreCapturedInPilotTui(string state, int columns, int rows)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var screen = state == "built"
            ? PageData.BuildableDesigns(Now, repo: true, idea: false, flight: FlightState.Flying, longNames: true)
            : PageData.BuildableDesigns(Now, repo: state == "ask-milestone", idea: state == "ask-milestone", flight: null, longNames: true);
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
        chrome.WithoutScrollBars();
        chrome.Show(PilotPage.Designs);
        chrome.Designs.Terminal = (columns, rows);
        chrome.Designs.OnBuild = (_, _, _, _) => { };
        chrome.Designs.Open("DSN-1");
        var rail = TerminalRail.Tree(PilotPage.Designs, GlyphMode.Emoji, null, null, Now, _ => { }, null, columns);
        Layout.Node Tree() => chrome.Designs.Tree(screen);
        var arranged = TerminalFrame.Build(rail, Tree(), null, columns, rows, CellMeasureContext.PixelAuthored);
        if (state != "built")
        {
            chrome.Designs.Build().ShouldBeFalse();
            arranged = TerminalFrame.Build(rail, Tree(), null, columns, rows, CellMeasureContext.PixelAuthored);
        }
        var buffer = new CellBuffer { ColorMode = ColorMode.TrueColor };
        TerminalWireframeSweepTests.Record(arranged, columns, rows, buffer);
        var lines = Enumerable.Range(0, rows).Select(y => string.Concat(Enumerable.Range(0, columns).Select(x => buffer.BackAt(x, y).Glyph))).ToArray();
        var text = string.Join('\n', lines);
        text.ShouldContain(state == "built" ? "PIL1153" : "Which ");
        Keep($"after-design-build-{state}-pilot-tui-{columns}x{rows}.png", DesignsWaitingIdeasTests.Png(lines));
    }

    // ---- The design as a document (PIL1171) ----

    private static DesignsScreen PhoneAndTerminalSideBySide()
    {
        var sample = PageData.DesignsFor("sample", Now);
        var cell = new DesignCell("Home", "Shows the home screen as a phone and as a terminal, side by side.", [new DesignFrame("home", "Phone"), new DesignFrame("home", "80x24")], "Each frame keeps its own size.");
        return sample with { Open = sample.Open.ShouldNotBeNull() with { Doc = sample.Open.Doc.ShouldNotBeNull() with { Cells = [cell] } } };
    }

    /// <summary>A cell with two frames, a phone and a terminal, each with its own toolbar in its own well, at 1920 wide: one PNG for the PR and no text overlap.</summary>
    [Fact]
    public async Task APhoneFrameAndATerminalFrameSideBySideEachWithItsToolbarAreCapturedInPilotGui()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        const int width = 1920, height = 1080;
        var screen = PhoneAndTerminalSideBySide();
        using var renderer = new RgbaImageRenderer(width, height);
        using var accent = Pilot.Ui.Palette.StandardForCapture(null);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.Show(PilotPage.Designs);
        await PageData.OpenDesignChat(chrome.Designs, "DSN-1", PageData.DesignChatPage());
        var data = PageData.For("sample");
        chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, height), data.Machines, null, data.Spend, screen);

        chrome.Designs.Players.Count.ShouldBe(2);
        chrome.Designs.FrameCellsOf(0, 1).ShouldNotBeNull();
        var arranged = Layout.Engine.Arrange(chrome.Designs.Tree(screen), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f)).ToList();
        // The Switch carries its hit on its whole control and its track: one switch per frame is one distinct action.
        arranged.Select(a => a.Node.Hit).OfType<HitResult.ButtonHit>().Select(h => h.Action).Where(act => act.StartsWith("designs:frame-point:", StringComparison.Ordinal)).Distinct().Count().ShouldBe(2, "a toolbar for each frame");
        TextOverlap.Faults([.. arranged]).Select(f => f.Line).ShouldBeEmpty();
        Keep($"after-design-phone-and-terminal-pilot-gui-{width}.png", SharpAstro.Png.PngWriter.Encode([.. renderer.Surface.Pixels], width, height));
    }

    /// <summary>The same two frames in pilot-tui: the phone's cells and the terminal's 80 x 24 grid, each under a toolbar of its own, the overlap check passing.</summary>
    [Fact]
    public void APhoneFrameAndATerminalFrameSideBySideEachWithItsToolbarAreCapturedInPilotTui()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        const int columns = 200, rows = 60;
        var screen = PhoneAndTerminalSideBySide();
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
        chrome.WithoutScrollBars();
        chrome.Show(PilotPage.Designs);
        chrome.Designs.Terminal = (columns, rows);
        chrome.Designs.Open("DSN-1");
        var rail = TerminalRail.Tree(PilotPage.Designs, GlyphMode.Emoji, null, null, Now, _ => { }, null, columns);
        var arranged = TerminalFrame.Build(rail, chrome.Designs.Tree(screen), null, columns, rows, CellMeasureContext.PixelAuthored);
        chrome.Designs.Players.Count.ShouldBe(2);
        chrome.Designs.FrameCellsOf(0, 1).ShouldBe((80, 24));
        arranged.Select(a => a.Node.Hit).OfType<HitResult.ButtonHit>().Select(h => h.Action).Where(act => act.StartsWith("designs:frame-point:", StringComparison.Ordinal)).Distinct().Count().ShouldBe(2, "a toolbar for each frame");
        var buttons = string.Join("; ", arranged.Where(a => a.Node.Hit is HitResult.ButtonHit { Action: { } act } && act.StartsWith("designs:frame-", StringComparison.Ordinal)).Select(a => $"{((HitResult.ButtonHit)a.Node.Hit.ShouldNotBeNull()).Action}@{a.Bounds.X},{a.Bounds.Y} {a.Bounds.Width}x{a.Bounds.Height}"));
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty(buttons);
        var buffer = new CellBuffer { ColorMode = ColorMode.TrueColor };
        TerminalWireframeSweepTests.Record(arranged, columns, rows, buffer);
        var lines = Enumerable.Range(0, rows).Select(y => string.Concat(Enumerable.Range(0, columns).Select(x => buffer.BackAt(x, y).Glyph))).ToArray();
        Keep($"after-design-phone-and-terminal-pilot-tui-{columns}x{rows}.png", DesignsWaitingIdeasTests.Png(lines));
    }

    /// <summary>The design opened as a document in pilot-gui at the owner's two window sizes, with short and with long content: PNGs for the PR, the text overlap check passing, and every frame playing inside its own frame.</summary>
    [Theory]
    [InlineData("sample", 1920, 1080)]
    [InlineData("sample", 2880, 1620)]
    [InlineData("long", 1920, 1080)]
    [InlineData("long", 2880, 1620)]
    public async Task TheDesignDocumentIsCapturedInPilotGuiWithNoTextOverlap(string state, int width, int height)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var screen = PageData.DesignsFor(state, Now);
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        using var accent = Pilot.Ui.Palette.StandardForCapture(null);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.Show(PilotPage.Designs);
        await PageData.OpenDesignChat(chrome.Designs, "DSN-1", PageData.DesignChatPage(lengthen: state == "long"));
        var data = PageData.For("sample");
        chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, height), data.Machines, null, data.Spend, screen);

        chrome.Designs.Players.Count.ShouldBe(2);
        var frame = chrome.Designs.FrameRectOf(0, 0).ShouldNotBeNull();
        frame.Width.ShouldBeGreaterThan(0f);
        var arranged = Layout.Engine.Arrange(chrome.Designs.Tree(screen), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty($"{state} at {width}");
        Keep($"after-design-document-pilot-gui-{state}-{width}.png", SharpAstro.Png.PngWriter.Encode([.. renderer.Surface.Pixels], width, height));
    }

    /// <summary>The same document in pilot-tui at 100 x 30 and 160 x 44: the document scrolls in cells, each frame is the screen's own cells under its caption, and the sweep's checks pass.</summary>
    [Theory]
    [InlineData("many", 100, 30)]
    [InlineData("many", 160, 44)]
    [InlineData("long", 100, 30)]
    [InlineData("long", 160, 44)]
    public async Task TheDesignDocumentIsCapturedInPilotTuiAndPassesTheCellChecks(string state, int columns, int rows)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var buffer = new CellBuffer { ColorMode = ColorMode.TrueColor };
        var frame = await TerminalWireframeSweepTests.RecordCase("design page", state, columns, rows, buffer);
        var lines = Enumerable.Range(0, rows).Select(y => string.Concat(Enumerable.Range(0, columns).Select(x => buffer.BackAt(x, y).Glyph))).ToArray();
        var text = string.Join(Environment.NewLine, lines);
        // The long state's design has a title of the longest allowed length (#1183): its first words, then an ellipsis where the column ends.
        text.ShouldContain(state == "long" ? "Mw Wm" : "Design 0");
        var result = TerminalWireframeSweepTests.Check(frame);
        var known = TerminalWireframeSweepTests.Baseline.Where(b => b.Case == TerminalWireframeSweepTests.Key("design page", state, columns, rows)).ToList();
        TerminalWireframeSweepTests.Findings(result).Where(f => !known.Any(b => b.Rule == f.Rule && f.What.Contains(b.What, StringComparison.Ordinal))).ShouldBeEmpty($"{state} {columns}x{rows}:{Environment.NewLine}{CellWireframe.Describe(result)}{Environment.NewLine}{text}");
        Keep($"after-design-document-pilot-tui-{state}-{columns}x{rows}.png", DesignsWaitingIdeasTests.Png(lines));
    }

    // ---- PIL1191: the design page at the owner's two sizes, for a design like DSN-1 and for one with two cells ----

    private static DesignsScreen AcceptedDesign(bool twoCells)
    {
        // The prototype's screen "home" is 640 x 240, so a frame naming no size plays at that size.
        var screen = PageData.TargetsDesigns(Now, doc =>
        {
            doc.Remove("targets");
            doc["width"] = 640;
            doc["height"] = 240;
        });
        var notes = "- one frame, played at its own size\n- the **notes** are *Markdown*\n- `code` stays inline";
        DesignCell[] cells = twoCells
            ?
            [
                new DesignCell("Home", "Shows the home screen at its own size.", [new DesignFrame("home")], notes),
                new DesignCell("Settings", "Lists the settings of the app.", [new DesignFrame("settings")], "Opens from the gear on Home."),
            ]
            : [new DesignCell("Home", null, [new DesignFrame("home")], notes)];
        return screen with { Open = screen.Open.ShouldNotBeNull() with { Doc = new DesignDocument("Targets", twoCells ? "A home screen and a settings screen." : null, cells) } };
    }

    /// <summary>
    /// A design's bottom-docked bar (DSN-3's screens dock a 60 high bar at the bottom) is painted at the bottom of the played frame, inside it, at
    /// the design's own size: not under the frame (#1167 R1.8, seen in j6918's own-size captures). The bar's colour is read just inside the frame's
    /// bottom edge and the body's colour above it; nothing of the bar is drawn below the frame.
    /// </summary>
    [Fact]
    public void ABottomDockedBarIsPaintedAtTheFramesBottomEdgeInsideTheFrame()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        static System.Text.Json.Nodes.JsonObject Bar(string side, int size, string background) => new()
        {
            ["kind"] = "hstack", ["side"] = side, ["size"] = size, ["background"] = background,
            ["children"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["kind"] = "spacer", ["width"] = "star" }),
        };
        var screen = PageData.TargetsDesigns(Now, doc =>
        {
            doc.Remove("targets");
            doc["width"] = 1920;
            doc["height"] = 1080;
            var root = new System.Text.Json.Nodes.JsonObject
            {
                ["kind"] = "dock", ["background"] = "ContentBg",
                ["children"] = new System.Text.Json.Nodes.JsonArray(Bar("top", 52, "HeaderBg"), Bar("bottom", 60, "Accent"), new System.Text.Json.Nodes.JsonObject { ["kind"] = "vstack" }),
            };
            doc["screens"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["id"] = "home", ["title"] = "Home", ["root"] = root });
        });
        screen = screen with { Open = screen.Open.ShouldNotBeNull() with { Doc = new DesignDocument("Targets", null, [new DesignCell("Home", null, [new DesignFrame("home")], "")]) } };
        const int width = 1920, height = 1080;
        using var renderer = new RgbaImageRenderer(width, height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Show(PilotPage.Designs);
        chrome.Notifications.Open = false;
        chrome.Designs.Open("DSN-7");
        var data = PageData.For("sample");
        chrome.Render(data.Sessions, data.Flights, null, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, height), data.Machines, null, data.Spend, screen);
        Keep("after-design-bottom-bar-pilot-gui-1920.png", SharpAstro.Png.PngWriter.Encode(renderer.Surface.Pixels, width, height));

        var frame = chrome.Designs.FrameRectOf(0, 0).ShouldNotBeNull();
        var surface = chrome.Designs.FrameSurfaceOf(0, 0).ShouldNotBeNull();
        var perUnit = frame.Height / surface.Height;
        byte[] pixels = [.. renderer.Surface.Pixels];
        uint At(float x, float y) => BitConverter.ToUInt32(pixels, ((int)y * width + (int)x) * 4);
        var middle = frame.X + frame.Width / 2f;
        var bar = At(middle, frame.Y + frame.Height - 30f * perUnit);
        var body = At(middle, frame.Y + frame.Height / 2f);
        var header = At(middle, frame.Y + 26f * perUnit);
        bar.ShouldNotBe(body, "the bottom bar is painted at the frame's bottom, over the body's colour");
        bar.ShouldNotBe(header);
        At(middle, frame.Y + frame.Height - 70f * perUnit).ShouldBe(body, "above the 60 high bar is the body");
        if (frame.Y + frame.Height + 40f < height)
        {
            At(middle, frame.Y + frame.Height + 30f).ShouldNotBe(bar, "nothing of the bar is drawn under the frame");
        }
    }

    /// <summary>The design page of DSN-1's shape (one cell, one 640 x 240 frame, Markdown notes, no objective) and of a design with two cells, at both window sizes: PNGs for the controller to set beside DSN-3 v3's opened.png.</summary>
    [Theory]
    [InlineData(false, 1920, 1080)]
    [InlineData(false, 2880, 1620)]
    [InlineData(true, 1920, 1080)]
    [InlineData(true, 2880, 1620)]
    public void TheDesignPageOfAOneCellAndOfATwoCellDesignIsCapturedInPilotGuiWithNoTextOverlap(bool twoCells, int width, int height)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var screen = AcceptedDesign(twoCells);
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        using var accent = Pilot.Ui.Palette.StandardForCapture(null);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.Show(PilotPage.Designs);
        chrome.Designs.OnEdit = (_, _, _, _, _) => { };
        // The open For-you bar covers the page's right edge by design; the page is captured with the bar collapsed so the chat shows whole.
        chrome.Notifications.Open = false;
        chrome.Designs.Open("DSN-7");
        var data = PageData.For("sample");
        chrome.Render(data.Sessions, data.Flights, null, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, height), data.Machines, null, data.Spend, screen);

        var page = chrome.PageBounds.ShouldNotBeNull();
        var arranged = Layout.Engine.Arrange(chrome.Designs.Tree(screen), new Rect<float>(page.X, page.Y, page.Width, page.Height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f)).ToList();
        var name = twoCells ? "two-cells" : "dsn1-like";
        arranged.Any(a => a.Bounds.Width == 420f && Math.Abs(a.Bounds.Right - (page.X + page.Width)) < 0.01f && a.Bounds.Height > page.Height / 2f).ShouldBeTrue($"{name}: a 420 chat at the right edge");
        arranged.Any(a => Math.Abs(a.Bounds.X - page.X) < 0.01f && Math.Abs(a.Bounds.Width - (page.Width - 420f)) < 0.01f && a.Bounds.Height > page.Height / 2f).ShouldBeTrue($"{name}: the document takes the rest");
        // The chat's words keep off the document's scroll bar: its heading starts inside its column, not on its edge (#1210 R1.7).
        var chatHeading = arranged.First(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: var v } } && v.StartsWith("Chat with the designer", StringComparison.Ordinal)).Bounds;
        chatHeading.X.ShouldBeGreaterThanOrEqualTo(page.X + page.Width - 420f + 8f - 0.01f, $"{name}: the chat is inset from the document");
        for (var cell = 0; cell < (twoCells ? 2 : 1); cell++)
        {
            var key = $"design-frame:{cell}:0";
            var frame = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Fill f } && f.Key == key).Bounds;
            var surface = chrome.Designs.FrameSurfaceOf(cell, 0).ShouldNotBeNull();
            var drawn = chrome.Designs.FrameRectOf(cell, 0).ShouldNotBeNull();
            var factor = drawn.Height / surface.Height;
            factor.ShouldBeGreaterThanOrEqualTo(1f);
            Math.Abs(factor - MathF.Round(factor)).ShouldBeLessThan(0.001f, $"{name} cell {cell}: a whole factor");
            (drawn.Width / surface.Width).ShouldBe(factor, 0.001f, $"{name} cell {cell}: the same factor across");
            ((factor + 1f) * surface.Width + 8f).ShouldBeGreaterThan(frame.Width, $"{name} cell {cell}: the next whole factor would not fit the well");
            drawn.X.ShouldBe(frame.X, 0.5f, $"{name} cell {cell}: at the well's left edge");
            if (cell == 0 && width == 1920)
            {
                factor.ShouldBe(2f, 0.001f, "640 x 240 at 1920 x 1080 is 2x");
            }
        }
        TextOverlap.Faults([.. arranged]).Select(f => f.Line).ShouldBeEmpty($"{name} at {width}");
        Keep($"after-design-page-{name}-pilot-gui-{width}.png", SharpAstro.Png.PngWriter.Encode([.. renderer.Surface.Pixels], width, height));
    }

    /// <summary>With the For-you bar open and a card in it (how the window opens), the design page stands left of the bar: the 420 chat ends where the bar starts and no text overlaps.</summary>
    [Fact]
    public void TheDesignPageWithTheForYouBarOpenKeepsTheChatClearOfTheBar()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        const int width = 1920, height = 1080;
        var screen = AcceptedDesign(false);
        using var renderer = new RgbaImageRenderer(width, height);
        using var accent = Pilot.Ui.Palette.StandardForCapture(null);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.Show(PilotPage.Designs);
        chrome.Designs.OnEdit = (_, _, _, _, _) => { };
        chrome.Designs.Open("DSN-7");
        var data = PageData.For("sample");
        chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, height), data.Machines, null, data.Spend, screen);

        chrome.ShowsCards.ShouldBeTrue("the bar is open with a card present");
        var bar = chrome.CardsBounds.ShouldNotBeNull();
        var page = chrome.PageBounds.ShouldNotBeNull();
        var arranged = Layout.Engine.Arrange(chrome.Designs.Tree(screen), new Rect<float>(page.X, page.Y, page.Width, page.Height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f)).ToList();
        var chat = arranged.Where(a => a.Bounds.Width == 420f && a.Bounds.Height > page.Height / 2f).ToList();
        chat.ShouldNotBeEmpty("a 420 chat");
        chat.ShouldAllBe(a => a.Bounds.Right <= bar.X + 0.5f, "the chat ends where the open bar starts");
        TextOverlap.Faults([.. arranged]).Select(f => f.Line).ShouldBeEmpty();
        Keep("after-design-page-bar-open-pilot-gui-1920.png", SharpAstro.Png.PngWriter.Encode([.. renderer.Surface.Pixels], width, height));
    }

    // ---- Repo-relative design ids (#1502) ----

    /// <summary>
    /// A repo design with its repo-relative id (TIA-DSN3, local key DSN-1) and the longest title, another node's mirrored design (PIL-DSN2) and a design with no repo (DSN-3),
    /// listed on SE1: the three shapes a person reads beside each other. The first is open.
    /// </summary>
    internal static DesignsScreen ShownIds()
    {
        var full = PageData.DesignsFor("sample", Now);
        var minted = full.Rows[0] with { RepoId = "TIA-DSN3", Title = PageData.MaxTitle };
        var mirrored = full.Rows[1] with { Id = "GH-SharpAstro-pilot-7", RepoId = "PIL-DSN2", MadeOn = "DE1", Title = "Mirrored from another node" };
        var plain = full.Rows[2] with { Repo = null, RepoId = null, Title = "No repo yet" };
        var open = full.Open.ShouldNotBeNull() with { Detail = full.Open.Detail with { Row = minted } };
        return full with { Rows = [minted, mirrored, plain], Open = open, Source = "SE1" };
    }

    [Fact]
    public void TheListShowsTheShownIdAndARepolessDesignBesideAMirroredOneSaysItsNode()
    {
        var folder = Capture("designs-shown-ids", 1600, 900, null, null, out _, ShownIds());
        try
        {
            using var renderer = new RgbaImageRenderer(1600, 900);
            using var accent = Pilot.Ui.Palette.StandardForCapture(null);
            var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
            chrome.Show(PilotPage.Designs);
            var arranged = Layout.Engine.Arrange(chrome.Designs.Tree(ShownIds()), new Rect<float>(0, 0, 1600, 900), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
            var said = SentenceRuns.Texts(arranged.Select(a => a.Node));
            said.ShouldContain(t => t.StartsWith("TIA-DSN3  ", StringComparison.Ordinal));
            said.ShouldContain(t => t.StartsWith("PIL-DSN2  ", StringComparison.Ordinal));
            said.ShouldContain("DSN-3  No repo yet");
            said.ShouldContain(t => t.Contains("made on DE1", StringComparison.Ordinal));
            said.ShouldContain(t => t.Contains("on SE1", StringComparison.Ordinal) && !t.Contains("made on", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The list and an open design with a TIA-DSN id, a mirrored design and a repo-less one, at a narrow and a wide size, bright and night: PNGs for the PR and no text over text.</summary>
    [Theory]
    [InlineData(480, 900, false)]
    [InlineData(480, 900, true)]
    [InlineData(1600, 900, false)]
    [InlineData(1600, 900, true)]
    public void TheShownIdsAreDrawnAtANarrowAndAWideSizeBrightAndNightWithNoTextOverlap(int width, int height, bool night)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var screen = ShownIds();
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        using var accent = Pilot.Ui.Palette.StandardForCapture(null);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.Show(PilotPage.Designs);
        foreach (var open in new string?[] { null, "DSN-1" })
        {
            if (open is not null)
            {
                // The old local key opens the design the page now calls TIA-DSN3.
                chrome.Designs.Open(open);
            }
            // Drawn once first, so the page knows its width as the window gives it (a tree arranged cold lays out at none).
            var data = PageData.For("sample");
            chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, height), data.Machines, null, data.Spend, screen);
            var arranged = Layout.Engine.Arrange(chrome.Designs.Tree(screen), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
            TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
            if (open is not null)
            {
                SentenceRuns.Texts(arranged.Select(a => a.Node)).ShouldContain(t => t.Contains("TIA-DSN3", StringComparison.Ordinal));
            }
            var png = Path.Combine(Path.GetTempPath(), $"pilot-shown-{Guid.NewGuid():N}.png");
            try
            {
                SessionsCapture.Write(new SessionsScreen([], "SE1", Now), png, width, height, page: PilotPage.Designs, designs: screen, openDesign: open, night: night);
                Keep($"after-design-shown-ids-{(open is null ? "list" : "open")}-{width}-{(night ? "night" : "bright")}.png", File.ReadAllBytes(png));
            }
            finally
            {
                File.Delete(png);
            }
        }
    }
}
