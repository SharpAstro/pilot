using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The tools the watchtower really has (PIL1862): the mcp__pilot__ tools its rules text names against the tools an init line lists, and the one
/// For-you card a missing one raises. In memory, over a fake claude process; no claude runs.
/// </summary>
public sealed class WatchtowerToolsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    private static string Rules() => Briefs.WatchtowerRules("wt", "pilot", autopilot: true);

    private static IReadOnlyList<string> Named() => Watchtower.ToolsNamedBy(Rules());

    [Fact]
    public void TheToolsTheRulesNameAreReadFromTheRulesTextItself()
    {
        var named = Named();

        named.ShouldContain("mcp__pilot__answer");
        named.ShouldContain("mcp__pilot__flight_merge");
        named.ShouldContain("mcp__pilot__leg_go-around");
        named.ShouldContain("mcp__pilot__flight_allow-round");
        // A placeholder or a sentence's end is no part of a name, and each is named once.
        named.ShouldNotContain(n => n.EndsWith('_') || n.EndsWith('-'));
        named.ShouldBe(named.Distinct());
        Watchtower.ToolsNamedBy("use `mcp__pilot__ring` then mcp__pilot__<verb>, and mcp__pilot__flag.").ShouldBe(["mcp__pilot__ring", "mcp__pilot__flag"]);
    }

    [Fact]
    public void AnswerAndFlightMergeAbsentFromTheInitsToolsAreNamed()
    {
        var tools = Named().Where(n => n is not ("mcp__pilot__answer" or "mcp__pilot__flight_merge")).Append("Bash").ToArray();

        Watchtower.MissingTools(Rules(), tools).ShouldBe(["mcp__pilot__answer", "mcp__pilot__flight_merge"], ignoreOrder: true);
    }

    [Fact]
    public void AllTheToolsPresentNamesNone()
    {
        Watchtower.MissingTools(Rules(), [.. Named(), "Bash", "Read"]).ShouldBeEmpty();
    }

    [Fact]
    public void NoToolsListJudgesNothing()
    {
        Watchtower.MissingTools(Rules(), null).ShouldBeEmpty();
        Watchtower.MissingTools(Rules(), []).ShouldBeEmpty();
    }

    // The fake stream: a watchtower over a fake claude process, its Claude profile a temporary one holding the user's settings.
    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-wttools-" + Guid.NewGuid().ToString("N"));
    private readonly TempProfile _profile = new();
    private readonly WatchtowerStreamTests.FakeLauncher _launcher = new();
    private readonly Watchtower _tower;

    public WatchtowerToolsTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _tower = new Watchtower(_state, new FakeWorkers(), (command, _) => Task.FromResult(_state.Complete(command, null)), new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1"), _time)
        {
            Pilot = "pilot",
            AllowedTools = ClaudePermissions.SessionRules("/bin/pilot.exe"),
            Streams = _launcher,
            Profile = _profile.Profile,
            Error = new StringWriter(),
        };
        _state.PutFlight(new FlightRow
        {
            Code = "TIA9", Repo = "tianwen", RepoPath = "/r", Issue = 9, Branch = "flight/tia9", Worktree = "/r/w", Base = "main",
            State = FlightState.Flying, CreatedAt = Start,
        });
        _state.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });
    }

    public void Dispose()
    {
        _profile.Dispose();
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    private CardRow[] ToolCards(bool openOnly = false) => [.. _state.Cards(openOnly).Where(c => c.Kind == CardKinds.WatchtowerToolsMissing)];

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("timed out waiting for " + what);
            }
            await Task.Delay(5);
        }
    }

    private async Task StartedAsync()
    {
        await _tower.LookAsync(Ct);
        _launcher.Started.ShouldHaveSingleItem();
    }

    // An init line as Claude Code writes it, with the tools and the pilot server's status the test gives; null leaves the field out.
    private string Init(IEnumerable<string>? tools, string? pilotStatus)
    {
        var line = new Dictionary<string, object?> { ["type"] = "system", ["subtype"] = "init", ["session_id"] = _launcher.SessionOf(0), ["model"] = "sonnet" };
        if (tools is not null)
        {
            line["tools"] = tools;
        }
        if (pilotStatus is not null)
        {
            line["mcp_servers"] = new[] { new { name = "pilot", status = pilotStatus } };
        }
        return JsonSerializer.Serialize(line);
    }

    private int _marks;

    private async Task EmitInitAsync(IEnumerable<string>? tools, string? pilotStatus)
    {
        var process = _launcher.Process(0);
        process.Emit(Init(tools, pilotStatus));
        // The lines are read in order on one thread and the card check runs inside the init's handling, so the words after it being read prove the check is done.
        var mark = $"mark{++_marks}";
        process.Emit(JsonSerializer.Serialize(new { type = "stream_event", @event = new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = mark } } }));
        await Until(() => _tower.CurrentStream() is { } session && session.PartialText.Contains(mark, StringComparison.Ordinal), "the init to be handled");
    }

    private static string[] Without(params string[] gone) => [.. Named().Where(n => !gone.Contains(n)), "Bash"];

    private void Deny(params string[] rules)
    {
        File.WriteAllText(Path.Combine(_profile.Profile.Root, "settings.json"), new System.Text.Json.Nodes.JsonObject
        {
            ["permissions"] = new System.Text.Json.Nodes.JsonObject { ["deny"] = new System.Text.Json.Nodes.JsonArray([.. rules.Select(r => (System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(r))]) },
        }.ToJsonString());
    }

    [Fact]
    public async Task AMissingToolRaisesOneForYouCardNamingItAndTheDenyThatRemovedIt()
    {
        Deny("mcp__pilot__answer", "mcp__pilot__flight_merge", "Bash(rm -rf:*)");
        await StartedAsync();

        await EmitInitAsync(Without("mcp__pilot__answer", "mcp__pilot__flight_merge"), "connected");

        var card = ToolCards(openOnly: true).ShouldHaveSingleItem();
        card.Kind.ShouldBe(CardKinds.WatchtowerToolsMissing);
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.Dismiss);
        card.Title.Length.ShouldBeLessThanOrEqualTo(70);
        card.Detail.ShouldNotBeNull().ShouldContain("`mcp__pilot__answer`");
        card.Detail.ShouldContain("`mcp__pilot__flight_merge`");
        card.Detail.ShouldContain("a deny rule in your Claude Code settings");
        card.Detail.ShouldContain("permissions.deny holds `mcp__pilot__answer`, `mcp__pilot__flight_merge`");
        card.Detail.ShouldNotContain("rm -rf");
        card.Detail.ShouldContain("remove that deny so the watchtower can press, or keep it and press those cards yourself");
        card.Detail.ShouldNotContain("—");
    }

    [Theory]
    [InlineData("mcp__pilot__flight_*")]
    [InlineData("mcp__pilot__*")]
    [InlineData("mcp__pilot")]
    [InlineData("mcp__*")]
    public async Task ADenyBroaderThanTheMissingToolIsNamedAsTheCause(string deny)
    {
        Deny(deny);
        await StartedAsync();

        await EmitInitAsync(Without("mcp__pilot__flight_merge"), "connected");

        var card = ToolCards(openOnly: true).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain($"permissions.deny holds `{deny}`");
        card.Detail.ShouldNotContain("No deny rule");
        card.Detail.ShouldContain("remove that deny");
    }

    [Fact]
    public async Task ADenyThatExplainsOnlySomeOfTheMissingToolsIsNotBlamedForTheRest()
    {
        Deny("mcp__pilot__flight_*");
        await StartedAsync();

        await EmitInitAsync(Without("mcp__pilot__answer", "mcp__pilot__flight_merge"), "connected");

        var card = ToolCards(openOnly: true).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("Claude Code removed `mcp__pilot__flight_merge` because");
        card.Detail.ShouldContain("No deny rule there covers `mcp__pilot__answer`.");
    }

    [Fact]
    public async Task WhenTheUserSettingsHoldNoMatchingDenyTheCardSaysNoneWasFoundAndNamesTheOtherPlaces()
    {
        await StartedAsync();

        await EmitInitAsync(Without("mcp__pilot__answer"), "connected");

        var card = ToolCards(openOnly: true).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("`mcp__pilot__answer`");
        card.Detail.ShouldContain("No deny rule naming it was found in your user settings file");
        card.Detail.ShouldContain("project's .claude/settings.json");
        card.Detail.ShouldContain("managed settings");
        card.Detail.ShouldContain("the installed pilot may not have it");
        card.Detail.ShouldNotContain("could not read");
        card.Detail.ShouldContain("remove the cause so the watchtower can press");
        card.Detail.ShouldContain("brings it back after a day");
    }

    [Fact]
    public async Task ASettingsFileThatCannotBeReadIsSaidSoAndNeverBlamedOnADeny()
    {
        File.WriteAllText(Path.Combine(_profile.Profile.Root, "settings.json"), "{ not json");
        await StartedAsync();

        await EmitInitAsync(Without("mcp__pilot__answer"), "connected");

        var card = ToolCards(openOnly: true).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("could not read your Claude Code settings file");
        card.Detail.ShouldNotContain("No deny rule naming it was found");
    }

    [Fact]
    public async Task AServerThatDidNotConnectHasItsOwnSummaryAndTheSummaryBlamesNoDeny()
    {
        await StartedAsync();

        await EmitInitAsync(null, "failed");

        var card = ToolCards(openOnly: true).ShouldHaveSingleItem();
        card.Title.ShouldContain("did not connect");
        var summary = CardSummaries.For(card.Kind, card.Subject, card.Title, card.Choices);
        summary.ShouldNotContain("remove that deny");
        summary.ShouldContain("MCP server did not connect");
    }

    [Fact]
    public async Task AnotherInitWithTheSameToolsMissingUpdatesTheCardInPlaceAndOneLaterWithAllOfThemClosesIt()
    {
        await StartedAsync();
        await EmitInitAsync(Without("mcp__pilot__answer", "mcp__pilot__flight_merge"), "connected");
        var first = ToolCards(openOnly: true).ShouldHaveSingleItem();

        // A restart of the stream lists them again: still one card, the same one.
        await EmitInitAsync(Without("mcp__pilot__answer", "mcp__pilot__flight_merge"), "connected");
        ToolCards().ShouldHaveSingleItem().Id.ShouldBe(first.Id);

        // One came back: the same card, now naming one.
        await EmitInitAsync(Without("mcp__pilot__answer"), "connected");
        var updated = ToolCards().ShouldHaveSingleItem();
        updated.Id.ShouldBe(first.Id);
        updated.State.ShouldBe(CardState.Open);
        updated.Detail.ShouldNotBeNull().ShouldNotContain("`mcp__pilot__flight_merge`");
        updated.Detail.ShouldContain("`mcp__pilot__answer`");

        // Every tool listed: it closes.
        await EmitInitAsync(Without(), "connected");
        ToolCards().ShouldHaveSingleItem().State.ShouldBe(CardState.Closed);
        ToolCards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailedPilotServerSaysItDidNotConnectInsteadOfNamingTools()
    {
        await StartedAsync();

        await EmitInitAsync(["Bash", "Read"], "failed");

        var card = ToolCards(openOnly: true).ShouldHaveSingleItem();
        card.Title.ShouldContain("did not connect");
        card.Detail.ShouldNotBeNull().ShouldContain("server did not connect");
        card.Detail.ShouldNotContain("deny rule");
    }

    [Fact]
    public async Task APendingServerOrAnInitWithNoToolsListedSaysNothing()
    {
        await StartedAsync();

        await EmitInitAsync(Without("mcp__pilot__answer"), "pending");
        ToolCards().ShouldBeEmpty();

        await EmitInitAsync(null, "connected");
        ToolCards().ShouldBeEmpty();

        await EmitInitAsync([], "connected");
        ToolCards().ShouldBeEmpty();

        await EmitInitAsync(Without("mcp__pilot__answer"), null);
        ToolCards().ShouldBeEmpty();
    }
}
