using Pilot.TestShared;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// pilot#1787: a click's setting in the cat's settings file survives a reader holding the file for a moment. A fake rename stands in for the held
/// target (the seam <c>AtomicFileTests</c> uses), so it needs no real handle and runs on every OS; a <see cref="SelfAdvancingClock"/> stands in for the clock and the waits between the tries (pilot#1790), so none of it waits for real.
/// </summary>
public sealed class BuddySettingsHeldFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("buddy-held-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void ASaveThatIsRefusedTwiceThenAllowedLeavesTheNewSettingInTheFile()
    {
        var path = Path.Combine(_folder, "buddy-settings.json");
        new BuddySettings().Save(path).ShouldBeTrue();
        var refusals = 0;
        var time = new SelfAdvancingClock();

        var saved = (new BuddySettings { Snooze = 2 }).Save(path, (from, to) =>
        {
            if (refusals++ < 2)
            {
                throw new UnauthorizedAccessException("held");
            }
            File.Move(from, to, overwrite: true);
        }, time: time);

        saved.ShouldBeTrue();
        refusals.ShouldBe(3);
        time.Elapsed.ShouldBe(TimeSpan.FromMilliseconds(30));
        BuddySettings.Load(path).Snooze.ShouldBe(2);
    }

    [Fact]
    public void AHotkeyStatusSaveThatIsRefusedTwiceThenAllowedLeavesTheNewStatusInTheFile()
    {
        var path = Path.Combine(_folder, "buddy-hotkey.json");
        var refusals = 0;
        var time = new SelfAdvancingClock();

        var saved = new BuddyHotkeyStatus { State = BuddyHotkeyStatus.Taken, Key = "x" }.Save(path, (from, to) =>
        {
            if (refusals++ < 2)
            {
                throw new IOException("held");
            }
            File.Move(from, to, overwrite: true);
        }, time: time);

        saved.ShouldBeTrue();
        refusals.ShouldBe(3);
        time.Elapsed.ShouldBe(TimeSpan.FromMilliseconds(30));
        BuddyHotkeyStatus.Load(path).ShouldNotBeNull().State.ShouldBe(BuddyHotkeyStatus.Taken);
    }

    [Fact]
    public void ARefusalThatNeverClearsGivesFalseAndLeavesTheOldFileWhole()
    {
        var path = Path.Combine(_folder, "buddy-settings.json");
        new BuddySettings { Snooze = 1 }.Save(path).ShouldBeTrue();

        var time = new SelfAdvancingClock();

        var saved = new BuddySettings { Snooze = 2 }.Save(path, (_, _) => throw new UnauthorizedAccessException("held"), TimeSpan.FromMilliseconds(60), time);

        saved.ShouldBeFalse();
        time.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(60));
        BuddySettings.Load(path).Snooze.ShouldBe(1);
    }
}
