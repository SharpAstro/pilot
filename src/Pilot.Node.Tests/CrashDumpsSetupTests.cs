using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The Crash dumps setup row (#1895): a plain line, Install and Remove through one administrator prompt each, the answer read from the
/// registry afterwards, a refusal told apart from a script that failed, and nobody but the person pressing it. The elevation and the registry are
/// fakes: no prompt appears and no registry is touched.
/// </summary>
public sealed class CrashDumpsSetupTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _data = Path.Combine(Path.GetTempPath(), $"pilot-crash-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    /// <summary>A fake registry and a fake prompt; <paramref name="onRun"/> gets the script's text and says whether the prompt was answered.</summary>
    private sealed class Fake
    {
        public (int? Type, string? Folder) Registry = (null, null);
        public List<string> Scripts { get; } = [];
        public Func<string, bool> OnRun = _ => true;
    }

    private NodeSetup Setup(Fake fake, bool canPrompt = true) =>
        new(new NodeOptions("sock", _data), @"C:\bin\pilot-node.exe", @"C:\claude")
        {
            CrashDumpsApply = true,
            CanPrompt = () => canPrompt,
            CrashDumpSetting = () => fake.Registry,
            RunElevated = (_, arguments) =>
            {
                var file = arguments[(arguments.IndexOf("-File \"", StringComparison.Ordinal) + 7)..].TrimEnd('"');
                var text = File.ReadAllText(file);
                fake.Scripts.Add(text);
                return fake.OnRun(text);
            },
        };

    [Fact]
    public void MissingTheRowSaysInWordsWhatInstallDoesAndKeepsTheCommandsBehindShowTheCommands()
    {
        var check = Setup(new Fake()).CrashDumpsCheck();

        check.Ok.ShouldBeFalse();
        check.Line.ShouldStartWith("Keep a crash dump when pilot-node crashes");
        check.Line.ShouldNotContain("reg add");
        check.Fix.ShouldBe("Install (asks for elevation)");
        check.Prompts.ShouldBe(true);
        check.ByHand.ShouldNotBeNull().Length.ShouldBe(2);
        check.ByHand.ShouldAllBe(c => c.StartsWith("reg add ", StringComparison.Ordinal));
        check.Also.ShouldBeNull();
    }

    [Fact]
    public async Task InstallAsksWindowsOnceForBothValuesAndIsDoneWhenTheRegistryReadsSo()
    {
        var fake = new Fake();
        fake.OnRun = _ => { fake.Registry = (1, Path.Combine(_data, "crash-dumps")); return true; };
        var setup = Setup(fake);

        (await setup.FixAsync(NodeSetup.CrashDumpsKey, Ct)).ShouldBeNull();

        fake.Scripts.Count.ShouldBe(1);
        fake.Scripts[0].ShouldContain("DumpFolder");
        fake.Scripts[0].ShouldContain("DumpType");
        var check = setup.CrashDumpsCheck();
        check.Ok.ShouldBeTrue();
        check.Line.ShouldContain(Path.Combine(_data, "crash-dumps"));
        check.Also.ShouldNotBeNull().Key.ShouldBe(NodeSetup.NoCrashDumpsKey);
    }

    [Fact]
    public async Task AScriptThatRanButLeftNoSettingIsNotDoneWhateverThePressSaid()
    {
        var fake = new Fake();

        var error = await Setup(fake).FixAsync(NodeSetup.CrashDumpsKey, Ct);

        error.ShouldNotBeNull().ShouldContain("registry still shows no crash-dump setting");
    }

    [Fact]
    public async Task ARefusedPromptLeavesTheRowAsItWasAndSaysNothingWasChanged()
    {
        var fake = new Fake { OnRun = _ => false };
        var setup = Setup(fake);

        var error = await setup.FixAsync(NodeSetup.CrashDumpsKey, Ct);

        error.ShouldBe("Windows was not given permission; nothing was changed");
        var check = setup.CrashDumpsCheck();
        check.Ok.ShouldBeFalse();
        check.Said.ShouldBe(error);
        check.Fix.ShouldNotBeNull();
    }

    [Fact]
    public async Task AScriptThatRanAndFailedSaysWhatFailedAndIsNotTakenForARefusal()
    {
        var fake = new Fake();
        fake.OnRun = _ => { File.WriteAllText(Path.Combine(_data, NodeSetup.CrashDumpErrorFile), "Requested registry access is not allowed."); return true; };
        var setup = Setup(fake);

        var error = await setup.FixAsync(NodeSetup.CrashDumpsKey, Ct);

        error.ShouldNotBeNull().ShouldContain("Requested registry access is not allowed.");
        error.ShouldNotContain("not given permission");
        setup.CrashDumpsCheck().Said.ShouldBe(error);
    }

    [Fact]
    public async Task WhileTheFixWaitsForWindowsTheCheckSaysSoItselfAndThenItIsMeasuredAgain()
    {
        var fake = new Fake();
        (bool? Waiting, string? Fix, int Generation) during = default;
        NodeSetup? setup = null;
        fake.OnRun = _ =>
        {
            var check = setup.ShouldNotBeNull().CrashDumpsCheck();
            during = (check.Waiting, check.Fix, setup.FixGeneration);
            return false;
        };
        setup = Setup(fake);
        var before = setup.FixGeneration;

        await setup.FixAsync(NodeSetup.CrashDumpsKey, Ct);

        during.Waiting.ShouldBe(true);
        during.Fix.ShouldBeNull();
        during.Generation.ShouldNotBe(before);
        setup.FixGeneration.ShouldNotBe(during.Generation, "it moves again at the end, so the cached checks are measured again");
        setup.CrashDumpsCheck().Waiting.ShouldBeNull();
    }

    [Fact]
    public async Task RemoveThroughTheSamePromptDeletesOnlyTheKeyInstallWrote()
    {
        var fake = new Fake { Registry = (1, @"C:\data\crash-dumps") };
        fake.OnRun = _ => { fake.Registry = (null, null); return true; };
        var setup = Setup(fake);

        (await setup.FixAsync(NodeSetup.NoCrashDumpsKey, Ct)).ShouldBeNull();

        fake.Scripts.Count.ShouldBe(1);
        fake.Scripts[0].ShouldContain("Remove-Item");
        fake.Scripts[0].ShouldContain("LocalDumps\\pilot-node.exe'");
        fake.Scripts[0].ShouldNotContain("DumpFolder");
        setup.CrashDumpsCheck().Ok.ShouldBeFalse();
    }

    [Fact]
    public async Task WhereNobodyCanAnswerAPromptThereIsNoButtonAndNoPromptAndTheRowSaysWhy()
    {
        var fake = new Fake();
        var setup = Setup(fake, canPrompt: false);

        var check = setup.CrashDumpsCheck();
        check.Fix.ShouldBeNull();
        check.Prompts.ShouldBeNull();
        check.Line.ShouldContain("nobody can answer");
        check.ByHand.ShouldNotBeNull();

        (await setup.FixAsync(NodeSetup.CrashDumpsKey, Ct)).ShouldNotBeNull().ShouldContain("nobody can answer");
        fake.Scripts.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnlyThePersonMayPressItNotTheWatchtowerAnInvestigatorAFlightSessionAnAssistantOrAGrant()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        foreach (var key in new[] { NodeSetup.CrashDumpsKey, NodeSetup.NoCrashDumpsKey })
        {
            var command = new CommandRequest { Verb = Verbs.Setup, Target = Verbs.NodeTarget, Args = [key], Who = "x" };
            foreach (var kind in new[] { StandingKind.Lookout, StandingKind.Investigator, StandingKind.FlightSession, StandingKind.Assistant, StandingKind.Grant })
            {
                new Standing(kind).Refusal(command, node.State).ShouldNotBeNull($"{kind} pressing {key}").ShouldContain("administrator");
            }
            new Standing(StandingKind.Person).Refusal(command, node.State).ShouldBeNull();
        }
    }

    [Fact]
    public async Task TheFirewallAndDefenderKeysAreNotMadeThePersonsAloneByThis()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var command = new CommandRequest { Verb = Verbs.Setup, Target = Verbs.NodeTarget, Args = ["defender"], Who = "x" };

        new Standing(StandingKind.Assistant).Refusal(command, node.State).ShouldBeNull();
    }
}
