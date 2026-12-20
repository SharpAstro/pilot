using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The Ideas page keeps its item rows (List and Canvas), the tree grid's rows and its detail across frames (DIR.Lib KeptRows, #1428), so a repeat frame
/// builds none. Proved on the DE-sized sample by the keep's build count and by the text the next frame's tree holds, never by the clock.
/// </summary>
public sealed class IdeasRowKeepTests
{
    private const int Width = 1400;
    private const int Height = 900;

    private sealed class Page : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new(Width, Height);
        private readonly RectF32 _area = new(0, 0, Width, Height);
        private readonly SessionsScreen _sessions = new([], "test", PageData.Now);
        private TaskCompletionSource? _gate;

        public Page(IdeasViewMode mode)
        {
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath };
            Chrome.Ideas.ViewMode = mode;
            Chrome.Ideas.Track = (run, _) => Tasks.Add(run());
            Chrome.Ideas.Send = async (verb, target, args, token) =>
            {
                if (_gate is { } gate)
                {
                    await gate.Task;
                }
                return Reply ?? new IdeaReply(true);
            };
            Chrome.Show(PilotPage.Ideas);
            Mode = mode;
        }

        public IdeasViewMode Mode { get; }

        public PilotChrome<RgbaImage> Chrome { get; }

        public IdeasView<RgbaImage> View => Chrome.Ideas;

        public List<Task> Tasks { get; } = [];

        public IdeaReply? Reply { get; set; }

        /// <summary>Holds the node's answers until <see cref="Release"/>.</summary>
        public void Hold() => _gate = new TaskCompletionSource();

        public async Task Release()
        {
            _gate?.SetResult();
            _gate = null;
            await Task.WhenAll(Tasks);
        }

        /// <summary>Renders a frame, and the fill frames the List view asks for after it (#1428), and says how many rows they built together.</summary>
        public int Frame(IdeasScreen screen)
        {
            var before = View.RowBuilds;
            for (var i = 0; i < 300; i++)
            {
                Chrome.Render(_sessions, null, null, null, null, null, null, _area, null, screen);
                if (!View.FillPending)
                {
                    break;
                }
            }
            return View.RowBuilds - before;
        }

        /// <summary>Every text the page's tree holds.</summary>
        public string Spoken(IdeasScreen screen)
        {
            // The List's pinned pane is as tall as the page lets it be, so every row is in view (a scrolled pane only holds what shows).
            if (Mode == IdeasViewMode.List)
            {
                View.SplitExtent = 40000f;
            }
            var arranged = Layout.Engine.Arrange(View.Tree(screen), new Rect<float>(0, 0, Width, 60000), new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, 1f));
            return string.Concat(arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value));
        }

        /// <summary>How many nodes of the page's tree are drawn on the ghost fill a dragged row takes.</summary>
        public int Ghosts(IdeasScreen screen)
        {
            if (Mode == IdeasViewMode.List)
            {
                View.SplitExtent = 40000f;
            }
            var arranged = Layout.Engine.Arrange(View.Tree(screen), new Rect<float>(0, 0, Width, 60000), new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, 1f));
            return arranged.Count(a => a.Node.Background == Palette.Standard.GhostBg);
        }

        /// <summary>The idea with a picture, its row of the page: in the Tree view it is picked, so its detail is shown.</summary>
        public BoardItem Target(IdeasScreen screen)
        {
            Frame(screen);
            var item = View.Board.Unsorted.Items.First(i => i.Idea is { Images.Length: > 0 });
            if (Mode == IdeasViewMode.Tree)
            {
                View.Select(item);
                Frame(screen);
            }
            return item;
        }

        public void Dispose() => _renderer.Dispose();
    }

    public static TheoryData<string> Views => new("List", "Tree", "Canvas");

    /// <summary>A fresh read of the same ideas and issues: every array is a new one, as a snapshot decodes them.</summary>
    private static IdeasScreen FreshRead(IdeasScreen screen) =>
        screen with
        {
            Ideas = [.. screen.Ideas.Select(i => i with { Images = [.. i.Images], Designs = [.. i.Designs] })],
            Issues = [.. screen.Issues.Select(i => i with { Readiness = i.Readiness is { } r ? r with { Reasons = [.. r.Reasons] } : null })],
            Flights = [.. screen.Flights],
        };

    [Theory]
    [MemberData(nameof(Views))]
    public void ARepeatFrameOfTheSameScreenBuildsNoRow(string view)
    {
        var mode = Enum.Parse<IdeasViewMode>(view);
        using var page = new Page(mode);
        var screen = IdeasFrameCostTests.DeSized();
        page.Frame(screen).ShouldBeGreaterThan(100, "the first frame builds every row");
        page.Frame(screen).ShouldBe(0);
        page.Frame(screen).ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void ANewScreenWithTheSameRowsBuildsNone(string view)
    {
        var mode = Enum.Parse<IdeasViewMode>(view);
        using var page = new Page(mode);
        var screen = IdeasFrameCostTests.DeSized();
        page.Frame(screen);
        // A flights change that leaves the rows as they were: a new screen, so the board is built again, from equal items.
        page.Frame(screen with { Flights = [.. screen.Flights] }).ShouldBe(0);
        page.View.BoardBuilds.ShouldBe(2);
        // A fresh read of the same ideas and issues, with new arrays.
        page.Frame(FreshRead(screen)).ShouldBe(0);
        page.View.BoardBuilds.ShouldBe(3);
        // A cards change: the same again.
        page.Frame(FreshRead(screen) with { Source = "another read" }).ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void OneChangedItemRebuildsOnlyItsRowAndTheNextFrameShowsIt(string view)
    {
        var mode = Enum.Parse<IdeasViewMode>(view);
        using var page = new Page(mode);
        var screen = IdeasFrameCostTests.DeSized();
        page.Frame(screen);
        var idea = page.View.Board.Unsorted.Items.First(i => i.Idea is not null).Idea.ShouldNotBeNull();
        var changed = screen with { Ideas = [.. screen.Ideas.Select(i => i.Id == idea.Id && i.Repo == idea.Repo ? i with { Title = i.Title + " EDITEDTITLE" } : i)] };
        page.Frame(changed).ShouldBe(1);
        page.Spoken(changed).ShouldContain("EDITEDTITLE");
        page.Frame(changed).ShouldBe(0);

        var issue = page.View.Board.Rest.SelectMany(s => s.Items).First(i => i.Idea is null);
        var issues = changed with { Issues = [.. changed.Issues.Select(i => i.Repo == issue.Repo && i.Number == issue.Number ? i with { Title = i.Title + " EDITEDISSUE" } : i)] };
        page.Frame(issues).ShouldBe(1);
        // The tree grid's scrolled rows only hold what shows, and an issue is far down it.
        if (mode != IdeasViewMode.Tree)
        {
            page.Spoken(issues).ShouldContain("EDITEDISSUE");
        }
    }

    [Theory]
    [MemberData(nameof(Views))]
    public async Task ABusyVerbThenItsAnswerAndItsAgeRebuildTheRowAndTheNextFrameShowsThem(string view)
    {
        var mode = Enum.Parse<IdeasViewMode>(view);
        using var page = new Page(mode);
        var screen = IdeasFrameCostTests.DeSized();
        var item = page.Target(screen);
        page.Frame(screen).ShouldBe(0);

        page.Hold();
        page.Reply = new IdeaReply(true, Readiness: new ReadinessResult(new IssueReadiness(false, ["needs KEEPREASON"], screen.AsOf)));
        page.Tasks.Add(page.View.CheckReadyAsync(item));
        page.Frame(screen).ShouldBe(1);
        page.Spoken(screen).ShouldContain("checking whether it is ready to fly");

        await page.Release();
        // The answer is on the row; in the tree grid it is on the grid's row too.
        page.Frame(screen).ShouldBe(mode == IdeasViewMode.Tree ? 2 : 1);
        var spoken = page.Spoken(screen);
        spoken.ShouldContain("needs KEEPREASON");
        spoken.ShouldContain("checked");
        page.Frame(screen).ShouldBe(0);

        // The same screen read ten minutes on: the age in the row's words is new, so the rows that show one are rebuilt, ours among them.
        var later = screen with { AsOf = screen.AsOf.AddMinutes(10) };
        page.Frame(later).ShouldBeGreaterThan(0);
        page.Spoken(later).ShouldContain("checked 10m ago");
        page.Frame(later).ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Views))]
    public async Task ASuggestionRebuildsItsRowAndTheNextFrameShowsIt(string view)
    {
        var mode = Enum.Parse<IdeasViewMode>(view);
        using var page = new Page(mode);
        var screen = IdeasFrameCostTests.DeSized();
        var item = page.Target(screen);
        var asked = new ItemSuggestion(item.Idea.ShouldNotBeNull().Number, item.Title, "Milestone 1", null, "SUGGESTREASON", item.UpdatedAt);
        page.Reply = new IdeaReply(true, Suggestions: new MilestoneSuggestions(item.Repo, [asked], []));
        page.Tasks.Add(page.View.SuggestAsync(item));
        await page.Release();
        // The node keeps the answer on the issue's row (the idea's own issue), which the next read carries; the row is drawn from it.
        var kept = screen with
        {
            Issues = [.. screen.Issues, new IssueRow { Repo = item.Repo, Number = asked.Number, Title = item.Title, Milestone = IdeaIds.Milestone, UpdatedAt = item.UpdatedAt,
                Suggestion = new IssueSuggestion(asked, "", "ada", screen.AsOf, "DE1") }],
        };
        // The tree grid's row is keyed on the item's whole content, so it rebuilds with its detail; the list and the canvas rebuild the one row.
        page.Frame(kept).ShouldBe(mode == IdeasViewMode.Tree ? 2 : 1);
        page.Spoken(kept).ShouldContain("SUGGESTREASON");
        page.Frame(kept).ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void AnActionOpenedOnARowIsBuiltEveryFrameAndOnceMoreWhenItCloses(string view)
    {
        var mode = Enum.Parse<IdeasViewMode>(view);
        using var page = new Page(mode);
        var screen = IdeasFrameCostTests.DeSized();
        var item = page.Target(screen);
        var idea = item.Idea.ShouldNotBeNull();
        page.View.OpenOn(idea, IdeasView<RgbaImage>.Mode.Drop);
        // Its editors change as typed: the row is not kept on them. In the tree grid only the detail has the action.
        page.Frame(screen).ShouldBe(1);
        page.Spoken(screen).ShouldContain("why?");
        page.Frame(screen).ShouldBe(1);
        page.View.OpenOn(idea, IdeasView<RgbaImage>.Mode.Drop);
        page.Frame(screen).ShouldBe(1);
        page.Spoken(screen).ShouldNotContain("why?");
        page.Frame(screen).ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void APressPendingThenRefusedRebuildsTheRowAndTheNextFrameShowsEach(string view)
    {
        var mode = Enum.Parse<IdeasViewMode>(view);
        using var page = new Page(mode);
        var screen = IdeasFrameCostTests.DeSized();
        var item = page.Target(screen);
        var key = item.Idea.ShouldNotBeNull().Qualified;
        page.View.Presses.NotePending(key, "ideas:drop:" + key);
        page.Frame(screen).ShouldBe(1);
        page.Spoken(screen).ShouldContain("● working…");
        page.Frame(screen).ShouldBe(0);
        page.View.Presses.NotePending(key, null);
        page.View.Presses.NoteRefused(key, "REFUSEDBECAUSE");
        page.Frame(screen).ShouldBe(1);
        page.Spoken(screen).ShouldContain("REFUSEDBECAUSE");
        page.Frame(screen).ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void TheDragAndThePriorityPickerRebuildTheRowsTheyAreOn(string view)
    {
        var mode = Enum.Parse<IdeasViewMode>(view);
        using var page = new Page(mode);
        var screen = IdeasFrameCostTests.DeSized();
        var item = page.Target(screen);
        var resting = page.Ghosts(screen);
        var capture = page.View.BeginDrag(item, new PointerPress(0, 0, MouseButton.Left, InputModifier.None, 1)).ShouldNotBeNull();
        page.View.Dragging.ShouldBe(item.Key);
        // The item's row is dimmed; in the tree grid its grid row and its detail both are.
        page.Frame(screen).ShouldBe(mode == IdeasViewMode.Tree ? 2 : 1);
        page.Ghosts(screen).ShouldBeGreaterThan(resting, "the next frame shows the dragged row dimmed");
        page.Frame(screen).ShouldBe(0);
        capture.Release(new PointerMove(0, 0, MouseButton.Left, InputModifier.None));
        page.View.Dragging.ShouldBeNull();
        page.Frame(screen).ShouldBe(mode == IdeasViewMode.Tree ? 2 : 1);
        page.Ghosts(screen).ShouldBe(resting, "the next frame shows the row as it was");
        page.Frame(screen).ShouldBe(0);

        // The picker's choices are in the row only while it is open (the tree grid's rows have none, its detail has).
        page.Spoken(screen).ShouldNotContain(PriorityPicker<RgbaImage>.NoPriorityLabel);
        page.View.TogglePriority(item.Key);
        page.Frame(screen).ShouldBe(1);
        page.Spoken(screen).ShouldContain(PriorityPicker<RgbaImage>.NoPriorityLabel);
        page.Frame(screen).ShouldBe(0);
        page.View.TogglePriority(item.Key);
        page.Frame(screen).ShouldBe(1);
        page.Spoken(screen).ShouldNotContain(PriorityPicker<RgbaImage>.NoPriorityLabel);
        page.Frame(screen).ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void APictureArrivingInTheGalleryRebuildsTheRowsThatHoldItAndTheNextFrameShowsIt(string view)
    {
        var mode = Enum.Parse<IdeasViewMode>(view);
        using var page = new Page(mode);
        var screen = IdeasFrameCostTests.DeSized();
        var item = page.Target(screen);
        var holding = page.View.Board.Unsorted.Items.Count(i => i.Idea is { Images.Length: > 0 });
        holding.ShouldBeGreaterThan(1);
        var picture = IdeasFrameCostTests.Screenshot();
        page.Chrome.Gallery.Lookup = _ => picture;
        // Every row with a picture in it; the tree grid keeps no gallery of its own, only the picked row's detail has one.
        page.Frame(screen).ShouldBe(mode == IdeasViewMode.Tree ? 1 : holding);
        page.Frame(screen).ShouldBe(0);
        // The host gives up on a picture: its well shows the extension, on the rows that hold one.
        var shown = page.Spoken(screen);
        page.Chrome.Gallery.Failed = _ => true;
        page.Frame(screen).ShouldBe(mode == IdeasViewMode.Tree ? 1 : holding);
        page.Spoken(screen).ShouldNotBe(shown, "the next frame shows the well's extension in place of the picture");
        page.Frame(screen).ShouldBe(0);
        item.Idea.ShouldNotBeNull();
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void TheNightSwitchRebuildsEveryRowInTheNewPalette(string view)
    {
        var mode = Enum.Parse<IdeasViewMode>(view);
        using var page = new Page(mode);
        var screen = IdeasFrameCostTests.DeSized();
        var first = page.Frame(screen);
        page.Frame(screen).ShouldBe(0);
        page.Chrome.Night.On = true;
        page.Frame(screen).ShouldBe(first);
        page.Ghosts(screen).ShouldBe(0, "no day fill is left in the night page");
        page.Frame(screen).ShouldBe(0);
        page.Chrome.Night.On = false;
        page.Frame(screen).ShouldBe(first);
    }
}
