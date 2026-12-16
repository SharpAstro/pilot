using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// pilot #1071: in pilot-tui the Flights page's view switch drew a run of blank cells that still took clicks. Its segments are one row high, and
/// DIR.Lib's inset button group split that row 1/8, 3/4, 1/8, which a grid of whole rows floors to 0, 0 and 1: the face got none. Since DIR.Lib
/// 11.112 the face keeps its label's row. Arranged as the terminal arranges the page.
/// </summary>
public sealed class ViewSwitchCellTests
{
    private static readonly DateTimeOffset Now = PageData.Now;

    private static FlightRow Flight() => new()
    {
        Code = "TIA1611", Repo = "tianwen", RepoPath = "/r/tianwen", Issue = 1611, Title = "Planets on the GPU", Branch = "flight/tia1611",
        Worktree = "/r/tianwen/.claude/worktrees/tia1611", Base = "origin/main", State = FlightState.Flying, CreatedAt = Now,
    };

    [Theory]
    [InlineData(160, 44)]
    [InlineData(250, 50)]
    public void TheFlightsViewSwitchsCanvasWordIsOneRowHigh(int columns, int rows)
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
        chrome.WithoutScrollBars();
        chrome.Play.ShowEverything();
        chrome.Show(PilotPage.Flights);
        var screen = new FlightsScreen([FlightLine.Build([Flight()], [], Now, []).Single()], "test", Now);

        var arranged = Layout.Engine.Arrange(chrome.Flights.Tree(screen), new Rect<int>(0, 0, columns, rows), CellMeasureContext.PixelAuthored);

        var canvas = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: "Canvas" } });
        canvas.Bounds.Height.ShouldBe(1, CellLayout.Describe(arranged));

        // With PILOT_TEST_CAPTURE naming a file, the page's top rows as the terminal paints them: a blank cell filled other than its row's
        // most common background (a button's fill) drawn as a light shade, so a switch whose face holds nothing shows as a shaded blank.
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } capture)
        {
            var buffer = new CellBuffer { ColorMode = ColorMode.TrueColor };
            buffer.Resize(columns, rows);
            CellLayout.Paint(new BufferedViewport(buffer, columns, rows), arranged);
            var lines = Enumerable.Range(0, 4).Select(y =>
            {
                var cells = Enumerable.Range(0, columns).Select(x => buffer.BackAt(x, y)).ToArray();
                var page = cells.GroupBy(c => c.Style.Background).MaxBy(g => g.Count()).ShouldNotBeNull().Key;
                return new string([.. cells.Select(c => c.Glyph is ' ' or '\0' ? c.Style.Background != page && c.Style.Background.Alpha > 0 ? '\u2591' : ' ' : c.Glyph)]).TrimEnd();
            });
            File.WriteAllText(Path.Combine(PathFolder.Of(capture), $"flights-header-{columns}x{rows}.txt"), string.Join("\n", lines) + "\n");
        }
    }

    private sealed class BufferedViewport(CellBuffer buffer, int width, int height) : ITerminalViewport
    {
        public (int Column, int Row) Offset => (0, 0);
        public (int Width, int Height) Size => (width, height);
        public TermCell CellSize => new(10, 20);
        public ColorMode ColorMode => ColorMode.TrueColor;

        public void SetCursorPosition(int left, int top) => buffer.MoveTo(left, top);
        public void Write(string text) => buffer.Write(text);
        public void WriteLine(string? text = null) { }
        public void Flush() { }
        public Stream OutputStream => Stream.Null;
    }
}
