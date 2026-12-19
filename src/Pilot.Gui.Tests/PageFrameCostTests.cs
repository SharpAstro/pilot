using System.Globalization;
using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// What one frame of every page PilotChrome shows costs (PIL1443), at 1400x900 DPI 1 and 500x900 DPI 1.5: a warm-up frame on a throwaway chrome (the
/// first case in a process otherwise carries the JIT), then the first frame on a fresh chrome and the best of three repeat frames of the same screen,
/// each split by <c>FrameStages</c> into the rail, the page and the panel (the For you bar's panel; the toasts layer is what is left of the chrome).
/// Data is DE1-sized for the Ideas and Sessions pages (<see cref="IdeasFrameCostTests"/>) and PageData's many sample for the rest. One line a case goes
/// to PILOT_FRAME_TIMES, else frame-times.txt in PILOT_JOB_ARTIFACTS. The numbers are reported, not asserted: the bound is generous and on processor time.
/// </summary>
public sealed class PageFrameCostTests
{
    private static readonly string[] AllPages = [.. Enum.GetNames<PilotPage>()];

    public static IEnumerable<TheoryDataRow<string, int, float, int>> Cases() =>
        from page in AllPages
        from size in new[] { (1400, 1f, 900), (500, 1.5f, 900) }
        select new TheoryDataRow<string, int, float, int>(page, size.Item1, size.Item2, size.Item3) { TestDisplayName = $"{page} | {size.Item1} wide | DPI {size.Item2.ToString(CultureInfo.InvariantCulture)}" };

    private static readonly Lock Gate = new();

    [Theory]
    [MemberData(nameof(Cases))]
    public void AFrameOfEveryPageIsTimedFirstAndRepeated(string pageName, int width, float dpi, int height)
    {
        var page = Enum.Parse<PilotPage>(pageName);
        var data = PageData.For("many");
        var deSized = page is PilotPage.Ideas or PilotPage.Sessions;
        var sessions = deSized ? IdeasFrameCostTests.Sessions() : data.Sessions;
        var ideas = page == PilotPage.Ideas ? IdeasFrameCostTests.DeSized() : null;
        var cards = deSized ? IdeasFrameCostTests.Cards() : data.Cards;
        var designs = PageTextOverlapTests.DesignsOf(data, "designs");
        var bounds = new RectF32(0, 0, width, height);

        PilotChrome<RgbaImage> Chrome(RgbaImageRenderer renderer)
        {
            var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = dpi };
            chrome.Play.ShowEverything();
            chrome.Flights.CanCommand = true;
            chrome.Jobs.CanCommand = true;
            chrome.Cards.CanTell = true;
            chrome.Nodes.Choices = data.Nodes;
            chrome.Notifications.State = BarStates.Docked;
            if (page == PilotPage.Settings && PageData.SettingsFor("many") is { } settingsPage)
            {
                chrome.Settings.Load = _ => Task.FromResult(settingsPage);
                chrome.Settings.LoadRepos = _ => Task.FromResult<RepoInfo[]>(data.WizardRepos);
            }
            // As the host does before its first frame: the chrome's fixed words are fitted by then.
            chrome.MeasureFixedWords();
            chrome.Show(page);
            return chrome;
        }
        void Render(PilotChrome<RgbaImage> chrome, SessionsScreen screen) =>
            chrome.Render(screen, data.Flights, cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, bounds, data.Machines, ideas, data.Spend, designs);

        using (var warm = new RgbaImageRenderer((uint)width, (uint)height))
        {
            Render(Chrome(warm), sessions);
        }

        using var surface = new RgbaImageRenderer((uint)width, (uint)height);
        var measured = Chrome(surface);
        var stages = new FrameStages();
        FrameStages.Current = stages;
        try
        {
            string Split(Func<(double Clock, double Cpu)> frame, out double total, out double cpu)
            {
                stages.Clear();
                (total, cpu) = frame();
                var rail = stages.Took(FrameStage.Rail).TotalMilliseconds;
                var pageMs = stages.Took(FrameStage.Page).TotalMilliseconds;
                var panel = stages.Took(FrameStage.Cards).TotalMilliseconds;
                return $"{total:F1} ms (rail {rail:F1} + page {pageMs:F1} + panel {panel:F1} + rest {total - rail - pageMs - panel:F1})";
            }
            var first = Split(() => ThreadCpu.Time(() => Render(measured, sessions)), out _, out _);
            Render(measured, sessions);
            var best = (Text: "", Total: double.MaxValue);
            double repeatCpu = 0;
            for (var i = 0; i < 3; i++)
            {
                var text = Split(() => ThreadCpu.Time(() => Render(measured, sessions)), out var total, out var cpu);
                repeatCpu = Math.Max(repeatCpu, cpu);
                if (total < best.Total)
                {
                    best = (text, total);
                }
            }
            var line = $"page frame | {page} | {width} wide | DPI {dpi.ToString(CultureInfo.InvariantCulture)}\tfirst frame {first}\trepeat frame {best.Text}";
            var file = Environment.GetEnvironmentVariable("PILOT_FRAME_TIMES") is { Length: > 0 } given ? given
                : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } dir ? Path.Combine(dir, "frame-times.txt")
                : null;
            if (file is not null)
            {
                lock (Gate)
                {
                    File.AppendAllLines(file, [line]);
                }
            }
            TestContext.Current.TestOutputHelper?.WriteLine(line);
            // Generous, and the CPU time of the frame, so a loaded machine does not fail it: as PageFrameTimeTests.
            repeatCpu.ShouldBeLessThan(1000d, line);
        }
        finally
        {
            FrameStages.Current = null;
        }
    }
}
