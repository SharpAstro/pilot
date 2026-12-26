using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// The references in the watchtower's words are links (PIL1860): a card link opens that card in the For you panel, a PR opens in the browser, and the
/// ones that leave the app read with the away mark. The pure rewrite first, then the Chat page of a chrome, every painted link clicked. CPU-rendered, no
/// window, no process, no wall-clock wait; a live window is the controller's to look at.
/// </summary>
public sealed class ChatLinksTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);
    private const float W = 1280f, H = 900f;
    private const string Pull = "https://github.com/SharpAstro/pilot/pull/";

    [Fact]
    public void ACardLinkInMarkdownIsKeptAndABareOneIsWordedByItsId()
    {
        ChatLinks.Rewrite("[the card](pilot://card/c1) and pilot://card/c2.").ShouldBe("[the card](pilot://card/c1) and [c2](pilot://card/c2).");
        ChatLinks.Rewrite("on SE1: pilot://card/c3?node=DE1, ok").ShouldBe("on SE1: [c3](pilot://card/c3?node=DE1), ok");
        ChatLinks.Rewrite("see pilot://flight/PIL1860/card-and-pr-links").ShouldBe("see [PIL1860/card-and-pr-links](pilot://flight/PIL1860/card-and-pr-links)");
    }

    [Fact]
    public void APullRequestIsWordedByItsRepoAndNumberWithTheAwayMarkWhicheverFormNamedIt()
    {
        var link = $"[SharpAstro/pilot#1901{Followable.Away}]({Pull}1901)";
        ChatLinks.Rewrite($"{Pull}1901").ShouldBe(link);
        ChatLinks.Rewrite($"{Pull}1901/files").ShouldBe(link, "another tab of the page is the page");
        ChatLinks.Rewrite("SharpAstro/pilot#1901").ShouldBe(link);
        ChatLinks.Rewrite($"done ({Pull}1901).").ShouldBe($"done ({link}).");
    }

    [Fact]
    public void AnyOtherBareWebAddressIsALinkOfItselfWithTheAwayMarkAndTheSentenceAroundItStaysOut()
    {
        ChatLinks.Rewrite("read https://example.org/a_b?x=1, then stop.").ShouldBe($"read [https://example.org/a\\_b?x=1{Followable.Away}](https://example.org/a_b?x=1), then stop.");
        ChatLinks.Rewrite("<https://example.org/x>").ShouldBe($"[https://example.org/x{Followable.Away}](https://example.org/x)");
    }

    [Fact]
    public void AMarkdownLinkToAWebPageGetsTheAwayMarkOnceAndAPilotOneNone()
    {
        var once = ChatLinks.Rewrite("[the docs](https://example.org/docs) and [a card](pilot://card/c1)");
        once.ShouldBe($"[the docs{Followable.Away}](https://example.org/docs) and [a card](pilot://card/c1)");
        ChatLinks.Rewrite(once).ShouldBe(once, "a second pass adds nothing");
        ChatLinks.Rewrite($"[PR]({Pull}7)").ShouldBe($"[PR{Followable.Away}]({Pull}7)");
    }

    [Fact]
    public void AFencedBlockAnImageAndALinkTargetAreLeftAlone()
    {
        var fenced = "before\n```\npilot://card/c9 SharpAstro/pilot#1 https://example.org\n```\nafter pilot://card/c8";
        ChatLinks.Rewrite(fenced).ShouldBe("before\n```\npilot://card/c9 SharpAstro/pilot#1 https://example.org\n```\nafter [c8](pilot://card/c8)");
        ChatLinks.Rewrite("~~~\nSharpAstro/pilot#1\n~~~").ShouldBe("~~~\nSharpAstro/pilot#1\n~~~");
        ChatLinks.Rewrite("![shot](https://example.org/a.png)").ShouldBe("![shot](https://example.org/a.png)");
        ChatLinks.Rewrite("[ref]: https://example.org/x").ShouldBe("[ref]: https://example.org/x");
        // The target of a link is not read again as a bare address.
        ChatLinks.Rewrite("[x](pilot://card/c1)").ShouldBe("[x](pilot://card/c1)");
    }

    [Fact]
    public void AnInlineCodeSpanOfExactlyOneReferenceIsLinkedAroundTheSpanAndAnyOtherIsLeft()
    {
        ChatLinks.Rewrite("run `pilot://card/c8` now").ShouldBe("run [`pilot://card/c8`](pilot://card/c8) now");
        ChatLinks.Rewrite("`SharpAstro/pilot#7`").ShouldBe($"[`SharpAstro/pilot#7`{Followable.Away}]({Pull}7)");
        ChatLinks.Rewrite("`pilot answer c8 SharpAstro/pilot#7`").ShouldBe("`pilot answer c8 SharpAstro/pilot#7`");
        ChatLinks.Rewrite("a `lone tick and SharpAstro/pilot#7").ShouldBe($"a `lone tick and [SharpAstro/pilot#7{Followable.Away}]({Pull}7)");
    }

    [Theory]
    [InlineData("see https://github.com/SharpAstro/pilot/issues/5#9 here")]
    [InlineData("a path src/Foo.cs#L12 and docs/plan#x")]
    [InlineData("a word xSharpAstro/pilot#1y and SharpAstro/pilot#12ab")]
    [InlineData("no pr: pilot://card/ and pilot://cards/x/y and https://")]
    public void AReferenceIsNotReadOutOfAUrlAPathOrAWord(string text)
    {
        var rewritten = ChatLinks.Rewrite(text);
        rewritten.ShouldNotContain($"{Pull}1)", Case.Sensitive, "no PR of a fragment");
        rewritten.ShouldNotContain("](https://github.com/SharpAstro/pilot/pull/9)");
        rewritten.ShouldNotContain("](https://github.com/src/Foo.cs/pull/");
        rewritten.ShouldNotContain("(pilot://card/)");
    }

    [Theory]
    [InlineData("see https://github.com/SharpAstro/pilot/issues/5#9 here", "see [https://github.com/SharpAstro/pilot/issues/5#9{A}](https://github.com/SharpAstro/pilot/issues/5#9) here")]
    [InlineData("a path src/Foo.cs#L12 and docs/plan#x", "a path [src/Foo.cs{A}](file:src/Foo.cs)#L12 and docs/plan#x")]
    [InlineData("a word xSharpAstro/pilot#1y and SharpAstro/pilot#12ab", "a word xSharpAstro/pilot#1y and SharpAstro/pilot#12ab")]
    [InlineData("src/Foo.cs#12", "[src/Foo.cs{A}](file:src/Foo.cs)#12")]
    public void AReferenceIsNotReadOutOfAUrlAPathOrAWordExactly(string text, string expected) =>
        ChatLinks.Rewrite(text).ShouldBe(expected.Replace("{A}", Followable.Away));

    [Fact]
    public void ALinkToOnePrCommentKeepsTheShortWordsAndTheAddressOwnFragment()
    {
        ChatLinks.Rewrite($"{Pull}1901#issuecomment-5").ShouldBe($"[SharpAstro/pilot#1901{Followable.Away}]({Pull}1901#issuecomment-5)");
    }

    [Fact]
    public void AWebAddressWithParenthesesIsALinkWithTheParenthesesEscapedInItsTarget()
    {
        ChatLinks.Rewrite("see https://en.wikipedia.org/wiki/A_(b) now").ShouldBe(
            $"see [https://en.wikipedia.org/wiki/A\\_(b){Followable.Away}](https://en.wikipedia.org/wiki/A_%28b%29) now");
    }

    [Theory]
    [InlineData("1. run this:\n\n    ```\n    src/Foo.cs:3\n    ```\n")]
    [InlineData("- one\n  - nested:\n\n    ```\n    src/Foo.cs:3\n    ```\n")]
    [InlineData("- ```\n  src/Foo.cs:3\n  ```\n")]
    [InlineData("> ```\n> src/Foo.cs:3\n> ```\n")]
    [InlineData("1. ~~~\n   SharpAstro/pilot#1\n   ~~~\n")]
    public void AFencedBlockInsideAListOrAQuoteIsLeftAlone(string markdown) => ChatLinks.Rewrite(markdown).ShouldBe(markdown);

    [Fact]
    public void ALinkAfterAFenceInAListIsMadeAgain()
    {
        ChatLinks.Rewrite("- ```\n  src/Foo.cs:3\n  ```\nthen src/Foo.cs:4").ShouldBe(
            $"- ```\n  src/Foo.cs:3\n  ```\nthen [src/Foo.cs:4{Followable.Away}](file:src/Foo.cs#L4)");
    }

    [Theory]
    [InlineData("[Foo.cs](src/Foo.cs:12)", "[Foo.cs{A}](file:src/Foo.cs#L12)")]
    [InlineData(@"[x](C:\repo\Foo.cs:3)", "[x{A}](file:///C:/repo/Foo.cs#L3)")]
    [InlineData("[the repo](SharpAstro/DIR.Lib)", "[the repo](SharpAstro/DIR.Lib)")]
    public void AMarkdownLinkWhoseTargetIsAPlainPathIsAFileLink(string text, string expected) =>
        ChatLinks.Rewrite(text).ShouldBe(expected.Replace("{A}", Followable.Away));

    [Fact]
    public void AWindowsPathWithASpaceIsLeftAsWordsNotCutIntoAWrongRelativeLink()
    {
        const string text = @"open C:\Program Files\foo\bar.cs:3 now";
        ChatLinks.Rewrite(text).ShouldBe(text);
    }

    [Fact]
    public void WordsWithNoReferenceAreTheSameText()
    {
        const string plain = "Nothing to open here: **bold**, a list\n- one\n- two\n\nand `code`.";
        ChatLinks.Rewrite(plain).ShouldBe(plain);
        ChatLinks.Rewrite("").ShouldBe("");
    }

    // ----- file references (PIL1860): by shape alone, no disk read -----

    [Fact]
    public void AnAbsoluteOrRelativePathWithALineIsALinkCarryingAFileUrlWithTheAwayMark()
    {
        ChatLinks.Rewrite(@"see C:\repo\src\Foo.cs:12:3.").ShouldBe($@"see [C:\\repo\\src\\Foo.cs:12:3{Followable.Away}](file:///C:/repo/src/Foo.cs#L12C3).");
        ChatLinks.Rewrite("in /home/me/a.py:7, then").ShouldBe($"in [/home/me/a.py:7{Followable.Away}](file:///home/me/a.py#L7), then");
        ChatLinks.Rewrite("edit src/Pilot.Ui/ChatLinks.cs:20.").ShouldBe($"edit [src/Pilot.Ui/ChatLinks.cs:20{Followable.Away}](file:src/Pilot.Ui/ChatLinks.cs#L20).");
        ChatLinks.Rewrite("the .github/docs/ui-changes.md page").ShouldBe($"the [.github/docs/ui-changes.md{Followable.Away}](file:.github/docs/ui-changes.md) page");
        ChatLinks.Rewrite("a path with a space: `/tmp/a b/c.txt`").ShouldBe("a path with a space: `/tmp/a b/c.txt`", "a code span of more than one word is left");
    }

    [Theory]
    [InlineData("choose and/or decide")]
    [InlineData("SharpAstro/pilot#12 and SharpAstro/pilot")]
    [InlineData("read https://example.org/a/b.html now")]
    [InlineData("or example.org/x.html, or e.g./i.e in words")]
    [InlineData("version v1.2.3 and README.md and Makefile and a/b.1x and a/b")]
    [InlineData("a network address file://host/a.cs and //host/share/a.cs")]
    [InlineData("the repos SharpAstro/DIR.Lib, SharpAstro/SdlVulkan.Renderer and SharpAstro/LALR.CC")]
    public void WhatIsNotAFileByItsShapeIsNotTakenForOne(string text)
    {
        ChatLinks.Rewrite(text).ShouldNotContain("](file:");
    }

    [Fact]
    public void AMarkdownLinkToAFileUrlGetsTheAwayMarkOnceAndOneToAHostGetsNone()
    {
        var once = ChatLinks.Rewrite("[the file](file:///C:/a%20b.cs#L3) and [other](file://host/a.cs)");
        once.ShouldBe($"[the file{Followable.Away}](file:///C:/a%20b.cs#L3) and [other](file://host/a.cs)");
        ChatLinks.Rewrite(once).ShouldBe(once);
        ChatLinks.Rewrite("`src/Foo.cs:3`").ShouldBe($"[`src/Foo.cs:3`{Followable.Away}](file:src/Foo.cs#L3)");
        ChatLinks.Rewrite("`rm src/Foo.cs`").ShouldBe("`rm src/Foo.cs`");
        ChatLinks.Rewrite("```\nsrc/Foo.cs:3\n```").ShouldBe("```\nsrc/Foo.cs:3\n```");
    }

    [Theory]
    [InlineData("C:/repo/a b/Foo.cs", 12, 3)]
    [InlineData("/home/me/a(1).py", 7, null)]
    [InlineData("src/Pilot.Ui/ChatLinks.cs", null, null)]
    public void AFileReferenceSurvivesItsUrl(string path, int? line, int? column)
    {
        var file = new FileRef(path, line, column);
        FileRef.TryFromUrl(file.Url, out var back).ShouldBeTrue();
        back.ShouldBe(file);
        file.Url.ShouldNotContain(" ");
        file.Url.ShouldNotContain("(");
    }

    [Theory]
    [InlineData("https://example.org/a.cs")]
    [InlineData("file://host/a.cs")]
    [InlineData("file:///a.cs?x=1")]
    [InlineData("file:///a.cs#frag")]
    [InlineData("file:%2F%2Fhost/share/a.cs")]
    [InlineData("file:%5C%5Chost%5Cshare%5Ca.cs")]
    [InlineData("file:///%2F%2Fhost/share/a.cs")]
    [InlineData("file:C:x.cs")]
    [InlineData("file:///a%0Ab.cs")]
    [InlineData("file:")]
    public void AUrlThatIsNotALocalFileIsRefused(string url) => FileRef.TryFromUrl(url, out _).ShouldBeFalse();

    // ----- the Chat page of a chrome, every painted link clicked -----

    private static CardRow Card(string id) => new()
    {
        Id = id, Bin = CardBin.Ring, Kind = "leg-failed", Subject = "flight/PIL1860", Title = $"PIL1860 needs an answer about {id}",
        Detail = "exit code 1 from dotnet test", At = At, State = CardState.Open,
    };

    internal const string Answer =
        "Three cards need you: [PIL1860 needs an answer](pilot://card/c1), pilot://card/c2 and, on the other node, pilot://card/c3?node=DE1.\n\n"
        + "PRs: https://github.com/SharpAstro/pilot/pull/1901, SharpAstro/DIR.Lib#412 and [the review fix](https://github.com/SharpAstro/pilot/pull/1902).\n\n"
        + "Docs: https://example.org/docs and `pilot://card/c8` and `SharpAstro/pilot#7`.\n\n"
        + "```\npilot://card/c9\nSharpAstro/pilot#1\n```\n";

    internal sealed class Window : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new((uint)W, (uint)H);
        private readonly PageData _data = PageData.For("sample");
        public readonly PilotChrome<RgbaImage> Chrome;
        public readonly List<string> Web = [];
        public readonly CardsScreen Cards = CardsScreen.From([Card("c1"), Card("c2"), Card("c3"), Card("c8")]);

        private readonly FlightsScreen? _flights;

        public Window(string answer, bool night = false, FlightsScreen? flights = null)
        {
            _flights = flights;
            var sessions = new SessionsView<RgbaImage>(_renderer);
            Chrome = new PilotChrome<RgbaImage>(_renderer, sessions) { FontPath = SessionsCapture.FontPath, Clock = () => At };
            Chrome.Night.On = night;
            Chrome.Nodes.Choices = [new NodeMark("se1", "se1", "SE1", Here: true), new NodeMark("de1:47731", "de1:47731", "DE1", Here: false)];
            TranscriptEntry[] feed = [new() { Index = 0, Kind = TranscriptKind.Assistant, Text = answer, At = At }];
            Chrome.Chat.Load = (after, _) => Task.FromResult(after < 0 ? new ChatPage { Entries = feed, Total = 1 } : new ChatPage { Entries = [], Total = 1 });
            Chrome.Chat.OnSend = _ => Task.FromResult<string?>(null);
            // The host's web opener, which a pilot: link must never reach.
            Chrome.Chat.OpenLink = Web.Add;
            Chrome.Show(PilotPage.Chat);
            for (var i = 0; i < 100 && Chrome.Chat.Entries.Count < 1; i++)
            {
                Frame();
                Task.Delay(50, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
            }
            Chrome.Chat.Entries.Count.ShouldBe(1, "the page did not finish loading");
            Frame();
            Frame();
        }

        public void Frame() => Chrome.Render(_data.Sessions, _flights ?? _data.Flights, Cards, _data.Jobs, _data.Fleet, _data.Repos, new RectF32(0, 0, W, H), _data.Machines);

        public List<ClickableRegion> Links()
        {
            var regions = new List<ClickableRegion>();
            Chrome.Chat.CollectPaintedRegions(regions);
            return [.. regions.Where(r => r.Result is HitResult.LinkHit)];
        }

        public string Texts() => ChatPictureFeedTests.Flat(string.Join('\n', Layout.Engine.Arrange(Chrome.Chat.Tree(), new Rect<float>(0, 0, W, H),
                new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, 1f))
            .Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)));

        public string[] Urls() => [.. Links().Select(l => ((HitResult.LinkHit)l.Result).Url).Distinct()];

        public void Click(string url) => Links().First(l => ((HitResult.LinkHit)l.Result).Url == url).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);

        public void Dispose() => _renderer.Dispose();
    }

    [Fact]
    public void EveryReferenceInTheAnswerIsALinkAndNoneIsMadeOfWhatIsInCode()
    {
        using var w = new Window(Answer);
        w.Urls().ShouldBe(
        [
            "pilot://card/c1", "pilot://card/c2", "pilot://card/c3?node=DE1", Pull + "1901", "https://github.com/SharpAstro/DIR.Lib/pull/412", Pull + "1902",
            "https://example.org/docs", "pilot://card/c8", Pull + "7",
        ], ignoreOrder: true);
        w.Texts().ShouldContain("pilot://card/c9", Case.Sensitive, "the fenced block is words");
    }

    [Fact]
    public void ACardLinkOpensThatCardInTheForYouPanelAndTheNodeOneShowsThatNodeFirst()
    {
        using var w = new Window(Answer);

        w.Click("pilot://card/c1");
        w.Chrome.Cards.HighlightedCard.ShouldBe("c1");
        w.Chrome.Notifications.Open.ShouldBeTrue("the For you panel is open on it");

        w.Frame();
        w.Click("pilot://card/c2");
        w.Chrome.Cards.HighlightedCard.ShouldBe("c2");

        w.Frame();
        w.Click("pilot://card/c8");
        w.Chrome.Cards.HighlightedCard.ShouldBe("c8", "a card named in a code span opens as well");

        w.Frame();
        w.Click("pilot://card/c3?node=DE1");
        w.Chrome.Nodes.Picked.ToArray().ShouldBe(["de1:47731"], "that node alone is shown");
        w.Chrome.Cards.HighlightedCard.ShouldBe("c3");

        w.Web.ShouldBeEmpty("a pilot: link never reaches the web or shell opener");
    }

    [Fact]
    public void EachPullRequestFormReachesTheWebOpenerWithThePullRequestsAddress()
    {
        using var w = new Window(Answer);
        foreach (var url in new[] { Pull + "1901", "https://github.com/SharpAstro/DIR.Lib/pull/412", Pull + "1902", Pull + "7", "https://example.org/docs" })
        {
            w.Click(url);
        }
        w.Web.ShouldBe([Pull + "1901", "https://github.com/SharpAstro/DIR.Lib/pull/412", Pull + "1902", Pull + "7", "https://example.org/docs"]);
        w.Web.ShouldAllBe(u => u.StartsWith("https://", StringComparison.Ordinal));
    }

    [Fact]
    public void WhatLeavesTheAppReadsWithTheAwayMarkAndACardLinkWithout()
    {
        using var w = new Window(Answer);
        var texts = w.Texts();
        foreach (var away in new[] { "SharpAstro/pilot#1901", "SharpAstro/DIR.Lib#412", "the review fix", "docs", "SharpAstro/pilot#7" })
        {
            texts.ShouldContain(away + Followable.Away, Case.Sensitive);
        }
        foreach (var here in new[] { "PIL1860 needs an answer", "c2", "c3", "c8" })
        {
            texts.ShouldNotContain(here + Followable.Away, Case.Sensitive);
        }
    }

    [Fact]
    public void ANodeTheWindowDoesNotKnowIsSaidAndNothingOpens()
    {
        using var w = new Window("on pilot://card/c3?node=NOWHERE please");
        w.Click("pilot://card/c3?node=NOWHERE");
        w.Chrome.Cards.HighlightedCard.ShouldBeNull();
        w.Chrome.Notifications.History.Select(n => n.Text).ShouldContain(t => t.Contains("NOWHERE"));
        w.Web.ShouldBeEmpty();
    }

    [Fact]
    public void TheSessionsPagesTranscriptKeepsWebOnlyLinks()
    {
        var web = new List<string>();
        var said = new List<string>();
        // The opener of the hosts', with nothing started.
        var view = new TranscriptEntryView { OpenLink = link => said.Add(SystemOpen.Link(link, what => { web.Add(what); return true; })?.Said ?? "opened") };
        List<TranscriptEntry> entries = [new() { Index = 0, Kind = TranscriptKind.Assistant, Text = "[card](pilot://card/c1) pilot://card/c2 https://example.org/x [pr](https://example.org/pr)", At = At }];
        using var renderer = new RgbaImageRenderer(900, 400);
        var arranged = Layout.Engine.Arrange(Layout.Builder.VStack([.. view.Rows(entries, live: false)]), new Rect<float>(0, 0, 900, 400),
            new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        var text = ChatPictureFeedTests.Flat(string.Join('\n', arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)));

        text.ShouldContain("pilot://card/c2", Case.Sensitive, "a bare reference stays words");
        text.ShouldContain("https://example.org/x", Case.Sensitive);
        text.ShouldNotContain(Followable.Away.Trim(), Case.Sensitive);
        foreach (var other in new[] { "pilot://card/c1", "file:///C:/repo/Foo.cs", "mailto:ada@example.org" })
        {
            view.Follow(other);
        }
        web.ShouldBeEmpty("nothing here opens them");
        said.ShouldBe([SystemOpen.NotWeb, SystemOpen.NotWeb, SystemOpen.NotWeb]);
        view.Follow("https://example.org/pr");
        web.ShouldBe(["https://example.org/pr"]);
    }
}
