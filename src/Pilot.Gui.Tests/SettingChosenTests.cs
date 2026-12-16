using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1896 (#1893): the choice in force is lit, and a value that is none of the choices is shown as its own segment, so no row looks unset.
/// The node says which choice is in force (<see cref="SettingRow.Chosen"/>); an older node says none and the page compares the spelling.
/// </summary>
public sealed class SettingChosenTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SettingRow Real(string key) => SettingsPageCaptureTests.RealRows().Single(r => r.Key == key);

    private const string Prune = "maintenance-prune-hours";

    // The node's answer for each state the issue names.
    private static SettingRow PruneRow(string value, string? chosen, bool saved = true) =>
        Real(Prune) with { Value = value, Saved = saved ? value : null, Source = saved ? SettingSources.File : SettingSources.Default, Chosen = chosen };

    private static readonly (string Name, SettingRow Row)[] States =
    [
        ("prune-default", PruneRow("", "off", saved: false)),
        ("prune-22-06", PruneRow("22:00-06:00", "22-06")),
        ("prune-off", PruneRow("", "off")),
        ("prune-own-22-30", PruneRow("22:30-06:00", null)),
        ("spot-price-default", Real("bench-spot-price") with { Chosen = "0.30" }),
        ("investigations-32", Real("autopilot-investigations") with { Value = "32", Saved = "32", Source = SettingSources.File, Chosen = null }),
    ];

    [Fact]
    public void TheChoiceTheNodeNamesIsTheLitOneWhateverTheSpelling()
    {
        var row = PruneRow("22:00-06:00", "22-06");
        SettingsView<RgbaImage>.ChosenIndex(row).ShouldBe(Array.IndexOf(row.Choices, "22-06"));
        SettingsView<RgbaImage>.OwnValue(row).ShouldBeNull();
        var price = Real("bench-spot-price") with { Chosen = "0.30" };
        price.Choices[SettingsView<RgbaImage>.ChosenIndex(price)].ShouldBe("0.30");
        SettingsView<RgbaImage>.OwnValue(price).ShouldBeNull();
    }

    [Fact]
    public void AValueThatIsNoneOfTheChoicesIsShownAsItsOwnLitSegment()
    {
        var row = PruneRow("22:30-06:00", null);
        SettingsView<RgbaImage>.ChosenIndex(row).ShouldBe(-1);
        SettingsView<RgbaImage>.OwnValue(row).ShouldBe("22:30-06:00");
        var investigations = States.Single(s => s.Name == "investigations-32").Row;
        SettingsView<RgbaImage>.OwnValue(investigations).ShouldBe("32");
        // A choice that is lit has no segment of its own, and an empty value says nothing to show.
        SettingsView<RgbaImage>.OwnValue(PruneRow("", "off")).ShouldBeNull();
    }

    [Fact]
    public void AnOlderNodeThatSendsNoChosenIsReadByItsSpelling()
    {
        var row = Real("autopilot-investigations") with { Value = "8", Saved = "8", Chosen = null };
        row.Choices[SettingsView<RgbaImage>.ChosenIndex(row)].ShouldBe("8");
        SettingsView<RgbaImage>.OwnValue(row).ShouldBeNull();
    }

    [Fact]
    public void APendingRowLightsWhatRunsNowAndNotWhatIsSaved()
    {
        // Saved 16, running 8: the lit segment is the one in force (8), the line under the row says 16 waits for a restart.
        var row = Real("autopilot-investigations") with { Value = "8", Saved = "16", Pending = true, Source = SettingSources.File, Chosen = "8" };
        row.Choices[SettingsView<RgbaImage>.ChosenIndex(row)].ShouldBe("8");
        // The same from an older node, which sends no Chosen.
        (row with { Chosen = null }).Choices[SettingsView<RgbaImage>.ChosenIndex(row with { Chosen = null })].ShouldBe("8");
    }

    [Theory]
    // Saved on, off still running: the switch is on and a press turns it off again.
    [InlineData("off", "on", true, "settings:lan:off")]
    // The saved value taken out while on still runs: the default is the other side of the pair.
    [InlineData("on", null, true, "settings:lan:on")]
    // Nothing waits: what runs.
    [InlineData("on", "on", false, "settings:lan:off")]
    [InlineData("off", null, false, "settings:lan:on")]
    public async Task ASwitchShowsWhatIsSetAlsoWhileItWaitsForARestart(string runs, string? saved, bool pending, string press)
    {
        using var renderer = new RgbaImageRenderer(1280, 600);
        var row = Real("lan") with { Value = runs, Chosen = runs, Saved = saved, Pending = pending, Source = SettingSources.File };
        var chrome = await SettingsPageCaptureTests.Loaded(renderer, SettingsPageCaptureTests.RealPage([row]), night: false, 1280, 600);
        var regions = new List<ClickableRegion>();
        chrome.Settings.CollectPaintedRegions(regions);
        var actions = regions.Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action).Where(a => a is "settings:lan:on" or "settings:lan:off").Distinct();
        actions.ShouldBe([press]);
    }

    [Fact]
    public void TheOwnValueSegmentIsInTheWidthTheRowNeedsAndDoesNothingWhenPressed()
    {
        var plain = Real("autopilot-investigations") with { Value = "8", Chosen = "8" };
        var own = plain with { Value = "32", Saved = "32", Chosen = null };
        float Measure(string text, float size) => text.Length * size * 0.5f;
        SettingsView<RgbaImage>.EditorNeed(own, Measure).ShouldBeGreaterThan(SettingsView<RgbaImage>.EditorNeed(plain, Measure));
    }

    [Fact]
    public async Task PressingTheOwnValueSegmentSendsNothingAndPressingAChoiceSends()
    {
        using var renderer = new RgbaImageRenderer(1280, 600);
        var page = SettingsPageCaptureTests.RealPage([States.Single(s => s.Name == "investigations-32").Row]);
        var chrome = await SettingsPageCaptureTests.Loaded(renderer, page, night: false, 1280, 600);
        var sent = 0;
        chrome.Settings.Send = (_, _, _) =>
        {
            Interlocked.Increment(ref sent);
            return Task.FromResult(new SettingsReply("ok", ReplyKind.Done));
        };
        var regions = new List<ClickableRegion>();
        chrome.Settings.CollectPaintedRegions(regions);
        var buttons = regions.Where(r => r.Result is HitResult.ButtonHit).ToDictionary(r => ((HitResult.ButtonHit)r.Result).Action, r => r);
        buttons.ShouldContainKey("settings:autopilot-investigations:own");
        buttons.ShouldContainKey("settings:autopilot-investigations:8");
        buttons["settings:autopilot-investigations:own"].OnClick?.Invoke(InputModifier.None);
        await Task.Delay(50, Ct);
        Volatile.Read(ref sent).ShouldBe(0);
        buttons["settings:autopilot-investigations:8"].OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        for (var i = 0; i < 200 && Volatile.Read(ref sent) == 0; i++)
        {
            await Task.Delay(25, Ct);
        }
        Volatile.Read(ref sent).ShouldBe(1);
    }

    [Theory]
    [InlineData(760, false)]
    [InlineData(760, true)]
    [InlineData(1600, false)]
    [InlineData(1600, true)]
    public async Task EachStateOfTheChosenValueIsCaptured(int width, bool night)
    {
        var dir = SettingsPageCaptureTests.CaptureDir();
        foreach (var (name, row) in States)
        {
            using var renderer = new RgbaImageRenderer((uint)width, 320);
            await SettingsPageCaptureTests.Loaded(renderer, SettingsPageCaptureTests.RealPage([row]), night, width, 320);
            if (dir is not null)
            {
                File.WriteAllBytes(Path.Combine(dir, $"{name}-{width}-{(night ? "night" : "standard")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, 320));
            }
        }
    }
}
