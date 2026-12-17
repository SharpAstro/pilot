using System.Collections.Immutable;
using System.Text.Json;
using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Shouldly;
using SharpAstro.Png;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The chat's 'Waiting on you' panel (PIL855): a permission prompt with Allow once, Always allow and Deny, a question with its options (radio marks, or
/// checkboxes for several), an Other box and Send answer. Drawn on the CPU from sample pages at a narrow and a wide size, with long
/// realistic content, in each palette; the answer is the node's answer-ask, once.
/// </summary>
public sealed class WaitingOnYouTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 8, 9, 40, 12, TimeSpan.Zero);

    // Worded by the node itself (AllowRuleWords): the long one's summary is cut there, its input and its rule are whole.
    private static ChatAsk Prompt(bool lengthen) => AllowRuleWords.Ask(lengthen ? "long" : "short", "p1", At);

    private const string KeptIn = @"kept by this node, for its watchtower only, and kept across a fresh watchtower, in C:\Users\SebastianGodelet\AppData\Local\pilot2\data\watchtower-allowed.json";

    private static ChatAnswer Ended(string id, string outcome, int after) => new() { Id = id, Summary = "run: git push origin main (Bash)", Outcome = outcome, At = At.AddSeconds(30 + after), AfterEntry = 1 };

    private static ChatAnswer[] AllEnds() =>
    [
        Ended("a1", "allowed", 1), Ended("a2", "always allowed: run commands starting git push (Bash)", 2), Ended("a3", "denied", 3),
        Ended("a4", "cancelled", 4), Ended("a5", "allowed by a kept rule: run commands starting git push (Bash)", 5),
    ];

    private static ChatAsk Question(bool multi, bool lengthen) => new()
    {
        Id = "q1",
        Tool = "AskUserQuestion",
        Summary = "Which repo?",
        At = At,
        Questions =
        [
            new ChatAskQuestion
            {
                Header = "Repo",
                Question = lengthen
                    ? "Which repo should the flight for issue 12 fly in? It touches the sky map and its renderer, so both tianwen and the renderer fit, and the choice decides who reviews it and where its PR is opened."
                    : "Which repo should the flight fly in?",
                MultiSelect = multi,
                Options =
                [
                    new ChatAskOption { Label = "tianwen", Description = lengthen ? "The sky map and its tests live here; the leg's files overlap PIL850's, which is flying now" : "the sky map" },
                    new ChatAskOption { Label = "pilot", Description = "this one" },
                    new ChatAskOption { Label = lengthen ? "SdlVulkan.Renderer (a sibling clone, so a change that spans repos is its own flight)" : "renderer" },
                ],
            },
        ],
    };

    private static ChatPage Page(params ChatAsk[] asks) => Page(null, asks);

    private static ChatPage Page(ChatAnswer[]? answered, params ChatAsk[] asks) => new()
    {
        Entries =
        [
            new TranscriptEntry { Index = 0, Kind = TranscriptKind.User, Text = "push the flight and tell me when it is up", At = At },
            new TranscriptEntry { Index = 1, Kind = TranscriptKind.Assistant, Text = "Pushing it now, I need your leave for the push.", At = At.AddSeconds(5) },
        ],
        Total = 2,
        Working = true,
        Doing = "running pilot status",
        Asks = asks,
        AllowedKeptIn = KeptIn,
        Answered = answered,
        Timings = StreamingChatTests.Timings(5),
    };

    private sealed record Answer(string Id, string Decision, string? Words);

    private static ChatView<RgbaImage> Chat(RgbaImageRenderer renderer, Func<ChatPage> page, List<Answer>? answers = null, bool night = false, string? refuse = null)
    {
        var chat = new ChatView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        chat.Load = (after, _) =>
        {
            var current = page();
            return Task.FromResult(after < 0 ? current : current with { Entries = [.. current.Entries.Where(e => e.Index > after)] });
        };
        chat.OnSend = _ => Task.FromResult<string?>(null);
        chat.OnAnswerAsk = (id, decision, words) =>
        {
            answers?.Add(new Answer(id, decision, words));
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
        await Until(() => chat.Entries.Count >= 2);
        chat.Close();
    }

    private static string Described(ChatView<RgbaImage> chat, int width = 160, int rows = 160) =>
        string.Join(' ', Layout.Engine.Arrange(chat.Tree(), new Rect<int>(0, 0, width, rows), CellMeasureContext.PixelAuthored)
            .Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value.Trim()));

    private static List<string> Actions(ChatView<RgbaImage> chat)
    {
        chat.Render(new RectF32(0, 0, 1280, 800));
        var regions = new List<ClickableRegion>();
        chat.CollectPaintedRegions(regions);
        return [.. regions.Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action)];
    }

    private static void Click(ChatView<RgbaImage> chat, string action)
    {
        chat.Render(new RectF32(0, 0, 1280, 800));
        var regions = new List<ClickableRegion>();
        chat.CollectPaintedRegions(regions);
        regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
    }

    /// <summary>pilot-tui draws the question's rows in cells, where an edge would take a row of cells above and below each (#953): a row is as tall as its lines, picked or not.</summary>
    [Fact]
    public async Task AQuestionsRowsInTheTerminalAreAsTallAsTheirLinesAndPickingMovesNone()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(Question(multi: false, lengthen: false)));
        chat.Cells = true;
        await Open(chat);
        (int Y, int Height)[] Rows() => [.. Layout.Engine.Arrange(chat.Tree(), new Rect<int>(0, 0, 160, 160), CellMeasureContext.PixelAuthored)
            .Where(a => a.Node.Hit is HitResult.ButtonHit { Action: var action } && action.StartsWith("chat:ask:q1:pick:", StringComparison.Ordinal)).Select(a => (a.Bounds.Y, a.Bounds.Height))];
        var before = Rows();
        before.Select(r => r.Height).ShouldBe([2, 2, 1], "two options say what they are under their label, the third is its label alone");

        Click(chat, "chat:ask:q1:pick:0:2");

        Rows().ShouldBe(before);
    }

    /// <summary>The hint under the options goes once one is picked, and the panel stands on the chat's bottom edge: its line stays, so no row moves under the pointer (#953).</summary>
    [Fact]
    public async Task PickingAnOptionMovesNoRowInTheWindow()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(Question(multi: false, lengthen: false)));
        await Open(chat);
        (float X, float Y, float Width, float Height)[] Rows()
        {
            chat.Render(new RectF32(0, 0, 1280, 800));
            var regions = new List<ClickableRegion>();
            chat.CollectPaintedRegions(regions);
            return [.. regions.Where(r => r.Result is HitResult.ButtonHit { Action: var action } && action.StartsWith("chat:ask:q1:pick:", StringComparison.Ordinal)).Select(r => (r.X, r.Y, r.Width, r.Height))];
        }
        var before = Rows();
        before.Length.ShouldBe(3);

        Click(chat, "chat:ask:q1:pick:0:2");

        Rows().ShouldBe(before);
    }

    [Fact]
    public async Task APromptShowsTheToolAndItsInputWithAllowAndDenyAndAllowAnswersItOnce()
    {
        var answers = new List<Answer>();
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(Prompt(false)), answers);
        await Open(chat);

        var text = Described(chat);
        text.ShouldContain("Waiting on you");
        text.ShouldContain("run: git push origin main (Bash)");
        text.ShouldContain("git push origin main");
        var actions = Actions(chat);
        actions.ShouldContain("chat:ask:p1:allow");
        actions.ShouldContain("chat:ask:p1:deny");

        Click(chat, "chat:ask:p1:allow");
        await Until(() => answers.Count == 1);
        answers.ShouldBe([new Answer("p1", "allow", null)]);
        // While the node has the answer a second press does nothing.
        chat.Presses.PendingOf("chat:ask:p1").ShouldBeNull();
    }

    /// <summary>Allow runs the whole call, so the panel shows the whole of a long command (PIL855's review): nothing past 600 characters is cut.</summary>
    [Fact]
    public async Task ALongCommandIsShownWholeWithItsTail()
    {
        var command = "git commit -m \"" + string.Join(" ", Enumerable.Range(0, 200).Select(i => $"word{i}")) + " TAILMARKER\"";
        command.Length.ShouldBeGreaterThan(600);
        var ask = Prompt(false) with { Input = JsonSerializer.Serialize(new { command }) };
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(ask), []);
        await Open(chat);

        // Laid out at a page tall enough that the capped panel holds it all: nothing cut, the tail is there.
        Described(chat, 1280, 4000).ShouldContain("TAILMARKER");
    }

    [Fact]
    public async Task EachOfTheThreeButtonsAnswersItsDecisionOnce()
    {
        foreach (var (hit, decision) in new[] { ("allow", "allow"), ("always", "always"), ("deny", "deny") })
        {
            var answers = new List<Answer>();
            using var renderer = new RgbaImageRenderer(1280, 800);
            var chat = Chat(renderer, () => Page(Prompt(false)), answers);
            await Open(chat);
            var text = Described(chat);
            text.ShouldContain("Allow once");
            text.ShouldContain("Always allow");
            text.ShouldContain("Deny");
            Click(chat, $"chat:ask:p1:{hit}");
            await Until(() => answers.Count == 1);
            answers.ShouldBe([new Answer("p1", decision, null)]);
        }
    }

    [Fact]
    public async Task ThePromptSaysWhatAlwaysAllowKeepsAndWhereAndTheLongOneIsWrappedWhole()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(Prompt(false)));
        await Open(chat);
        var text = Described(chat);
        text.ShouldContain("Always allow keeps: run commands starting git push (Bash); kept by this node");
        text.Replace(" ", "").ShouldContain("watchtower-allowed.json");

        var chat2 = Chat(renderer, () => Page(Prompt(true)));
        await Open(chat2);
        // Broken at separators, so the pieces are joined again to read it: the node's whole rule, its tail with it.
        Described(chat2, 400, 4000).Replace(" ", "").ShouldContain(("Always allow keeps: " + AllowRuleWords.Says("long")).Replace(" ", ""));
    }

    [Fact]
    public async Task TheNodesAnswersAreQuietLinesInItsWords()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(AllEnds()));
        await Open(chat);
        var text = Described(chat);
        text.ShouldContain("You allowed once: run: git push origin main (Bash)");
        text.ShouldContain("You always allowed: run commands starting git push (Bash)");
        text.ShouldContain("You denied: run: git push origin main (Bash)");
        text.ShouldContain("Called off: run: git push origin main (Bash)");
        text.ShouldContain("Allowed by your rule: run: git push origin main (Bash)");
    }

    [Fact]
    public void AnAlwaysWhoseRuleWasNotKeptReadsAsAllowedOnceAndSaysWhy() =>
        ChatView<RgbaImage>.AnsweredWords(Ended("a1", ChatAnswer.RuleNotKept + "the disk is full", 1))
            .ShouldBe("You allowed once: run: git push origin main (Bash). Always allow was not kept: the disk is full");

    /// <summary>With no words for what would be kept (an unreadable rules file, an older node) Always allow could only be refused, so it is not offered.</summary>
    [Fact]
    public async Task APromptTheNodeCouldKeepNoRuleForOffersNoAlwaysAllow()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(Prompt(false) with { AlwaysSays = null }));
        await Open(chat);

        var actions = Actions(chat);
        actions.ShouldContain("chat:ask:p1:allow");
        actions.ShouldContain("chat:ask:p1:deny");
        actions.ShouldNotContain("chat:ask:p1:always");
        Described(chat).ShouldNotContain("Always allow");
    }

    /// <summary>A rule for one exact command is as long as the command: its words scroll in their share of the panel, and the buttons stay in view.</summary>
    [Theory]
    [InlineData(500)]
    [InlineData(1280)]
    public async Task AVeryLongRuleNeverPushesTheButtonsOutOfView(int width)
    {
        var command = "git commit -m \"" + string.Join(" ", Enumerable.Range(0, 600).Select(i => $"word{i}")) + "\"";
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var chat = Chat(renderer, () => Page(Prompt(false) with { Input = JsonSerializer.Serialize(new { command }), AlwaysSays = $"run: {command} (Bash)" }));
        await Open(chat);

        chat.Render(new RectF32(0, 0, width, 800));
        chat.Render(new RectF32(0, 0, width, 800));
        var regions = new List<ClickableRegion>();
        chat.CollectPaintedRegions(regions);
        foreach (var decision in new[] { "allow", "always", "deny" })
        {
            var button = regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == $"chat:ask:p1:{decision}");
            button.Height.ShouldBeGreaterThan(20f, decision);
            (button.Y + button.Height).ShouldBeLessThan(760f, decision);
        }
        TextOverlap.Faults(Arranged(chat, renderer, width, 800)).ShouldBeEmpty();
    }

    /// <summary>An answer's line stands after the entry the node names, so what is said later is drawn below it and the line scrolls away with the feed.</summary>
    [Fact]
    public async Task AnAnswersLineStandsAfterItsEntryAndALaterMessageIsDrawnBelowIt()
    {
        TranscriptEntry Said(int index, string text) => new() { Index = index, Kind = TranscriptKind.Assistant, Text = text, At = At.AddSeconds(index) };
        var feed = new List<TranscriptEntry> { Said(0, "FIRST"), Said(1, "SECOND") };
        ChatAnswer[] answered =
        [
            Ended("a1", "allowed", 1) with { Summary = "ONE", AfterEntry = 0 }, Ended("a2", "denied", 2) with { Summary = "TWO", AfterEntry = 1 },
            Ended("a3", "cancelled", 3) with { Summary = "THREE", AfterEntry = 1 }, Ended("a4", "allowed", 4) with { Summary = "UNPLACED", AfterEntry = null },
        ];
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page() with { Entries = [.. feed], Total = feed.Count, Answered = answered, Working = false, Doing = null });
        await Open(chat);
        Order(chat, "FIRST", "ONE", "SECOND", "TWO", "THREE", "UNPLACED");

        // A call and what it gave back are one row: a line after the result stands after the call's row.
        feed.Add(new TranscriptEntry { Index = 2, Kind = TranscriptKind.ToolUse, Tool = "Bash", Text = "CALLED", ToolUseId = "t1", At = At });
        feed.Add(new TranscriptEntry { Index = 3, Kind = TranscriptKind.ToolResult, Text = "done", ToolUseId = "t1", At = At });
        answered = [.. answered.Take(3), Ended("a5", "allowed", 5) with { Summary = "AFTERCALL", AfterEntry = 3 }];
        feed.Add(Said(4, "LATER"));
        chat.Open();
        await Until(() => chat.Entries.Count == 5);
        chat.Close();
        Order(chat, "FIRST", "ONE", "SECOND", "TWO", "THREE", "CALLED", "AFTERCALL", "LATER");

        static void Order(ChatView<RgbaImage> chat, params string[] words)
        {
            var text = Described(chat, 400, 4000);
            words.Select(w => text.IndexOf(w, StringComparison.Ordinal)).ShouldBeInOrder(SortDirection.Ascending, text);
            words.ShouldAllBe(w => text.Contains(w, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task APressShowsWorkingUntilTheNodeAnswersAndARefusalIsSaidUnderTheButtons()
    {
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(Prompt(false)));
        chat.OnAnswerAsk = (_, _, _) => gate.Task;
        await Open(chat);
        Click(chat, "chat:ask:p1:always");
        await Until(() => chat.Presses.PendingOf("chat:ask:p1") is not null);
        Described(chat).ShouldContain("Always allow …");
        gate.SetResult("refused: nope, called off");
        await Until(() => chat.Presses.RefusedOf("chat:ask:p1") is not null);
        Described(chat).ShouldContain("nope, called off");
    }

    [Fact]
    public async Task ADeniedPromptAndARefusedAnswerAreSaidUnderTheButtons()
    {
        var answers = new List<Answer>();
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(Prompt(false)), answers, refuse: "refused: ask p1 is not waiting: it was answered already, or claude called it off");
        await Open(chat);

        Click(chat, "chat:ask:p1:deny");
        await Until(() => answers.Count == 1);
        answers[0].ShouldBe(new Answer("p1", "deny", null));
        await Until(() => chat.Presses.RefusedOf("chat:ask:p1") is not null);
        Described(chat).ShouldContain("not waiting");
    }

    [Fact]
    public async Task AQuestionShowsItsOptionsWithMarksAndSendsAnswerOnlyOnceItHasOne()
    {
        var answers = new List<Answer>();
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(Question(false, false)), answers);
        await Open(chat);

        var text = Described(chat);
        text.ShouldContain("Waiting on you");
        text.ShouldContain("Which repo should the flight fly in?");
        System.Text.RegularExpressions.Regex.IsMatch(text, @"○\s*tianwen").ShouldBeTrue("an option is a radio row (the shared choice list)");
        text.ShouldContain("Other");
        text.ShouldContain("Choose an option or write your own.");
        // Nothing chosen: no Send answer to press, and Decline is there.
        var before = Actions(chat);
        before.ShouldNotContain("chat:ask:q1:answer");
        before.ShouldContain("chat:ask:q1:deny");

        Click(chat, "chat:ask:q1:pick:0:2");
        System.Text.RegularExpressions.Regex.IsMatch(Described(chat), @"●\s*pilot").ShouldBeTrue();
        Actions(chat).ShouldContain("chat:ask:q1:answer");
        Click(chat, "chat:ask:q1:pick:0:1");
        // One choice: the other is let go.
        var after = Described(chat);
        System.Text.RegularExpressions.Regex.IsMatch(after, @"●\s*tianwen").ShouldBeTrue();
        System.Text.RegularExpressions.Regex.IsMatch(after, @"○\s*pilot").ShouldBeTrue();

        Click(chat, "chat:ask:q1:answer");
        await Until(() => answers.Count == 1);
        answers[0].Id.ShouldBe("q1");
        answers[0].Decision.ShouldBe("answer");
        JsonDocument.Parse(answers[0].Words.ShouldNotBeNull()).RootElement.GetProperty("Which repo should the flight fly in?").GetString().ShouldBe("tianwen");
    }

    [Fact]
    public async Task AMultiSelectQuestionTakesCheckboxesAndAnOtherBoxAndJoinsTheAnswers()
    {
        var answers = new List<Answer>();
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(Question(true, false)), answers);
        await Open(chat);
        Described(chat).ShouldContain("[ ] tianwen");

        Click(chat, "chat:ask:q1:pick:0:1");
        Click(chat, "chat:ask:q1:pick:0:3");
        Described(chat).ShouldContain("[x] tianwen");
        chat.OtherBox("q1", 0).Text = "and the docs";
        Click(chat, "chat:ask:q1:answer");
        await Until(() => answers.Count == 1);

        JsonDocument.Parse(answers[0].Words.ShouldNotBeNull()).RootElement.GetProperty("Which repo should the flight fly in?").GetString().ShouldBe("tianwen, renderer, and the docs");
    }

    [Fact]
    public async Task OtherWordsAnswerAQuestionWithNoOptionChosenAndDeclineDeniesIt()
    {
        var answers = new List<Answer>();
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(Question(false, false)), answers);
        await Open(chat);
        Described(chat);

        chat.OtherBox("q1", 0).Text = "a repo of my own";
        Click(chat, "chat:ask:q1:answer");
        await Until(() => answers.Count == 1);
        JsonDocument.Parse(answers[0].Words.ShouldNotBeNull()).RootElement.EnumerateObject().Single().Value.GetString().ShouldBe("a repo of my own");

        Click(chat, "chat:ask:q1:deny");
        await Until(() => answers.Count == 2);
        answers[1].ShouldBe(new Answer("q1", "deny", null));
    }

    [Fact]
    public async Task SeveralAsksShowTheFirstAndSayHowManyWait()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page(Prompt(false), Question(false, false)));
        await Open(chat);

        var text = Described(chat);
        text.ShouldContain("Waiting on you · 1 of 2");
        text.ShouldContain("run: git push origin main (Bash)");
        text.ShouldNotContain("Which repo should the flight fly in?");
    }

    [Fact]
    public async Task APageWithNoAsksShowsNoPanel()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var chat = Chat(renderer, () => Page());
        await Open(chat);

        Described(chat).ShouldNotContain("Waiting on you");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThePanelsTextsAndButtonEdgesMeetAaOnItsGroundAsDrawn(bool night)
    {
        using var renderer = new RgbaImageRenderer(1280, 2000);
        var chat = Chat(renderer, () => Page(Prompt(true)), night: night);
        await Open(chat);

        PanelContrast.ShouldMeetAa(Arranged(chat, renderer, 1280, 2000), night ? Palette.Night : Palette.Standard, buttons: 3);
    }

    private static ImmutableArray<Layout.ArrangedNode<float>> Arranged(ChatView<RgbaImage> chat, RgbaImageRenderer renderer, int width, int height) =>
        Layout.Engine.Arrange(chat.Tree(), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

    public static IEnumerable<TheoryDataRow<int, bool, bool, string>> Sizes() =>
        from size in new[] { 500, 1280, 2000 }
        from night in new[] { false, true }
        from lengthen in new[] { false, true }
        from kind in new[] { "prompt", "question", "several", "answered", "sending", "refused" }
        select new TheoryDataRow<int, bool, bool, string>(size, night, lengthen, kind) { TestDisplayName = $"{kind} {size}px {(night ? "night" : "day")} {(lengthen ? "long" : "sample")}" };

    private static ChatPage PageOf(string kind, bool lengthen) => kind switch
    {
        "prompt" => Page(Prompt(lengthen)),
        "question" => Page(Question(true, lengthen)),
        "answered" => Page(AllEnds(), Prompt(lengthen)),
        "sending" or "refused" => Page(Prompt(lengthen)),
        _ => Page(Question(false, lengthen), Prompt(lengthen)),
    };

    // Puts the prompt's panel in the state a press leaves it in: with the node (its answer held back), or refused.
    private static async Task PressFor(ChatView<RgbaImage> chat, string kind)
    {
        if (kind is not ("sending" or "refused"))
        {
            return;
        }
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.OnAnswerAsk = (_, _, _) => answer.Task;
        Click(chat, "chat:ask:p1:always");
        await Until(() => chat.Presses.PendingOf("chat:ask:p1") is not null);
        if (kind == "refused")
        {
            answer.SetResult("refused: ask p1 is not waiting: it was answered already, or claude called it off");
            await Until(() => chat.Presses.RefusedOf("chat:ask:p1") is not null);
        }
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task NoTextOverlapsAtNarrowAndWideSizesWithLongContentInEachPalette(int width, bool night, bool lengthen, string kind)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var chat = Chat(renderer, () => PageOf(kind, lengthen), night: night);
        await Open(chat);
        await PressFor(chat, kind);

        TextOverlap.Faults(Arranged(chat, renderer, width, 800)).ShouldBeEmpty();
        // A frame draws it all: the feed, the panel with its buttons, the box.
        chat.Render(new RectF32(0, 0, width, 800));
    }

    [Fact]
    public async Task CapturesAtNarrowAndWideSizes()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 })
        {
            return;
        }
        // The job's artifacts folder (the GUI lane's), else the temp folder: never the plane.
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } art ? art : Path.GetTempPath();
        foreach (var (width, night) in new[] { (520, false), (1280, false), (2000, false), (520, true), (1280, true), (2000, true) })
        {
            foreach (var kind in new[] { "prompt", "question", "answered", "sending", "refused" })
            {
                using var renderer = new RgbaImageRenderer((uint)width, 800);
                var chat = Chat(renderer, () => PageOf(kind, true), night: night);
                await Open(chat);
                if (kind == "question")
                {
                    Described(chat);
                    Click(chat, "chat:ask:q1:pick:0:1");
                    Click(chat, "chat:ask:q1:pick:0:3");
                }
                await PressFor(chat, kind);
                // Twice, as a window does: a scroll bar is known to be needed only from the frame before.
                chat.Render(new RectF32(0, 0, width, 800));
                chat.Render(new RectF32(0, 0, width, 800));
                File.WriteAllBytes(Path.Combine(dir, $"chat-waiting-{kind}-{width}{(night ? "-night" : "")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, 800));
            }
        }
    }
}
