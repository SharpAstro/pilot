using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The setup checks take the node seconds, and stand above every other group of the Settings page. What the person looks at stays where it is when they come, and with the ones the node still holds the page is whole from the start.</summary>
public sealed class SettingsInPlaceTests : IDisposable
{
    private const string Jobs = "settings:group:jobs", Machine = "settings:group:machine";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RgbaImageRenderer _renderer = new(1920, 1350);
    private readonly TaskCompletionSource<SetupChecks> _measured = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // The window's room in design units, and the display's scale.
    private float _width = 1280f, _height = 900f, _scale = 1f;

    public void Dispose() => _renderer.Dispose();

    private static SettingsPage Page => new()
    {
        File = @"C:\Users\ada\AppData\Local\pilot2\settings.json",
        Groups = [new SettingGroup("machine", "This machine", "how this node listens and updates"), new SettingGroup("jobs", "Jobs", "what the node runs for you"), new SettingGroup("more", "More", "the rest")],
        Settings = [.. Rows("machine", 6), .. Rows("jobs", 40), .. Rows("more", 40)],
    };

    private static IEnumerable<SettingRow> Rows(string group, int count) => Enumerable.Range(1, count)
        .Select(i => new SettingRow { Key = $"{group}-{i}", Label = $"{group} {i}", Detail = $"detail {i}", Value = "1", Source = SettingSources.Default, Group = group });

    // As many as a node has, and some with a line that goes under its row.
    private static SetupChecks Checks(string line, DateTimeOffset at) => new()
    {
        CheckedAt = at,
        Checks = [.. Enumerable.Range(1, 21).Select(i => new SetupCheck { Key = $"check-{i}", Title = $"Check {i}", Ok = true, Line = i % 4 == 0 ? $"{line}: {new string('x', 40)} {new string('y', 40)} {new string('z', 40)}" : line })],
    };

    private async Task<PilotChrome<RgbaImage>> OpenAsync(Func<CancellationToken, Task<SetupChecks?>>? held = null, Action<SettingsView<RgbaImage>>? wire = null)
    {
        var chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = _scale };
        chrome.Settings.Load = _ => Task.FromResult(Page);
        chrome.Settings.LoadChecks = (_, ct) => _measured.Task.WaitAsync(ct);
        chrome.Settings.LoadHeldChecks = held;
        wire?.Invoke(chrome.Settings);
        chrome.Show(PilotPage.Settings);
        await UntilAsync(chrome, () => chrome.Settings.Page is not null);
        return chrome;
    }

    private void Draw(PilotChrome<RgbaImage> chrome) => chrome.Render(new SessionsScreen([], "test", Live.At), new RectF32(0, 0, _width * _scale, _height * _scale));

    private async Task UntilAsync(PilotChrome<RgbaImage> chrome, Func<bool> done)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        Draw(chrome);
        while (!done())
        {
            await Task.Delay(10, limit.Token);
        }
    }

    // The checks come between two frames.
    private async Task MeasuredAsync(PilotChrome<RgbaImage> chrome)
    {
        _measured.SetResult(Checks("measured", DateTimeOffset.UtcNow));
        await UntilAsync(chrome, () => chrome.Settings.Checks?.Checks[0].Line == "measured");
    }

    // Where a group's heading is painted.
    private float TopOf(PilotChrome<RgbaImage> chrome, string heading)
    {
        Draw(chrome);
        var painted = new List<ClickableRegion>();
        chrome.Settings.CollectPaintedRegions(painted);
        return painted.First(r => r.Result is HitResult.ButtonHit b && b.Action == heading).Y;
    }

    [Theory]
    [InlineData(900f, 1f)]
    [InlineData(900f, 1.5f)]
    // The checks are three times as tall as this one, so the group is far from what the layout arranges once they are there.
    [InlineData(420f, 1f)]
    public async Task TheGroupInViewStaysWhereItIsWhenTheChecksCome(float height, float scale)
    {
        (_height, _scale) = (height, scale);
        var chrome = await OpenAsync();
        chrome.Settings.JumpTo("group:jobs");
        var top = TopOf(chrome, Jobs);
        chrome.Settings.JumpHere.ShouldBe("group:jobs");

        await MeasuredAsync(chrome);

        TopOf(chrome, Jobs).ShouldBe(top, 1f);
        chrome.Settings.JumpHere.ShouldBe("group:jobs");
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.25f)]
    [InlineData(1.5f)]
    public async Task TheGroupThatWasPressedInTheListIsTheOneThatIsMarkedThere(float scale)
    {
        _scale = scale;
        var chrome = await OpenAsync();
        foreach (var group in new[] { "group:jobs", "group:more", "group:machine", "group:jobs" })
        {
            chrome.Settings.JumpTo(group);
            Draw(chrome);

            chrome.Settings.JumpHere.ShouldBe(group);
        }
    }

    // The group opens above what was in view, and moves all of that down.
    [Fact]
    public async Task AFoldedGroupPressedFromFarBelowItIsGoneToAtItsHeading()
    {
        var chrome = await OpenAsync();
        chrome.Settings.JumpTo("group:more");
        Draw(chrome);
        chrome.Settings.Scroll.AtomOffset += 1100;
        Draw(chrome);
        chrome.Settings.JumpHere.ShouldBe("group:more");

        chrome.Settings.JumpTo("group:jobs");
        var top = TopOf(chrome, Jobs);

        chrome.Settings.JumpHere.ShouldBe("group:jobs");
        TopOf(chrome, Jobs).ShouldBe(top, 1f);
    }

    [Theory]
    [InlineData("group:jobs")]
    [InlineData("group:machine")]
    [InlineData("section:setup")]
    public async Task APressFromDeepInsideALongGroupGoesThere(string key)
    {
        // So low that no heading at all is near the view.
        _height = 420f;
        var chrome = await OpenAsync();
        chrome.Settings.JumpTo("group:more");
        Draw(chrome);
        chrome.Settings.Scroll.AtomOffset += 1000;
        Draw(chrome);
        chrome.Settings.JumpHere.ShouldBe("group:more");

        chrome.Settings.JumpTo(key);
        Draw(chrome);

        chrome.Settings.JumpHere.ShouldBe(key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatIsSelectedIsPaintedInTheListAlone(bool audit)
    {
        var copied = new List<string>();
        var chrome = await OpenAsync(wire: settings =>
        {
            settings.CopyText = copied.Add;
            settings.LoadRemoteAudit = (_, _, _, _) => Task.FromResult(new RemoteAuditPage
            {
                Entries = [.. Enumerable.Range(0, 60).Select(i => new RemoteAuditEntry { No = 60 - i, At = DateTimeOffset.UtcNow, Kind = RemoteAuditKinds.Request, Device = "Pixel 9", What = "Viewed the sessions", Result = RemoteAuditResults.Allowed })],
            });
        });
        if (audit)
        {
            // In the settings' place, with a list of its own.
            chrome.Settings.OpenAudit();
            Draw(chrome);
        }
        else
        {
            chrome.Settings.JumpTo("group:jobs");
        }
        Draw(chrome);
        // Down until the top of the list goes through the middle of a line of text, where its letters are.
        SelectableTextRegion[] cut = [];
        for (var i = 0; i < 200 && cut.Length == 0; i++)
        {
            chrome.Settings.Scroll.AtomOffset++;
            Draw(chrome);
            var edge = chrome.Settings.Scroll.Viewport.Y;
            cut = [.. chrome.Settings.SelectableTextRegions.ToArray().Where(r => MathF.Abs(r.Y + r.Height / 2f - edge) < 4f)];
        }
        cut.ShouldNotBeEmpty();
        var (line, top) = (cut[0], chrome.Settings.Scroll.Viewport.Y);
        byte[] Above()
        {
            byte[] all = [.. _renderer.Surface.Pixels];
            return all[..((int)top * _renderer.Surface.Width * 4)];
        }
        var before = Above();

        Drag(chrome, line, top + 1f);
        Draw(chrome);

        // Not over the search row, which is above it.
        Above().AsSpan().SequenceEqual(before).ShouldBeTrue("the row above the list is painted over");
        chrome.HandleInput(new InputEvent.KeyDown(InputKey.C, InputModifier.Ctrl)).ShouldBeTrue();
        copied.ShouldBe([line.Text]);
    }

    private static void Drag(PilotChrome<RgbaImage> chrome, SelectableTextRegion text, float y)
    {
        chrome.HandleInput(new InputEvent.MouseDown(text.X + 0.5f, y));
        chrome.HandleInput(new InputEvent.MouseMove(text.X + text.Width - 0.5f, y, MouseButton.Left));
        chrome.HandleInput(new InputEvent.MouseUp(text.X + text.Width - 0.5f, y));
    }

    [Fact]
    public async Task NothingIsSelectedUnderTheAboutCard()
    {
        var chrome = await OpenAsync(wire: settings => settings.CopyText = _ => { });
        Draw(chrome);
        var text = chrome.Settings.SelectableTextRegions.ToArray().First(r => r.Text == "machine 1");

        chrome.Settings.About.ShouldNotBeNull().Toggle();
        Draw(chrome);
        Drag(chrome, text, text.Y + text.Height / 2f);
        chrome.Settings.Selection.HasSelection.ShouldBeFalse();

        chrome.Settings.About.ShouldNotBeNull().Close();
        Draw(chrome);
        Drag(chrome, text, text.Y + text.Height / 2f);
        chrome.Settings.Selection.HasSelection.ShouldBeTrue();
    }

    [Fact]
    public async Task FarDownInALongGroupItIsTheOneThatIsMarked()
    {
        // Its own heading is far above then, and the next one is near.
        var chrome = await OpenAsync();
        chrome.Settings.JumpTo("group:more");
        chrome.Settings.JumpTo("section:notifications");
        Draw(chrome);
        var next = chrome.Settings.ScrollOffset;
        chrome.Settings.JumpTo("group:more");
        Draw(chrome);
        var heading = chrome.Settings.Scroll.AtomOffset;
        next.ShouldBeGreaterThan(heading + 1000f);

        for (var offset = heading; offset < next - 1f; offset += 60)
        {
            chrome.Settings.Scroll.AtomOffset = offset;
            Draw(chrome);

            chrome.Settings.JumpHere.ShouldBe("group:more", $"at {offset}, with the next heading at {next}");
        }
    }

    // A machine may stand in both lists, under Given by this node and under Held by you.
    [Fact]
    public async Task TheListStaysWhereItIsPutWithAMachineInBothListsOfGrants()
    {
        // Short enough that a held row is the first in view while its machine's given row is still arranged.
        _height = 520f;
        var names = Enumerable.Range(1, 8).Select(i => $"DE{i}").ToArray();
        var chrome = await OpenAsync(wire: settings =>
        {
            settings.LoadGrants = _ => Task.FromResult<GrantInfo[]>([.. names.Select(n => new GrantInfo { Id = $"id-{n}", Name = n, GrantedAt = Live.At })]);
            settings.LoadHeld = () => [.. names.Select(n => new HeldGrant(n, "", "token"))];
        });
        await UntilAsync(chrome, () => chrome.Settings.Held.Length > 0 && chrome.Settings.Given.Length > 0);
        chrome.Settings.JumpTo("section:grants");
        Draw(chrome);
        var from = chrome.Settings.ScrollOffset;

        chrome.Settings.Scroll.AtomOffset = 100_000;
        Draw(chrome);
        var end = chrome.Settings.ScrollOffset;
        end.ShouldBeGreaterThan(from + 200f);

        for (var offset = (int)from; offset < end; offset += 4)
        {
            chrome.Settings.Scroll.AtomOffset = offset;
            Draw(chrome);

            chrome.Settings.ScrollOffset.ShouldBe(offset, 1f, $"put at {offset}");
        }
    }

    [Fact]
    public async Task TheRowThatStoodForTheChecksIsNotWhatStaysButTheGroupBelowIt()
    {
        var chrome = await OpenAsync();
        chrome.Settings.JumpTo("group:jobs");
        Draw(chrome);
        chrome.Settings.Scroll.AtomOffset = 60;
        var top = TopOf(chrome, Machine);

        await MeasuredAsync(chrome);

        TopOf(chrome, Machine).ShouldBe(top, 1f);
    }

    [Fact]
    public async Task ThePersonsOwnScrollingCountsWhenTheChecksComeWithIt()
    {
        var chrome = await OpenAsync();
        chrome.Settings.JumpTo("group:jobs");
        var top = TopOf(chrome, Jobs);
        var offset = chrome.Settings.ScrollOffset;
        chrome.Settings.Scroll.HandleInput(new InputEvent.Scroll(2f, 600f, 400f, InputModifier.None)).ShouldBeTrue();
        var up = offset - chrome.Settings.ScrollOffset;
        up.ShouldBeGreaterThan(10f);

        await MeasuredAsync(chrome);

        TopOf(chrome, Jobs).ShouldBe(top + up, 1f);
    }

    [Fact]
    public async Task ASlowScrollIsNotHeldBack()
    {
        var chrome = await OpenAsync();
        chrome.Settings.JumpTo("group:jobs");
        Draw(chrome);
        var from = chrome.Settings.ScrollOffset;
        for (var i = 0; i < 20; i++)
        {
            // Less than half a pixel each, as a touch pad gives them: rounded to whole ones, they would come to nothing.
            chrome.Settings.Scroll.HandleInput(new InputEvent.Scroll(0.002f, 600f, 400f, InputModifier.None));
            Draw(chrome);
        }

        (from - chrome.Settings.ScrollOffset).ShouldBeInRange(2f, 9.9f);
    }

    [Fact]
    public async Task AtTheTopThePageStaysAtTheTopSoTheChecksAreSeen()
    {
        var chrome = await OpenAsync();

        await MeasuredAsync(chrome);
        Draw(chrome);

        chrome.Settings.ScrollOffset.ShouldBe(0f);
        chrome.Settings.JumpHere.ShouldBe("section:setup");
    }

    [Fact]
    public async Task TheChecksThatTheNodeHoldsStandThereAtOnceAndNothingMovesForTheNewOnes()
    {
        var asked = 0;
        var chrome = await OpenAsync(_ =>
        {
            asked++;
            return Task.FromResult<SetupChecks?>(Checks("held", DateTimeOffset.UtcNow.AddHours(-3)));
        });
        await UntilAsync(chrome, () => chrome.Settings.Checks is not null);
        chrome.Settings.Search.Text = "Check 3";
        Shown(chrome).ShouldContain("checking… (reads files)", "an old line would read as a new one");
        chrome.Settings.Search.Text = "";
        chrome.Settings.JumpTo("group:jobs");
        var top = TopOf(chrome, Jobs);

        await MeasuredAsync(chrome);

        TopOf(chrome, Jobs).ShouldBe(top, 1f);
        asked.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhereTheNodeHoldsNoneOrDoesNotAnswerThePageWaitsForTheChecksAsBefore(bool answers)
    {
        var chrome = await OpenAsync(_ => answers ? Task.FromResult<SetupChecks?>(new SetupChecks { Checks = [], CheckedAt = DateTimeOffset.UtcNow }) : throw new HttpRequestException("no answer"));
        Shown(chrome).ShouldContain("Setup checks");

        await MeasuredAsync(chrome);

        Shown(chrome).ShouldContain("Check 1");
    }

    private string[] Shown(PilotChrome<RgbaImage> chrome) => [.. Layout.Engine.Arrange(chrome.Settings.Tree(DateTimeOffset.UtcNow, _width), new Rect<float>(0, 0, _width, _height),
        new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, 1f)).Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(leaf => leaf.Content).OfType<Layout.Content.Text>().Select(text => text.Value)];
}
