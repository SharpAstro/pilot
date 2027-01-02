using System.Collections.Concurrent;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The group "Remote connections" of the Settings page, and the whole audit log: what each state shows, and what each button asks of the node.</summary>
public sealed class RemoteGroupTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 14, 52, 0, TimeSpan.Zero);

    private static readonly SetupCheck SignedIn = new() { Key = SignInKeys.Check, Title = "Signed in with GitHub", Ok = true, Line = "as ada, since 30 December 2026" };
    private static readonly SetupCheck Registered = new() { Key = RemoteKeys.Access, Title = "Registered with the relay", Ok = true, Line = "" };
    private static readonly SetupCheck Paired = new() { Key = "remote-paired", Title = "A paired device", Ok = true, Line = "Pixel 9, Surface laptop, Kitchen tablet" };

    private static readonly SetupCheck[] AtFirst =
    [
        SignedIn, Registered with { Ok = false, Line = "it connects your devices with this computer", Fix = "Request access" }, Paired with { Ok = false, Line = "pair it on the Fleet page, with the device beside you" },
    ];

    private static readonly SetupCheck Asked = Registered with
    {
        Ok = false, Line = "requested at 14:01. Approve it with this command, in cloud-ops", ByHand = ["pwsh pilot/relay.ps1 -AddDevice DU1 -Request \"C:\\p\\DU1.csr\" -Node 0f1e2d && pwsh pilot/relay.ps1 -Provision"],
    };

    private static readonly RemoteDevice[] Devices =
    [
        new RemoteDevice { Name = "Kitchen tablet", Key = "9f0e 1d2c", Allowed = false },
        new RemoteDevice { Name = "Pixel 9", Key = "a1b2 c3d4", Allowed = true, LastConnected = At(14, 20), LastEnded = At(14, 45) },
        new RemoteDevice { Name = "Surface laptop", Key = "5e6f 7a8b", Allowed = true, LastConnected = At(18, 20, days: -1), LastEnded = At(18, 52, days: -1) },
    ];

    private static readonly RemoteAuditEntry[] Log =
    [
        Line(1204, At(14, 45), RemoteAuditKinds.Disconnect, "Pixel 9", "Disconnected", RemoteAuditResults.Allowed, "after 25 min, 48 requests"),
        Line(1203, At(14, 41), RemoteAuditKinds.Request, "Pixel 9", "Answered a card: PR #63 is ready (Merge)", RemoteAuditResults.Waiting),
        Line(1202, At(14, 21), RemoteAuditKinds.Request, "Pixel 9", "Viewed the decisions", RemoteAuditResults.Allowed),
        Line(1201, At(14, 20), RemoteAuditKinds.Request, "Pixel 9", "set node maintenance on", RemoteAuditResults.Refused, "it is only possible at the computer itself"),
        Line(1200, At(14, 20), RemoteAuditKinds.Connect, "Pixel 9", "Connected", RemoteAuditResults.Allowed),
        Line(1199, At(13, 58), RemoteAuditKinds.Connect, null, "Tried to connect", RemoteAuditResults.Refused, "it is not paired with this computer") with { Key = "0c1d 2e3f" },
        Line(1198, At(13, 39), RemoteAuditKinds.Change, null, "Kitchen tablet switched off", RemoteAuditResults.Changed),
        Line(1197, At(18, 40, days: -1), RemoteAuditKinds.Request, "Surface laptop", "Answered a card: PR #60 is ready (Merge)", RemoteAuditResults.Allowed, "approved at DU1 by ada"),
        Line(1196, At(18, 2, days: -1), RemoteAuditKinds.Change, null, "Remote connections switched on", RemoteAuditResults.Changed),
        Line(1195, At(9, 20, days: -3), RemoteAuditKinds.Change, null, "Remote connections switched off", RemoteAuditResults.Changed) with { By = "helper" },
        Line(1194, At(9, 10, days: -3), RemoteAuditKinds.Change, null, "Surface laptop paired, so it may connect", RemoteAuditResults.Changed) with { Doer = RemoteAuditDoers.Fleet },
        Line(1193, At(9, 5, days: -3), RemoteAuditKinds.Change, null, "pilot started, with remote connections on", RemoteAuditResults.Changed) with { Doer = RemoteAuditDoers.Pilot },
    ];

    private static readonly RemotePage Off = new() { On = false, State = RemoteStates.Off, Steps = AtFirst };

    private static readonly RemotePage On = new()
    {
        On = true, State = RemoteStates.Ready, Since = At(14, 0), Steps = [SignedIn, Registered, Paired], Devices = Devices, Audit = Log[..4], AuditCount = 1204, AuditFolder = @"C:\Users\ada\AppData\Local\pilot2\audit",
    };

    private static readonly RemotePage Inside = On with { State = RemoteStates.Connected, Devices = [Devices[0], Devices[1] with { ConnectedSince = At(14, 20), LastRequest = At(14, 50), LastConnected = null, LastEnded = null }, Devices[2]] };

    private static readonly RemotePage Trusted = Inside with { Devices = [Devices[0], Inside.Devices[1] with { May = [new RemotePermission { What = "run jobs", Until = At(15, 41) }] }, Devices[2]] };

    private readonly List<IDisposable> _made = [];

    /// <summary>What the page asked of its host, in order.</summary>
    private readonly ConcurrentQueue<string> _did = [];

    private static DateTimeOffset At(int hour, int minute, int days = 0) => new DateTimeOffset(2026, 12, 31, hour, minute, 7, TimeSpan.Zero).AddDays(days);

    private static RemoteAuditEntry Line(long no, DateTimeOffset at, string kind, string? device, string what, string result, string? why = null) => new() { No = no, At = at, Kind = kind, Device = device, What = what, Result = result, Why = why };

    public void Dispose() => _made.ForEach(made => made.Dispose());

    /// <summary>The page as it is drawn, in a window of some size.</summary>
    private sealed record Shown(PilotChrome<RgbaImage> Chrome, RgbaImageRenderer Renderer, int Width, int Height) : IDisposable
    {
        public void Draw() => Chrome.Render(new SessionsScreen([], "test", Now), new RectF32(0, 0, Width, Height));

        private IEnumerable<Layout.Content> Leaves() => Layout.Engine.Arrange(Chrome.Settings.Tree(Now), new Rect<float>(0, 0, Width - 78, 4000f),
            new PixelMeasureContext<RgbaImage>(Renderer, SessionsCapture.FontPath, 1f)).Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(leaf => leaf.Content);

        public string[] Texts() => [.. Leaves().OfType<Layout.Content.Text>().Select(text => text.Value)];

        /// <summary>All of it in one line: a text that is wrapped comes in pieces.</summary>
        public string Words() => string.Join(' ', Texts().SelectMany(text => text.Split(' ', StringSplitOptions.RemoveEmptyEntries)));

        public string[] Buttons() => [.. Regions().Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action)];

        public bool Has(string button) => Buttons().Contains(button);

        public void Press(string button)
        {
            Draw();
            Regions().First(r => r.Result is HitResult.ButtonHit hit && hit.Action == button).OnClick.ShouldNotBeNull()(InputModifier.None);
            Draw();
        }

        private List<ClickableRegion> Regions()
        {
            var regions = new List<ClickableRegion>();
            Chrome.Settings.CollectPaintedRegions(regions);
            return regions;
        }

        public void Dispose() => Renderer.Dispose();
    }

    [Fact]
    public async Task WhoeverOnlyWantsToConnectFromHereIsToldThatTheSwitchIsNotForThat()
    {
        (await ShowAsync(Off)).Words().ShouldContain("To connect from this computer to your others, steps 1 and 2 are enough");
        // A device to connect to this computer is what is left then, and nothing that this computer needs.
        (await ShowAsync(Off with { Steps = [SignedIn, Registered, AtFirst[2]] })).Words().ShouldContain("This computer can connect to your others remotely That works with the switch off.");
        (await ShowAsync(On)).Words().ShouldNotContain("your others");
    }

    private async Task<Shown> ShowAsync(RemotePage page, int width = 1280, int height = 860, bool night = false, bool desktop = true)
    {
        var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        var shown = new Shown(chrome, renderer, width, height);
        _made.Add(shown);
        chrome.Night.On = night;
        // A picture says no real computer's name.
        chrome.Nodes.Choices = [new NodeMark("a", "a", "DU1", true)];
        var settings = chrome.Settings;
        settings.Zone = TimeZoneInfo.Utc;
        settings.Load = _ => Task.FromResult(new SettingsPage
        {
            File = @"C:\Users\ada\AppData\Local\pilot2\settings.json",
            Groups = [new SettingGroup("machine", "This machine", "what this machine is called and where it looks"), new SettingGroup("remote", "Remote connections", "reach this computer from another network"),
                new SettingGroup("models", "Models", "the range each role may use")],
            Settings =
            [
                new SettingRow { Key = RemoteKeys.Setting, Label = "Allow remote connections", Group = "remote", Value = page.On ? "on" : "off", Choices = ["on", "off"], Source = page.On ? SettingSources.File : SettingSources.Default,
                    Detail = "Your paired devices can connect from any network. The connection is end-to-end encrypted. Can only be changed at this computer" },
                new SettingRow { Key = RemoteKeys.InClaude, Label = "Approve in the Claude app", Group = "remote", Value = "off", Choices = ["on", "off"], Source = SettingSources.Default,
                    Detail = "What needs your approval is also asked in the Claude app, by the watchtower. Whoever is signed in to your Claude account can approve it there. Can only be changed at this computer" },
                new SettingRow { Key = "toasts", Label = "Desktop toasts", Group = "models", Value = "on", Choices = ["on", "off"], Source = SettingSources.Default, Detail = "Something else" },
            ],
        });
        settings.LoadRemote = (lines, _) => Task.FromResult<RemotePage?>(page);
        settings.LoadRemoteAudit = (before, search, only, _) =>
        {
            _did.Enqueue($"log {before} {search} {only}".TrimEnd());
            var all = Log.Where(e => (before is null || e.No < before) && (search is null || $"{e.What} {e.Why} {e.Device}".Contains(search, StringComparison.OrdinalIgnoreCase))
                && (only is null || (only == RemoteAuditKinds.Change ? e.Kind == only : e.Result == only))).ToArray();
            return Task.FromResult(new RemoteAuditPage { Entries = all.Length > 8 ? all[..8] : all, Next = all.Length > 8 ? all[7].No : null });
        };
        settings.Send = (verb, args, _) =>
        {
            _did.Enqueue($"{verb} {string.Join(' ', args)}");
            return Task.FromResult(new SettingsReply("done"));
        };
        settings.CopyText = desktop ? text => _did.Enqueue($"copied {text}") : null;
        settings.OnOpenPath = desktop ? path => _did.Enqueue($"opened {path.Path}") : null;
        settings.RestoreOpenGroups(["remote"]);
        chrome.Show(PilotPage.Settings);
        shown.Draw();
        await UntilAsync(() => settings.Page is not null && settings.Remote is not null);
        shown.Draw();
        return shown;
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (!done())
        {
            await Task.Delay(5, limit.Token);
        }
    }

    private static async Task CaptureAsync(Shown shown, string name)
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE_DIR") is { Length: > 0 } folder)
        {
            await File.WriteAllBytesAsync(Path.Combine(folder, $"remote-{name}.png"), PngWriter.Encode(shown.Renderer.Surface.Pixels, shown.Width, shown.Height), TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(760, false)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    [InlineData(2000, false)]
    public async Task EachStateSaysHowItStandsAndIsCaptured(int width, bool night)
    {
        const string Switch = "settings:set:remote-connections";
        foreach (var (name, page, says, buttons) in new (string, RemotePage, string[], string[])[]
        {
            ("first", Off, ["off", "Finish the 2 steps below first", "2 steps left", "It connects your devices with this computer."], ["settings:remote:access", "settings:remote:pair"]),
            ("asked", Off with { Steps = [SignedIn, Asked, Paired] }, ["Finish the step below first", "1 step left", "Waiting", "Requested at 14:01. Approve it with this command, in cloud-ops."], ["settings:remote:copy"]),
            ("ready-to-allow", Off with { Steps = On.Steps, Devices = Devices }, ["off"], [Switch]),
            ("ready", On, ["Ready, no device connected", "today, 14:20 to 14:45", "yesterday, 18:20 to 18:52", "never", "See all 1,204 ›", "Waits for your approval"], [Switch, "settings:audit:open", "settings:remote:device:a1b2 c3d4"]),
            ("inside", Inside, ["Pixel 9 connected", "Pixel 9 connected, since 14:20", "last request 1m ago", "connected now, since 14:20"], [Switch, "settings:remote:end:a1b2 c3d4"]),
            ("trusted", Trusted, ["Pixel 9 may run jobs without asking until 15:41", "You allowed it for this session. It ends when the device disconnects, too."], [Switch, "settings:remote:revoke:a1b2 c3d4"]),
            ("offline", On with { State = RemoteStates.NoNetwork, Line = "No network, next try in 30 s" }, ["on, no network", "No network, next try in 30 s, 14:00", "It tries again by itself."], [Switch]),
            ("refused", On with { State = RemoteStates.Refused, Fix = RemoteKeys.Access, Line = "The relay refused this computer: request access again. Your devices stay paired" },
                ["on, refused", "The relay refused this computer, 14:00", "Request access again. Your devices stay paired."], [Switch, "settings:remote:access"]),
            ("stopped", On with { State = RemoteStates.NoLog, Line = "The disk is full." }, ["on, stopped", "The audit log cannot be written, so remote connections are stopped", "The disk is full."], [Switch]),
        })
        {
            var shown = await ShowAsync(page, width, night: night);

            foreach (var words in says)
            {
                shown.Words().ShouldContain(words, customMessage: name);
            }
            foreach (var button in buttons)
            {
                shown.Has(button).ShouldBeTrue($"{name}: {button} is not among {string.Join(", ", shown.Buttons())}");
            }
            // Before everything is done the switch is there to be seen, and takes no press.
            shown.Has(Switch).ShouldBe(buttons.Contains(Switch), name);
            await CaptureAsync(shown, $"{name}-{width}{(night ? "-night" : "")}");
        }
    }

    [Theory]
    [InlineData(760)]
    [InlineData(1280)]
    [InlineData(2000)]
    public async Task WhatDevicesCanDoAndTheWholeLogAreCaptured(int width)
    {
        var shown = await ShowAsync(Inside, width, height: 1000);
        shown.Words().ShouldNotContain("Merge or land a flight");
        shown.Press("settings:remote:can");
        shown.Words().ShouldContain("Needs your approval Run a job, which can be any command Merge or land a flight Run failed checks again");
        shown.Words().ShouldContain("View and cancel their own jobs");
        await CaptureAsync(shown, $"can-{width}");

        shown.Press("settings:audit:open");
        await UntilAsync(() => shown.Words().Contains("Kitchen tablet switched off", StringComparison.Ordinal));
        shown.Draw();
        var words = shown.Words();
        foreach (var said in new[] { "Audit log", "Today", "Yesterday", "14:45:07", "unknown device (0c1d 2e3f)", "it is not paired with this computer", "this computer (you)", "approved at DU1 by ada" })
        {
            words.ShouldContain(said);
        }
        await CaptureAsync(shown, $"audit-{width}");
    }

    [Fact]
    public async Task ARefusalOffersTheStepThatHelpsAndNoneWhereNoneDoes()
    {
        const string Access = "settings:remote:access";
        const string SignIn = "settings:remote:sign-in";
        foreach (var (fix, button) in new (string?, string?)[] { (RemoteKeys.Access, Access), (SignInKeys.Check, SignIn), (null, null) })
        {
            var shown = await ShowAsync(On with { State = RemoteStates.Refused, Fix = fix, Line = "This machine's key cannot be read: pair each device again" });

            shown.Words().ShouldContain("Pair each device again.");
            shown.Buttons().Where(b => b is Access or SignIn).ShouldBe(button is null ? [] : [button]);
        }
    }

    [Fact]
    public async Task EachButtonAsksForItsOwnThing()
    {
        var off = await ShowAsync(Off with { Steps = On.Steps, Devices = Devices });
        var asks = await ShowAsync(Off);
        var asked = await ShowAsync(Off with { Steps = [SignedIn, Asked, Paired] });
        var inside = await ShowAsync(Inside);
        var trusted = await ShowAsync(Trusted);

        foreach (var (page, button, does) in new (Shown, string, string)[]
        {
            (off, "settings:set:remote-connections", "set remote-connections on"),
            (asks, "settings:remote:access", "setup remote-access"),
            (asked, "settings:remote:copy", $"copied {Asked.ByHand.ShouldNotBeNull()[0]}"),
            (inside, "settings:remote:end:a1b2 c3d4", "setup remote-disconnect Pixel 9"),
            (inside, "settings:remote:device:a1b2 c3d4", "setup remote-block Pixel 9"),
            (inside, "settings:remote:device:9f0e 1d2c", "setup remote-allow Kitchen tablet"),
            (inside, "settings:set:remote-connections", "set remote-connections off"),
            (inside, "settings:set:remote-approve-in-claude", "set remote-approve-in-claude on"),
            (trusted, "settings:remote:revoke:a1b2 c3d4", "setup remote-revoke Pixel 9"),
        })
        {
            // Each is sent on a task of its own, so the next one waits for it.
            page.Press(button);
            await UntilAsync(() => !_did.IsEmpty);

            _did.ShouldHaveSingleItem().ShouldBe(does);
            _did.Clear();
        }
    }

    [Fact]
    public async Task ThePairingIsOnTheFleetPage()
    {
        var shown = await ShowAsync(Off);

        shown.Press("settings:remote:pair");

        shown.Chrome.Page.ShouldBe(PilotPage.Fleet);
    }

    [Fact]
    public async Task ATerminalWithoutAClipboardShowsTheCommand()
    {
        var shown = await ShowAsync(Off with { Steps = [SignedIn, Asked, Paired] }, desktop: false);

        shown.Has("settings:remote:copy").ShouldBeFalse();
        shown.Words().ShouldContain("pwsh pilot/relay.ps1 -AddDevice DU1");
    }

    [Fact]
    public async Task TheLogIsSearchedSortedOutAndReadOn()
    {
        var shown = await ShowAsync(On, height: 1000);
        shown.Press("settings:audit:open");
        await UntilAsync(() => shown.Words().Contains("Show older lines", StringComparison.Ordinal));
        shown.Words().ShouldNotContain("this computer (helper)");

        shown.Press("settings:audit:older");
        await UntilAsync(() => shown.Words().Contains("this computer (helper)", StringComparison.Ordinal));
        shown.Words().ShouldContain("Monday 28 December");
        // Nobody did those at this computer.
        shown.Words().ShouldContain("the fleet Surface laptop paired, so it may connect");
        shown.Words().ShouldContain("this computer pilot started, with remote connections on");
        await CaptureAsync(shown, "audit-older");
        shown.Words().ShouldNotContain("Show older lines");

        shown.Press("settings:audit:only:1");
        await UntilAsync(() => !shown.Words().Contains("Kitchen tablet switched off", StringComparison.Ordinal) && shown.Words().Contains("set node maintenance on", StringComparison.Ordinal));
        shown.Chrome.Settings.AuditSearch.Text = "nothing has this";
        await UntilAsync(() => shown.Words().Contains("No line has 'nothing has this'", StringComparison.Ordinal));

        // Escape and the button lead back to the settings.
        shown.Press("settings:audit:back");
        shown.Chrome.Settings.AuditShown.ShouldBeFalse();
        shown.Words().ShouldContain("Allow remote connections");
        shown.Press("settings:audit:open");
        shown.Chrome.HandleInput(new InputEvent.KeyDown(InputKey.Escape)).ShouldBeTrue();
        shown.Chrome.Settings.AuditShown.ShouldBeFalse();
        shown.Chrome.Settings.AuditSearch.Text.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALineThatIsMissingIsSaid()
    {
        var shown = await ShowAsync(On);
        shown.Chrome.Settings.LoadRemoteAudit = (_, _, _, _) => Task.FromResult(new RemoteAuditPage { Entries = Log[..2], Unreadable = 3 });

        shown.Press("settings:audit:open");

        await UntilAsync(() => shown.Words().Contains("3 lines cannot be read or are missing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASearchFindsTheGroupsPartsWhileItIsFolded()
    {
        var shown = await ShowAsync(On);
        shown.Chrome.Settings.RestoreOpenGroups([]);
        shown.Words().ShouldNotContain("Paired devices");

        shown.Chrome.Settings.Search.Text = "audit log";

        shown.Words().ShouldContain("every connection and request, refused ones too");
        shown.Words().ShouldNotContain("Surface laptop");
    }
}
