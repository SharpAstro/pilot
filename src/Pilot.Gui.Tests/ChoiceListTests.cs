using System.Diagnostics;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The choice list (#953, #955): a card with several or long choices draws a row per option, the recommended one first and preselected, own
/// words as the last row, one list per question, and one action that is the only thing that sends. Rendered with no display; a click is the
/// painted region's own click, so a click on a row and then on the action are the person's two.
/// </summary>
public sealed class ChoiceListTests(Xunit.ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private static CardChoice Choice(string label, string consequence, string? cost = null, bool recommended = false, string? asksFor = null, string? status = null) =>
        new() { Label = label, Verb = Verbs.FixPr, Target = "pr/SharpAstro/pilot#1", Args = [label], Consequence = consequence, Cost = cost, Recommended = recommended, AsksFor = asksFor, Status = status };

    private static CardRow ThreeOptions(bool recommended = true) => new()
    {
        Id = "c1", Bin = CardBin.Ring, Kind = "worker-idle", Subject = "flight/PIL1/leg", Title = "PIL1/leg's worker is idle", At = Now, State = CardState.Open,
        Summary = "The worker of PIL1/leg has been idle with its leg unfinished.",
        Choices =
        [
            Choice("Nudge it to finish", "The worker is told to finish; nothing stops.", "About 12k tokens, $0.20 on Sonnet."),
            Choice("Start a fresh worker", "The old worker stops and a new one starts the leg again.", "About 80k tokens, $1.40 on Opus.", recommended),
            Choice("Retire the leg", "The leg is dropped and the flight goes on without it."),
        ],
    };

    private static CardRow TwoQuestions() => new()
    {
        Id = "c2", Bin = CardBin.Ring, Kind = "pr-review-design", Subject = "pr/SharpAstro/pilot#888", Title = "SharpAstro/pilot#888: the review asks two questions of design", At = Now, State = CardState.Open,
        Summary = "Two questions: how a stalled worker is handled, and when a leg is done.",
        QuestionsAction = "Post this answer on the PR",
        Questions =
        [
            new CardQuestion
            {
                Text = "Should a stalled worker be restarted or reminded first?",
                Options =
                [
                    new CardOption { Tag = "1A", Label = "remind it first", Explanation = "restart it only if the reminder does nothing, so a worker that only paused keeps its context", Recommended = true, Answer = "Should a stalled worker be restarted or reminded first? => remind it first" },
                    new CardOption { Tag = "1B", Label = "restart it at once", Answer = "Should a stalled worker be restarted or reminded first? => restart it at once" },
                ],
            },
            new CardQuestion
            {
                Text = "Is a leg done when its check passes?",
                Options =
                [
                    new CardOption { Tag = "2A", Label = "mark it done when its check passes", Explanation = "the review comes after, on the whole flight", Recommended = true, Answer = "Is a leg done when its check passes? => mark it done" },
                    new CardOption { Tag = "2B", Label = "wait for the review too", Answer = "Is a leg done when its check passes? => wait for review" },
                ],
            },
        ],
        Choices = [new CardChoice { Label = "Answer in your own words", Verb = Verbs.FixPr, Target = "pr/SharpAstro/pilot#888", AsksFor = "Your answer to each question" }],
    };

    private sealed class Rig : IDisposable
    {
        private readonly RgbaImageRenderer _renderer;
        public CardsView<RgbaImage> View { get; }
        public List<(CardRow Card, int Number)> Answers { get; } = [];
        public List<(CardRow Card, int Number, string Words)> Words { get; } = [];
        public int Width { get; }

        public Rig(int width = 420, int height = 3000)
        {
            Width = width;
            _renderer = new RgbaImageRenderer((uint)width, (uint)height);
            View = new CardsView<RgbaImage>(_renderer) { FontPath = SessionsCapture.FontPath, OnAnswer = (c, n) => Answers.Add((c, n)), OnAnswerWords = (c, n, w) => Words.Add((c, n, w)) };
        }

        public CardsScreen Screen { get; set; } = CardsScreen.Empty;

        public List<ClickableRegion> Draw()
        {
            View.Render(Screen, new RectF32(0, 0, Width, _renderer.Height));
            var regions = new List<ClickableRegion>();
            View.CollectPaintedRegions(regions);
            return regions;
        }

        public System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Arrange() =>
            Layout.Engine.Arrange(View.Tree(Screen), new Rect<float>(0, 0, Width, _renderer.Height), new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, 1f));

        public void Click(string action) =>
            Draw().First(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);

        public void Dispose() => _renderer.Dispose();
    }

    private static Rig With(CardRow card, int width = 420) => new(width) { Screen = CardsScreen.From([card], null, Now) };

    private static IEnumerable<string> Actions(List<ClickableRegion> regions) => regions.Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action);

    // ---- the rule ----

    [Fact]
    public void TheRuleMakesAListOfThreeChoicesOfQuestionsOrOfTwoLongOnesAndNotOfOneOrTwoShortOnes()
    {
        ChoiceListRule.IsList(ThreeOptions()).ShouldBeTrue();
        ChoiceListRule.IsList(TwoQuestions()).ShouldBeTrue();
        var two = ThreeOptions() with { Choices = ThreeOptions().Choices[..2] };
        ChoiceListRule.IsList(two with { Choices = [Choice("Nudge", "Told to finish."), Choice("Retire", "Dropped.")] }).ShouldBeFalse();
        ChoiceListRule.IsList(two with { Choices = [Choice("Nudge", "Told to finish."), Choice("Start a fresh worker on PIL716/failure-investigation now", "x")] }).ShouldBeTrue();
        ChoiceListRule.IsList(two with { Choices = [Choice("Nudge", "Told to finish."), Choice("Retire", new string('x', 80))] }).ShouldBeTrue();
        ChoiceListRule.IsList(two with { Choices = [Choice("Only", new string('x', 200))] }).ShouldBeFalse();
    }

    // ---- three options ----

    [Fact]
    public void ACardWithThreeChoicesIsAListTheRecommendedOneFirstAndPreselectedAndNothingIsSentUntilTheAction()
    {
        using var rig = With(ThreeOptions());

        var regions = rig.Draw();
        var text = ArrangedText.Concat(rig.Arrange());

        Actions(regions).Where(a => a.Contains(":pick:", StringComparison.Ordinal)).ShouldBe(["card:c1:pick:0:1", "card:c1:pick:0:2", "card:c1:pick:0:3"]);
        text.IndexOf("Start a fresh worker", StringComparison.Ordinal).ShouldBeLessThan(text.IndexOf("Nudge it to finish", StringComparison.Ordinal));
        text.ShouldContain("(recommended)");
        text.ShouldContain("About 80k tokens, $1.40 on Opus.");
        // The action carries what will happen: the preselected choice's label, and its number is the choice's own (2).
        Actions(regions).ShouldContain("card:c1:2");

        rig.Click("card:c1:pick:0:2");
        rig.Answers.ShouldBeEmpty();
        Actions(rig.Draw()).ShouldContain("card:c1:1");

        rig.Click("card:c1:1");
        rig.Answers.Select(a => a.Number).ShouldBe([1]);
    }

    [Fact]
    public void ThePickIsKeptByWhatTheChoiceIsSoACostThatChangesDoesNotMoveIt()
    {
        var card = ThreeOptions();
        using var rig = With(card);
        rig.Click("card:c1:pick:0:3");
        Actions(rig.Draw()).ShouldContain("card:c1:3");

        var changed = card with { Choices = [.. card.Choices.Select(c => c with { Cost = "About 99k tokens, $9.99 on Opus." })] };
        rig.Screen = CardsScreen.From([changed], null, Now);

        Actions(rig.Draw()).ShouldContain("card:c1:3");
    }

    [Fact]
    public void WithNothingRecommendedNothingIsPreselectedAndTheActionIsDeadSayingWhatToDo()
    {
        using var rig = With(ThreeOptions() with { Choices = [.. ThreeOptions().Choices.Select(c => c with { Recommended = false })] });

        var regions = rig.Draw();

        Actions(regions).Where(a => System.Text.RegularExpressions.Regex.IsMatch(a, @"^card:c1:\d+$")).ShouldBeEmpty();
        ArrangedText.Concat(rig.Arrange()).ShouldContain("Choose one to continue");
    }

    // ---- questions and own words ----

    [Fact]
    public void ACardOfTwoQuestionsDrawsOneListEachAndOneActionSendsBothAnswersTogether()
    {
        using var rig = With(TwoQuestions());
        var text = ArrangedText.Concat(rig.Arrange());
        text.ShouldContain("1. Should a stalled worker be restarted or reminded first?");
        text.ShouldContain("2. Is a leg done when its check passes?");
        text.ShouldContain("Post this answer on the PR");

        rig.Click("card:c2:pick:1:2");
        rig.Words.ShouldBeEmpty();
        rig.Click("card:c2:1");

        var sent = rig.Words.ShouldHaveSingleItem();
        sent.Number.ShouldBe(1);
        sent.Words.ShouldBe("Should a stalled worker be restarted or reminded first? => remind it first\nIs a leg done when its check passes? => wait for review");
    }

    [Fact]
    public void OwnWordsAreTheLastRowOpenTheBoxInPlaceAndTheSameActionSendsThem()
    {
        using var rig = With(TwoQuestions() with { Questions = [TwoQuestions().Questions?[0] ?? throw new InvalidOperationException("no question")] });
        var before = rig.Draw();
        Actions(before).Where(a => a.Contains(":pick:", StringComparison.Ordinal)).ShouldBe(["card:c2:pick:0:1", "card:c2:pick:0:2", "card:c2:pick:0:3"]);
        before.Any(r => r.Result is HitResult.TextInputHit).ShouldBeFalse();

        rig.Click("card:c2:pick:0:3");
        var after = rig.Draw();
        after.Any(r => r.Result is HitResult.TextInputHit).ShouldBeTrue();
        Actions(after).ShouldNotContain("card:c2:1");

        rig.View.Lists.WordsOf("c2", "q0").Text = "restart it, but only after the reminder";
        rig.Click("card:c2:1");

        rig.Words.ShouldHaveSingleItem().Words.ShouldBe("restart it, but only after the reminder");
    }

    // ---- buttons stay for one or two short choices ----

    [Fact]
    public void OneOrTwoShortChoicesKeepTheirButtonsEachWithItsConsequenceUnderIt()
    {
        var card = ThreeOptions() with { Choices = [Choice("Nudge it", "The worker is told to finish.", "About 12k tokens."), Choice("Retire it", "The leg is dropped.")] };
        using var rig = With(card);

        var regions = rig.Draw();

        Actions(regions).ShouldContain("card:c1:1");
        Actions(regions).ShouldContain("card:c1:2");
        Actions(regions).ShouldNotContain(a => a.Contains(":pick:", StringComparison.Ordinal));
        var text = ArrangedText.Concat(rig.Arrange());
        text.ShouldContain("The worker is told to finish. About 12k tokens.");
        text.ShouldContain("The leg is dropped.");
    }

    // ---- dead while an answer is underway ----

    [Fact]
    public void WhileAnAnswerIsUnderwayTheListIsDeadWithThePickMarked()
    {
        var card = ThreeOptions() with { Answering = new CardAnswering { Choice = "Nudge it to finish", By = "cli", At = Now } };
        using var rig = With(card);

        var regions = rig.Draw();

        Actions(regions).ShouldNotContain(a => a.Contains(":pick:", StringComparison.Ordinal));
        rig.Answers.ShouldBeEmpty();
    }

    // ---- looks ----

    public static IEnumerable<object[]> Cards() => [[nameof(ThreeOptions)], [nameof(TwoQuestions)]];

    private static CardRow Named(string name) => name == nameof(ThreeOptions) ? ThreeOptions() : TwoQuestions();

    [Theory]
    [MemberData(nameof(Cards))]
    public void TheListAt420DrawsNothingOverTextAndNoWordPastThePanel(string name)
    {
        foreach (var night in new[] { false, true })
        {
            Palette.Current = night ? Palette.Night : Palette.Standard;
            try
            {
                using var rig = With(Named(name));
                var arranged = rig.Arrange();
                TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
                arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ShouldAllBe(a => a.Bounds.X + a.Bounds.Width <= 420.5f);
            }
            finally
            {
                Palette.Current = Palette.Standard;
            }
        }
    }

    [Fact]
    public void TheRowTextReadsAtAAOnItsPlainHoverAndPickedGroundsByDayAndNight()
    {
        foreach (var night in new[] { false, true })
        {
            Palette.Current = night ? Palette.Night : Palette.Standard;
            try
            {
                var p = Palette.Current;
                var (plain, hover, picked, pickedHover) = ChoiceList.Grounds(p.MenuBg);
                foreach (var ground in new[] { plain, hover, picked, pickedHover })
                {
                    foreach (var ink in new[] { p.Bright, p.Body })
                    {
                        Contrast.Ratio(ChoiceList.InkOn(ink, plain, hover), ground).ShouldBeGreaterThanOrEqualTo(Contrast.AA, $"night={night}");
                    }
                }
            }
            finally
            {
                Palette.Current = Palette.Standard;
            }
        }
    }

    [Fact]
    public void FrameTimeOfThePanelWithManyCardsIsRecorded()
    {
        var cards = Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? ThreeOptions() : TwoQuestions()) with { Id = $"c{i + 10}" }).ToArray();
        using var rig = new Rig(420, 6000) { Screen = CardsScreen.From(cards, null, Now) };
        rig.Draw();
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
        {
            rig.Draw();
        }
        output.WriteLine($"cards panel, 20 list cards at 420: {watch.Elapsed.TotalMilliseconds / 10:F1} ms a frame");
        watch.Elapsed.TotalSeconds.ShouldBeLessThan(30);
    }

    [Fact]
    public void CapturesOfTheListAt420AndWideDayAndNight()
    {
        // The folder a person names, else the job's artifacts folder (outside the plane), so a job's run leaves the captures to look at.
        if ((Environment.GetEnvironmentVariable("PILOT_CARDS_CAPTURES") is { Length: > 0 } named ? named : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS")) is not { Length: > 0 } folder)
        {
            return;
        }
        Directory.CreateDirectory(folder);
        foreach (var night in new[] { false, true })
        {
            Palette.Current = night ? Palette.Night : Palette.Standard;
            try
            {
                foreach (var width in new[] { 420, 900 })
                {
                    const int height = 1500;
                    using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                    var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
                    view.Render(CardsScreen.From([ThreeOptions(), TwoQuestions()], null, Now), new RectF32(0, 0, width, height));
                    File.WriteAllBytes(Path.Combine(folder, $"choice-list-{(night ? "night" : "day")}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
                }
            }
            finally
            {
                Palette.Current = Palette.Standard;
            }
        }
    }
}
