using System.Collections.Concurrent;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The row of the sign-in with GitHub on the Settings page: what it shows in each state, the code and the button that takes the person to GitHub with it, and that it follows the sign-in by itself.</summary>
public sealed class SignInRowTests : IDisposable
{
    private const string Copy = "settings:code:sign-in";
    private const string Stop = "settings:fix:no-sign-in";
    private const string Start = "settings:fix:sign-in";

    private static readonly SetupCheck SignedOut = new()
    {
        Key = SignInKeys.Check, Title = "pilot signed in with GitHub", Ok = false, Optional = true, Runs = "asks Google",
        Line = "not signed in. Only for reaching this computer from another network, which pilot cannot do yet", Fix = "Sign in with GitHub",
    };

    private static readonly SetupCheck Waits = SignedOut with
    {
        Fix = null, Line = "enter WDJB-MJHT at github.com/login/device until 14:32", Also = new SetupAction { Label = "Stop signing in", Key = SignInKeys.End },
        Code = new SetupCode { Code = "WDJB-MJHT", Address = "https://github.com/login/device" },
    };

    private static readonly SetupCheck SignedIn = SignedOut with { Ok = true, Fix = null, Line = "as ada, since 30 December 2026", Also = new SetupAction { Label = "Sign out", Key = SignInKeys.End } };

    private static SettingsPage PageWith(string key) => new()
    {
        File = @"C:\Users\ada\AppData\Local\pilot2\settings.json",
        Settings = [new SettingRow { Key = SignInKeys.Setting, Label = "Sign-in key", Detail = "The Web API key of pilot's Firebase project", Value = key, Source = SettingSources.Default, Secret = true, Choices = [] }],
    };

    private readonly List<IDisposable> _made = [];

    /// <summary>What the page asked of its host, in order.</summary>
    private readonly ConcurrentQueue<string> _did = [];

    public void Dispose() => _made.ForEach(made => made.Dispose());

    /// <summary>A Settings page as it is drawn, in a window or a terminal of some width.</summary>
    private sealed record Shown(PilotChrome<RgbaImage> Chrome, RgbaImageRenderer Renderer, int Width) : IDisposable
    {
        public const uint Height = 400;

        public void Draw() => Chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, Width, Height));

        private IEnumerable<Layout.Content> Leaves() => Layout.Engine.Arrange(Chrome.Settings.Tree(DateTimeOffset.UtcNow), new Rect<float>(0, 0, Width - 78, 2000f),
            new PixelMeasureContext<RgbaImage>(Renderer, SessionsCapture.FontPath, 1f)).Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(leaf => leaf.Content);

        public string[] Texts() => [.. Leaves().OfType<Layout.Content.Text>().Select(text => text.Value)];

        /// <summary>All of it in one line: a text that is wrapped comes in pieces.</summary>
        public string Words() => string.Join(' ', Texts().SelectMany(text => text.Split(' ', StringSplitOptions.RemoveEmptyEntries)));

        public TextInputState[] Fields() => [.. Leaves().OfType<Layout.Content.TextInput>().Select(field => field.State)];

        public string[] Buttons() => [.. Regions().Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action)];

        public void Press(string button)
        {
            Draw();
            Regions().First(r => r.Result is HitResult.ButtonHit hit && hit.Action == button).OnClick.ShouldNotBeNull()(InputModifier.None);
        }

        private List<ClickableRegion> Regions()
        {
            var regions = new List<ClickableRegion>();
            Chrome.Settings.CollectPaintedRegions(regions);
            return regions;
        }

        public void Dispose() => Renderer.Dispose();
    }

    private async Task<Shown> ShowAsync(SetupCheck check, int width = 1280, bool night = false, bool desktop = true, Func<SetupCheck>? alone = null, string key = "")
    {
        var renderer = new RgbaImageRenderer((uint)width, Shown.Height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        var shown = new Shown(chrome, renderer, width);
        _made.Add(shown);
        chrome.Night.On = night;
        // A picture says no real computer's name.
        chrome.Nodes.Choices = [new NodeMark("a", "a", "DU1", true)];
        chrome.Settings.Load = _ => Task.FromResult(PageWith(key));
        chrome.Settings.LoadChecks = (_, _) => Task.FromResult(new SetupChecks { CheckedAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(3), Checks = [check] });
        chrome.Settings.Send = (verb, args, _) =>
        {
            _did.Enqueue($"{verb} {string.Join(' ', args)}");
            return Task.FromResult(new SettingsReply("done"));
        };
        chrome.Settings.CopyText = desktop ? text => _did.Enqueue($"copied {text}") : null;
        chrome.Settings.OnOpen = desktop ? address => _did.Enqueue($"opened {address}") : null;
        chrome.Settings.LoadSignIn = alone is null ? null : _ =>
        {
            _did.Enqueue("read alone");
            return Task.FromResult<SetupCheck?>(alone());
        };
        chrome.Show(PilotPage.Settings);
        shown.Draw();
        await UntilAsync(() => chrome.Settings.Page is not null && chrome.Settings.Checks is not null);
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

    [Theory]
    [InlineData(760, false)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public async Task EachStateShowsWhatThePersonCanDoAndIsCaptured(int width, bool night)
    {
        foreach (var (name, check, buttons, labels) in new (string, SetupCheck, string[], string[])[]
        {
            ("no-key", SignedOut with { Fix = null, Line = "needs its key first, as this pilot was built without one: enter it under Sign-in key on the Settings page, or with pilot settings set sign-in-key <key>. Only for reaching this computer from another network, which pilot cannot do yet" }, [], []),
            ("signed-out", SignedOut, [Start], ["Sign in with GitHub"]),
            ("waits", Waits, [Stop, Copy], ["Stop signing in", "Copy code and open browser ↗"]),
            ("cancelled", SignedOut with { Said = "it was cancelled at GitHub" }, [Start], ["Sign in with GitHub"]),
            ("signed-in", SignedIn, [Stop], ["Sign out"]),
        })
        {
            var key = name == "no-key" ? "" : "built in";
            var shown = await ShowAsync(check, width, night, key: key);

            shown.Buttons().Where(b => b is Start or Stop or Copy).ShouldBe(buttons, name);
            shown.Fields().ShouldContain(field => field.OnCommit != null && field.Placeholder == key, 1, name);
            shown.Words().Contains("waiting for you", StringComparison.Ordinal).ShouldBe(check.Code is not null, name);
            shown.Words().Contains("it was cancelled at GitHub", StringComparison.Ordinal).ShouldBe(check.Said is not null, name);
            // Whole: the library ends a label that does not fit in dots.
            labels.ShouldBeSubsetOf(shown.Texts(), name);
            if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE_DIR") is { Length: > 0 } folder)
            {
                await File.WriteAllBytesAsync(Path.Combine(folder, $"sign-in-{name}-{width}-{(night ? "night" : "day")}.png"), PngWriter.Encode(shown.Renderer.Surface.Pixels, width, (int)Shown.Height), TestContext.Current.CancellationToken);
            }
        }
    }

    [Fact]
    public async Task TheButtonTakesTheCodeAlongToGitHub()
    {
        var shown = await ShowAsync(Waits);
        shown.Texts().ShouldContain("WDJB-MJHT");
        shown.Texts().ShouldContain("Copy code and open browser ↗");

        shown.Press(Copy);

        _did.ShouldBe(["copied WDJB-MJHT", "opened https://github.com/login/device"]);
    }

    [Fact]
    public async Task TheCodeCanBeSelectedAndCopied()
    {
        var shown = await ShowAsync(Waits);
        var code = shown.Chrome.Settings.SelectableTextRegions.ToArray().Single(r => r.Text == "WDJB-MJHT");

        shown.Chrome.HandleInput(new InputEvent.MouseDown(code.X + 0.5f, code.Y + code.Height / 2f)).ShouldBeTrue();
        shown.Chrome.HandleInput(new InputEvent.MouseMove(code.X + code.Width - 0.5f, code.Y + code.Height / 2f, MouseButton.Left));
        shown.Chrome.HandleInput(new InputEvent.MouseUp(code.X + code.Width - 0.5f, code.Y + code.Height / 2f));
        shown.Chrome.HandleInput(new InputEvent.KeyDown(InputKey.C, InputModifier.Ctrl)).ShouldBeTrue();

        _did.ShouldBe(["copied WDJB-MJHT"]);
    }

    [Fact]
    public async Task ItsCodeAndItsButtonsStayWhileTheOtherChecksAreRead()
    {
        foreach (var (check, button) in new[] { (Waits, Copy), (SignedOut, Start) })
        {
            var shown = await ShowAsync(check);
            var whole = new TaskCompletionSource<SetupChecks>();
            shown.Chrome.Settings.LoadChecks = (_, _) => whole.Task;

            shown.Press("settings:checks:refresh");
            shown.Draw();

            shown.Buttons().ShouldNotContain("settings:checks:refresh", "they are being read");
            shown.Buttons().ShouldContain(button);
            shown.Words().ShouldNotContain("checking…");
            whole.SetResult(new SetupChecks { CheckedAt = DateTimeOffset.UtcNow, Checks = [check] });
        }
    }

    [Fact]
    public async Task AmongChecksOfHoursAgoItIsNotShownAsOld()
    {
        var other = new SetupCheck { Key = "autostart", Title = "pilot starts at logon", Ok = true, Line = "it does" };
        var shown = await ShowAsync(SignedOut);
        // As after a restart: the node still has what it measured hours ago, with the sign-in as it is now, and measures again.
        var whole = new TaskCompletionSource<SetupChecks>();
        shown.Chrome.Settings.LoadChecks = (_, _) => Task.FromResult(new SetupChecks { CheckedAt = DateTimeOffset.UtcNow - TimeSpan.FromHours(5), Checks = [SignedOut, other] });
        shown.Press("settings:checks:refresh");
        await UntilAsync(() => shown.Chrome.Settings.Checks?.Checks.Length == 2);
        shown.Draw();

        shown.Texts().ShouldContain("optional");
        shown.Texts().ShouldContain("done · checked 5h ago (stale)");
        whole.SetResult(new SetupChecks { CheckedAt = DateTimeOffset.UtcNow, Checks = [SignedOut, other] });
    }

    [Fact]
    public async Task ItsButtonEndsWhereRefreshDoesInTheMiddleOfTheRow()
    {
        foreach (var check in new[] { SignedOut, SignedIn })
        {
            var shown = await ShowAsync(check);
            var regions = new List<ClickableRegion>();
            shown.Chrome.Settings.CollectPaintedRegions(regions);
            var (refresh, button) = (Of("settings:checks:refresh"), Of(check.Ok ? Stop : Start));
            var title = shown.Chrome.Settings.SelectableTextRegions.ToArray().Single(r => r.Text == check.Title);

            (button.X + button.Width).ShouldBe(refresh.X + refresh.Width, 1f);
            // The row's own middle: 10 under that of its title, whose line of 22 has one of 18 below it.
            (button.Y + button.Height / 2f).ShouldBe(title.Y + title.Height / 2f + 10f, 2f);

            ClickableRegion Of(string action) => regions.Single(r => r.Result is HitResult.ButtonHit hit && hit.Action == action);
        }
    }

    [Fact]
    public async Task WhereNoPageCanBeOpenedTheCodeStandsAlone()
    {
        var shown = await ShowAsync(Waits, desktop: false);

        shown.Texts().ShouldContain("WDJB-MJHT");
        shown.Buttons().ShouldNotContain(Copy);
    }

    [Fact]
    public async Task TheRowIsReadAloneWhileItsCodeWaitsAndNoMoreOnceItIsOver()
    {
        var shown = await ShowAsync(Waits, alone: () => SignedIn);

        await UntilAsync(() => shown.Chrome.Settings.Checks?.Checks.Single().Ok == true);

        shown.Texts().ShouldContain("as ada, since 30 December 2026");
        shown.Draw();
        _did.ShouldBe(["read alone"]);
    }

    [Fact]
    public async Task APressIsFollowedByTheRowAloneAndNotByTheWholeChecklist()
    {
        var shown = await ShowAsync(SignedOut, alone: () => SignedIn);
        shown.Chrome.Settings.Send = (verb, args, _) =>
        {
            _did.Enqueue($"{verb} {string.Join(' ', args)}");
            return Task.FromResult(new SettingsReply("enter WDJB-MJHT at github.com/login/device until 14:32"));
        };

        shown.Press(Start);
        await UntilAsync(() => shown.Chrome.Settings.Checks?.Checks.Single().Ok == true);

        _did.ShouldBe([$"{Verbs.Setup} sign-in", "read alone"]);
        shown.Words().ShouldNotContain("WDJB-MJHT", Case.Sensitive, "its row had the code, and that is over");
    }

    [Theory]
    [InlineData("login", true)]
    [InlineData("log in", true)]
    [InlineData("sign in", true)]
    [InlineData("github", true)]
    [InlineData("login", false)]
    [InlineData("sign in", false)]
    public async Task TheSearchFindsItByWhatAPersonCallsIt(string words, bool signedOut)
    {
        var shown = await ShowAsync(signedOut ? SignedOut : SignedIn);
        shown.Chrome.Settings.Search.Text = words;

        shown.Texts().ShouldContain("pilot signed in with GitHub");
    }

    [Fact]
    public async Task AWholeReadThatWasAlreadyOutDoesNotPutTheOldRowBack()
    {
        var shown = await ShowAsync(SignedOut, alone: () => SignedIn);
        var whole = new TaskCompletionSource<SetupChecks>();
        shown.Chrome.Settings.LoadChecks = (_, _) => whole.Task;
        var sent = new TaskCompletionSource<SettingsReply>();
        shown.Chrome.Settings.Send = (_, _, _) => sent.Task;
        shown.Press(Start);
        shown.Press("settings:checks:refresh");

        sent.SetResult(new SettingsReply("done"));
        await UntilAsync(() => shown.Chrome.Settings.Checks?.Checks.Single().Ok == true);
        var at = DateTimeOffset.UtcNow;
        whole.SetResult(new SetupChecks { CheckedAt = at, Checks = [SignedOut] });
        await UntilAsync(() => shown.Chrome.Settings.Checks?.CheckedAt == at);

        shown.Chrome.Settings.Checks.ShouldNotBeNull().Checks.Single().Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task AKeyThatWasTypedIsNotRepeatedOnThePage()
    {
        var shown = await ShowAsync(SignedOut);
        var sent = new TaskCompletionSource<SettingsReply>();
        shown.Chrome.Settings.Send = (_, args, _) =>
        {
            _did.Enqueue(string.Join(' ', args));
            return sent.Task;
        };

        var box = shown.Fields().Single(field => field.Placeholder == "" && field.OnCommit is not null);
        box.Text = "AIza-the-key";
        await box.OnCommit.ShouldNotBeNull()(box.Text);
        box.Text.ShouldBeEmpty();

        await UntilAsync(() => !_did.IsEmpty);
        _did.ShouldBe(["sign-in-key AIza-the-key"]);
        shown.Texts().ShouldContain(text => text.Contains("Sign-in key…", StringComparison.Ordinal));
        shown.Texts().ShouldNotContain(text => text.Contains("AIza", StringComparison.Ordinal));
        shown.Fields().ShouldAllBe(field => !field.Text.Contains("AIza"));
        sent.SetResult(new SettingsReply("sign-in-key saved, and in force now"));
    }
}
