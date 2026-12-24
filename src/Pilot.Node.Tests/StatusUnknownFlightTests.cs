using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #2126: <c>pilot status &lt;code&gt;</c> of a code that is no flight says so and exits 1, in every output format; an archived flight,
/// a landed one and an archive that could not be read are said as what they are. Against an in-memory node.
/// </summary>
public sealed class StatusUnknownFlightTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node { get => _nodeOrNull ?? throw new InvalidOperationException("_node is not set: InitializeAsync has not run"); set => _nodeOrNull = value; }

    public async ValueTask InitializeAsync() => _node = await NodeHarness.StartOnModelAsync(Ct, machine: "DU1");

    public async ValueTask DisposeAsync() => await _node.DisposeAsync();

    private void Land(string code) => _node.State.PutFlight(new FlightRow
    {
        Code = code, Repo = "tianwen", RepoPath = "/r", Issue = 1, Title = $"Title of {code}", Branch = $"flight/{code.ToLowerInvariant()}",
        Worktree = $"/nowhere/{code}", Base = "main", State = FlightState.Landed, CreatedAt = Start, LandedAt = Start,
    });

    private async Task<(int Exit, string Output)> Pilot(params string[] args)
    {
        var output = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, .. args], _node.Folder, output, output, Ct);
        return (exit, output.ToString());
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("markdown")]
    [InlineData(null)]
    public async Task ACodeThatIsNoFlightIsRefusedByName(string? format)
    {
        var (exit, output) = await Pilot(["status", "ZZZ999", .. format is null ? Array.Empty<string>() : ["--output-format", format]]);

        exit.ShouldBe(1, output);
        output.Trim().ShouldBe("refused: status ZZZ999: there is no flight ZZZ999 on DU1");
    }

    [Fact]
    public async Task ALandedFlightAndAnArchivedOneReadAsThemselves()
    {
        Land("TIA1001");

        var (landed, shown) = await Pilot("status", "TIA1001", "--output-format", "plain");
        (await Pilot("flight", "archive", "TIA1001")).Exit.ShouldBe(0);
        var (archived, kept) = await Pilot("status", "tia1001", "--output-format", "plain");

        landed.ShouldBe(0, shown);
        shown.ShouldContain("Title of TIA1001");
        archived.ShouldBe(0, kept);
        kept.ShouldContain("archived  archived ");
        kept.ShouldNotContain("there is no flight");
    }

    [Fact]
    public async Task AnArchiveThatCannotBeReadIsNotSaidToBeNoFlight()
    {
        Land("TIA1001");
        (await Pilot("flight", "archive", "TIA1001")).Exit.ShouldBe(0);
        var file = Directory.EnumerateFiles(_node.Options.DataFolder, "TIA1001.json", SearchOption.AllDirectories).ShouldHaveSingleItem();
        File.Delete(file);

        var (exit, output) = await Pilot("status", "TIA1001", "--output-format", "plain");

        exit.ShouldBe(1, output);
        output.ShouldContain("its archive could not be read");
        output.ShouldContain("TIA1001 is archived, but its archive file could not be read");
        output.ShouldNotContain("there is no flight TIA1001 on");
    }
}
