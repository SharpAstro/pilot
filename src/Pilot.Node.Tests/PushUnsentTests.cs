using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A push the watchtower asks for and Claude Code does not send is seen (#1861): the texts below, the two refusals and the sent one, are Claude Code's own PushNotification
/// results, copied verbatim from the transcripts on SE1 (41 pushes since 2026-11-17, all refused, nobody told). Runs on a fake stream process.
/// </summary>
public sealed class PushUnsentTests : IDisposable
{
    private const string RemoteInactive = "Mobile push not sent (Remote Control inactive).";
    private const string TerminalActive = "Not sent \u2014 this terminal is active, so your output here already reaches the user; a separate notification would be redundant.";
    private const string Sent = "Terminal notification sent. Mobile push requested.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempProfile _profile = new();
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
    private readonly NodeState _state;
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-pushunsent-" + Guid.NewGuid().ToString("N"));
    private readonly Watchtower _tower;
    private readonly WatchtowerStreamTests.FakeLauncher _launcher = new();

    public PushUnsentTests()
    {
        var options = new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1");
        _state = CardSeeds.State(_time);
        _tower = new Watchtower(_state, new FakeWorkers(), (command, _) => Task.FromResult(_state.Complete(command, null)), options, _time) { Pilot = "pilot" };
    }

    public void Dispose()
    {
        _profile.Dispose();
        if (Directory.Exists(_data))
        {
            TestDirs.DeleteTree(_data);
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("timed out waiting for " + what);
            }
            await Task.Delay(5, Ct);
        }
    }

    private async Task<WatchtowerStreamTests.FakeProcess> StreamAsync()
    {
        _tower.Streams = _launcher;
        (await _tower.RestartAsync("start", Ct)).ShouldBeNull();
        var process = _launcher.Process(0);
        process.Emit($$"""{"type":"system","subtype":"init","session_id":"{{_launcher.SessionOf(0)}}","model":"sonnet"}""");
        await UntilAsync(() => _tower.CurrentStream() is { Working: true }, "its first turn");
        return process;
    }

    private static string Call(string id, string tool, string message) =>
        JsonSerializer.Serialize(new { type = "assistant", message = new { role = "assistant", content = new object[] { new { type = "tool_use", id, name = tool, input = new { message } } } } });

    private static string Result(string id, string text) =>
        JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = id, content = text } } } });

    // Lines are read in order: the end of the turn, handled last, shows every line before it was.
    private static async Task FlushAsync(WatchtowerStreamTests.FakeProcess process, Watchtower tower)
    {
        process.Emit("""{"type":"result","subtype":"success","is_error":false,"duration_ms":900,"session_id":"x"}""");
        await UntilAsync(() => tower.CurrentStream() is { Working: false }, "the turn to end");
    }

    private CardRow[] Unsent() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == "push-unsent")];

    [Fact]
    public async Task AnUnsentPushRaisesOneForYouCardNamingClaudeCodesWords()
    {
        var process = await StreamAsync();

        process.Emit(Call("p1", "PushNotification", "tianwen#2483: press Allow one more fix round"));
        process.Emit(Result("p1", RemoteInactive));
        await UntilAsync(() => Unsent().Length == 1, "the push-unsent card for Remote Control inactive");
        process.Emit(Call("p2", "PushNotification", "pilot#1861: review passed"));
        process.Emit(Result("p2", TerminalActive));
        await UntilAsync(() => Unsent().Length == 2, "the push-unsent card for the active terminal");

        var cards = Unsent();
        cards.ShouldAllBe(c => c.Kind == "push-unsent");
        cards.ShouldAllBe(c => c.Bin == CardBin.ForYou);
        var remote = cards.Single(c => c.Detail.ShouldNotBeNull().Contains(RemoteInactive));
        remote.Detail.ShouldNotBeNull().ShouldContain("tianwen#2483: press Allow one more fix round");
        remote.Title.ShouldBe("A push the watchtower asked for was not sent");
        var terminal = cards.Single(c => c.Detail.ShouldNotBeNull().Contains(TerminalActive));
        terminal.Detail.ShouldNotBeNull().ShouldContain("pilot#1861: review passed");
    }

    [Fact]
    public async Task ARepeatOfAReasonUpdatesItsCardAndASentPushClosesIt()
    {
        var process = await StreamAsync();
        process.Emit(Call("p1", "PushNotification", "first words"));
        process.Emit(Result("p1", RemoteInactive));
        await UntilAsync(() => Unsent().Length == 1, "the card");
        var id = Unsent().Single().Id;

        process.Emit(Call("p2", "PushNotification", "second words"));
        process.Emit(Result("p2", RemoteInactive));
        await UntilAsync(() => Unsent().Single().Detail.ShouldNotBeNull().Contains("second words"), "the repeat to update the card");
        Unsent().Single().Id.ShouldBe(id, "one card per reason");
        Unsent().Single().Detail.ShouldNotBeNull().ShouldContain("2 times");

        process.Emit(Call("p3", "PushNotification", "third words"));
        process.Emit(Result("p3", Sent));
        await UntilAsync(() => Unsent().Length == 0, "a sent push to close the card");
    }

    // A refusal, then the end of its turn, so every line before is read: what cards there are then is final.
    private async Task RefuseAsync(WatchtowerStreamTests.FakeProcess process, string id, string words)
    {
        process.Emit(Call(id, "PushNotification", words));
        process.Emit(Result(id, RemoteInactive));
        await UntilAsync(() => _tower.CurrentStream() is { Working: true }, "the call's turn");
        await FlushAsync(process, _tower);
    }

    private CardRow[] All() => [.. _state.Cards().Where(c => c.Kind == "push-unsent")];

    [Fact]
    public async Task AReasonRaisesOneCardPerWatchtowerEvenOnceItWasClosedAndAFreshOneCountsFromOne()
    {
        var process = await StreamAsync();
        await RefuseAsync(process, "p1", "first words");
        _state.CloseCard(All().Single().Id, "dismissed: seen", "du1-watchtower").ShouldBeTrue();

        _time.Advance(TimeSpan.FromMinutes(1));
        await RefuseAsync(process, "p2", "second words");
        All().ShouldHaveSingleItem().State.ShouldBe(CardState.Closed);

        // Past the day a dismissal holds, the same watchtower still raises none; a fresh one does, and counts its own refusals only.
        _time.Advance(TimeSpan.FromHours(25));
        await RefuseAsync(process, "p3", "third words");
        All().ShouldHaveSingleItem();

        (await _tower.RestartAsync("test", Ct)).ShouldBeNull();
        var fresh = _launcher.Process(1);
        fresh.Emit($$"""{"type":"system","subtype":"init","session_id":"{{_launcher.SessionOf(1)}}","model":"sonnet"}""");
        await RefuseAsync(fresh, "p4", "fourth words");
        var card = Unsent().ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("fourth words");
        card.Detail.ShouldNotContain("times for this reason");
        await RefuseAsync(fresh, "p5", "fifth words");
        Unsent().ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain("(2 times for this reason since the watchtower started)");
    }

    [Fact]
    public async Task TheCardIsNotSaidToTheWatchtower()
    {
        var process = await StreamAsync();
        await RefuseAsync(process, "p1", "words");

        Unsent().ShouldHaveSingleItem();
        _tower.Untold().ShouldNotContain(c => c.Kind == "push-unsent");
    }

    [Fact]
    public async Task ASentPushOrAnotherToolsResultRaisesNothing()
    {
        var process = await StreamAsync();

        process.Emit(Call("p1", "PushNotification", "words"));
        process.Emit(Result("p1", Sent));
        // Another tool's result may say the same words; only PushNotification's is read.
        process.Emit(Call("t1", "Bash", "echo"));
        process.Emit(Result("t1", RemoteInactive));
        await FlushAsync(process, _tower);

        Unsent().ShouldBeEmpty();
    }
}
