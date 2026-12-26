using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The Pull requests page hides a button whose hook is null, and each host wires the page's hooks with its own node client. pilot-tui
/// wired Refresh and Open but never Review or Address review, so the terminal's page had neither while the window's had both
/// (the owner, 2026-12-03). Every hook of the page the window's Program.cs sets, pilot-tui's sets too; hooks the shared chrome wires
/// (OnAnswer, OnFlight) are in neither and need nothing here.
/// </summary>
[Trait("Category", "Invariant")]
public sealed class TuiWiresThePullRequestsPageTests
{
    internal static string Source(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Pilot.slnx")))
        {
            dir = dir.Parent;
        }
        dir.ShouldNotBeNull("no folder holding Pilot.slnx above the test's directory");
        return File.ReadAllText(Path.Combine([dir.FullName, .. parts]));
    }

    private static string[] Hooks(string source, string receiver) =>
        [.. Regex.Matches(source, $@"\b{Regex.Escape(receiver)}\.(On[A-Z]\w*)\s*=(?!=)").Select(m => m.Groups[1].Value).Distinct().Order()];

    [Fact]
    public void EveryPullRequestsHookTheWindowWiresPilotTuiWiresToo()
    {
        var window = Hooks(Source("Pilot.Gui", "Program.cs"), "chrome.PullRequests");
        var terminal = Hooks(Source("Pilot.Tui", "Program.cs"), "pullRequests");

        window.ShouldContain("OnReview", "the scan reads the window's wiring");
        window.Except(terminal).ShouldBeEmpty("wire these on pilot-tui's pullRequests too, or the terminal's page hides their buttons");
    }
}
