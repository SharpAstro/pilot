using System.Text.Json;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>Forming and matching the watchtower's always-allow rules (PIL1857): no wider than the prompt, in memory and on a temp file.</summary>
public sealed class AllowRulesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset At = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pilot-allow-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            TestDirs.DeleteTree(_folder);
        }
    }

    private static PendingAsk Ask(string tool, string inputJson, string? prefix = null) =>
        new("a1", tool, JsonDocument.Parse(inputJson).RootElement.Clone(), null, At, null) { SuggestedPrefix = prefix };

    private static PendingAsk Bash(string command, string? prefix = null) => Ask("Bash", JsonSerializer.Serialize(new { command }), prefix);

    private static AllowRule Form(PendingAsk ask) => AllowRules.FormOf(ask, "r1", At, "person").ShouldNotBeNull();

    [Fact]
    public void ASuggestedPrefixIsTheRuleAndItMatchesThatCommandWithMoreWordsButNotAnotherCommand()
    {
        var rule = Form(Bash("git push origin main", "git push"));

        rule.Match.ShouldBe(AllowRule.Prefix);
        rule.Value.ShouldBe("git push");
        rule.Words.ShouldBe("run commands starting git push (Bash)");
        AllowRules.Matches(rule, Bash("git push")).ShouldBeTrue();
        AllowRules.Matches(rule, Bash("git push origin feature")).ShouldBeTrue();
        AllowRules.Matches(rule, Bash("git pushall")).ShouldBeFalse();
        AllowRules.Matches(rule, Bash("git status")).ShouldBeFalse();
        AllowRules.Matches(rule, Ask("PowerShell", """{"command":"git push origin main"}""")).ShouldBeFalse();
    }

    [Fact]
    public void WithNoSuggestionTheRuleIsTheCommandExactly()
    {
        var rule = Form(Bash("dotnet test -c Release"));

        rule.Match.ShouldBe(AllowRule.Exact);
        AllowRules.Matches(rule, Bash("dotnet test -c Release")).ShouldBeTrue();
        AllowRules.Matches(rule, Bash("dotnet test -c Debug")).ShouldBeFalse();
        AllowRules.Matches(rule, Bash("dotnet test -c Release extra")).ShouldBeFalse();
        // A command is never compared ignoring case.
        AllowRules.Matches(rule, Bash("DOTNET test -c Release")).ShouldBeFalse();
    }

    [Theory]
    [InlineData("git push; rm -rf /")]
    [InlineData("git push && rm x")]
    [InlineData("git push | tee out")]
    [InlineData("git push\nrm x")]
    [InlineData("git push `whoami`")]
    [InlineData("git push $(whoami)")]
    [InlineData("git push > out.txt")]
    public void ACompoundCommandIsNeverMatchedByAPrefixAndAsksAgain(string command)
    {
        var rule = Form(Bash("git push origin main", "git push"));

        AllowRules.IsCompound(command).ShouldBeTrue();
        AllowRules.Matches(rule, Bash(command)).ShouldBeFalse();
    }

    [Fact]
    public void ACompoundSuggestionIsNotKeptAsAPrefix()
    {
        var rule = Form(Bash("git push origin main", "git push; rm"));

        rule.Match.ShouldBe(AllowRule.Exact);
        rule.Value.ShouldBe("git push origin main");
    }

    [Fact]
    public void AWebFetchRuleIsTheHostWhateverThePath()
    {
        var rule = Form(Ask("WebFetch", """{"url":"https://Example.com/a/b?q=1"}"""));

        rule.Match.ShouldBe(AllowRule.Host);
        rule.Value.ShouldBe("example.com");
        AllowRules.Matches(rule, Ask("WebFetch", """{"url":"https://example.com/other"}""")).ShouldBeTrue();
        AllowRules.Matches(rule, Ask("WebFetch", """{"url":"https://evil.example.org/a"}""")).ShouldBeFalse();
    }

    [Fact]
    public void AFileRuleIsThePathExactlyAndOnWindowsIgnoresCase()
    {
        var rule = Form(Ask("Edit", """{"file_path":"C:/Repo/Notes.md"}"""));

        rule.Match.ShouldBe(AllowRule.Exact);
        AllowRules.Matches(rule, Ask("Edit", """{"file_path":"C:/Repo/Notes.md"}""")).ShouldBeTrue();
        AllowRules.Matches(rule, Ask("Edit", """{"file_path":"C:/Repo/Other.md"}""")).ShouldBeFalse();
        AllowRules.Matches(rule, Ask("Write", """{"file_path":"C:/Repo/Notes.md"}""")).ShouldBeFalse();
        AllowRules.Matches(rule, Ask("Edit", """{"file_path":"c:/repo/notes.md"}""")).ShouldBe(OperatingSystem.IsWindows());
    }

    [Fact]
    public void AToolThatNamesNothingIsKeptWholeAndAToolWithALineByThatLineExactly()
    {
        var whole = Form(Ask("ExitPlanMode", "{}"));
        whole.Match.ShouldBe(AllowRule.ToolWhole);
        AllowRules.Matches(whole, Ask("ExitPlanMode", "{}")).ShouldBeTrue();
        AllowRules.Matches(whole, Ask("Other", "{}")).ShouldBeFalse();

        var line = Form(Ask("WebSearch", """{"query":"pilot docs"}"""));
        line.Match.ShouldBe(AllowRule.Exact);
        AllowRules.Matches(line, Ask("WebSearch", """{"query":"pilot docs"}""")).ShouldBeTrue();
        AllowRules.Matches(line, Ask("WebSearch", """{"query":"something else"}""")).ShouldBeFalse();
    }

    [Fact]
    public void AQuestionAndAShellCallWithNoCommandKeepNoRule()
    {
        AllowRules.FormOf(Ask("AskUserQuestion", "{}"), "r", At, "person").ShouldBeNull();
        AllowRules.FormOf(Ask("Bash", "{}"), "r", At, "person").ShouldBeNull();
    }

    [Fact]
    public async Task ARuleIsWrittenToTheFileAndALaterRulesObjectReadsItBack()
    {
        var path = Path.Combine(_folder, "allowed.json");
        var rules = new AllowRules(path);
        rules.Rules.ShouldBeEmpty();

        (await rules.AddAsync(Form(Bash("git push origin main", "git push")), Ct)).ShouldBeNull();
        // The same rule again is not a second one.
        (await rules.AddAsync(Form(Bash("git push origin main", "git push")), Ct)).ShouldBeNull();
        rules.Rules.Count.ShouldBe(1);

        var again = new AllowRules(path);
        again.Problem.ShouldBeNull();
        again.Rules.Single().ShouldBe(rules.Rules.Single());
        again.Allows(Bash("git push origin x")).ShouldBeTrue();
        again.Allows(Bash("git push; ls")).ShouldBeFalse();
    }

    [Fact]
    public async Task AMissingFileIsNoRulesAndAnUnreadableOneAppliesNothingKeepsNothingAndIsLeftAsItIs()
    {
        new AllowRules(Path.Combine(_folder, "nothing.json")).Problem.ShouldBeNull();

        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "broken.json");
        await File.WriteAllTextAsync(path, "{ not json", Ct);
        var rules = new AllowRules(path);

        rules.Problem.ShouldNotBeNull();
        rules.Allows(Bash("git push")).ShouldBeFalse();
        (await rules.AddAsync(Form(Bash("git push")), Ct)).ShouldNotBeNull();
        (await File.ReadAllTextAsync(path, Ct)).ShouldBe("{ not json");
    }

    [Fact]
    public async Task AStoredRuleMissingMembersReadsWithDefaultsAndNoNulls()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "old.json");
        await File.WriteAllTextAsync(path, """{"rules":[{"tool":"Bash","match":"prefix","value":"git status"}]}""", Ct);

        var rule = new AllowRules(path).Rules.Single();
        rule.Id.ShouldBe("");
        rule.Words.ShouldBe("");
        rule.AddedAt.ShouldBeNull();
        rule.AddedBy.ShouldBe("");
    }

    [Fact]
    public async Task ARevokedRuleIsDroppedFromTheListAndTheFileAndAnUnknownIdNamesTheKeptOnes()
    {
        var path = Path.Combine(_folder, "allowed.json");
        var rules = new AllowRules(path);
        (await rules.AddAsync(Form(Bash("git push origin main", "git push")), Ct)).ShouldBeNull();

        var (unknown, error) = await rules.RemoveAsync("zzz", Ct);
        unknown.ShouldBeNull();
        error.ShouldNotBeNull().ShouldContain("the kept ones are r1 (run commands starting git push (Bash))");

        var (dropped, none) = await rules.RemoveAsync("r1", Ct);
        none.ShouldBeNull();
        dropped.ShouldNotBeNull().Id.ShouldBe("r1");
        rules.Rules.ShouldBeEmpty();
        new AllowRules(path).Rules.ShouldBeEmpty();
        JsonDocument.Parse(await File.ReadAllTextAsync(path, Ct)).RootElement.GetProperty("rules").GetArrayLength().ShouldBe(0);
        rules.Allows(Bash("git push origin main")).ShouldBeFalse();
    }
}
