using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.TestShared;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1896 (row-fixes, #1788): a refused save of the cat's file says so in its section in space that is always reserved, and the saves run off the render
/// thread in the order pressed; every text box is as high as the buttons beside it, a long value is elided to its box with the whole text on hover and
/// is edited whole; the search hint is readable; every description wraps and none ends in an ellipsis. All on the CPU render, no real wait: the held
/// file is the rename seam of BuddySettingsHeldFileTests and the clock a self-advancing one.
/// </summary>
public sealed class SettingsRowFixesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Directory.CreateTempSubdirectory("row-fixes-").FullName;
    private readonly List<BuddySettingsSource> _owned = [];
    private string FilePath => Path.Combine(_folder, "buddy-settings.json");

    public void Dispose()
    {
        foreach (var source in _owned)
        {
            source.Dispose();
        }
        Directory.Delete(_folder, recursive: true);
    }

    private BuddySettingsSource Source(Action<string, string>? rename = null)
    {
        var source = new BuddySettingsSource(FilePath, debounce: TimeSpan.FromMilliseconds(20)) { SaveRename = rename, SaveClock = new SelfAdvancingClock() };
        _owned.Add(source);
        return source;
    }

    private static SettingsPage Page(params SettingRow[] rows) => new() { File = @"C:\Users\ada\AppData\Local\pilot2\settings.json", Settings = rows };

    private static async Task<PilotChrome<RgbaImage>> Loaded(RgbaImageRenderer renderer, SettingsPage page, BuddySettingsSource? source, int width, int height, bool night = false)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, Clock = () => Now };
        chrome.Night.On = night;
        chrome.Settings.Load = _ => Task.FromResult(page);
        chrome.Settings.LoadGrants = _ => Task.FromResult<GrantInfo[]>([]);
        chrome.Settings.Buddy = source;
        chrome.Show(PilotPage.Settings);
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, height));
        for (var i = 0; i < 200 && chrome.Settings.Page is null; i++)
        {
            await Task.Delay(10, Ct);
        }
        chrome.Settings.Page.ShouldNotBeNull();
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, height));
        return chrome;
    }

    private static List<Layout.ArrangedNode<float>> Arrange(PilotChrome<RgbaImage> chrome, RgbaImageRenderer renderer, float width, float height) =>
        [.. Layout.Engine.Arrange(chrome.Settings.Tree(Now, width), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))];

    private static IEnumerable<(string Text, Rect<float> Bounds)> TextsOf(IEnumerable<Layout.ArrangedNode<float>> arranged) =>
        arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).Select(a => (((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value, a.Bounds));

    private static void Click(PilotChrome<RgbaImage> chrome, RgbaImageRenderer renderer, string action, int height = 1400)
    {
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, 1280, height));
        var regions = new List<ClickableRegion>();
        chrome.Settings.CollectPaintedRegions(regions);
        var at = regions.FindIndex(r => r.Result is HitResult.ButtonHit b && b.Action == action);
        (at >= 0).ShouldBeTrue($"no painted '{action}'");
        regions[at].OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
    }

    private const string Held = "Could not save the cat's size: buddy-settings.json is held by another program. Try again.";

    [Fact]
    public async Task ARefusedSaveSaysWhichSettingAndWhyAndTheNextSaveThatWorksClearsIt()
    {
        var held = true;
        var source = Source((from, to) =>
        {
            if (held)
            {
                throw new UnauthorizedAccessException("held");
            }
            File.Move(from, to, overwrite: true);
        });
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var chrome = await Loaded(renderer, Page(), source, 1280, 1400);
        TextsOf(Arrange(chrome, renderer, 1280, 1400)).ShouldNotContain(t => t.Text.StartsWith("Could not save", StringComparison.Ordinal));

        Click(chrome, renderer, "settings:buddy-size:2");
        await chrome.Settings.CatSaved;
        chrome.Settings.CatFaultLine.ShouldBe(Held);
        File.Exists(FilePath).ShouldBeFalse("nothing was written");
        TextsOf(Arrange(chrome, renderer, 1280, 1400)).Select(t => t.Text).ShouldContain(Held.Split(' ')[0] + " ", Held);

        held = false;
        Click(chrome, renderer, "settings:buddy-size:2");
        await chrome.Settings.CatSaved;
        chrome.Settings.CatFaultLine.ShouldBeNull();
        BuddySettings.Load(FilePath).SizeIndex.ShouldBe(2);
    }

    [Theory]
    [InlineData("a full disk", 112, "the disk is full")]
    public void TheReasonIsInPlainWordsForAFullDisk(string _, int win32, string words)
    {
        var result = new BuddySettings().TrySave(FilePath, (_, _) => throw new IOException("x", unchecked((int)(0x80070000 | (uint)win32))), TimeSpan.Zero, new SelfAdvancingClock());
        result.Saved.ShouldBeFalse();
        result.Why.ShouldNotBeNull().ShouldContain(words);
    }

    [Fact]
    public void AReadOnlyFolderIsSaidSo()
    {
        var folder = Path.Combine(_folder, "ro");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "buddy-settings.json");
        // The temporary file is the target's name plus .tmp: a directory of that name cannot be written as a file.
        Directory.CreateDirectory(path + ".tmp");
        var result = new BuddySettings().TrySave(path);
        result.Saved.ShouldBeFalse();
        result.Why.ShouldNotBeNull().ShouldContain("buddy-settings.json");
    }

    [Fact]
    public async Task TheLinesSpaceIsReservedSoNothingMovesWhenItAppears()
    {
        var source = Source((_, _) => throw new UnauthorizedAccessException("held"));
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var chrome = await Loaded(renderer, Page(), source, 1280, 1400);
        float PlacementY() => TextsOf(Arrange(chrome, renderer, 1280, 1400)).First(t => t.Text == "Placement").Bounds.Y;
        var before = PlacementY();
        Click(chrome, renderer, "settings:buddy-size:2");
        await chrome.Settings.CatSaved;
        chrome.Settings.CatFaultLine.ShouldNotBeNull();
        PlacementY().ShouldBe(before);
    }

    [Fact]
    public async Task SavesRunOffTheRenderThreadAndLandInTheOrderPressed()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var order = new List<string>();
        var source = Source((from, to) =>
        {
            lock (order)
            {
                order.Add(File.ReadAllText(from).Contains("\"corner\": 1", StringComparison.Ordinal) ? "corner1" : "corner2");
            }
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10), Ct);
            File.Move(from, to, overwrite: true);
        });
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var chrome = await Loaded(renderer, Page(), source, 1280, 1400);

        Click(chrome, renderer, "settings:buddy-corner:1");
        Click(chrome, renderer, "settings:buddy-corner:2");
        // Both presses returned while the first save is still in its rename: the render thread did not wait.
        entered.Wait(TimeSpan.FromSeconds(10), Ct).ShouldBeTrue();
        chrome.Settings.CatSaved.IsCompleted.ShouldBeFalse();
        release.Set();
        await chrome.Settings.CatSaved;
        lock (order)
        {
            order.ShouldBe(["corner1", "corner2"]);
        }
        BuddySettings.Load(FilePath).CornerIndex.ShouldBe(2);
    }

    private static SettingRow Bench(string key, string value) => new() { Key = key, Label = key, Detail = "d", Value = value, Source = SettingSources.Default };

    [Theory]
    [InlineData(760)]
    [InlineData(1600)]
    public async Task EveryTextBoxIsAsHighAsTheButtons(int width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 9000);
        var chrome = await SettingsPageCaptureTests.Loaded(renderer, SettingsPageCaptureTests.RealPage(), night: false, width, 9000);
        var arranged = Arrange(chrome, renderer, width, 9000);
        var boxes = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.TextInput }).ToList();
        boxes.Count.ShouldBeGreaterThan(5);
        foreach (var box in boxes)
        {
            box.Bounds.Height.ShouldBe(28f, "a text box is ControlH high, as the buttons beside it");
        }
    }

    [Fact]
    public async Task ALongValueIsElidedToItsBoxWithTheWholeOnHoverAndEditedWhole()
    {
        const string image = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/pilot-bench/providers/Microsoft.Compute/images/standard_f16s_v2-golden";
        using var renderer = new RgbaImageRenderer(760, 900);
        var chrome = await Loaded(renderer, Page(Bench("bench-image", image)), null, 760, 900);
        var box = chrome.Settings.FieldOf("bench-image").ShouldNotBeNull();
        box.Placeholder.ShouldNotBe(image);
        box.Placeholder.ShouldContain("…");
        box.Placeholder.Length.ShouldBeLessThan(image.Length);

        chrome.Settings.Ui.Focus.Focus(box);
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, 760, 900));
        box.Text.ShouldBe(image, "focused, it holds the whole value to read and edit");

        chrome.Settings.Ui.Focus.Blur();
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, 760, 900));
        box.Text.ShouldBe("", "leaving puts it back unchanged");
        box.Placeholder.ShouldContain("…");
    }

    [Theory]
    // The node says it is a secret, whatever its key; an older one says nothing and the word set is taken for one.
    [InlineData("a-third-secret", true)]
    [InlineData("bench-sp-secret", null)]
    public async Task ASecretIsNeverPutInItsBox(string key, bool? secret)
    {
        using var renderer = new RgbaImageRenderer(760, 900);
        var chrome = await Loaded(renderer, Page(Bench(key, "set") with { Secret = secret }), null, 760, 900);
        var box = chrome.Settings.FieldOf(key).ShouldNotBeNull();
        chrome.Settings.Ui.Focus.Focus(box);
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, 760, 900));
        box.Text.ShouldBe("");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSearchHintReadsAtAAAndTheBoxIsNotFocusedWhenThePageOpens(bool night)
    {
        using var renderer = new RgbaImageRenderer(760, 900);
        var chrome = await Loaded(renderer, Page(), null, 760, 900, night);
        chrome.Settings.Search.Placeholder.ShouldBe("Search settings");
        chrome.Settings.Search.IsActive.ShouldBeFalse("the hint is hidden while the box has the keyboard");
        var colors = SettingsView<RgbaImage>.FieldColors();
        Contrast.Ratio(colors.Placeholder, colors.Background).ShouldBeGreaterThanOrEqualTo(Contrast.AA);
    }

    [Theory]
    [InlineData("fleet")]
    [InlineData("on")]
    [InlineData("file")]
    [InlineData("answered")]
    [InlineData("command")]
    public async Task EverySectionsHintReadsAtAAOnThePagesGround(string lastWord)
    {
        // The last word of the hints of Setup, Settings, Desktop cat, Notifications and Grants: they were in Faint, 2.9:1.
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var chrome = await SettingsPageCaptureTests.Loaded(renderer, Page(), night: false, 1280, 1400);
        chrome.Settings.LoadGrants = _ => Task.FromResult<GrantInfo[]>([]);
        chrome.Settings.Buddy = Source();
        var inks = Arrange(chrome, renderer, 1280, 1400)
            .Select(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text text } ? text : null)
            .OfType<Layout.Content.Text>()
            .Where(t => t.FontSize == 12f && t.Value.Trim() == lastWord)
            .Select(t => t.Color)
            .ToList();
        inks.ShouldNotBeEmpty();
        inks.ShouldAllBe(ink => Contrast.Ratio(ink, Palette.Current.Ground) >= Contrast.AA);
    }

    [Theory]
    [InlineData(760)]
    [InlineData(1600)]
    public async Task EveryDescriptionWrapsAndNoneEndsInAnEllipsis(int width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 12000);
        var rows = SettingsPageCaptureTests.RealRows();
        var chrome = await SettingsPageCaptureTests.Loaded(renderer, SettingsPageCaptureTests.RealPage(rows), night: false, width, 12000);
        var texts = TextsOf(Arrange(chrome, renderer, width, 12000)).Select(t => t.Text).ToList();
        texts.ShouldNotContain(t => t.TrimEnd().EndsWith('…'));
        var longest = rows.OrderByDescending(r => r.Detail.Length).First();
        longest.Detail.Length.ShouldBeGreaterThan(200);
        var lastWord = longest.Detail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[^1];
        texts.ShouldContain(t => t.Contains(lastWord, StringComparison.Ordinal), $"the last word of '{longest.Key}' is on the page");
    }

    private static void Save(RgbaImageRenderer renderer, int width, int height, string name)
    {
        if (SettingsPageCaptureTests.CaptureDir() is { } dir)
        {
            File.WriteAllBytes(Path.Combine(dir, name), SharpAstro.Png.PngWriter.Encode(renderer.Surface.Pixels, width, height));
        }
    }

    /// <summary>The captures of this leg (written only when PILOT_TEST_CAPTURE_DIR is set): the page after, and the cat section with and without the refused-save line.</summary>
    [Theory]
    [InlineData(760, false)]
    [InlineData(760, true)]
    [InlineData(1600, false)]
    [InlineData(1600, true)]
    public async Task TheRowFixesAreCaptured(int width, bool night)
    {
        var palette = night ? "night" : "standard";
        using (var renderer = new RgbaImageRenderer((uint)width, 9000))
        {
            var rows = SettingsPageCaptureTests.RealRows().Select(r => r.Key == "bench-image"
                ? r with { Value = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/pilot-bench/providers/Microsoft.Compute/images/standard_f16s_v2-golden" }
                : r).ToArray();
            await SettingsPageCaptureTests.Loaded(renderer, SettingsPageCaptureTests.RealPage(rows), night, width, 9000);
            Save(renderer, width, 9000, $"settings-all-{width}-{palette}-after.png");
        }
        var held = true;
        var source = Source((from, to) =>
        {
            if (held)
            {
                throw new UnauthorizedAccessException("held");
            }
            File.Move(from, to, overwrite: true);
        });
        using var cat = new RgbaImageRenderer((uint)width, 1500);
        var chrome = await Loaded(cat, SettingsPageCaptureTests.RealPage(), source, width, 1500, night);
        // The cat section is far down the page: the search narrows the list to the rows about the cat.
        chrome.Settings.Search.Text = "the cat";
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, 1500));
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, 1500));
        Save(cat, width, 1500, $"cat-ok-{width}-{palette}.png");
        Click(chrome, cat, "settings:buddy-size:2", 1500);
        await chrome.Settings.CatSaved;
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, 1500));
        Save(cat, width, 1500, $"cat-refused-{width}-{palette}.png");
    }

    [Fact]
    public async Task TheFrameTimeAfterIsRecorded()
    {
        using var renderer = new RgbaImageRenderer(1600, 900);
        var chrome = await SettingsPageCaptureTests.Loaded(renderer, SettingsPageCaptureTests.RealPage(), night: false, 1600, 900);
        var screen = new SessionsScreen([], "test", Live.At);
        for (var i = 0; i < 40; i++)
        {
            chrome.Render(screen, new RectF32(0, 0, 1600, 900));
        }
        var best = double.MaxValue;
        for (var i = 0; i < 15; i++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            chrome.Render(screen, new RectF32(0, 0, 1600, 900));
            best = Math.Min(best, watch.Elapsed.TotalMilliseconds);
        }
        var line = $"settings page after row-fixes, {SettingsPageCaptureTests.RealRows().Length} rows, 1600x900: best frame {best:F1} ms";
        TestContext.Current.SendDiagnosticMessage(line);
        if (SettingsPageCaptureTests.CaptureDir() is { } dir)
        {
            File.WriteAllText(Path.Combine(dir, "settings-frame-time-after.txt"), line + Environment.NewLine);
        }
        best.ShouldBeLessThan(AdmissionViewsTests.FrameBudgetMs);
    }
}
