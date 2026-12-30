using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A watchtower refused Remote Control says so on one For-you card with Claude Code's words (#2242); the refusal below is the one SE1 logged.
/// Runs on a fake stream process.
/// </summary>
public sealed class RemoteRefusedTests : IDisposable
{
    private const string ApiKey = "Remote Control requires claude.ai subscription auth. ANTHROPIC_API_KEY is set, so this session is using API-key auth";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 30, 9, 0, 0, TimeSpan.Zero));
    private readonly NodeState _state;
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-rcrefused-" + Guid.NewGuid().ToString("N"));
    private readonly Watchtower _tower;
    private readonly WatchtowerStreamTests.FakeLauncher _launcher = new();

    public RemoteRefusedTests()
    {
        var options = new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1");
        _state = CardSeeds.State(_time);
        _tower = new Watchtower(_state, new FakeWorkers(), (command, _) => Task.FromResult(_state.Complete(command, null)), options, _time) { Pilot = "pilot", Streams = _launcher, Error = new StringWriter() };
    }

    public void Dispose()
    {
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
        (await _tower.RestartAsync("start", Ct)).ShouldBeNull();
        var process = _launcher.Process(0);
        process.Emit($$"""{"type":"system","subtype":"init","session_id":"{{_launcher.SessionOf(0)}}","model":"sonnet"}""");
        return process;
    }

    private static string RequestId(WatchtowerStreamTests.FakeProcess process) =>
        process.Lines.Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .Single(r => r.GetProperty("type").GetString() == "control_request" && r.GetProperty("request").GetProperty("subtype").GetString() == "remote_control")
            .GetProperty("request_id").GetString().ShouldNotBeNull();

    private static void Refuse(WatchtowerStreamTests.FakeProcess process, string words) =>
        process.Emit(JsonSerializer.Serialize(new { type = "control_response", response = new { subtype = "error", request_id = RequestId(process), error = words } }));

    private static void Grant(WatchtowerStreamTests.FakeProcess process) =>
        process.Emit(JsonSerializer.Serialize(new { type = "control_response", response = new { subtype = "success", request_id = RequestId(process), response = new { session_url = "https://claude.ai/code/session_x" } } }));

    private CardRow[] All() => [.. _state.Cards().Where(c => c.Kind == "watchtower-remote-refused")];

    private CardRow[] Open() => [.. All().Where(c => c.State == CardState.Open)];

    // Lines are read in order: the end of the turn, handled last, shows every line before it was.
    private async Task FlushAsync(WatchtowerStreamTests.FakeProcess process)
    {
        process.Emit("""{"type":"result","subtype":"success","is_error":false,"duration_ms":900,"session_id":"x"}""");
        await UntilAsync(() => _tower.CurrentStream() is { Working: false }, "the turn to end");
    }

    [Fact]
    public async Task ARefusedRequestRaisesOneForYouCardWithClaudeCodesWordsAndTheWatchtowerIsNotToldOfIt()
    {
        var process = await StreamAsync();

        Refuse(process, ApiKey);
        await FlushAsync(process);

        var card = Open().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Title.ShouldBe("The watchtower was refused Remote Control");
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain(ApiKey);
        detail.ShouldContain("phone hears nothing");
        detail.ShouldContain("claude auth login");
        card.Choices.Select(c => c.Verb).ShouldBe([Verbs.RestartWatchtower, Verbs.Dismiss]);
        _tower.Untold().ShouldNotContain(c => c.Kind == "watchtower-remote-refused");
        _tower.Current().ShouldNotBeNull().RemoteControlRefused.ShouldBe(ApiKey);
    }

    [Fact]
    public async Task ASecondRefusalForTheSameReasonMakesNoSecondCardAndAGrantClosesIt()
    {
        var process = await StreamAsync();
        Refuse(process, ApiKey);
        Refuse(process, ApiKey);
        await FlushAsync(process);
        All().ShouldHaveSingleItem().State.ShouldBe(CardState.Open);

        Grant(process);
        await UntilAsync(() => Open().Length == 0, "the grant to close the card");
        await UntilAsync(() => _tower.Current() is { RemoteControlRefused: null }, "the row to lose the reason");
    }

    [Fact]
    public async Task AnotherReasonReplacesTheOpenCard()
    {
        var process = await StreamAsync();
        Refuse(process, ApiKey);
        Refuse(process, "Remote Control is disabled by your organization");
        await FlushAsync(process);

        Open().ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain("disabled by your organization");
        All().Length.ShouldBe(2);
    }

    [Theory]
    [InlineData("Remote Control is only available with claude.ai subscriptions. Please use /login to sign in", true)]
    [InlineData("Remote Control is disabled by your organization", false)]
    [InlineData("Remote Control could not reach the service", false)]
    public async Task TheCardAdvisesALoginOnlyWhereTheReasonIsAboutTheAccount(string reason, bool login)
    {
        var process = await StreamAsync();

        Refuse(process, reason);
        await FlushAsync(process);

        var detail = Open().ShouldHaveSingleItem().Detail.ShouldNotBeNull();
        detail.ShouldContain(reason);
        detail.Contains("claude auth login", StringComparison.Ordinal).ShouldBe(login);
        detail.ShouldEndWith("then start a fresh watchtower.");
    }

    [Fact]
    public async Task ADismissedCardIsNotRaisedAgainForTheSameReason()
    {
        var process = await StreamAsync();
        Refuse(process, ApiKey);
        await UntilAsync(() => Open().Length == 1, "the card");
        _state.CloseCard(Open().Single().Id, "dismissed", "person").ShouldBeTrue();

        Refuse(process, ApiKey);
        await FlushAsync(process);

        All().ShouldHaveSingleItem().State.ShouldBe(CardState.Closed);
    }
}
