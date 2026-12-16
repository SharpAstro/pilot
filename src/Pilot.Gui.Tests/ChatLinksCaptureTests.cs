using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// Captures of the Chat page with an answer holding every kind of link (PIL1860), day and night, narrow and wide, written to PILOT_JOB_ARTIFACTS for
/// the PR, and the contrast a link is read at against the ground it is drawn on.
/// </summary>
public sealed class ChatLinksCaptureTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    private static string ArtifactDir()
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } given ? given : System.IO.Path.Combine(AppContext.BaseDirectory, "captures");
        Directory.CreateDirectory(dir);
        return dir;
    }

    // Every kind of link, a PR with a long title at the wrap edge among them, and a long answer around them.
    private const string LongAnswer =
        "Three things need you. First [PIL1860 needs an answer about the card and PR links in the chat, a long title that wraps at the edge](pilot://card/c1), "
        + "then pilot://card/c2 and, on the other node, pilot://card/c3?node=DE1.\n\n"
        + "The PRs: https://github.com/SharpAstro/pilot/pull/1901, SharpAstro/DIR.Lib#412 and [Watchtower chat: a permission prompt appears inline, naming the tool and what it would do, with allow once and always allow](https://github.com/SharpAstro/pilot/pull/1902). "
        + "A link at the wrap edge: lorem ipsum dolor sit amet consectetur adipiscing elit sed do eiusmod tempor SharpAstro/pilot#1860 incididunt ut labore.\n\n"
        + "Docs: https://example.org/a/very/long/path/that/has/no/spaces/in/it/at/all/and/keeps/going/until/it/is/broken/at/a/slash and `pilot://card/c8` and `SharpAstro/pilot#7`.\n\n"
        + "Files: C:\\Users\\someone\\source\\repos\\sharpastro\\pilot\\.claude\\worktrees\\pil1860\\src\\Pilot.Ui\\TranscriptEntryView.cs:925, `src/Pilot.Gui.Tests/ChatFileLinksTests.cs:40` and /home/someone/repos/sharpastro/pilot/src/Pilot.Ui/EditorOpen.cs.\n\n"
        + "```\npilot://card/c9 stays words in a fenced block\n```\n";

    [Theory]
    [InlineData(false, 560, 900)]
    [InlineData(false, 1500, 800)]
    [InlineData(true, 560, 900)]
    [InlineData(true, 1500, 800)]
    public async Task TheChatShowsEveryKindOfLinkReadableAndTheAwayMarkOnlyAfterWhatLeavesTheApp(bool night, int width, int height)
    {
        var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        try
        {
            var sessions = new SessionsView<RgbaImage>(renderer);
            var chrome = new PilotChrome<RgbaImage>(renderer, sessions) { FontPath = SessionsCapture.FontPath, Clock = () => At };
            chrome.Night.On = night;
            TranscriptEntry[] feed =
            [
                new() { Index = 0, Kind = TranscriptKind.User, Text = "what needs me?", At = At },
                new() { Index = 1, Kind = TranscriptKind.Assistant, Text = LongAnswer, At = At },
            ];
            chrome.Chat.Load = (after, _) => Task.FromResult(after < 0 ? new ChatPage { Entries = feed, Total = 2 } : new ChatPage { Entries = [], Total = 2 });
            chrome.Chat.OnSend = _ => Task.FromResult<string?>(null);
            chrome.Chat.OpenLink = _ => { };
            chrome.Show(PilotPage.Chat);
            var data = PageData.For("sample");
            void Frame() => chrome.Render(data.Sessions, data.Flights, null, data.Jobs, data.Fleet, data.Repos, new RectF32(0, 0, width, height), data.Machines);
            for (var i = 0; i < 100 && chrome.Chat.Entries.Count < 2; i++)
            {
                Frame();
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
            chrome.Chat.Entries.Count.ShouldBe(2, "the page did not finish loading");
            Frame();
            Frame();

            // The links are drawn in the link ink, which reads at 4.5:1 on the chat's ground in this palette.
            var ground = Palette.Current.Ground;
            Contrast.Ratio(TranscriptEntryView.LinkInk, ground).ShouldBeGreaterThanOrEqualTo(4.5, $"night {night}");
            var arranged = Layout.Engine.Arrange(chrome.Chat.Tree(), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
            var words = arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().ToList();
            var linked = words.Where(t => t.Color == TranscriptEntryView.LinkInk).ToList();
            linked.ShouldNotBeEmpty("the links are drawn in the link ink");
            var all = ChatPictureFeedTests.Flat(string.Join('\n', words.Select(t => t.Value)));
            all.ShouldContain("SharpAstro/pilot#1901" + Followable.Away);
            all.ShouldNotContain("c2" + Followable.Away);
            // A long path is broken after its separators into several words, so it is compared with its white space gone; the away mark follows its last word.
            var squeezed = string.Concat(all.Where(c => !char.IsWhiteSpace(c)));
            var away = string.Concat(Followable.Away.Where(c => !char.IsWhiteSpace(c)));
            squeezed.ShouldContain("TranscriptEntryView.cs:925" + away, Case.Sensitive);
            squeezed.ShouldContain("ChatFileLinksTests.cs:40" + away, Case.Sensitive);
            all.ShouldContain("pilot://card/c9", Case.Sensitive, "a fenced block is words");

            var regions = new List<ClickableRegion>();
            chrome.Chat.CollectPaintedRegions(regions);
            regions.Count(r => r.Result is HitResult.LinkHit).ShouldBeGreaterThan(10);

            var path = System.IO.Path.Combine(ArtifactDir(), $"chat-links-{(night ? "night" : "day")}-{width}.png");
            File.WriteAllBytes(path, PngWriter.Encode(renderer.Surface.Pixels, width, height));
        }
        finally
        {
            renderer.Dispose();
        }
    }
}
