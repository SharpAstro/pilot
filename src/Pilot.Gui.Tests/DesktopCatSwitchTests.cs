using System.Collections.Concurrent;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The switch of the Desktop cat section. Off, the cat is seen off and the switch is all that is left of the section; on, it is started. buddy-settings.json says which, and says it before the cat is asked anything. Fakes only: no process, no window.</summary>
public sealed class DesktopCatSwitchTests : IDisposable
{
    private const string Switch = "settings:buddy-on";
    private const int Width = 1280, Height = 1400;

    private static readonly string[] Others =
    [
        "Running", "Start at logon", "Wake for asks", "Wake for merges", "Wake for failures", "Placement", "Corner", "Size", "Go away after", "Away after", "In remote sessions", "Click-through", "Wake hotkey", "Snooze for", "Toasts",
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pilot-cat-switch-" + Guid.NewGuid().ToString("N"));
    private readonly RgbaImageRenderer _renderer = new(Width, Height);
    private BuddySettingsSource? _source;

    private string FilePath => Path.Combine(_folder, "buddy-settings.json");

    private bool IsOn => BuddySettings.Load(FilePath).IsOn;

    public void Dispose()
    {
        _source?.Dispose();
        _renderer.Dispose();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    /// <summary>A cat that notes what is asked of it, and what the file said of the switch by then.</summary>
    private sealed class FakeCat(DesktopCatSwitchTests test, bool? running) : ICatDesk
    {
        private readonly Lock _gate = new();
        private bool? _running = running;

        /// <summary>Why it does not leave; null when it does.</summary>
        public string? Stays { get; init; }

        /// <summary>Until this ends it is on its way, and not there yet.</summary>
        public Task Coming { get; init; } = Task.CompletedTask;

        public ConcurrentQueue<string> Asked { get; } = [];

        public Task<bool?> IsRunningAsync(CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_running);
            }
        }

        public Task<string?> StartAsync(CancellationToken cancellationToken) => Answer("start", true, null, Coming.WaitAsync(cancellationToken));

        public Task<string?> StopAsync(CancellationToken cancellationToken) => Answer("leave", Stays is not null, Stays, Task.CompletedTask);

        private async Task<string?> Answer(string what, bool runs, string? why, Task until)
        {
            Asked.Enqueue($"{what}, the file says {(test.IsOn ? "on" : "off")}");
            await until;
            lock (_gate)
            {
                _running = runs;
            }
            return why;
        }
    }

    private async Task<PilotChrome<RgbaImage>> ShowAsync(BuddySettings file, ICatDesk cat, Action<string, string>? rename = null)
    {
        Directory.CreateDirectory(_folder);
        file.Save(FilePath);
        _source = new BuddySettingsSource(FilePath, zone: TimeZoneInfo.Utc, debounce: TimeSpan.FromMilliseconds(20)) { SaveRename = rename };
        var chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Settings.Load = _ => Task.FromResult(new SettingsPage { File = @"C:\Users\ada\AppData\Local\pilot2\settings.json", Settings = [] });
        // A picture says no real computer's name.
        chrome.Nodes.Choices = [new NodeMark("a", "a", "DU1", true)];
        chrome.Settings.LoadHotkeyStatus = () => null;
        chrome.Settings.Buddy = _source;
        chrome.Settings.CatDesk = cat;
        chrome.Show(PilotPage.Settings);
        Draw(chrome);
        await UntilAsync(chrome, () => chrome.Settings.Page is not null);
        return chrome;
    }

    private static void Draw(PilotChrome<RgbaImage> chrome) => chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, Width, Height));

    private static async Task UntilAsync(PilotChrome<RgbaImage> chrome, Func<bool> done)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (!done())
        {
            await Task.Delay(10, limit.Token);
            Draw(chrome);
        }
    }

    private string[] Texts(PilotChrome<RgbaImage> chrome) => [.. Layout.Engine.Arrange(chrome.Settings.Tree(DateTimeOffset.UtcNow, Width), new Rect<float>(0, 0, Width, Height),
        new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, 1f)).Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(leaf => leaf.Content).OfType<Layout.Content.Text>().Select(text => text.Value)];

    private string Words(PilotChrome<RgbaImage> chrome) => string.Join(' ', Texts(chrome).SelectMany(text => text.Split(' ', StringSplitOptions.RemoveEmptyEntries)));

    // The switch takes no other press until this one has ended.
    private static void Press(PilotChrome<RgbaImage> chrome)
    {
        Draw(chrome);
        var regions = new List<ClickableRegion>();
        chrome.Settings.CollectPaintedRegions(regions);
        regions.Single(r => r.Result is HitResult.ButtonHit { Action: Switch } && r.OnClick is not null).OnClick.ShouldNotBeNull()(InputModifier.None);
    }

    // To its end: what the cat was to be asked it has been asked by then.
    private static async Task PressToTheEndAsync(PilotChrome<RgbaImage> chrome)
    {
        Press(chrome);
        await UntilAsync(chrome, () => chrome.Settings.Presses.PendingOf(Switch) is null);
    }

    [Fact]
    public async Task OffTheSwitchIsAllThatIsLeftOfTheSection()
    {
        var chrome = await ShowAsync(new BuddySettings { On = false }, new FakeCat(this, running: false));

        var shown = Texts(chrome);
        shown.ShouldContain("Desktop cat");
        shown.ShouldContain("Show the cat");
        shown.Intersect(Others).ShouldBeEmpty();
        (chrome.Settings.Search.Text, chrome.Settings.Search.CursorPos) = ("buddy-corner", 12);
        Texts(chrome).ShouldNotContain("Corner", "the search finds nothing that is hidden");
    }

    [Fact]
    public async Task AFileFromBeforeTheSwitchIsOnAndShowsAllOfIt()
    {
        var chrome = await ShowAsync(new BuddySettings(), new FakeCat(this, running: true));

        Others.ShouldBeSubsetOf(Texts(chrome));
    }

    [Fact]
    public async Task SwitchedOffTheCatIsSeenOffOnceTheFileSaysSoAndOnBringsItAndItsSettingsBack()
    {
        var cat = new FakeCat(this, running: true);
        var chrome = await ShowAsync(new BuddySettings { WakeMerged = false, Corner = 1 }, cat);

        await PressToTheEndAsync(chrome);
        Texts(chrome).ShouldNotContain("Placement");
        await PressToTheEndAsync(chrome);
        Texts(chrome).ShouldContain("Placement");

        cat.Asked.ShouldBe(["leave, the file says off", "start, the file says on"]);
        var file = BuddySettings.Load(FilePath);
        (file.On, file.WakeMerged, file.Corner).ShouldBe((true, false, 1), "the others stay as they were");
    }

    [Fact]
    public async Task ACatThatStaysIsSaidInTheSection()
    {
        var chrome = await ShowAsync(new BuddySettings(), new FakeCat(this, running: true) { Stays = "the cat that runs now did not leave" });

        await PressToTheEndAsync(chrome);

        Words(chrome).ShouldContain("The cat is still there: the cat that runs now did not leave");
        IsOn.ShouldBeFalse();
    }

    [Fact]
    public async Task WhileTheSwitchBringsTheCatTheRunningRowDoesNotSayThatThereIsNone()
    {
        var coming = new TaskCompletionSource();
        var chrome = await ShowAsync(new BuddySettings(), new FakeCat(this, running: false) { Coming = coming.Task });
        // The probe has answered, so the row has something to say that would be out of date.
        await UntilAsync(chrome, () => Texts(chrome).Contains("Not running"));
        await PressToTheEndAsync(chrome);

        Press(chrome);
        await UntilAsync(chrome, () => Texts(chrome).Contains("Placement"));
        var shown = Texts(chrome);
        coming.SetResult();
        await UntilAsync(chrome, () => chrome.Settings.Presses.PendingOf(Switch) is null);

        shown.ShouldNotContain("Not running");
        shown.ShouldNotContain("Start", "there is one on its way");
        // The row's title, and what the probe says now.
        Texts(chrome).Count(text => text == "Running").ShouldBe(2);
    }

    [Fact]
    public async Task WhereTheFileCannotBeWrittenTheCatIsLeftAloneAndTheSwitchStandsAsItWas()
    {
        var cat = new FakeCat(this, running: true);
        var chrome = await ShowAsync(new BuddySettings(), cat, rename: (_, _) => throw new UnauthorizedAccessException("held"));

        await PressToTheEndAsync(chrome);

        Words(chrome).ShouldContain("Could not save the cat's switch");
        cat.Asked.ShouldBeEmpty();
        Texts(chrome).ShouldContain("Placement");
    }

    [Fact]
    public async Task AHostThatCannotTellWhetherACatRunsOnlyWritesTheFile()
    {
        var cat = new FakeCat(this, running: null);
        var chrome = await ShowAsync(new BuddySettings(), cat);

        await PressToTheEndAsync(chrome);

        IsOn.ShouldBeFalse();
        Texts(chrome).ShouldNotContain("Placement");
        cat.Asked.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ItIsCaptured(bool on)
    {
        if ((Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE_DIR") is { Length: > 0 } given ? given : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS")) is not { Length: > 0 } folder)
        {
            return;
        }
        var chrome = await ShowAsync(new BuddySettings { On = on }, new FakeCat(this, running: on));
        // The row's title, and what the probe said.
        await UntilAsync(chrome, () => !on || Texts(chrome).Count(text => text == "Running") == 2);
        (chrome.Settings.Search.Text, chrome.Settings.Search.CursorPos) = ("cat", 3);
        Draw(chrome);
        File.WriteAllBytes(Path.Combine(folder, $"cat-switch-{(on ? "on" : "off")}.png"), PngWriter.Encode(_renderer.Surface.Pixels, Width, Height));
    }
}
