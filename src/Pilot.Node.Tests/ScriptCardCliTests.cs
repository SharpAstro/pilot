using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A script card in <c>pilot cards</c> and <c>pilot card show</c> (#2127): the list collapses the script and says what it left out; show prints it whole.</summary>
public sealed class ScriptCardCliTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node { get => _nodeOrNull ?? throw new InvalidOperationException("_node is not set: InitializeAsync has not run"); set => _nodeOrNull = value; }

    public async ValueTask InitializeAsync()
    {
        _node = await NodeHarness.StartAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _node.DisposeAsync();
    }

    private async Task<(int Exit, string Said)> Pilot(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, .. args], _node.Folder, output, error, Ct);
        return (exit, output.ToString() + error);
    }

    private static string Blob()
    {
        var bytes = new byte[19_488];
        new Random(2127).NextBytes(bytes);
        return Convert.ToBase64String(bytes);
    }

    private static string OneLineScript() => $"echo {Blob()} > job.b64; git branch -D old-branch";

    private static string Reviewed(string script, int line)
    {
        var request = new ScriptReviewRequest(script, "bash", "/r/orbit", "xy1-orb204-parser");
        return ScriptGate.DetailOf(request, FakeScriptReviewer.Refuse(request, line, "git branch -D has no '# evidence:' and no guard before it"));
    }

    private CardRow Raise(string detail) => _node.State.RaiseCard(CardBin.ForYou, "test", "node", "A script was refused", detail, []);

    [Theory]
    [InlineData("plain")]
    [InlineData("markdown")]
    public async Task TheListShowsAScriptCardCollapsedAndSaysWhatItLeftOut(string format)
    {
        var card = Raise(Reviewed(OneLineScript(), 1));

        var (exit, said) = await Pilot("cards", "--output-format", format);

        exit.ShouldBe(0, said);
        said.ShouldContain("base64, 25,984 characters");
        said.ShouldContain("left out");
        said.ShouldContain($"card show {card.Id}");
        said.ShouldNotContain(Blob()[..60]);
        said.Length.ShouldBeLessThan(1500);
    }

    [Fact]
    public async Task ACardStoredWithTheWholeRefusedLineIsCutByTheListToo()
    {
        var script = OneLineScript();
        var card = Raise($"Refused line 1: {script}\nReason: {Blob()}\nShell: bash\nFolder: /r/orbit\nHanded over by: xy1\n\nScript:\n{script}");

        var (exit, said) = await Pilot("cards");

        exit.ShouldBe(0, said);
        said.ShouldContain("‹base64, 25,984 characters›");
        said.ShouldNotContain(Blob()[..60]);
        said.ShouldContain($"'pilot card show {card.Id}' prints the whole.");
        said.Length.ShouldBeLessThan(1500);
    }

    [Fact]
    public async Task ALongScriptShowsTheWindowRoundTheRefusedLineAndCountsTheLinesLeftOut()
    {
        var script = string.Join('\n', Enumerable.Range(1, 500).Select(n => n == 300 ? "rm -rf $HOME/*" : $"echo step {n}"));
        var card = Raise(Reviewed(script, 300));

        var (exit, said) = await Pilot("cards");

        exit.ShouldBe(0, said);
        said.ShouldContain("▶ 300  rm -rf $HOME/*");
        said.ShouldContain("460 lines and ");
        said.ShouldContain($"card show {card.Id}");
        said.ShouldNotContain("echo step 1\n");
        said.Length.ShouldBeLessThan(2000);
    }

    [Fact]
    public async Task AShortScriptPrintsAsItDidBefore()
    {
        var detail = Reviewed("git branch -D old-branch", 1);
        Raise(detail);

        var (exit, said) = await Pilot("cards");

        exit.ShouldBe(0, said);
        said.ShouldContain("      git branch -D old-branch");
        said.ShouldNotContain("left out");
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("markdown")]
    public async Task ShowPrintsTheWholeScript(string format)
    {
        var script = OneLineScript();
        var card = Raise(Reviewed(script, 1));

        var (exit, said) = await Pilot("card", "show", card.Id, "--output-format", format);

        exit.ShouldBe(0, said);
        said.ShouldNotContain("left out");
        if (format == "plain")
        {
            said.ShouldContain($"      {script}");
        }
        else
        {
            said.Length.ShouldBeGreaterThan(script.Length);
        }
    }

    [Fact]
    public async Task ShowSaysSoForACardThatIsNotThere()
    {
        var (exit, said) = await Pilot("card", "show", "c999");

        exit.ShouldBe(1);
        said.ShouldStartWith("pilot: ");
        said.ShouldContain("c999");
    }
}
