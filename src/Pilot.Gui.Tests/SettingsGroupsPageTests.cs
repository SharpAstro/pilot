using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The Settings page's groups (#1896): folding headings, the count of what differs, hidden settings, the Cloud benches switch, search through folds and the jump list.</summary>
public sealed class SettingsGroupsPageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SettingRow Row(string key, string label, string group, string value = "on", bool differs = false, SettingCondition? when = null, bool? needed = null, string? saved = null, string[]? choices = null) =>
        new()
        {
            Key = key, Label = label, Detail = $"detail of {label}", Value = value, Source = SettingSources.Default, Group = group, Differs = differs,
            Condition = when, Needed = needed, Saved = saved, Choices = choices ?? [],
        };

    private static SettingsPage PageWith(string cloud = "off", params SettingRow[] more) => new()
    {
        File = @"C:\Users\ada\AppData\Local\pilot2\settings.json",
        Groups =
        [
            new SettingGroup("machine", "This machine", "how this node listens and updates"),
            new SettingGroup("jobs", "Jobs", "what the node runs for you"),
            new SettingGroup("cloud", "Cloud benches", "benches that run in Azure"),
        ],
        Settings =
        [
            Row("lan", "On the LAN", "machine", choices: ["on", "off"]),
            Row("job-timeout", "Job timeout", "jobs", "30", differs: true),
            Row("job-keep", "Job keep", "jobs", "5", differs: true),
            Row("job-quiet", "Job quiet", "jobs", "1"),
            Row("bench-cloud", "Cloud benches", "cloud", cloud, choices: ["on", "off"]),
            Row("bench-subscription", "Bench subscription", "cloud", "", when: SettingCondition.On("bench-cloud", "on"), needed: true),
            Row("bench-resource-group", "Bench resource group", "cloud", "", when: SettingCondition.On("bench-cloud", "on"), needed: true),
            Row("bench-tenant", "Bench tenant", "cloud", "t-1", when: SettingCondition.On("bench-cloud", "on"), saved: "t-1"),
            .. more,
        ],
    };

    private static async Task<PilotChrome<RgbaImage>> LoadedAsync(RgbaImageRenderer renderer, SettingsPage page, int width = 1280, int height = 900)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Settings.Load = _ => Task.FromResult(page);
        chrome.Settings.LoadChecks = (_, _) => Task.FromResult(new SetupChecks { CheckedAt = DateTimeOffset.UtcNow, Checks = [] });
        chrome.Settings.LoadGrants = _ => Task.FromResult<GrantInfo[]>([]);
        chrome.Show(PilotPage.Settings);
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, height));
        for (var i = 0; i < 200 && (chrome.Settings.Page is null || chrome.Settings.Checks is null); i++)
        {
            await Task.Delay(25, Ct);
        }
        chrome.Settings.Page.ShouldNotBeNull();
        chrome.Settings.Checks.ShouldNotBeNull();
        return chrome;
    }

    private static List<string> Texts(PilotChrome<RgbaImage> chrome, RgbaImageRenderer renderer, float width = 1280, float height = 900)
    {
        var arranged = Layout.Engine.Arrange(chrome.Settings.Tree(DateTimeOffset.UtcNow, width), new Rect<float>(0, 0, width, height),
            new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        return [.. arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)];
    }

    private static ClickableRegion Region(PilotChrome<RgbaImage> chrome, string action, int width = 1280, int height = 900)
    {
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, height));
        var regions = new List<ClickableRegion>();
        chrome.Settings.CollectPaintedRegions(regions);
        return regions.First(r => r.Result is HitResult.ButtonHit b && b.Action == action);
    }

    private static void Press(PilotChrome<RgbaImage> chrome, string action, int width = 1280, int height = 900) =>
        Region(chrome, action, width, height).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);

    private static void Type(PilotChrome<RgbaImage> chrome, string text)
    {
        chrome.Settings.Search.Text = text;
        chrome.Settings.Search.CursorPos = text.Length;
    }

    [Fact]
    public async Task WithNothingRememberedThisMachineIsOpenAndTheRestAreFolded()
    {
        using var renderer = new RgbaImageRenderer(1280, 900);
        var chrome = await LoadedAsync(renderer, PageWith());
        var texts = Texts(chrome, renderer);
        texts.ShouldContain("This machine");
        texts.ShouldContain("Jobs");
        texts.ShouldContain("Cloud benches");
        texts.ShouldContain("On the LAN");
        texts.ShouldNotContain("Job timeout");
        texts.ShouldNotContain("Bench subscription");
        chrome.Settings.OpenGroupsChosen.ShouldBeFalse();
    }

    [Fact]
    public async Task AFoldedGroupSaysHowManyDifferAndAnOpenOneAlreadyShowsThem()
    {
        using var renderer = new RgbaImageRenderer(1280, 900);
        var chrome = await LoadedAsync(renderer, PageWith());
        Texts(chrome, renderer).ShouldContain("2 changed");
        Texts(chrome, renderer).Count(t => t == "2 changed").ShouldBe(1);
        // The group with nothing different says nothing of the kind.
        Texts(chrome, renderer).Count(t => t.EndsWith("changed", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public async Task PressingAHeadingOpensItsGroupAndAgainFoldsIt()
    {
        using var renderer = new RgbaImageRenderer(1280, 900);
        var chrome = await LoadedAsync(renderer, PageWith());
        Press(chrome, "settings:group:jobs");
        Texts(chrome, renderer).ShouldContain("Job timeout");
        chrome.Settings.OpenGroups.ShouldBe(["machine", "jobs"], ignoreOrder: true);
        Press(chrome, "settings:group:jobs");
        Texts(chrome, renderer).ShouldNotContain("Job timeout");
        chrome.Settings.OpenGroupsChosen.ShouldBeTrue();
    }

    // The window's own order for a key and a press (Program.cs): the chrome, then the router, whose leftovers go to the page.
    private static Func<InputEvent, bool> Window(PilotChrome<RgbaImage> chrome, int height = 900)
    {
        var router = new InputRouter(chrome.Settings.Ui, new BackgroundTaskTracker(), static () => { }) { Widgets = () => chrome.Widgets, Unhandled = evt => chrome.PageWidget.HandleInput(evt) };
        void Paint() => chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, 1280, height));
        Paint();
        return evt =>
        {
            var taken = chrome.HandleInput(evt) || router.Handle(evt);
            Paint();
            return taken;
        };
    }

    [Fact]
    public async Task TheArrowsWalkTheHeadingsAndEnterAndSpaceFoldTheOneTheyStandOn()
    {
        using var renderer = new RgbaImageRenderer(1280, 900);
        var chrome = await LoadedAsync(renderer, PageWith("off", Row("update-policy", "Updates", "machine", "ask", choices: ["auto", "ask", "off"])));
        var sent = 0;
        chrome.Settings.Send = (_, _, _) =>
        {
            Interlocked.Increment(ref sent);
            return Task.FromResult(new SettingsReply("ok", ReplyKind.Done));
        };
        var send = Window(chrome);

        // Nothing is lit, so Enter folds nothing.
        send(new InputEvent.KeyDown(InputKey.Enter));
        chrome.Settings.OpenGroupsChosen.ShouldBeFalse();

        send(new InputEvent.KeyDown(InputKey.Down)).ShouldBeTrue();
        chrome.Settings.GroupAtKeyboard.ShouldBe("machine");
        send(new InputEvent.KeyDown(InputKey.Down)).ShouldBeTrue();
        chrome.Settings.GroupAtKeyboard.ShouldBe("jobs");
        send(new InputEvent.KeyDown(InputKey.Enter)).ShouldBeTrue();
        chrome.Settings.IsGroupOpen("jobs").ShouldBeTrue();
        send(new InputEvent.KeyDown(InputKey.Space)).ShouldBeTrue();
        chrome.Settings.IsGroupOpen("jobs").ShouldBeFalse();
        send(new InputEvent.KeyDown(InputKey.Up)).ShouldBeTrue();
        chrome.Settings.GroupAtKeyboard.ShouldBe("machine");

        // A press elsewhere takes the light away, and Enter is then no heading's; the next arrow lights the heading last stood on.
        var bar = Region(chrome, "settings:update-policy:ask");
        send(new InputEvent.MouseDown(bar.X + bar.Width / 2f, bar.Y + bar.Height / 2f, MouseButton.Left, InputModifier.None, 1));
        send(new InputEvent.MouseUp(bar.X + bar.Width / 2f, bar.Y + bar.Height / 2f, MouseButton.Left));
        chrome.Settings.GroupAtKeyboard.ShouldBeNull();
        send(new InputEvent.KeyDown(InputKey.Down)).ShouldBeTrue();
        chrome.Settings.GroupAtKeyboard.ShouldBe("machine");
        // The bar was pressed last, so the router holds it for the active list: Enter is still the lit heading's, and nothing is sent.
        var before = Volatile.Read(ref sent);
        send(new InputEvent.KeyDown(InputKey.Enter)).ShouldBeTrue();
        chrome.Settings.IsGroupOpen("machine").ShouldBeFalse();
        Volatile.Read(ref sent).ShouldBe(before);

        // A field with the keyboard keeps its keys.
        chrome.Settings.Ui.Focus.Focus(chrome.Settings.Search);
        send(new InputEvent.KeyDown(InputKey.Space));
        send(new InputEvent.KeyDown(InputKey.Enter));
        chrome.Settings.IsGroupOpen("machine").ShouldBeFalse();
    }

    [Fact]
    public async Task AHeadingTheArrowsReachIsBroughtIntoViewAndLit()
    {
        using var renderer = new RgbaImageRenderer(1280, 260);
        var chrome = await LoadedAsync(renderer, PageWith("on"), 1280, 260);
        chrome.Settings.RestoreOpenGroups(["machine", "jobs", "cloud"]);
        var send = Window(chrome, 260);
        for (var i = 0; i < 3; i++)
        {
            send(new InputEvent.KeyDown(InputKey.Down)).ShouldBeTrue();
        }
        chrome.Settings.GroupAtKeyboard.ShouldBe("cloud");
        var heading = Region(chrome, "settings:group:cloud", 1280, 260);
        (heading.Y + heading.Height).ShouldBeLessThanOrEqualTo(260.5f);
        // The heading's own ground, just inside its corner where no word is drawn.
        var at = ((int)(heading.Y + 3) * 1280 + (int)(heading.X + 3)) * 4;
        var px = renderer.Surface.Pixels;
        new RGBAColor32(px[at], px[at + 1], px[at + 2], 255).ShouldBe(Palette.Current.RowFocusBg);
    }

    [Fact]
    public async Task OnlyTheSwitchShowsWhileCloudBenchesIsOffAndTheSavedValueIsOffered()
    {
        using var renderer = new RgbaImageRenderer(1280, 900);
        var chrome = await LoadedAsync(renderer, PageWith("off"));
        Press(chrome, "settings:group:cloud");
        var texts = Texts(chrome, renderer);
        texts.ShouldContain("Cloud benches");
        texts.ShouldNotContain("Bench subscription");
        texts.ShouldNotContain("Bench resource group");
        texts.ShouldNotContain("Bench tenant");
        texts.ShouldNotContain(t => t.StartsWith("Still needed", StringComparison.Ordinal));
        texts.ShouldContain(SettingsView<RgbaImage>.HiddenLine(1));
    }

    [Fact]
    public async Task OnShowsTheRestAndSaysWhatIsStillNeeded()
    {
        using var renderer = new RgbaImageRenderer(1280, 900);
        var chrome = await LoadedAsync(renderer, PageWith("on"));
        Press(chrome, "settings:group:cloud");
        var texts = Texts(chrome, renderer);
        texts.ShouldContain("Bench subscription");
        texts.ShouldContain("Bench tenant");
        texts.ShouldContain("Still needed: Bench subscription, Bench resource group");
        texts.ShouldNotContain(t => t.Contains("hidden setting", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhenEverythingNeededHasAValueTheStillNeededLineGoes()
    {
        using var renderer = new RgbaImageRenderer(1280, 900);
        var page = PageWith("on") with
        {
            Settings = [.. PageWith("on").Settings.Select(s => s.Needed == true ? s with { Value = "filled" } : s)],
        };
        var chrome = await LoadedAsync(renderer, page);
        Press(chrome, "settings:group:cloud");
        Texts(chrome, renderer).ShouldNotContain(t => t.StartsWith("Still needed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThePressedHiddenLineDrawsTheSettingWithWhyAndCanBeUndone()
    {
        using var renderer = new RgbaImageRenderer(1280, 900);
        var chrome = await LoadedAsync(renderer, PageWith("off"));
        Press(chrome, "settings:group:cloud");
        Press(chrome, "settings:hidden:cloud");
        var shown = Texts(chrome, renderer);
        shown.ShouldContain("Bench tenant");
        shown.ShouldContain(t => t.StartsWith("Hidden: ", StringComparison.Ordinal));
        shown.ShouldContain(SettingsView<RgbaImage>.HiddenShownLine(1));
        Press(chrome, "settings:hidden:cloud");
        var again = Texts(chrome, renderer);
        again.ShouldNotContain("Bench tenant");
        again.ShouldContain(SettingsView<RgbaImage>.HiddenLine(1));
    }

    [Fact]
    public async Task SearchFindsASettingInAFoldedGroupAndAHiddenOneWithWhyThenTheFoldsComeBack()
    {
        using var renderer = new RgbaImageRenderer(1280, 900);
        var chrome = await LoadedAsync(renderer, PageWith("off"));
        Type(chrome, "tenant");
        var found = Texts(chrome, renderer);
        found.ShouldContain("Cloud benches");
        found.ShouldContain("Bench tenant");
        found.ShouldContain(t => t.StartsWith("Hidden: ", StringComparison.Ordinal));
        found.ShouldNotContain("Job timeout");
        Type(chrome, "timeout");
        Texts(chrome, renderer).ShouldContain("Job timeout");

        Type(chrome, "");
        var cleared = Texts(chrome, renderer);
        cleared.ShouldNotContain("Job timeout");
        cleared.ShouldNotContain("Bench tenant");
        cleared.ShouldContain("On the LAN");
    }

    [Fact]
    public async Task APageFromANodeWithoutGroupsKeepsOneOpenSettingsHeading()
    {
        using var renderer = new RgbaImageRenderer(1280, 900);
        var page = new SettingsPage
        {
            File = "settings.json",
            Settings = [new SettingRow { Key = "lan", Label = "On the LAN", Detail = "d", Value = "on", Source = SettingSources.Default }],
        };
        var chrome = await LoadedAsync(renderer, page);
        var texts = Texts(chrome, renderer);
        texts.ShouldContain("Settings");
        texts.ShouldContain("On the LAN");
    }

    [Fact]
    public async Task ASettingWhoseGroupIsNotNamedStillShowsUnderOtherSettings()
    {
        using var renderer = new RgbaImageRenderer(1280, 900);
        var chrome = await LoadedAsync(renderer, PageWith("off", Row("odd", "Odd one", "nonesuch")));
        var texts = Texts(chrome, renderer);
        texts.ShouldContain("Other settings");
        texts.ShouldContain("Odd one");
    }

    [Fact]
    public async Task AWideWindowHasTheJumpListAndANarrowOneDoesNot()
    {
        using var narrow = new RgbaImageRenderer(760, 900);
        var chromeNarrow = await LoadedAsync(narrow, PageWith(), 760);
        chromeNarrow.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, 760, 900));
        chromeNarrow.Settings.JumpListShown.ShouldBeFalse();

        using var wide = new RgbaImageRenderer(1600, 900);
        var chrome = await LoadedAsync(wide, PageWith(), 1600);
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, 1600, 900));
        chrome.Settings.JumpListShown.ShouldBeTrue();
        // The groups first, then the other sections.
        var keys = chrome.Settings.JumpKeys;
        keys.Take(3).ShouldBe(["group:machine", "group:jobs", "group:cloud"]);
        keys.ShouldContain("section:setup");
        keys.ToList().IndexOf("section:setup").ShouldBeGreaterThan(keys.ToList().IndexOf("group:cloud"));
    }

    [Fact]
    public async Task PressingAJumpEntryOpensItsGroupAndMarksWhereYouAre()
    {
        using var renderer = new RgbaImageRenderer(1600, 500);
        var chrome = await LoadedAsync(renderer, PageWith(), 1600, 500);
        Press(chrome, "settings:jump:group:jobs", 1600, 500);
        chrome.Settings.IsGroupOpen("jobs").ShouldBeTrue();
        for (var i = 0; i < 6; i++)
        {
            chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, 1600, 500));
        }
        chrome.Settings.JumpHere.ShouldNotBeNull();
        Texts(chrome, renderer, 1600, 500).ShouldContain("Job timeout");
    }

    [Theory]
    [InlineData("long", 333f)]
    [InlineData("many", 333f)]
    [InlineData("long", 420f)]
    public async Task NoTextOfTheGroupedPageReachesPastItsRightEdge(string state, float width)
    {
        using var renderer = new RgbaImageRenderer(1280, 900);
        var page = PageData.SettingsFor(state).ShouldNotBeNull();
        async Task<List<string>> PastOf(SettingsPage shown)
        {
            var chrome = await LoadedAsync(renderer, shown, 1280);
            chrome.Settings.RestoreOpenGroups(shown.Groups.Select(g => g.Key));
            var arranged = Layout.Engine.Arrange(chrome.Settings.Tree(DateTimeOffset.UtcNow, width), new Rect<float>(0, 0, width, 20000),
                new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
            return [.. arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text } && a.Bounds.X + a.Bounds.Width > width + 0.5f)
                .Select(a => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value.Trim())];
        }
        // What the page already did before it had groups (a long word of a row's detail, the retention pills) is not this test's; the groups add nothing.
        var before = await PastOf(page with { Groups = [] });
        var past = (await PastOf(page)).Where(t => !before.Contains(t)).ToList();
        past.ShouldBeEmpty(string.Join('\n', past));
    }

    [Fact]
    public void TheStillNeededLineNamesOnlyTheNeededSettingsThatApplyWithoutAValue()
    {
        var page = PageWith("on");
        SettingsView<RgbaImage>.StillNeeded(page.Settings, page.Settings.Where(s => s.Group == "cloud")).ShouldBe("Still needed: Bench subscription, Bench resource group");
        var off = PageWith("off");
        SettingsView<RgbaImage>.StillNeeded(off.Settings, off.Settings.Where(s => s.Group == "cloud")).ShouldBeNull();
    }
}
