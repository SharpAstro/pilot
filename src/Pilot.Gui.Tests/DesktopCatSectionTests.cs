using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The Settings pane's Desktop cat section (#1373): each control writes buddy-settings.json through BuddySettings, the file's answer is what shows, and the search finds its rows.</summary>
public sealed class DesktopCatSectionTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pilot-cat-section-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = [];

    private string FilePath => Path.Combine(_folder, "buddy-settings.json");

    public void Dispose()
    {
        foreach (var owned in _owned)
        {
            owned.Dispose();
        }
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);

    private static readonly SettingsPage Sample = new()
    {
        File = @"C:\Users\ada\AppData\Local\pilot2\settings.json",
        Settings =
        [
            new SettingRow { Key = "toasts", Label = "Desktop toasts", Detail = "Show a desktop toast for every Ring card", Value = "on", Source = SettingSources.Default, Choices = ["on", "off"] },
            new SettingRow { Key = "lan", Label = "On the LAN", Detail = "Listen on the LAN and announce it", Value = "on", Saved = "on", Source = SettingSources.File, Choices = ["on", "off"] },
        ],
    };

    private BuddySettingsSource Source(BuddySettings? start = null)
    {
        Directory.CreateDirectory(_folder);
        start?.Save(FilePath);
        var source = new BuddySettingsSource(FilePath, new FixedClock(Now), TimeZoneInfo.Utc, TimeSpan.FromMilliseconds(20));
        _owned.Add(source);
        return source;
    }

    private static async Task<PilotChrome<RgbaImage>> LoadedAsync(RgbaImageRenderer renderer, BuddySettingsSource source, int width, int height, BuddyHotkeyStatus? hotkey = null)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, Clock = () => Now };
        chrome.Settings.Load = _ => Task.FromResult(Sample);
        chrome.Settings.LoadGrants = _ => Task.FromResult<GrantInfo[]>([]);
        chrome.Settings.Buddy = source;
        chrome.Settings.LoadHotkeyStatus = () => hotkey;
        chrome.Settings.HotkeyPlatformSupported = true;
        chrome.Show(PilotPage.Settings);
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, height));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(Deadline);
        while (chrome.Settings.Page is null)
        {
            await Task.Delay(10, deadline.Token);
        }
        return chrome;
    }

    private static void Render(PilotChrome<RgbaImage> chrome, int width, int height) =>
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, height));

    private static void Click(PilotChrome<RgbaImage> chrome, string action, int height = 1400)
    {
        Render(chrome, 1280, height);
        var regions = new List<ClickableRegion>();
        chrome.Settings.CollectPaintedRegions(regions);
        var at = regions.FindIndex(r => r.Result is HitResult.ButtonHit b && b.Action == action);
        (at >= 0).ShouldBeTrue($"no painted '{action}' among: {string.Join(", ", regions.Select(r => (r.Result as HitResult.ButtonHit)?.Action).Where(a => a is not null))}");
        regions[at].OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        // The save runs off the render thread (a held file makes it wait): the tests read the file once it has ended.
        chrome.Settings.CatSaved.GetAwaiter().GetResult();
    }

    private static List<string> Texts(PilotChrome<RgbaImage> chrome, RgbaImageRenderer renderer, float width = 1280, float height = 1400)
    {
        var arranged = Layout.Engine.Arrange(chrome.Settings.Tree(Now, width), new Rect<float>(0, 0, width, height),
            new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        return [.. arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)];
    }

    [Theory]
    [InlineData("settings:buddy-wake-ask")]
    [InlineData("settings:buddy-wake-merged")]
    [InlineData("settings:buddy-wake-failed")]
    public async Task AWakeSwitchWritesTheFileAndShowsTheFilesAnswer(string action)
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var source = Source();
        var chrome = await LoadedAsync(renderer, source, 1280, 1400);
        Click(chrome, action);

        var written = BuddySettings.Load(FilePath);
        (action switch
        {
            "settings:buddy-wake-ask" => written.WakeAsk,
            "settings:buddy-wake-merged" => written.WakeMerged,
            _ => written.WakeFailed,
        }).ShouldBe(false);
        source.Current.ShouldBe(written);
        Texts(chrome, renderer).ShouldContain("Off");
    }

    [Fact]
    public async Task ClickThroughAndCornerAndSnoozeWriteTheFile()
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var source = Source();
        var chrome = await LoadedAsync(renderer, source, 1280, 1400);

        Click(chrome, "settings:buddy-click-through");
        BuddySettings.Load(FilePath).ClicksPassThrough.ShouldBeTrue();

        Click(chrome, "settings:buddy-corner:2");
        BuddySettings.Load(FilePath).CornerIndex.ShouldBe(2);

        Click(chrome, "settings:buddy-snooze:1");
        var snoozed = BuddySettings.Load(FilePath);
        snoozed.SnoozeIndex.ShouldBe(1);
        snoozed.SnoozedUntil.ShouldBe(Now.AddHours(1));
        // The other settings stay as they were written.
        snoozed.ClicksPassThrough.ShouldBeTrue();
        snoozed.CornerIndex.ShouldBe(2);
    }

    [Fact]
    public async Task GoAwayAfterAndRemoteSessionsAreRowsThatWriteTheFileAndShowTheFilesAnswer()
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var source = Source();
        var chrome = await LoadedAsync(renderer, source, 1280, 1400);
        var texts = Texts(chrome, renderer);
        texts.ShouldContain("Go away after");
        texts.ShouldContain("30 min");
        texts.ShouldContain("In remote sessions");

        Click(chrome, "settings:buddy-long-sleep:2");
        BuddySettings.Load(FilePath).LongSleepMinutes.ShouldBe(60);
        Click(chrome, "settings:buddy-remote");
        BuddySettings.Load(FilePath).ShowsInRemoteSessions.ShouldBeTrue();
        BuddySettings.Load(FilePath).LongSleepMinutes.ShouldBe(60, "the other setting stays as written");
    }

    [Fact]
    public async Task AwayAfterIsARowThatWritesTheFileAndShowsTheFilesAnswer()
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var source = Source();
        var chrome = await LoadedAsync(renderer, source, 1280, 1400);
        var texts = Texts(chrome, renderer);
        texts.ShouldContain("Away after");
        texts.ShouldContain("Only when locked");

        Click(chrome, "settings:buddy-away-after:2");
        BuddySettings.Load(FilePath).AwayAfterMinutes.ShouldBe(10);
        Click(chrome, "settings:buddy-away-after:5");
        BuddySettings.Load(FilePath).AwayAfterMinutes.ShouldBe(0, "only a lock counts");
        BuddySettings.Load(FilePath).AwayAfter.ShouldBeNull();
        BuddySettings.Load(FilePath).AwayAfterIndex.ShouldBe(5);
    }

    [Fact]
    public async Task PlacementAndSizeAreSegmentsThatWriteTheFileAndFreeHidesTheCornerRow()
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var source = Source();
        var chrome = await LoadedAsync(renderer, source, 1280, 1400);
        Texts(chrome, renderer).ShouldContain("Bottom right");
        Texts(chrome, renderer).ShouldContain("Size");

        Click(chrome, "settings:buddy-size:2");
        BuddySettings.Load(FilePath).SizeIndex.ShouldBe(2);
        Click(chrome, "settings:buddy-placement:1");
        var free = BuddySettings.Load(FilePath);
        free.IsFree.ShouldBeTrue();
        free.SizeIndex.ShouldBe(2, "the other settings stay as they were written");
        Texts(chrome, renderer).ShouldNotContain("Bottom right");
        Texts(chrome, renderer).ShouldContain("Placement");
    }

    [Fact]
    public async Task WakeNowClearsTheSnooze()
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        // The page paints against the real clock (Settings.Render takes UtcNow), so the snooze is set from it: a fixed past date would be over by the time the test runs.
        var source = Source(new BuddySettings().WithSnooze(1, DateTimeOffset.UtcNow, TimeZoneInfo.Utc));
        var chrome = await LoadedAsync(renderer, source, 1280, 1400);
        var texts = Texts(chrome, renderer);
        texts.ShouldContain("Snoozed until");
        texts.ShouldContain("Wake now");

        Click(chrome, "settings:buddy-wake-now");
        BuddySettings.Load(FilePath).SnoozedUntil.ShouldBeNull();
        var after = Texts(chrome, renderer);
        after.ShouldNotContain("Snoozed until");
        after.ShouldNotContain("Wake now");
    }

    [Fact]
    public async Task AChangeWrittenByTheCatsCardShowsWithoutARestart()
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var source = Source();
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Changed = () => changed.TrySetResult();
        var chrome = await LoadedAsync(renderer, source, 1280, 1400);
        Texts(chrome, renderer).ShouldNotContain("Snoozed until");

        // As the cat's card saves it: a temporary file moved over the settings.
        new BuddySettings { WakeAsk = false }.WithSnooze(2, Now, TimeZoneInfo.Utc).Save(FilePath).ShouldBeTrue();
        await changed.Task.WaitAsync(Deadline, Ct);

        source.Current.WakesForAsk.ShouldBeFalse();
        var texts = Texts(chrome, renderer);
        texts.ShouldContain("Snoozed until");
    }

    [Fact]
    public async Task TheSearchFindsTheRowsByTitleDescriptionAndKey()
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var source = Source();
        var chrome = await LoadedAsync(renderer, source, 1280, 1400);
        foreach (var (query, title) in new[]
        {
            ("Click-through", "Click-through"),
            ("the window below", "Click-through"),
            ("buddy-corner", "Corner"),
            ("CI failed", "Wake for failures"),
            ("buddy-snooze", "Snooze for"),
            ("a flight landed", "Wake for merges"),
            ("buddy-away-after", "Away after"),
            ("one digest shows", "Away after"),
        })
        {
            chrome.Settings.Search.Text = query;
            chrome.Settings.Search.CursorPos = query.Length;
            var found = Texts(chrome, renderer);
            found.ShouldContain(title, $"query '{query}'");
            found.ShouldContain("Desktop cat");
            found.ShouldNotContain("Desktop toasts");
        }
    }

    [Fact]
    public async Task WithNoBuddyPathTheSectionIsLeftOut()
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var source = Source();
        var chrome = await LoadedAsync(renderer, source, 1280, 1400);
        chrome.Settings.Buddy = null;
        Texts(chrome, renderer).ShouldNotContain("Desktop cat");
    }

    // A long hint is words so it can end in an ellipsis: its whole text is the words joined.
    private static string Joined(PilotChrome<RgbaImage> chrome, RgbaImageRenderer renderer) => System.Text.RegularExpressions.Regex.Replace(string.Join(' ', Texts(chrome, renderer)), @"\s+", " ");

    private static async Task WaitForTextAsync(PilotChrome<RgbaImage> chrome, RgbaImageRenderer renderer, string text)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(Deadline);
        while (!Joined(chrome, renderer).Contains(text, StringComparison.Ordinal))
        {
            await Task.Delay(10, deadline.Token);
        }
    }

    [Fact]
    public async Task TheWakeHotkeyRowShowsTheChosenKeyAndChoosingAnotherWritesTheFile()
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var source = Source();
        var chrome = await LoadedAsync(renderer, source, 1280, 1400);
        Texts(chrome, renderer).ShouldContain("Wake hotkey");
        Texts(chrome, renderer).ShouldContain("Win+'");
        Joined(chrome, renderer).ShouldContain("Win+' wakes it and opens its chat");

        Click(chrome, "settings:buddy-hotkey:1");
        BuddySettings.Load(FilePath).Hotkey.ShouldBe(1);
        Joined(chrome, renderer).ShouldContain("Win+Shift+' wakes it");

        Click(chrome, "settings:buddy-hotkey:2");
        BuddySettings.Load(FilePath).Hotkey.ShouldBe(2);
        Joined(chrome, renderer).ShouldContain("hotkey is off");
    }

    [Fact]
    public async Task ATakenKeyIsSaidOnTheRowAndARegisteredOneIsNot()
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var taken = await LoadedAsync(renderer, Source(), 1280, 1400, new BuddyHotkeyStatus { State = BuddyHotkeyStatus.Taken, Key = "Win+'" });
        await WaitForTextAsync(taken, renderer, "taken by another program");

        using var renderer2 = new RgbaImageRenderer(1280, 1400);
        var ok = await LoadedAsync(renderer2, Source(), 1280, 1400, new BuddyHotkeyStatus { State = BuddyHotkeyStatus.Registered, Key = "Win+'" });
        await StatusReadAsync(ok);
        Render(ok, 1280, 1400);
        Joined(ok, renderer2).ShouldNotContain("taken by another program");

        // A report about another key than the chosen one is stale and not shown.
        using var renderer3 = new RgbaImageRenderer(1280, 1400);
        var stale = await LoadedAsync(renderer3, Source(new BuddySettings { Hotkey = 1 }), 1280, 1400, new BuddyHotkeyStatus { State = BuddyHotkeyStatus.Taken, Key = "Win+'" });
        await StatusReadAsync(stale);
        Render(stale, 1280, 1400);
        Joined(stale, renderer3).ShouldNotContain("taken by another program");
    }

    [Fact]
    public async Task OffWindowsTheRowSaysTheHotkeyIsWindowsOnlyBeforeTheCatHasWrittenAnything()
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var chrome = await LoadedAsync(renderer, Source(), 1280, 1400);
        chrome.Settings.HotkeyPlatformSupported = false;
        Render(chrome, 1280, 1400);
        Joined(chrome, renderer).ShouldContain("Windows only");
    }

    [Fact]
    public async Task OffWindowsTheClickThroughRowSaysThereIsNoWakeHotkey()
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var chrome = await LoadedAsync(renderer, Source(), 1280, 1400);
        chrome.Settings.HotkeyPlatformSupported = false;
        Render(chrome, 1280, 1400);
        var text = Joined(chrome, renderer);
        text.ShouldContain("there is no wake hotkey here");
        text.ShouldNotContain("wakes it and opens its chat");
    }

    [Fact]
    public async Task AnUnsupportedReportFromTheCatIsSaidOnTheRow()
    {
        using var renderer = new RgbaImageRenderer(1280, 1400);
        var chrome = await LoadedAsync(renderer, Source(), 1280, 1400, new BuddyHotkeyStatus { State = BuddyHotkeyStatus.Unsupported });
        await WaitForTextAsync(chrome, renderer, "Windows only");
    }

    // Waits, bounded, until the section has read the status file (the read is off the UI thread, so the row may not have it on the first frames).
    private static async Task StatusReadAsync(PilotChrome<RgbaImage> chrome)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(Deadline);
        while (chrome.Settings.HotkeyStatus is null)
        {
            await Task.Delay(10, deadline.Token);
        }
    }

    [Theory]
    [InlineData(755, false)]
    [InlineData(755, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public async Task CapturesTheSectionBrightAndDarkNarrowAndWide(int width, bool night)
    {
        if ((Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE_DIR") is { Length: > 0 } given ? given : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS")) is not { Length: > 0 } dir)
        {
            return;
        }
        using var renderer = new RgbaImageRenderer((uint)width, 900);
        var source = Source(new BuddySettings { WakeMerged = false, ClickThrough = true, Corner = 1 }.WithSnooze(2, Now, TimeZoneInfo.Utc));
        var chrome = await LoadedAsync(renderer, source, width, 900, new BuddyHotkeyStatus { State = BuddyHotkeyStatus.Taken, Key = "Win+'" });
        await WaitForTextAsync(chrome, renderer, "taken by another program");
        chrome.Night.On = night;
        // The query keeps the section's rows alone (every key holds "buddy"), so the capture is the section.
        chrome.Settings.Search.Text = "buddy";
        chrome.Settings.Search.CursorPos = 5;
        Render(chrome, width, 900);
        File.WriteAllBytes(Path.Combine(dir, $"desktop-cat-{width}-{(night ? "dark" : "bright")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, 900));
    }
}
