using DIR.Lib;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The open groups of the Settings page are kept in gui-settings.json (#1896) and an older file reads as before.</summary>
public sealed class SettingsGroupsMemoryTests
{
    private static string TempFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pilot-groups-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "gui-settings.json");
    }

    private static void Clean(string path)
    {
        if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static PilotChrome<RgbaImage> Chrome()
    {
        var renderer = new RgbaImageRenderer(800, 600);
        return new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
    }

    [Fact]
    public void NothingRememberedLeavesThisMachineAloneOpen()
    {
        var path = TempFile();
        try
        {
            using var file = GuiSettingsFile.Open(path);
            var chrome = Chrome();
            chrome.KeepColumnWidths(file, () => { });
            chrome.Settings.OpenGroupsChosen.ShouldBeFalse();
            chrome.Settings.OpenGroups.ShouldBe(["machine"]);
            file.SettingsOpenGroups.ShouldBeNull();
        }
        finally
        {
            Clean(path);
        }
    }

    [Fact]
    public void TheOpenGroupsComeBackAfterARestartAndAnEmptyListMeansAllFolded()
    {
        var path = TempFile();
        try
        {
            using (var file = GuiSettingsFile.Open(path))
            {
                var chrome = Chrome();
                chrome.KeepColumnWidths(file, () => { });
                chrome.Settings.ToggleGroup("jobs");
                file.Flush();
            }
            File.ReadAllText(path).ShouldContain("\"settingsOpenGroups\"");

            using (var reopened = GuiSettingsFile.Open(path))
            {
                var again = Chrome();
                again.KeepColumnWidths(reopened, () => { });
                again.Settings.OpenGroups.ShouldBe(["machine", "jobs"], ignoreOrder: true);
                again.Settings.ToggleGroup("machine");
                again.Settings.ToggleGroup("jobs");
                reopened.Flush();
            }

            using var folded = GuiSettingsFile.Open(path);
            var last = Chrome();
            last.KeepColumnWidths(folded, () => { });
            last.Settings.OpenGroupsChosen.ShouldBeTrue();
            last.Settings.OpenGroups.ShouldBeEmpty();
        }
        finally
        {
            Clean(path);
        }
    }

    [Fact]
    public void AFileFromAnOlderBuildReadsAsBefore()
    {
        var path = TempFile();
        try
        {
            File.WriteAllText(path, "{\"sorts\":{\"sessions\":{\"column\":\"Spend\",\"descending\":true}}}");
            using var file = GuiSettingsFile.Open(path);
            file.SettingsOpenGroups.ShouldBeNull();
            var chrome = Chrome();
            chrome.KeepColumnWidths(file, () => { });
            chrome.Settings.OpenGroupsChosen.ShouldBeFalse();
            chrome.Settings.OpenGroups.ShouldBe(["machine"]);
        }
        finally
        {
            Clean(path);
        }
    }

    [Fact]
    public void ABrokenFileLeavesTheDefault()
    {
        var path = TempFile();
        try
        {
            File.WriteAllText(path, "{ not json");
            using var file = GuiSettingsFile.Open(path);
            file.SettingsOpenGroups.ShouldBeNull();
        }
        finally
        {
            Clean(path);
        }
    }
}
