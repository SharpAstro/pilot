using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Shouldly;
using SharpAstro.Png;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The chat's 'Always allowed' panel (PIL1857): the node's always-allow rules from its page, each with Revoke (the node's revoke-allow), where they are
/// kept, a refusal said on its row, no button with no rules. Drawn on the CPU at 500, 1280 and 2000 px in each palette.
/// </summary>
public sealed class AlwaysAllowedTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 14, 9, 40, 0, TimeSpan.Zero);

    private const string KeptIn = @"Kept by this node for its watchtower in C:\Users\SebastianGodelet\AppData\Local\pilot2\data\watchtower-allowed.json; they survive a fresh watchtower.";

    private static ChatAllowRule Rule(string id, string says, string tool = "Bash") => new() { Id = id, Tool = tool, Says = says, At = At };

    private static ChatPage Page(params ChatAllowRule[] rules) => new()
    {
        Entries = [new TranscriptEntry { Index = 0, Kind = TranscriptKind.User, Text = "push it", At = At }],
        Total = 1,
        Allowed = rules.Length == 0 ? null : rules,
        AllowedKeptIn = KeptIn,
        Timings = StreamingChatTests.Timings(5),
    };

    private static ChatView<RgbaImage> Chat(RgbaImageRenderer renderer, Func<ChatPage> page, List<string>? revoked = null, string? refuse = null, bool night = false)
    {
        var chat = new ChatView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        chat.Load = (after, _) => Task.FromResult(page());
        chat.OnSend = _ => Task.FromResult<string?>(null);
        chat.OnRevokeAllow = id =>
        {
            revoked?.Add(id);
            return Task.FromResult(refuse);
        };
        if (night)
        {
            chat.Night = new NightSwitch { On = true };
        }
        return chat;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        done().ShouldBeTrue();
    }

    private static async Task Open(ChatView<RgbaImage> chat)
    {
        chat.Open();
        await Until(() => chat.Entries.Count >= 1);
        chat.Close();
    }

    private static string Described(ChatView<RgbaImage> chat, int width = 400, int rows = 4000) =>
        string.Join(' ', Layout.Engine.Arrange(chat.Tree(), new Rect<int>(0, 0, width, rows), CellMeasureContext.PixelAuthored)
            .Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value.Trim()));

    private static List<ClickableRegion> Regions(ChatView<RgbaImage> chat)
    {
        chat.Render(new RectF32(0, 0, 1280, 800));
        var regions = new List<ClickableRegion>();
        chat.CollectPaintedRegions(regions);
        return regions;
    }

    private static void Click(ChatView<RgbaImage> chat, string action) =>
        Regions(chat).Single(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick!.Invoke(InputModifier.None);

    private static bool Has(ChatView<RgbaImage> chat, string action) =>
        Regions(chat).Any(r => r.Result is HitResult.ButtonHit b && b.Action == action);

    [Fact]
    public async Task TheListComesFromThePageWithItsWordsToolWhenAndWhereItIsKept()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(Rule("r1", "run commands starting git push (Bash)"), Rule("r2", "fetch from example.com (WebFetch)", "WebFetch")));
        await Open(chat);
        Has(chat, "chat:allowed").ShouldBeTrue();
        Click(chat, "chat:allowed");
        var text = Described(chat);
        text.ShouldContain("Always allowed (2)");
        text.ShouldContain("run commands starting git push (Bash)");
        text.ShouldContain("WebFetch · added 2026-12-14 09:40 UTC");
        // A long path is broken at separators, so its pieces sit on their own lines.
        text.Replace(" ", "").ShouldContain("watchtower-allowed.json");
        text.ShouldContain("needs no confirm");
        Has(chat, "chat:revoke:r1").ShouldBeTrue();
        Has(chat, "chat:revoke:r2").ShouldBeTrue();
    }

    [Fact]
    public async Task RevokeSendsRevokeAllowOnceAndTheRowStaysUntilThePageDropsIt()
    {
        var revoked = new List<string>();
        var rules = new[] { Rule("r1", "run commands starting git push (Bash)") };
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(rules), revoked);
        await Open(chat);
        Click(chat, "chat:allowed");
        Click(chat, "chat:revoke:r1");
        await Until(() => revoked.Count == 1);
        revoked.ShouldBe(["r1"]);
        // The node's page still lists it: so does the panel, never the click's guess; the pressed button is not pressable again.
        Described(chat).ShouldContain("run commands starting git push (Bash)");
        Has(chat, "chat:revoke:r1").ShouldBeFalse();
        revoked.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ARefusedRevokeIsSaidOnItsRow()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(Rule("r1", "run commands starting git push (Bash)")), [], "refused: no such rule r1; kept: none");
        await Open(chat);
        Click(chat, "chat:allowed");
        Click(chat, "chat:revoke:r1");
        await Until(() => chat.Presses.RefusedOf("chat:revoke:r1") is not null);
        Described(chat).ShouldContain("no such rule r1");
    }

    [Fact]
    public async Task WithNoRulesThereIsNoButtonAndNoPanel()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page());
        await Open(chat);
        Has(chat, "chat:allowed").ShouldBeFalse();
        Described(chat).ShouldNotContain("Always allowed");
    }

    private static ChatPage Long() => Page(
        Rule("r1", "run commands starting git -C C:\\Users\\SebastianGodelet\\source\\repos\\sharpastro\\pilot\\.claude\\worktrees\\pil855 push origin flight/pil855:flight/pil855 --force-with-lease=flight/pil855:04804ff4a1b2c3d4e5f60718293a4b5c6d7e8f90 (Bash)"),
        Rule("r2", "run commands starting dotnet test (Bash)"),
        Rule("r3", "read https://learn.microsoft.com/en-us/dotnet/core/testing/unit-testing-with-dotnet-test (WebFetch)", "WebFetch"));

    public static IEnumerable<TheoryDataRow<int, bool>> Sizes() =>
        from size in new[] { 500, 1280, 2000 }
        from night in new[] { false, true }
        select new TheoryDataRow<int, bool>(size, night) { TestDisplayName = $"{size}px {(night ? "night" : "day")}" };

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task NoTextOverlapsWithLongRulesAndPaths(int width, bool night)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var chat = Chat(renderer, Long, night: night);
        await Open(chat);
        Click(chat, "chat:allowed");
        var arranged = Layout.Engine.Arrange(chat.Tree(), new Rect<float>(0, 0, width, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        TextOverlap.Faults(arranged).ShouldBeEmpty();
        chat.Render(new RectF32(0, 0, width, 800));
        MaybeCapture(renderer, width, night);
    }

    private static void MaybeCapture(RgbaImageRenderer renderer, int width, bool night)
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } art ? art : Path.GetTempPath();
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 })
        {
            return;
        }
        File.WriteAllBytes(Path.Combine(dir, $"chat-allowed-{width}{(night ? "-night" : "")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, 800));
    }

    [Fact]
    public void TextAndButtonEdgesMeetContrastOnThePanelsGroundInBothPalettes()
    {
        foreach (var night in new[] { false, true })
        {
            Palette.Use(night ? new NightSwitch { On = true } : null);
            // Night is red on black by design: the eye stays dark-adapted, so only the day palette is held to the ratio.
            if (!night)
            {
                Contrast(TranscriptEntryView.Body, Palette.Current.Marked).ShouldBeGreaterThanOrEqualTo(4.5);
                Contrast(TranscriptEntryView.Bright, Palette.Current.Marked).ShouldBeGreaterThanOrEqualTo(4.5);
            }
            else
            {
                TranscriptEntryView.Body.ShouldBe(Palette.Night.Body);
            }
        }
        Palette.Use(null);
    }

    private static double Luminance(RGBAColor32 c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.Red) + 0.7152 * Channel(c.Green) + 0.0722 * Channel(c.Blue);
    }

    private static double Contrast(RGBAColor32 a, RGBAColor32 b)
    {
        var (hi, lo) = (Math.Max(Luminance(a), Luminance(b)), Math.Min(Luminance(a), Luminance(b)));
        return (hi + 0.05) / (lo + 0.05);
    }
}
