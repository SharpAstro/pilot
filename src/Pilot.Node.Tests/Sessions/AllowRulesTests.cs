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

    private static PendingAsk Bash(string command, string? prefix = null) => Shell("Bash", command, prefix);

    private static PendingAsk Shell(string tool, string command, string? prefix = null) => Ask(tool, JsonSerializer.Serialize(new { command }), prefix);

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
    [InlineData("Bash", "git push", "git push; rm -rf /")]
    [InlineData("Bash", "git push", "git push && rm x")]
    [InlineData("Bash", "git push", "git push | tee out")]
    [InlineData("Bash", "git push", "git push\nrm x")]
    [InlineData("Bash", "git push", "git push `whoami`")]
    [InlineData("Bash", "git push", "git push $(whoami)")]
    [InlineData("Bash", "git push", "git push > out.txt")]
    [InlineData("Bash", "git push", "git push <(rm x)")]
    [InlineData("PowerShell", "Write-Output", "Write-Output (Remove-Item -Recurse C:\\x)")]
    [InlineData("PowerShell", "Write-Output", "Write-Output @(Remove-Item x)")]
    [InlineData("PowerShell", "Write-Output", "Write-Output \"$(Remove-Item x)\"")]
    [InlineData("PowerShell", "ForEach-Object", "ForEach-Object { Remove-Item x }")]
    [InlineData("PowerShell", "Write-Output", "Write-Output a; Remove-Item x")]
    public void ACompoundCommandIsNeverMatchedByAPrefixAndAsksAgain(string tool, string prefix, string command)
    {
        var rule = Form(Shell(tool, prefix + " a", prefix));

        rule.Match.ShouldBe(AllowRule.Prefix);
        AllowRules.IsCompound(command).ShouldBeTrue();
        AllowRules.Matches(rule, Shell(tool, command)).ShouldBeFalse();
    }

    /// <summary>The suggestion on a compound line is for a part of it: the prefix would never cover the line it came with, and would allow another one.</summary>
    [Theory]
    [InlineData("cd /c/x && git push origin main", "git push")]
    [InlineData("git push origin main && rm x", "git push")]
    [InlineData("npm test", "git push")]
    public void APrefixThatDoesNotCoverTheAskItCameWithIsNotKeptTheWholeLineIs(string command, string prefix)
    {
        var rule = Form(Bash(command, prefix));

        (rule.Match, rule.Value).ShouldBe((AllowRule.Exact, command));
        AllowRules.Matches(rule, Bash(command)).ShouldBeTrue();
        AllowRules.Matches(rule, Bash("git push origin other")).ShouldBeFalse();
    }

    public static TheoryData<string, string, string?> EveryKindOfAsk() => new()
    {
        { "Bash", """{"command":"git push origin main"}""", "git push" },
        { "Bash", """{"command":" git push origin main "}""", " git push " },
        { "Bash", """{"command":"cd x && git push"}""", "git push" },
        { "Bash", """{"command":"git push","dangerouslyDisableSandbox":true}""", "git push" },
        { "PowerShell", """{"command":"ForEach-Object { Remove-Item x }"}""", "ForEach-Object" },
        { "WebFetch", """{"url":"https://Example.com/a","prompt":"p"}""", null },
        { "WebFetch", """{"url":"not a url","prompt":"p"}""", null },
        { "WebFetch", "{}", null },
        { "WebSearch", """{"query":"pilot docs"}""", null },
        { "Read", """{"file_path":"C:/Repo/Notes.md"}""", null },
        { "NotebookEdit", """{"notebook_path":"C:/Repo/a.ipynb","new_source":"x"}""", null },
        { "Grep", """{"pattern":"x","path":"C:/Repo"}""", null },
        { "ExitPlanMode", "{}", null },
        { "mcp__x", """{"path":"a","action":"read","deep":{"b":[1,null,"é"],"a":true}}""", null },
        { "mcp__pilot__run", """{"command":["dotnet","--info"]}""", null },
    };

    [Theory]
    [MemberData(nameof(EveryKindOfAsk))]
    public void EveryRuleMatchesTheAskItWasKeptFrom(string tool, string input, string? prefix)
    {
        var ask = Ask(tool, input, prefix);

        AllowRules.Matches(Form(ask), ask).ShouldBeTrue();
    }

    /// <summary>The one line the prompt shows of a tool this code does not know is a part of what the call does, so the rule is the whole input.</summary>
    [Fact]
    public void ARuleForAnyOtherToolIsItsWholeInputWhateverTheOrderAndSpacingAndSaysSo()
    {
        var rule = Form(Ask("mcp__x", """{"path":"a","action":"read"}"""));

        rule.Match.ShouldBe(AllowRule.Input);
        rule.Words.ShouldBe("""use mcp__x, given exactly {"action":"read","path":"a"}""");
        AllowRules.Matches(rule, Ask("mcp__x", """{ "action": "read", "path": "a" }""")).ShouldBeTrue();
        AllowRules.Matches(rule, Ask("mcp__x", """{"path":"a","action":"delete"}""")).ShouldBeFalse();
        AllowRules.Matches(rule, Ask("mcp__x", """{"path":"a"}""")).ShouldBeFalse();
        AllowRules.Matches(rule, Ask("mcp__x", """{"path":"a","action":"read","force":true}""")).ShouldBeFalse();

        var run = Form(Ask("mcp__pilot__run", """{"command":["dotnet","--info"]}"""));
        AllowRules.Matches(run, Ask("mcp__pilot__run", """{"command":["dotnet","--info"]}""")).ShouldBeTrue();
        AllowRules.Matches(run, Ask("mcp__pilot__run", """{"command":["rm","-rf","x"]}""")).ShouldBeFalse();
    }

    [Fact]
    public void ACallOutsideTheSandboxIsNotCoveredByARuleKeptInsideItNorTheOtherWayRound()
    {
        static PendingAsk Outside(string command, string value = "true") => Ask("Bash", $$"""{"command":"{{command}}","dangerouslyDisableSandbox":{{value}}}""", "git push");
        var inside = Form(Bash("git push origin main", "git push"));
        var outside = Form(Outside("git push origin main"));

        AllowRules.Matches(inside, Outside("git push origin main")).ShouldBeFalse();
        AllowRules.Matches(inside, Outside("git push origin main", "\"yes\"")).ShouldBeFalse();
        AllowRules.Matches(inside, Outside("git push origin main", "false")).ShouldBeTrue();
        outside.Words.ShouldBe("run commands starting git push (Bash), outside the sandbox");
        AllowRules.Matches(outside, Outside("git push origin other")).ShouldBeTrue();
        AllowRules.Matches(outside, Bash("git push origin main")).ShouldBeFalse();
    }

    /// <summary>Two long commands that differ only in their tail are two rules the person must be able to tell apart.</summary>
    [Fact]
    public void ALongRuleIsSaidWhole()
    {
        var plane = "C:/Users/SebastianGodelet/source/repos/sharpastro/pilot/.claude/worktrees/pil1857/with/a/longer/path/still";
        var (one, other) = (Form(Bash($"git -C {plane} push origin flight/a")), Form(Bash($"git -C {plane} push origin --force main")));

        one.Words.ShouldBe($"run: git -C {plane} push origin flight/a (Bash)");
        other.Words.ShouldBe($"run: git -C {plane} push origin --force main (Bash)");
    }

    /// <summary>The asks and rules the GUI's captures and wrap tests show are worded as the node words them: <c>Pilot.Gui.Tests/Fixtures/allow-rule-words.json</c>.</summary>
    [Fact]
    public void TheGuiTestsFixtureHoldsTheNodesOwnWords()
    {
        var path = Path.Combine(CardKindTests.Src.Value, "Pilot.Gui.Tests", "Fixtures", "allow-rule-words.json");
        foreach (var item in JsonDocument.Parse(File.ReadAllText(path)).RootElement.EnumerateArray())
        {
            var ask = Ask(item.GetProperty("tool").GetString() ?? "", item.GetProperty("input").GetRawText(), item.GetProperty("prefix").GetString());
            PermissionAsks.Describe(ask.Tool, ask.Summary).ShouldBe(item.GetProperty("summary").GetString(), path);
            Form(ask).Words.ShouldBe(item.GetProperty("says").GetString(), path);
        }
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
        // Its words come from what it matches, and it has an id, the same one on every load, so it can be revoked.
        rule.Words.ShouldBe("run commands starting git status (Bash)");
        rule.Id.Length.ShouldBe(8);
        new AllowRules(path).Rules.Single().Id.ShouldBe(rule.Id);
        rule.AddedAt.ShouldBeNull();
        rule.AddedBy.ShouldBe("");

        var rules = new AllowRules(path);
        (await rules.RemoveAsync(rule.Id, Ct)).Error.ShouldBeNull();
        rules.Rules.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"rules":{"r1":{"tool":"Bash"}}}""")]
    [InlineData("""{"Rules":[]}""")]
    [InlineData("[]")]
    public async Task AFileWhoseRulesAreNotAListIsUnreadableNotEmptyAndIsNeverWrittenOver(string json)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "other.json");
        await File.WriteAllTextAsync(path, json, Ct);

        var rules = new AllowRules(path);
        rules.Problem.ShouldNotBeNull();
        (await rules.AddAsync(Form(Bash("git push")), Ct)).ShouldNotBeNull();
        (await File.ReadAllTextAsync(path, Ct)).ShouldBe(json);
    }

    [Fact]
    public async Task ARuleThatCannotBeWrittenIsNotKeptAndLeavesNothingBehind()
    {
        // A folder where the copy beside the file would be written: that write fails at once, on any OS.
        var path = Path.Combine(_folder, "allowed.json");
        Directory.CreateDirectory(path + ".new");
        var rules = new AllowRules(path);

        (await rules.AddAsync(Form(Bash("git push")), Ct)).ShouldNotBeNull().ShouldContain(path);

        rules.Rules.ShouldBeEmpty();
        Directory.GetFiles(_folder).ShouldBeEmpty();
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
