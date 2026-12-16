using System.Collections.Immutable;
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

    private const string KeptIn = @"kept by this node, for its watchtower only, and kept across a fresh watchtower, in C:\Users\SebastianGodelet\AppData\Local\pilot2\data\watchtower-allowed.json";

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
        Regions(chat).Single(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);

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

    // Rules as the node words them, two of them long and alike up to their tails.
    private static ChatPage Long() => Page(
        AllowRuleWords.Rule("long", "r1", At), AllowRuleWords.Rule("long-main", "r2", At), AllowRuleWords.Rule("prefix", "r3", At), AllowRuleWords.Rule("fetch", "r4", At), AllowRuleWords.Rule("mcp", "r5", At));

    private static ChatPage Many() => Page([.. Enumerable.Range(1, 40).Select(i => AllowRuleWords.Rule(i % 2 == 0 ? "long" : "prefix", $"r{i}", At))]);

    /// <summary>Forty rules scroll inside the panel: the last one's Revoke is reached by the wheel, never cut off.</summary>
    [Fact]
    public async Task ManyRulesScrollInThePanelAndTheLastOneCanBeRevoked()
    {
        var revoked = new List<string>();
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, Many, revoked);
        await Open(chat);
        Click(chat, "chat:allowed");
        Has(chat, "chat:revoke:r1").ShouldBeTrue();
        Has(chat, "chat:revoke:r40").ShouldBeFalse("it is below the panel's foot");

        var first = Regions(chat).Single(r => r.Result is HitResult.ButtonHit { Action: "chat:revoke:r1" });
        var (x, y) = (first.X - 20f, first.Y + first.Height / 2);
        chat.ScrollTargetAt(x, y).ShouldNotBeNull("the list scrolls under the pointer").HandleInput(new InputEvent.Scroll(-400f, x, y)).ShouldBeTrue();
        Click(chat, "chat:revoke:r40");
        await Until(() => revoked.Count == 1);
        revoked.ShouldBe(["r40"]);
    }

    [Fact]
    public async Task ALongRuleIsListedWholeSoTwoAlikeAreToldApart()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, Long);
        await Open(chat);
        Click(chat, "chat:allowed");

        // Broken at separators, so the pieces are joined again to read them.
        var text = Described(chat).Replace(" ", "");
        foreach (var id in new[] { "long", "long-main", "mcp" })
        {
            text.ShouldContain(AllowRuleWords.Says(id).Replace(" ", ""));
        }
    }

    public static IEnumerable<TheoryDataRow<int, bool, string>> Sizes() =>
        from size in new[] { 500, 1280, 2000 }
        from night in new[] { false, true }
        from state in new[] { "list", "revoking", "refused", "many" }
        select new TheoryDataRow<int, bool, string>(size, night, state) { TestDisplayName = $"{state} {size}px {(night ? "night" : "day")}" };

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task NoTextOverlapsWithLongRulesAndPathsInEachState(int width, bool night, string state)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var chat = Chat(renderer, state == "many" ? Many : Long, night: night);
        await Open(chat);
        Click(chat, "chat:allowed");
        if (state is "revoking" or "refused")
        {
            var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.OnRevokeAllow = _ => answer.Task;
            Click(chat, "chat:revoke:r1");
            await Until(() => chat.Presses.PendingOf("chat:revoke:r1") is not null);
            if (state == "refused")
            {
                answer.SetResult(@"refused: the rule could not be dropped from C:\Users\SebastianGodelet\AppData\Local\pilot2\data\watchtower-allowed.json: it is open in another program");
                await Until(() => chat.Presses.RefusedOf("chat:revoke:r1") is not null);
            }
        }
        TextOverlap.Faults(Arranged(chat, renderer, width, 800)).ShouldBeEmpty();
        // Twice, as a window does: a scroll bar is known to be needed only from the frame before.
        chat.Render(new RectF32(0, 0, width, 800));
        chat.Render(new RectF32(0, 0, width, 800));
        MaybeCapture(renderer, width, night, state);
    }

    private static ImmutableArray<Layout.ArrangedNode<float>> Arranged(ChatView<RgbaImage> chat, RgbaImageRenderer renderer, int width, int height) =>
        Layout.Engine.Arrange(chat.Tree(), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

    private static void MaybeCapture(RgbaImageRenderer renderer, int width, bool night, string state)
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } art ? art : Path.GetTempPath();
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 })
        {
            return;
        }
        File.WriteAllBytes(Path.Combine(dir, $"chat-allowed-{state}-{width}{(night ? "-night" : "")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, 800));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TextAndButtonEdgesMeetAaOnThePanelsGroundAsDrawn(bool night)
    {
        using var renderer = new RgbaImageRenderer(1280, 4000);
        var chat = Chat(renderer, Long, night: night);
        await Open(chat);
        Click(chat, "chat:allowed");

        PanelContrast.ShouldMeetAa(Arranged(chat, renderer, 1280, 4000), night ? Palette.Night : Palette.Standard, buttons: 5);
    }
}
