using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The setup rows of #1895: the Crash dumps row in each state, with its Install and Remove, its waiting words, its refusal and its commands.</summary>
public sealed class SetupRowsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Folder = @"C:\Users\ada\AppData\Local\pilot2\crash-dumps";

    private static readonly string[] Add =
    [
        $"reg add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\Windows Error Reporting\\LocalDumps\\pilot-node.exe\" /v DumpFolder /t REG_EXPAND_SZ /d \"{Folder}\" /f",
        "reg add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\Windows Error Reporting\\LocalDumps\\pilot-node.exe\" /v DumpType /t REG_DWORD /d 1 /f",
    ];

    private static readonly SettingsPage Page = new()
    {
        File = @"C:\Users\ada\AppData\Local\pilot2\settings.json",
        Settings = [new SettingRow { Key = "lan", Label = "On the LAN", Detail = "Listen on the LAN", Value = "on", Saved = "on", Source = SettingSources.File, Choices = ["on", "off"] }],
    };

    private static SetupCheck Missing => new()
    {
        Key = "crash-dumps", Title = "Crash dumps", Ok = false, Optional = true, Prompts = true, ByHand = Add,
        Line = $"Keep a crash dump when pilot-node crashes: Windows Error Reporting then writes one to {Folder}. Install asks Windows once for administrator rights to set that",
        Fix = "Install it",
    };

    private static readonly (string Name, SetupCheck Check)[] States =
    [
        ("missing", Missing),
        ("waiting", Missing with { Fix = null, Waiting = true, Line = "waiting for Windows: answer its administrator prompt; the setting is read again when it ends" }),
        ("refused", Missing with { Said = "Windows was not given permission; nothing was changed" }),
        ("failed", Missing with { Said = "Windows ran the script and it failed: Requested registry access is not allowed." }),
        ("installed", new SetupCheck
        {
            Key = "crash-dumps", Title = "Crash dumps", Ok = true, Optional = true, Prompts = true,
            Line = $"Windows keeps a crash dump of pilot-node in {Folder} (dump type 1)",
            ByHand = ["reg delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\Windows Error Reporting\\LocalDumps\\pilot-node.exe\" /f"],
            Also = new SetupAction { Label = "Remove it", Key = "no-crash-dumps" },
        }),
    ];

    private sealed record Shown(PilotChrome<RgbaImage> Chrome, RgbaImageRenderer Renderer, List<(string Verb, string[] Args)> Sent);

    private static async Task<Shown> ShowAsync(SetupCheck check, int width, bool night)
    {
        const uint Height = 560;
        var renderer = new RgbaImageRenderer((uint)width, Height);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Night.On = night;
        var sent = new List<(string Verb, string[] Args)>();
        var checks = new SetupChecks { CheckedAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(3), Checks = [check] };
        chrome.Settings.Load = _ => Task.FromResult(Page);
        chrome.Settings.LoadChecks = (_, _) => Task.FromResult(checks);
        chrome.Settings.Send = (verb, args, _) =>
        {
            lock (sent)
            {
                sent.Add((verb, args));
            }
            return Task.FromResult(new SettingsReply("done"));
        };
        chrome.Show(PilotPage.Settings);
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, Height));
        await WaitAsync(() => chrome.Settings.Page is not null && chrome.Settings.Checks is not null);
        chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, Height));
        return new Shown(chrome, renderer, sent);
    }

    private static void Draw(Shown s, int width) => s.Chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, width, 560));

    private static List<string> Buttons(Shown s)
    {
        var regions = new List<ClickableRegion>();
        s.Chrome.Settings.CollectPaintedRegions(regions);
        return [.. regions.Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action)];
    }

    private static void Click(Shown s, string action)
    {
        var regions = new List<ClickableRegion>();
        s.Chrome.Settings.CollectPaintedRegions(regions);
        var click = regions.Where(r => r.Result is HitResult.ButtonHit b && b.Action == action).Select(r => r.OnClick).FirstOrDefault(c => c is not null);
        click.ShouldNotBeNull($"a button {action}").Invoke(InputModifier.None);
    }

    private static string AllText(Shown s, int width)
    {
        var arranged = Layout.Engine.Arrange(s.Chrome.Settings.Tree(DateTimeOffset.UtcNow), new Rect<float>(0, 0, width - 78, 2000f),
            new PixelMeasureContext<RgbaImage>(s.Renderer, SessionsCapture.FontPath, 1f));
        return System.Text.RegularExpressions.Regex.Replace(string.Join(' ', arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)), @"\s+", " ");
    }

    private static void Capture(Shown s, int width, string name)
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE_DIR") ?? Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS");
        if (dir is { Length: > 0 })
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, $"{name}-{width}.png"), PngWriter.Encode(s.Renderer.Surface.Pixels, width, 560));
        }
    }

    [Theory]
    [InlineData(760, false)]
    [InlineData(1600, false)]
    [InlineData(760, true)]
    [InlineData(1600, true)]
    public async Task EachStateOfTheCrashDumpsRowShowsWhatItShouldAndIsCaptured(int width, bool night)
    {
        foreach (var (name, check) in States)
        {
            using var shown = new DisposableShown(await ShowAsync(check, width, night));
            var s = shown.Value;
            var buttons = Buttons(s);
            var text = AllText(s, width);
            switch (name)
            {
                case "missing" or "refused" or "failed":
                    buttons.ShouldContain("settings:fix:crash-dumps");
                    buttons.ShouldContain("settings:commands:crash-dumps");
                    text.ShouldNotContain("reg add");
                    text.ShouldContain("Keep a crash dump");
                    if (name == "refused")
                    {
                        text.ShouldContain("Windows was not given permission; nothing was changed");
                    }
                    if (name == "failed")
                    {
                        text.ShouldContain("Requested registry access is not allowed.");
                    }
                    break;
                case "waiting":
                    text.ShouldContain("waiting for Windows");
                    break;
                case "installed":
                    buttons.ShouldContain("settings:fix:no-crash-dumps");
                    text.ShouldContain("crash");
                    break;
            }

            if (name is "missing")
            {
                Capture(s, width, $"crash-dumps-missing-{(night ? "night" : "light")}");
                Click(s, "settings:commands:crash-dumps");
                Draw(s, width);
                AllText(s, width).ShouldContain("reg add");
                AllText(s, width).ShouldContain("DumpType");
                Capture(s, width, $"crash-dumps-commands-{(night ? "night" : "light")}");
                Click(s, "settings:commands:crash-dumps");
                Draw(s, width);
                AllText(s, width).ShouldNotContain("reg add");
            }
            else
            {
                Capture(s, width, $"crash-dumps-{name}-{(night ? "night" : "light")}");
            }
        }
    }

    [Theory]
    [InlineData(760)]
    [InlineData(1000)]
    [InlineData(1600)]
    public async Task ACheckLineIsBesideItsTitleOnlyWhereItFitsAndElseWrapsUnderIt(int width)
    {
        // Under the letters a wide row holds, yet wider than what a narrow row leaves: it was cut to "waiting for Windows: ans…".
        var check = States.Single(s => s.Name == "waiting").Check;
        using var shown = new DisposableShown(await ShowAsync(check, width, night: false));
        var s = shown.Value;
        var measure = new PixelMeasureContext<RgbaImage>(s.Renderer, SessionsCapture.FontPath, 1f);
        var arranged = Layout.Engine.Arrange(s.Chrome.Settings.Tree(DateTimeOffset.UtcNow), new Rect<float>(0, 0, width - 78, 2000f), measure);
        var beside = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text text } && text.Value == check.Line).ToArray();
        foreach (var line in beside)
        {
            s.Renderer.MeasureText(check.Line.AsSpan(), SessionsCapture.FontPath, 12f).Width.ShouldBeLessThanOrEqualTo(line.Bounds.Width + 0.5f);
        }
        beside.Length.ShouldBe(width == 1600 ? 1 : 0);
        AllText(s, width).ShouldContain("read again when it ends");
    }

    [Fact]
    public async Task InstallAndRemoveAreTheSetupVerbOnTheirOwnKeys()
    {
        var installed = await ShowAsync(States[4].Check, 1280, night: false);
        Click(installed, "settings:fix:no-crash-dumps");
        await WaitAsync(() => { lock (installed.Sent) { return installed.Sent.Count == 1; } });
        installed.Sent[0].Verb.ShouldBe(Verbs.Setup);
        installed.Sent[0].Args.ShouldBe(["no-crash-dumps"]);

        var missing = await ShowAsync(Missing, 1280, night: false);
        Click(missing, "settings:fix:crash-dumps");
        await WaitAsync(() => { lock (missing.Sent) { return missing.Sent.Count == 1; } });
        missing.Sent[0].Args.ShouldBe(["crash-dumps"]);
    }

    [Fact]
    public async Task AnOlderNodesRowWithNoNewMembersLooksAsItAlwaysDid()
    {
        var old = new SetupCheck { Key = "crash-dumps", Title = "Crash dumps", Ok = false, Optional = true, Line = "a pilot-node crash leaves no dump" };
        var s = await ShowAsync(old, 1280, night: false);

        Buttons(s).ShouldNotContain("settings:commands:crash-dumps");
        AllText(s, 1280).ShouldContain("a pilot-node crash leaves no dump");
    }

    private sealed class DisposableShown(Shown value) : IDisposable
    {
        public Shown Value => value;

        public void Dispose() => value.Renderer.Dispose();
    }

    private static async Task WaitAsync(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
        {
            await Task.Delay(25, Ct);
        }
        done().ShouldBeTrue();
    }
}
