using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Whatever pilot prints goes through one writer that leaves out what a terminal would act on: no command has to think of who wrote what is in its lines.</summary>
public sealed class PlainWriterTests
{
    private const string Escape = "\u001b";

    private const string Theirs = $"one{Escape}[2J two{Escape}]0;three\u0007\u202e";

    private const string Shown = "one two ]0;three  ";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryWayToWriteATextLeavesOutWhatATerminalWouldActOn()
    {
        var end = Environment.NewLine;
        (string What, Func<TextWriter, Task> Write, string Said)[] ways =
        [
            ("Write", w => { w.Write(Theirs); return Task.CompletedTask; }, Shown),
            ("Write a span", w => { w.Write(Theirs.AsSpan()); return Task.CompletedTask; }, Shown),
            ("Write an array", w => { w.Write(Theirs.ToCharArray()); return Task.CompletedTask; }, Shown),
            ("Write an object", w => { w.Write((object)Theirs); return Task.CompletedTask; }, Shown),
            ("Write in a format", w => { w.Write("{0}", Theirs); return Task.CompletedTask; }, Shown),
            ("WriteLine", w => { w.WriteLine(Theirs); return Task.CompletedTask; }, Shown + end),
            ("WriteLine a span", w => { w.WriteLine(Theirs.AsSpan()); return Task.CompletedTask; }, Shown + end),
            ("WriteLine a character", w => { w.WriteLine('\u001b'); return Task.CompletedTask; }, " " + end),
            ("WriteAsync", w => w.WriteAsync(Theirs), Shown),
            ("WriteAsync a memory", w => w.WriteAsync(Theirs.AsMemory(), Ct), Shown),
            ("WriteAsync an array", w => w.WriteAsync(Theirs.ToCharArray()), Shown),
            ("WriteAsync a character", w => w.WriteAsync('\u009b'), " "),
            ("WriteLineAsync", w => w.WriteLineAsync(Theirs), Shown + end),
            ("WriteLineAsync a memory", w => w.WriteLineAsync(Theirs.AsMemory(), Ct), Shown + end),
            ("WriteLineAsync a character", w => w.WriteLineAsync('\u202e'), " " + end),
            ("nothing", async w => { w.WriteLine(); await w.WriteLineAsync(); await w.WriteLineAsync((string?)null); w.Write((string?)null); }, end + end + end),
            ("all else as it is", w => w.WriteLineAsync("Grüße,\t日本 😀\r\nDE1"), "Grüße,\t日本 😀\r\nDE1" + end),
        ];
        foreach (var (what, write, said) in ways)
        {
            var to = new StringWriter();
            await using var plain = new PlainWriter(to);
            await write(plain);
            await plain.FlushAsync(Ct);
            to.ToString().ShouldBe(said, what);
        }
    }

    /// <summary>The links in a line are pilot's own, and are made of what is left of it. What a renderer draws goes to the terminal as it is, and what it is given to draw is plain.</summary>
    [Fact]
    public async Task ACommandsLinesArePlainAndItsLinksAndWhatItDrawsAreNot()
    {
        await using var node = await NodeHarness.StartAsync(Ct, machine: "DE1");
        var card = node.State.RaiseCard(CardBin.ForYou, "session-stuck", Verbs.NodeTarget, $"A title {Theirs}", Theirs, []);

        async Task<string> RunAsync(RichOutput? rich, params string[] args)
        {
            var (output, error) = (new StringWriter(), new StringWriter());
            (await PilotCommand.InvokeCoreAsync([.. args, "--node-socket", node.SocketPath], node.Options.DataFolder, output, error, "cli", bySession: true, console: false, Ct, agent: false, rich: rich, terminalLinks: true)).ShouldBe(0, error.ToString());
            return output.ToString();
        }

        (await RunAsync(null, "cards")).ShouldSatisfyAllConditions(s => s.ShouldContain($"A title {Shown.TrimEnd()}"), s => s.ShouldNotContain("\u001b"), s => s.ShouldNotContain("\u202e"));
        (await RunAsync(null, "dismiss", card.Id)).ShouldContain($"{Escape}]8;;{ToastLink.ForCard(card.Id, null)}\u0007{card.Id}{Escape}]8;;\u0007");

        var drawn = "";
        (await RunAsync(async (_, markdown, _, to, _) =>
        {
            drawn = await markdown();
            await to.WriteAsync("\u001b[1mdrawn\u001b[0m");
            return true;
        }, "cards", "--all")).ShouldBe("\u001b[1mdrawn\u001b[0m");
        drawn.ShouldSatisfyAllConditions(s => s.ShouldContain("A title one"), s => s.ShouldNotContain("\u001b"), s => s.ShouldNotContain("\u0007"), s => s.ShouldNotContain("\u202e"));
    }
}
