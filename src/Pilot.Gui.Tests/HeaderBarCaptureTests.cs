using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// CPU-rendered captures of the Sessions, Flights and Jobs headers (PIL1713), narrow (720: at 480 the cards panel covers the bars) and wide, in Standard and Night, with one, two
/// and three nodes, a node that is down and a long node name. They write PNGs only where PILOT_HEADERBAR_CAPTURES names a folder
/// (outside the plane); with it unset nothing is written, so CI writes nothing. The light Standard follows the desktop (#1745).
/// </summary>
public sealed class HeaderBarCaptureTests
{
    private static readonly DateTimeOffset Now = PageData.Now;

    private static string? CaptureFolder()
    {
        // A pilot run job has an artifact folder, but every Gui test run through it would then write all these PNGs: the folder takes them
        // only when PILOT_TEST_CAPTURE asks for captures (as the other capture tests are), so a plain run writes nothing.
        var folder = Environment.GetEnvironmentVariable("PILOT_HEADERBAR_CAPTURES");
        if (string.IsNullOrEmpty(folder) && Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 }
            && Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts)
        {
            folder = Path.Combine(artifacts, "captures");
        }
        if (string.IsNullOrEmpty(folder))
        {
            return null;
        }
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static IReadOnlyList<NodeMark> Marks(int count, bool longName) => new[]
    {
        new NodeMark("node.sock", "node.sock", "SE1", true),
        new NodeMark("10.0.0.9:47731", "10.0.0.9:47731", longName ? "DE1-the-very-long-workstation-name" : "DE1", false),
        new NodeMark("10.0.0.10:47731", "10.0.0.10:47731", "LE1", false),
    }.Take(count).ToList();

    [Fact]
    public void TheHeaderCapturesAreWritten()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        if (CaptureFolder() is not { } folder)
        {
            return;
        }
        var data = PageData.For("sample");
        foreach (var night in new[] { false, true })
        foreach (var (width, label) in new[] { (720, "narrow"), (1600, "wide") })
        foreach (var (nodes, down, longName, tag) in new[] { (1, false, false, "n1"), (2, false, false, "n2"), (3, true, false, "n3-down"), (3, true, true, "n3-long") })
        foreach (var page in new[] { PilotPage.Sessions, PilotPage.Flights, PilotPage.Jobs })
        {
            using var renderer = new RgbaImageRenderer((uint)width, 220u);
            var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
            chrome.Cards.Clock = () => Now;
            chrome.Night.On = night;
            chrome.Nodes.Choices = Marks(nodes, longName);
            if (down)
            {
                chrome.Nodes.Down = new Dictionary<string, DateTimeOffset?> { [chrome.Nodes.Choices[^1].Key] = Now.AddHours(-3) };
            }
            if (nodes > 1)
            {
                chrome.Nodes.Pick(chrome.Nodes.Choices[1].Key, InputModifier.None);
            }
            chrome.Show(page);
            chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, 220), data.Machines, null, data.Spend);
            var name = $"{page.ToString().ToLowerInvariant()}-{label}-{(night ? "night" : "standard")}-{tag}.png";
            File.WriteAllBytes(Path.Combine(folder, name), PngWriter.Encode([.. renderer.Surface.Pixels], width, 220));
        }
    }

    /// <summary>The PR page (its filter row under the header) and the Spend header (PIL1728): the same set, named pullrequests-... and spend-...</summary>
    [Fact]
    public void ThePullRequestsAndSpendCapturesAreWritten()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        if (CaptureFolder() is not { } folder)
        {
            return;
        }
        var data = PageData.For("sample");
        foreach (var night in new[] { false, true })
        foreach (var (width, label) in new[] { (720, "narrow"), (1600, "wide") })
        foreach (var (nodes, down, longName, tag) in new[] { (1, false, false, "n1"), (2, false, false, "n2"), (3, true, false, "n3-down") })
        foreach (var page in new[] { PilotPage.PullRequests, PilotPage.Spend })
        {
            using var renderer = new RgbaImageRenderer((uint)width, 320u);
            var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
            chrome.Cards.Clock = () => Now;
            chrome.Night.On = night;
            chrome.Nodes.Choices = Marks(nodes, longName);
            if (down)
            {
                chrome.Nodes.Down = new Dictionary<string, DateTimeOffset?> { [chrome.Nodes.Choices[^1].Key] = Now.AddHours(-3) };
            }
            chrome.Show(page);
            if (page == PilotPage.PullRequests)
            {
                chrome.PullRequests.Filter = PullRequestFilter.Mine;
            }
            chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, 320), data.Machines, null, data.Spend);
            File.WriteAllBytes(Path.Combine(folder, $"{page.ToString().ToLowerInvariant()}-{label}-{(night ? "night" : "standard")}-{tag}.png"), PngWriter.Encode([.. renderer.Surface.Pixels], width, 320));
        }
    }

    /// <summary>The fleet chat's header (PIL1728): the same set as the other headers, drawn by the chat page itself.</summary>
    [Fact]
    public void TheChatHeaderCapturesAreWritten()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        if (CaptureFolder() is not { } folder)
        {
            return;
        }
        foreach (var night in new[] { false, true })
        foreach (var (width, label) in new[] { (720, "narrow"), (1600, "wide") })
        foreach (var (nodes, down, longName, tag) in new[] { (1, false, false, "n1"), (2, false, false, "n2"), (3, true, false, "n3-down"), (3, true, true, "n3-long") })
        {
            using var renderer = new RgbaImageRenderer((uint)width, 220u);
            var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
            chrome.Cards.Clock = () => Now;
            chrome.Night.On = night;
            chrome.Chat.Load = (_, _) => Task.FromResult(new ChatPage { Entries = [], Total = 0 });
            chrome.Chat.OnSend = _ => Task.FromResult<string?>(null);
            chrome.Chat.OnRestart = () => Task.FromResult<string?>(null);
            chrome.Nodes.Choices = Marks(nodes, longName);
            if (down)
            {
                chrome.Nodes.Down = new Dictionary<string, DateTimeOffset?> { [chrome.Nodes.Choices[^1].Key] = Now.AddHours(-3) };
            }
            chrome.Show(PilotPage.Chat);
            var data = PageData.For("sample");
            chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, 220), data.Machines, null, data.Spend);
            File.WriteAllBytes(Path.Combine(folder, $"chat-{label}-{(night ? "night" : "standard")}-{tag}.png"), PngWriter.Encode([.. renderer.Surface.Pixels], width, 220));
        }
    }

    /// <summary>
    /// The header's shared corner (Night and Autopilot, #1288) with the cards panel closed, so the corner the panel otherwise covers is in the
    /// picture: Sessions, Flights, Chat and Repos, narrow and wide, Standard and Night, autopilot on and off, three nodes with a long name.
    /// Named corner-...
    /// </summary>
    [Fact]
    public void TheHeaderCornerCapturesAreWritten()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        if (CaptureFolder() is not { } folder)
        {
            return;
        }
        var data = PageData.For("sample");
        foreach (var night in new[] { false, true })
        foreach (var autopilot in new[] { false, true })
        foreach (var (width, label) in new[] { (720, "narrow"), (1600, "wide") })
        foreach (var page in new[] { PilotPage.Sessions, PilotPage.Flights, PilotPage.Chat, PilotPage.Repos })
        {
            using var renderer = new RgbaImageRenderer((uint)width, 220u);
            var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
            chrome.Cards.Clock = () => Now;
            chrome.Notifications.Open = false;
            chrome.Night.On = night;
            chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
            chrome.Autopilot.On = autopilot;
            chrome.Chat.Load = (_, _) => Task.FromResult(new ChatPage { Entries = [], Total = 0 });
            chrome.Chat.OnSend = _ => Task.FromResult<string?>(null);
            chrome.Chat.OnRestart = () => Task.FromResult<string?>(null);
            chrome.Nodes.Choices = Marks(3, longName: true);
            chrome.Nodes.Pick(chrome.Nodes.Choices[1].Key, InputModifier.None);
            chrome.Show(page);
            chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, 220), data.Machines, null, data.Spend);
            var name = $"corner-{page.ToString().ToLowerInvariant()}-{label}-{(night ? "night" : "standard")}-autopilot-{(autopilot ? "on" : "off")}.png";
            File.WriteAllBytes(Path.Combine(folder, name), PngWriter.Encode([.. renderer.Surface.Pixels], width, 220));
        }
    }
}
