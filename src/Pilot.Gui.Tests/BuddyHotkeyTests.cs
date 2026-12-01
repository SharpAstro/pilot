using DIR.Lib;
using Pilot.Buddy;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The cat's global wake hotkey (#1574) on fakes: no window, no real RegisterHotKey, no node. A press summons the cat and opens the chat, the setting
/// round-trips through the file, and a refused registration is recorded as taken and tried again when the choice changes.
/// </summary>
public sealed class BuddyHotkeyTests
{
    private sealed class FakeNode : IBuddyNode
    {
        public Task<string?> SayAsync(string text, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AskAsync(string question, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ChatNowAsync(string sendId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AnswerAskAsync(string requestId, string decision, string? words, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<ChatPage?> GetChatAsync(int after, CancellationToken cancellationToken) => Task.FromResult<ChatPage?>(new ChatPage { Entries = [], Total = 0 });
    }

    private sealed class FakeGui : IGuiHandOff
    {
        public bool Open(string link) => true;
    }

    private sealed class FakeWindow : IBuddyWindow
    {
        public List<bool> TextInputs { get; } = [];

        public void MoveBy(int dx, int dy)
        {
        }

        public void Dropped()
        {
        }

        public int Raises { get; private set; }

        public void TextInput(bool on) => TextInputs.Add(on);

        public void Raise() => Raises++;
    }

    private sealed class FakeShell : IHotkeyShell
    {
        public bool Supported { get; set; } = true;

        public bool Refuse { get; set; }

        public List<(int Id, uint Modifiers, uint Key)> Registered { get; } = [];

        public int Unregistered { get; private set; }

        public bool Register(int id, uint modifiers, uint virtualKey)
        {
            if (Refuse)
            {
                return false;
            }
            Registered.Add((id, modifiers, virtualKey));
            return true;
        }

        public void Unregister(int id) => Unregistered++;
    }

    private sealed class Rig
    {
        public Rig()
        {
            Clock = new FakeClock();
            Model = new BuddyModel(Clock) { LongSleep = TimeSpan.FromMinutes(30) };
            var chat = new BuddyChat(new FakeNode(), new FakeGui(), () => null);
            var feed = new BuddyFeed(Model, Clock, () => new BuddySettings());
            Desk = new BuddyDesk(Model, feed, chat, new FakeGui(), Window, () => new BuddySettings(), _ => { }, Clock, TimeZoneInfo.Utc, new object(), () => { });
            Shell = new FakeShell();
            Hotkey = new BuddyHotkey(Shell, status => Recorded.Add(status), Desk.Summon, Logged.Add, () => Hidden);
        }

        public bool Hidden { get; set; }

        public FakeClock Clock { get; }

        public BuddyModel Model { get; }

        public FakeWindow Window { get; } = new();

        public BuddyDesk Desk { get; }

        public FakeShell Shell { get; }

        public BuddyHotkey Hotkey { get; }

        public List<BuddyHotkeyStatus> Recorded { get; } = [];

        public List<string> Logged { get; } = [];
    }

    [Fact]
    public void AKeyPressWakesASleepingCatAndOpensTheChatWithTextInputOn()
    {
        var rig = new Rig();
        rig.Hotkey.Apply(new BuddySettings());

        rig.Hotkey.Pressed(BuddyHotkey.Id).ShouldBeTrue();

        rig.Desk.Card.ShouldBe(DeskCard.Chat);
        rig.Window.TextInputs.ShouldBe([true]);
        rig.Model.Phase.ShouldBe(AwayPhase.Present);
    }

    [Fact]
    public void AKeyPressWhileTheCatIsHiddenIsIgnored()
    {
        var rig = new Rig { Hidden = true };
        rig.Hotkey.Apply(new BuddySettings());

        rig.Hotkey.Pressed(BuddyHotkey.Id).ShouldBeFalse();

        rig.Desk.Card.ShouldNotBe(DeskCard.Chat);
        rig.Window.TextInputs.ShouldBeEmpty();
    }

    [Fact]
    public void TheClickThroughHintsSayThereIsNoHotkeyOffWindows()
    {
        var settings = new BuddySettings();

        settings.ClickThroughHintFor(false).ShouldNotContain("wakes it");
        settings.ClickThroughHintFor(false).ShouldContain("no wake hotkey");
        settings.ClickThroughCardHintFor(false).ShouldNotContain("Win+");
        settings.ClickThroughCardHintFor(true).ShouldBe("Win+' wakes the cat");
    }

    [Fact]
    public void AKeyPressBringsAGoneAwayCatBack()
    {
        var rig = new Rig();
        rig.Hotkey.Apply(new BuddySettings());
        rig.Clock.Advance(TimeSpan.FromMinutes(30) + BuddyModel.LeaveFor + TimeSpan.FromSeconds(1));
        rig.Model.Phase.ShouldBe(AwayPhase.Gone);

        rig.Hotkey.Pressed(BuddyHotkey.Id).ShouldBeTrue();

        rig.Model.Phase.ShouldBe(AwayPhase.Returning);
        rig.Desk.Card.ShouldBe(DeskCard.Chat);
        rig.Window.TextInputs.ShouldBe([true]);
    }

    [Fact]
    public void AKeyPressWithTheChatOpenKeepsItOpenAndAsksForTheKeyboardAgain()
    {
        var rig = new Rig();
        rig.Hotkey.Apply(new BuddySettings());
        rig.Hotkey.Pressed(BuddyHotkey.Id);

        rig.Hotkey.Pressed(BuddyHotkey.Id);

        rig.Desk.Card.ShouldBe(DeskCard.Chat);
        rig.Window.TextInputs.ShouldBe([true], "text input is already on; only a separate raise request reaches the host again");
        rig.Window.Raises.ShouldBe(1);
    }

    [Fact]
    public void AnotherIdOrAnUnregisteredKeyDoesNothing()
    {
        var rig = new Rig();
        rig.Hotkey.Pressed(BuddyHotkey.Id).ShouldBeFalse("nothing is registered yet");
        rig.Hotkey.Apply(new BuddySettings());

        rig.Hotkey.Pressed(BuddyHotkey.Id + 1).ShouldBeFalse();

        rig.Desk.Card.ShouldBe(DeskCard.None);
    }

    [Fact]
    public void TheChatOpenTakesClicksEvenWhileClickThroughIsOn()
    {
        var rig = new Rig();
        rig.Hotkey.Apply(new BuddySettings { ClickThrough = true });
        rig.Hotkey.Pressed(BuddyHotkey.Id);

        using var renderer = new RgbaImageRenderer(480, 1000);
        var layout = BuddyScene.Draw(renderer, SessionsCapture.FontPath, BuddyPalette.For(false), BuddyScene.ViewOf(rig.Model), 1f, false, 0, rig.Desk.CardFactory<RgbaImage>());

        BuddySilhouette.PassesClicks(new BuddyGeometry(layout), asleep: rig.Model.Current is null, setting: true).ShouldBeFalse();
    }

    [Fact]
    public void TheChoiceMapsToWin32ModifiersAndKeyWithNoRepeatAndOffToNone()
    {
        BuddySettings.HotkeyBindingOf(0).ShouldBe((0x8u | 0x4000u, 0xDEu));
        BuddySettings.HotkeyBindingOf(1).ShouldBe((0x8u | 0x4u | 0x4000u, 0xDEu));
        BuddySettings.HotkeyBindingOf(2).ShouldBeNull();
        new BuddySettings().HotkeyBinding.ShouldBe(BuddySettings.HotkeyBindingOf(0));
        new BuddySettings { Hotkey = 99 }.HotkeyIndex.ShouldBe(BuddySettings.HotkeyChoices.Count - 1);
    }

    [Fact]
    public void TheSettingRoundTripsThroughSaveAndLoadAndAFileWithoutItReadsTheDefault()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pilot-hotkey-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(folder, "buddy-settings.json");
            new BuddySettings { Hotkey = 1 }.Save(path).ShouldBeTrue();
            BuddySettings.Load(path).HotkeyIndex.ShouldBe(1);

            File.WriteAllText(path, """{ "corner": 1 }""");
            var older = BuddySettings.Load(path);
            older.Hotkey.ShouldBeNull();
            older.HotkeyIndex.ShouldBe(0);
            older.HotkeyLabel.ShouldBe("Win+'");

            var statusPath = Path.Combine(folder, "buddy-hotkey.json");
            BuddyHotkeyStatus.Load(statusPath).ShouldBeNull();
            new BuddyHotkeyStatus { State = BuddyHotkeyStatus.Taken, Key = "Win+'" }.Save(statusPath).ShouldBeTrue();
            BuddyHotkeyStatus.Load(statusPath).ShouldBe(new BuddyHotkeyStatus { State = BuddyHotkeyStatus.Taken, Key = "Win+'" });
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }

    [Fact]
    public void ARefusedRegistrationIsRecordedAsTakenOnceAndALaterChoiceRegistersAgain()
    {
        var rig = new Rig();
        rig.Shell.Refuse = true;

        rig.Hotkey.Apply(new BuddySettings());
        rig.Hotkey.Apply(new BuddySettings());

        rig.Hotkey.Status.State.ShouldBe(BuddyHotkeyStatus.Taken);
        rig.Logged.Count.ShouldBe(1, "a taken key is logged once");
        rig.Hotkey.Pressed(BuddyHotkey.Id).ShouldBeFalse();

        rig.Shell.Refuse = false;
        rig.Hotkey.Apply(new BuddySettings { Hotkey = 1 });

        rig.Hotkey.Status.ShouldBe(new BuddyHotkeyStatus { State = BuddyHotkeyStatus.Registered, Key = "Win+Shift+'" });
        rig.Shell.Registered.ShouldBe([(BuddyHotkey.Id, 0x8u | 0x4u | 0x4000u, 0xDEu)]);
        rig.Recorded.Last().State.ShouldBe(BuddyHotkeyStatus.Registered);
    }

    [Fact]
    public void OffReleasesTheKeyAndUnsupportedRegistersNothing()
    {
        var rig = new Rig();
        rig.Hotkey.Apply(new BuddySettings());
        rig.Hotkey.Apply(new BuddySettings { Hotkey = 2 });

        rig.Shell.Unregistered.ShouldBe(1);
        rig.Hotkey.Status.State.ShouldBe(BuddyHotkeyStatus.Off);
        rig.Hotkey.Pressed(BuddyHotkey.Id).ShouldBeFalse();

        var other = new Rig();
        other.Shell.Supported = false;
        other.Hotkey.Apply(new BuddySettings());
        other.Hotkey.Status.State.ShouldBe(BuddyHotkeyStatus.Unsupported);
        other.Shell.Registered.ShouldBeEmpty();
    }
}
