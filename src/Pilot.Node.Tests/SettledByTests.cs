using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #2220: a raise says with <c>--settled-by</c> what settles its card. The forms and refusals, a fact that holds already, the line the card ends
/// with, and the case of the issue end to end through the node: an investigator flags "issue #2215 needs a flight", makes the flight and ends.
/// A test node on an in-memory journal and git model, a manual clock: no real process.
/// </summary>
public sealed class SettledByTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 28, 4, 25, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Name = "de1-investigate-pil1";
    private const string Title = "Pilot issue #2215 needs a flight";
    private const string Fact = "flight:pilot#2215";

    private sealed record Rig(NodeHarness Node, SeededRepos Repos, Investigator Investigator, string RepoPath) : IAsyncDisposable
    {
        public NodeState State => Node.State;

        public async ValueTask DisposeAsync()
        {
            await Node.DisposeAsync();
            Repos.Dispose();
        }
    }

    private static async Task<Rig> StartAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2t", Guid.NewGuid().ToString("N")[..8]);
        var repos = new SeededRepos(folder);
        var time = new ManualTime(Start);
        var on = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
        var node = await NodeHarness.StartAsync(Ct, folder: folder, git: repos.Git, repoRoots: [folder], journal: new InMemoryJournal(), time: time, saved: on, machine: "DE1");
        node.State.CardRecords = new MemoryCardRecords();
        repos.Seed("pilot", "https://github.com/SharpAstro/pilot.git");
        var path = node.App.Services.GetRequiredService<RepoCatalog>().Repos().Where(r => r.Name == "pilot").ShouldHaveSingleItem().Path;
        var investigator = node.App.Services.GetRequiredService<Investigator>();
        investigator.Begin(InvestigationTrigger.Stale, "PIL1", "flight/PIL1", ["it sat"]).ShouldBe(InvestigationStart.Started);
        await investigator.SettledAsync();
        return new Rig(node, repos, investigator, path);
    }

    private static async Task<CommandResult> SendAsync(Rig rig, string settledBy, string verbBin = "for-you", string target = "flight/PIL1", string who = Name) =>
        (await rig.Node.Client.SendAsync(new CommandRequest { Verb = Verbs.Raise, Target = target, Args = [verbBin, Title, "refused twice"], Who = who, Agent = true, SettledBy = settledBy }, Ct))
            .Response.ShouldNotBeNull();

    private static FlightRow Flight(Rig rig, string code = "PIL2215") => new()
    {
        Code = code, Repo = "pilot", RepoPath = rig.RepoPath, Issue = 2215, Title = "Something", Branch = "flight/pil2215",
        Worktree = rig.RepoPath + "/.claude/worktrees/pil2215", Base = "origin/main", State = FlightState.Flying, CreatedAt = Start,
    };

    private static CardRow[] Flagged(Rig rig) => [.. rig.State.Cards().Where(c => c.Title == Title)];

    [Theory]
    [InlineData("flight:pilot#2215", CardFact.Flight)]
    [InlineData("flight:SharpAstro/pilot#2215", CardFact.Flight)]
    [InlineData("merged:SharpAstro/pilot#7", CardFact.Merged)]
    [InlineData("closed:pilot#7", CardFact.Closed)]
    [InlineData("landed:pil2215", CardFact.Landed)]
    public void TheFourFormsAreRead(string given, string kind)
    {
        var facts = new CardFacts(new NodeState(new InMemoryJournal(), new ManualTime(Start)), new FakeGitHub(),
            () => [new RepoInfo { Name = "pilot", Path = "C:/repos/pilot", GitHub = "SharpAstro/pilot" }]);

        var (fact, refusal) = facts.Parse(given);

        refusal.ShouldBeNull();
        fact.ShouldNotBeNull().Kind.ShouldBe(kind);
        if (kind == CardFact.Landed)
        {
            fact.Code.ShouldBe("PIL2215");
        }
        else
        {
            fact.Repo.ShouldBe("SharpAstro/pilot");
        }
    }

    [Theory]
    [InlineData("flight:pilot")]
    [InlineData("opened:pilot#1")]
    [InlineData("merged:pilot#1")]
    [InlineData("flight:nowhere#1")]
    [InlineData("flight:pilot#0")]
    [InlineData("landed:PIL")]
    public async Task AnotherFormOrAnUntrackedRepoIsRefusedWithTheForms(string given)
    {
        await using var rig = await StartAsync();

        var result = await SendAsync(rig, given);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain(CardFacts.Forms);
        Flagged(rig).ShouldBeEmpty();
    }

    [Fact]
    public async Task WordsForAnExistingCardTakeNoFact()
    {
        await using var rig = await StartAsync();
        var card = rig.State.RaiseCard(CardBin.ForYou, Watchtower.RaisedKind, "node", "a card");

        var result = await SendAsync(rig, Fact, target: Verbs.CardTarget(card.Id));

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain(CardFacts.Forms);
    }

    [Fact]
    public async Task AFactThatHoldsAlreadyRaisesNoCardAndSaysSo()
    {
        await using var rig = await StartAsync();
        rig.State.PutFlight(Flight(rig));

        var result = await SendAsync(rig, Fact, who: "an-assistant");

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldNotBeNull().ShouldContain("PIL2215 flies SharpAstro/pilot#2215");
        result.Made.ShouldBeNull();
        Flagged(rig).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("ring")]
    [InlineData("for-you")]
    public async Task TheCardEndsInTheLineSayingWhatClosesIt(string bin)
    {
        await using var rig = await StartAsync();

        (await SendAsync(rig, Fact, bin, who: "an-assistant")).Ok.ShouldBeTrue();

        var card = Flagged(rig).ShouldHaveSingleItem();
        card.SettledBy.ShouldNotBeNull().Number.ShouldBe(2215);
        card.Detail.ShouldNotBeNull().ShouldEndWith("Closes by itself once a flight flies SharpAstro/pilot#2215.");
    }

    [Theory]
    [InlineData("stayed", true)]
    [InlineData("moved", false)]
    [InlineData("folded", false)]
    public async Task OnlyAFlightThatLandedItselfSettlesALandedFact(string how, bool holds)
    {
        var state = new NodeState(new InMemoryJournal(), new ManualTime(Start));
        state.PutFlight(new FlightRow
        {
            Code = "PIL2215", Repo = "pilot", RepoPath = "C:/repos/pilot", Issue = 2215, Title = "Something", Branch = "flight/pil2215",
            Worktree = "C:/repos/pilot/plane", Base = "origin/main", State = FlightState.Landed, CreatedAt = Start,
            MovedTo = how == "moved" ? new FlightMovedTo { To = "DU1", At = Start } : null,
            FoldedInto = how == "folded" ? "PIL1" : null,
        });
        var facts = new CardFacts(state, new FakeGitHub(), () => []);

        var said = await facts.HoldsAsync(new CardFact { Kind = CardFact.Landed, Code = "PIL2215" }, Start, askOutside: false, Ct);

        (said is not null).ShouldBe(holds);
    }

    [Fact]
    public async Task AnAssistantsCardClosesWhenAnySenderMakesTheFlight()
    {
        await using var rig = await StartAsync();
        (await SendAsync(rig, Fact, who: "an-assistant")).Ok.ShouldBeTrue();
        var card = Flagged(rig).ShouldHaveSingleItem();

        rig.State.PutFlight(Flight(rig));
        await rig.Node.App.Services.GetRequiredService<CardSettler>().LookAsync(slow: false, Ct);

        rig.State.FindCard(card.Id).ShouldNotBeNull().State.ShouldBe(CardState.Closed);
    }

    [Fact]
    public async Task TheCaseOfTheIssueLeavesNoCardAndOneHandledLine()
    {
        await using var rig = await StartAsync();
        (await SendAsync(rig, Fact)).Ok.ShouldBeTrue();
        rig.State.PutFlight(Flight(rig));

        rig.Investigator.Outcome(Name, "flight/PIL1", Investigator.IssueOutcome, "filed #2218 and flight PIL2215 (job j962)").ShouldBeNull();

        rig.State.Cards(openOnly: true).ShouldNotContain(c => c.Title == Title);
        rig.State.Cards().Where(c => c.Kind is Investigator.HandledKind or StaleCards.HandledKind).ShouldHaveSingleItem().Kind.ShouldBe(Investigator.HandledKind);
    }

    [Fact]
    public async Task TheSameInvestigatorDyingAfterTheFlightLeavesNoCard()
    {
        await using var rig = await StartAsync();
        (await SendAsync(rig, Fact)).Ok.ShouldBeTrue();
        rig.State.PutFlight(Flight(rig));

        rig.Investigator.On = () => false;
        rig.Investigator.Look();
        await rig.Node.App.Services.GetRequiredService<CardSettler>().SettledAsync();

        rig.State.Cards(openOnly: true).ShouldNotContain(c => c.Title == Title);
        rig.State.Cards().Where(c => c.Kind == StaleCards.HandledKind).ShouldHaveSingleItem().Title.ShouldContain("PIL2215 flies");
    }

    [Fact]
    public async Task TheSameInvestigatorDyingWithoutAFlightLeavesTheCard()
    {
        await using var rig = await StartAsync();
        (await SendAsync(rig, Fact)).Ok.ShouldBeTrue();

        rig.Investigator.On = () => false;
        rig.Investigator.Look();
        await rig.Node.App.Services.GetRequiredService<CardSettler>().SettledAsync();

        var card = rig.State.Cards(openOnly: true).Where(c => c.Title == Title).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Held.ShouldBeNull();
    }
}
