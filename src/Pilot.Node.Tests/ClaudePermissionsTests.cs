using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>pilot's allow rules in Claude Code's <c>permissions.allow</c>: the missing-rule diff on fixture settings texts,
/// the install that appends only those, and the setup check and fix (with its backup) around them.</summary>
public sealed class ClaudePermissionsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2cp-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            TestDirs.DeleteTree(_root);
        }
    }

    private const string NodePath = "/opt/pilot2/bin/pilot-node";

    private static readonly IReadOnlyList<string> Rules = ClaudePermissions.Rules(NodePath);

    private const string Other = """
        {
          "model": "opus",
          "permissions": { "allow": [ "Bash(git status:*)", "Read" ], "deny": [ "Bash(rm -rf:*)" ] },
          "hooks": {
            "Stop": [ { "hooks": [ { "type": "command", "command": "/x/stop.sh" } ] } ]
          }
        }
        """;

    private static IEnumerable<string> Allow(string settings) =>
        JsonNode.Parse(settings).ShouldNotBeNull()["permissions"].ShouldNotBeNull()["allow"].ShouldNotBeNull().AsArray().Select(e => e.ShouldNotBeNull().GetValue<string>());

    [Fact]
    public void TheRulesAreEachVerbForBothShellsThenTheNodesBinariesByPath()
    {
        Rules.ShouldContain("Bash(pilot update:*)");
        Rules.ShouldContain("PowerShell(pilot update:*)");
        foreach (var verb in new[] { "update", "node", "answer", "dismiss", "settings", "job", "jobs", "cancel", "leg", "flight", "review", "tell", "say", "cards", "status", "sessions" })
        {
            Rules.ShouldContain($"Bash(pilot {verb}:*)");
            Rules.ShouldContain($"PowerShell(pilot {verb}:*)");
        }
        Rules.ShouldContain($"Bash({NodePath}:*)");
        Rules.ShouldContain($"PowerShell({NodePath}:*)");
        var cli = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(NodePath)).ShouldNotBeNull(), "pilot");
        Rules.ShouldContain($"Bash({cli}:*)");
        Rules.ShouldContain($"PowerShell({cli}:*)");
        Rules.ShouldContain($"Bash(\"{cli}\":*)");
        Rules.ShouldContain($"PowerShell(\"{NodePath}\":*)");
        Rules.Count.ShouldBe((16 + 2 + 2) * 2);
        Rules.Distinct().Count().ShouldBe(Rules.Count);
    }

    [Fact]
    public void TheSettingsRulesGainNoBareExeFormSoAnUpdateReadsNoneNewlyMissing()
    {
        // #1269 R1.8: the bare 'pilot.exe <verb>' form rides on the watchtower's own start (SessionRules), not in the settings check.
        Rules.ShouldNotContain(r => r.StartsWith("Bash(pilot.exe ", StringComparison.Ordinal) || r.StartsWith("PowerShell(pilot.exe ", StringComparison.Ordinal));
        Rules.ShouldNotContain("Bash(pilot:*)");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/run/pilot.sock")]
    public void TheWatchtowersOwnCommandFormsAreRuledOneVerbWide(string? socket)
    {
        const string cli = @"C:\Users\x\AppData\Local\Programs\pilot2\pilot.exe";
        var rules = ClaudePermissions.SessionRules(cli, socket);
        var suffixes = socket is null ? new[] { "" } : ["", $" --node-socket \"{socket}\""];
        // Every verb and sub-verb a press takes, in every form a session writes: bare pilot and pilot.exe (SE1's
        // 'pilot.exe answer c12854 1 --why ...'), the full path bare and quoted, PowerShell's call operator, each with and without the socket.
        string[] verbs = ["answer", "dismiss", "cards", "status", "tell", "say", "sessions", "review", "flight merge", "flight clear", "flight fold", "flight connect", "flight allow-round", "flight note-end", "leg plan", "leg start"];
        foreach (var verb in verbs)
        {
            foreach (var suffix in suffixes)
            {
                foreach (var name in new[] { "pilot", "pilot.exe", cli, $"\"{cli}\"" })
                {
                    rules.ShouldContain($"Bash({name}{suffix} {verb}:*)");
                    rules.ShouldContain($"PowerShell({name}{suffix} {verb}:*)");
                    rules.ShouldContain($"PowerShell(& {name}{suffix} {verb}:*)");
                }
            }
        }
        rules.ShouldContain($"Bash({Pilot.Node.Flights.Briefs.Run(cli, socket)} answer:*)");
        rules.ShouldContain("mcp__pilot");
        // Never a rule without its verb, so update, node restart and flight withdraw stay with the classifier.
        rules.Where(r => r != "mcp__pilot").ShouldAllBe(r => verbs.Any(v => r.EndsWith($" {v}:*)", StringComparison.Ordinal)));
        foreach (var uncovered in new[] { "update", "node", "node restart", "flight withdraw", "flight", "leg" })
        {
            rules.ShouldNotContain(r => r.EndsWith($" {uncovered}:*)", StringComparison.Ordinal));
        }
        rules.ShouldNotContain($"Bash({cli}:*)");
        rules.ShouldNotContain($"Bash(\"{cli}\":*)");
        rules.ShouldNotContain("Bash(pilot:*)");
        rules.ShouldNotContain("Bash(pilot.exe:*)");
    }

    /// <summary>
    /// Every spelling a shell can give the CLI's path, as (shell tool, command head); the next spelling a press shows up in is one line
    /// here, and fails <see cref="EverySpellingOfTheCliPathMatchesASessionRule"/> until SessionRules covers it (#1691: a press written
    /// with the path in single quotes matched nothing).
    /// </summary>
    private static IEnumerable<(string Tool, string Head)> Spellings(string cli, string bash)
    {
        foreach (var name in new[] { "pilot", "pilot.exe", cli, $"\"{cli}\"", $"'{cli}'" })
        {
            yield return ("Bash", name);
            yield return ("PowerShell", name);
            yield return ("PowerShell", $"& {name}");
        }
        yield return ("Bash", bash);
        yield return ("Bash", $"\"{bash}\"");
        yield return ("Bash", $"'{bash}'");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/run/pilot.sock")]
    public void EverySpellingOfTheCliPathMatchesASessionRule(string? socket)
    {
        const string cli = @"C:\Users\x\AppData\Local\Programs\pilot2\pilot.exe";
        const string bash = "/c/Users/x/AppData/Local/Programs/pilot2/pilot.exe";
        var rules = ClaudePermissions.SessionRules(cli, socket);
        var suffixes = socket is null ? new[] { "" } : ["", $" --node-socket \"{socket}\""];
        var missed = new List<string>();
        foreach (var verb in ClaudePermissions.SessionVerbs)
        {
            foreach (var suffix in suffixes)
            {
                foreach (var (tool, head) in Spellings(cli, bash))
                {
                    var command = $"{head}{suffix} {verb} c123 1 --why x";
                    // Claude Code's prefix rule: Tool(prefix:*) matches a command that starts with prefix.
                    if (!rules.Any(r => r.StartsWith(tool + "(", StringComparison.Ordinal) && r.EndsWith(":*)", StringComparison.Ordinal)
                        && command.StartsWith(r[(tool.Length + 1)..^3], StringComparison.Ordinal)))
                    {
                        missed.Add($"{tool}: {command}");
                    }
                }
            }
        }
        missed.ShouldBeEmpty();
    }

    [Fact]
    public void TheWatchtowersCliPathAsGitBashWritesItIsRuledToo()
    {
        // pilot #1434: the watchtower wrote "/c/Users/.../pilot2/pilot.exe" flight allow-round LAL12 ..., matched no rule, and auto mode refused it.
        const string cli = @"C:\Users\x\AppData\Local\pilot2\pilot.exe";
        const string bash = "/c/Users/x/AppData/Local/pilot2/pilot.exe";
        ClaudePermissions.GitBashPath(cli).ShouldBe(bash);
        ClaudePermissions.GitBashPath("/bin/pilot.exe").ShouldBeNull();

        var rules = ClaudePermissions.SessionRules(cli);

        rules.ShouldContain($"Bash({bash} flight allow-round:*)");
        rules.ShouldContain($"Bash(\"{bash}\" flight allow-round:*)");
        rules.ShouldNotContain($"Bash({bash}:*)");
        rules.ShouldNotContain(r => r.StartsWith($"PowerShell({bash}", StringComparison.Ordinal));
    }

    [Fact]
    public void ABinaryNamedPilotIsNotRuledTwice() =>
        ClaudePermissions.Rules("/bin/pilot").Count.ShouldBe((16 + 1 + 1) * 2);

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{ "permissions": {} }""")]
    [InlineData("""{ "permissions": { "allow": [] } }""")]
    public void NoFileOrNoPermissionsMissesEveryRule(string settings) =>
        ClaudePermissions.Missing(settings, Rules).ShouldBe(Rules);

    [Fact]
    public void SomeRulesPresentLeavesTheOthersMissingInOrder()
    {
        var settings = $$"""{ "permissions": { "allow": [ "Bash(pilot update:*)", "PowerShell(pilot answer:*)", "Bash({{NodePath}}:*)" ] } }""";

        var missing = ClaudePermissions.Missing(settings, Rules);

        missing.ShouldBe(Rules.Except(["Bash(pilot update:*)", "PowerShell(pilot answer:*)", $"Bash({NodePath}:*)"]).ToList());
        missing.ShouldContain("Bash(pilot answer:*)");
        missing.ShouldContain("PowerShell(pilot update:*)");
    }

    [Fact]
    public void AllRulesPresentMissesNoneAndInstallsNothing()
    {
        var settings = new JsonObject { ["permissions"] = new JsonObject { ["allow"] = new JsonArray(Rules.Select(r => (JsonNode)JsonValue.Create(r).ShouldNotBeNull()).ToArray()) } }.ToJsonString();

        ClaudePermissions.Missing(settings, Rules).ShouldBeEmpty();
        ClaudePermissions.Install(settings, Rules).ShouldBeSameAs(settings);
    }

    [Theory]
    [InlineData("""{ "permissions": { "allow": [ "Bash" ] } }""", "Bash")]
    [InlineData("""{ "permissions": { "allow": [ "Bash(pilot:*)" ] } }""", "Bash(pilot update:*)")]
    public void AWiderRuleCoversThePilotRulesItIncludes(string settings, string covered)
    {
        ClaudePermissions.Missing(settings, Rules).ShouldNotContain(covered);
        ClaudePermissions.Missing(settings, Rules).ShouldContain("PowerShell(pilot update:*)");
        ClaudePermissions.Missing(settings, Rules).ShouldNotContain("Bash(pilot answer:*)");
    }

    [Fact]
    public void InstallAppendsOnlyTheMissingOnesAfterTheExistingEntriesInOrder()
    {
        var settings = """{ "permissions": { "allow": [ "Bash(git status:*)", "PowerShell(pilot say:*)", "Read" ] } }""";

        var updated = ClaudePermissions.Install(settings, Rules);

        var allow = Allow(updated).ToList();
        allow.Take(3).ShouldBe(["Bash(git status:*)", "PowerShell(pilot say:*)", "Read"]);
        allow.Skip(3).ShouldBe(Rules.Where(r => r != "PowerShell(pilot say:*)").ToList());
        allow.Distinct().Count().ShouldBe(allow.Count);
        ClaudePermissions.Missing(updated, Rules).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{ "model": "opus" }""")]
    [InlineData("""{ "permissions": {} }""")]
    public void InstallCreatesPermissionsAndAllowWhenAbsent(string settings)
    {
        var updated = ClaudePermissions.Install(settings, Rules);

        Allow(updated).ShouldBe(Rules);
    }

    [Fact]
    public void InstallKeepsEveryOtherKeyAndHookAsItWas()
    {
        var updated = ClaudePermissions.Install(Other, Rules);

        var before = JsonNode.Parse(Other).ShouldNotBeNull().AsObject();
        var after = JsonNode.Parse(updated).ShouldNotBeNull().AsObject();
        after["model"].ShouldNotBeNull().GetValue<string>().ShouldBe("opus");
        JsonNode.DeepEquals(after["hooks"], before["hooks"]).ShouldBeTrue();
        JsonNode.DeepEquals(after["permissions"].ShouldNotBeNull()["deny"], before["permissions"].ShouldNotBeNull()["deny"]).ShouldBeTrue();
        after.Select(p => p.Key).ShouldBe(before.Select(p => p.Key));
        Allow(updated).Take(2).ShouldBe(["Bash(git status:*)", "Read"]);
    }

    [Fact]
    public void ASecondInstallGivesTheSameTextBack()
    {
        var once = ClaudePermissions.Install(Other, Rules);

        ClaudePermissions.Install(once, Rules).ShouldBeSameAs(once);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[1, 2]")]
    [InlineData("""{ "permissions": [] }""")]
    [InlineData("""{ "permissions": { "allow": "Bash" } }""")]
    public void ATextThatIsNotASettingsObjectIsRefused(string settings)
    {
        Should.Throw<JsonException>(() => ClaudePermissions.Missing(settings, Rules));
        Should.Throw<JsonException>(() => ClaudePermissions.Install(settings, Rules));
    }

    [Fact]
    public void TheMissingRulesAreDescribedGroupedByTheToolsTheyMiss()
    {
        var settings = """{ "permissions": { "allow": [ "Bash(pilot answer:*)", "PowerShell(pilot update:*)" ] } }""";

        var line = ClaudePermissions.Describe(ClaudePermissions.Missing(settings, Rules));

        // node comes right after update in the verbs, so its two tools' group is met before answer's one.
        line.ShouldStartWith("pilot update (Bash); pilot node, dismiss, settings, job,");
        line.ShouldContain($"{NodePath}, ");
        line.ShouldEndWith("(Bash, PowerShell); pilot answer (PowerShell)");
    }

    private (NodeSetup Setup, string Settings) Setup(string? settingsText)
    {
        var settings = Path.Combine(_root, ".claude", "settings.json");
        if (settingsText is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settings).ShouldNotBeNull());
            File.WriteAllText(settings, settingsText);
        }
        var setup = new NodeSetup(new NodeOptions("/tmp/n.sock", _root), NodePath, Path.Combine(_root, ".claude"))
        {
            SettingsFile = settings,
            FindRunawayAgent = () => null,
            Run = (_, _, _) => (1, ""),
        };
        return (setup, settings);
    }

    private static string Deny(params string[] rules) =>
        new JsonObject { ["permissions"] = new JsonObject { ["deny"] = new JsonArray([.. rules.Select(r => (JsonNode?)JsonValue.Create(r))]) } }.ToJsonString();

    [Fact]
    public void ShadowedNamesTheDenyRulesThatRemoveAToolTheWatchtowerUses()
    {
        var settings = Deny("mcp__pilot__answer", "mcp__pilot__flight_merge", "Bash(rm -rf:*)", "Bash(pilot answer:*)", "PowerShell(& \"C:/bin/pilot.exe\" flight merge:*)",
            "Bash(pilot update:*)", "mcp__pilot__settings_set", "mcp__pilot2__answer", "Bash(git push:*)", "Bash(pilot flight merge *)");

        var shadowed = ClaudePermissions.Shadowed(settings);

        // update and settings_set are no tool of the watchtower's; rm and git are not pilot's.
        shadowed.ShouldBe(["mcp__pilot__answer", "mcp__pilot__flight_merge", "Bash(pilot answer:*)", "PowerShell(& \"C:/bin/pilot.exe\" flight merge:*)", "Bash(pilot flight merge *)"], ignoreOrder: true);
    }

    [Fact]
    public void ShadowedNamesTheWholeServerAndEveryPilotVerb()
    {
        ClaudePermissions.Shadowed(Deny("mcp__pilot")).ShouldBe(["mcp__pilot"]);
        ClaudePermissions.Shadowed(Deny("mcp__pilot__*")).ShouldBe(["mcp__pilot__*"]);
        ClaudePermissions.Shadowed(Deny("Bash(pilot:*)")).ShouldBe(["Bash(pilot:*)"]);
    }

    [Fact]
    public void ShadowedNamesADenyBroaderThanOneVerb()
    {
        ClaudePermissions.Shadowed(Deny("Bash(pilot flight:*)")).ShouldBe(["Bash(pilot flight:*)"]);
        ClaudePermissions.Shadowed(Deny("Bash(pilot leg:*)")).ShouldBe(["Bash(pilot leg:*)"]);
        ClaudePermissions.Shadowed(Deny("PowerShell(pilot flight *)")).ShouldBe(["PowerShell(pilot flight *)"]);
        ClaudePermissions.Shadowed(Deny("Bash")).ShouldBe(["Bash"]);
        ClaudePermissions.Shadowed(Deny("PowerShell")).ShouldBe(["PowerShell"]);
        ClaudePermissions.Shadowed(Deny("mcp__pilot__flight_*")).ShouldBe(["mcp__pilot__flight_*"]);
        ClaudePermissions.Shadowed(Deny("mcp__*")).ShouldBe(["mcp__*"]);
        // A word that only starts a verb's word is no match, nor a glob over no tool of the watchtower's.
        ClaudePermissions.Shadowed(Deny("Bash(pilot fl:*)", "mcp__pilot__zzz_*", "mcp__pilot2__*", "Read")).ShouldBeEmpty();
    }

    [Fact]
    public void ShadowedIsEmptyForNoDenyAndForADenyOfOtherThings()
    {
        ClaudePermissions.Shadowed("").ShouldBeEmpty();
        ClaudePermissions.Shadowed(Other).ShouldBeEmpty();
        ClaudePermissions.Shadowed("""{"permissions":{"allow":["Bash"]}}""").ShouldBeEmpty();
    }

    [Fact]
    public async Task TheCheckNamesAShadowingDenyInItsLineAsAWarningAndItsFixNeverRemovesIt()
    {
        var settings = Deny("mcp__pilot__answer", "mcp__pilot__flight_merge");
        var (setup, path) = Setup(settings);

        var before = PermissionsCheck(setup);
        before.Line.ShouldContain("Warning: permissions.deny");
        before.Line.ShouldContain("mcp__pilot__answer, mcp__pilot__flight_merge");
        before.Line.ShouldContain("pilot never removes a deny");

        // The fix allows what is missing and leaves the person's deny as it was.
        ClaudePermissions.Missing(File.ReadAllText(path), Rules).ShouldNotBeEmpty();
        (await setup.FixAsync(NodeSetup.ClaudePermissionsKey, Ct)).ShouldBeNull();
        var written = File.ReadAllText(path);
        ClaudePermissions.Shadowed(written).ShouldBe(["mcp__pilot__answer", "mcp__pilot__flight_merge"]);
        ClaudePermissions.Missing(written, Rules).ShouldBeEmpty();

        // All rules allowed, the warning stands: the line is not ok while the deny removes a tool, and offers no fix.
        var after = PermissionsCheck(setup);
        (after.Ok, after.Fix).ShouldBe((false, null));
        after.Line.ShouldContain("all");
        after.Line.ShouldContain("Warning: permissions.deny");
    }

    private static SetupCheck PermissionsCheck(NodeSetup setup) => setup.Checks().Single(c => c.Key == NodeSetup.ClaudePermissionsKey);

    [Fact]
    public async Task TheCheckIsTodoNamingWhatIsMissingUntilItsFixAllowsThemAndASecondFixChangesNothing()
    {
        var (setup, settings) = Setup(Other);

        var before = PermissionsCheck(setup);
        (before.Ok, before.Optional, before.Fix).ShouldBe((false, false, "Allow pilot's commands"));
        before.Line.ShouldContain($"{Rules.Count} of {Rules.Count}");
        before.Line.ShouldContain("pilot update, node, answer, dismiss, settings, job, jobs, cancel, leg, flight, review, tell, say, cards, status, sessions");
        before.Line.ShouldContain($"{NodePath}");
        before.Line.ShouldContain("(Bash, PowerShell)");
        before.Line.ShouldContain(settings);
        before.Line.ShouldContain("node still refuses a caller without the role");

        (await setup.FixAsync(NodeSetup.ClaudePermissionsKey, Ct)).ShouldBeNull();

        var after = PermissionsCheck(setup);
        (after.Ok, after.Fix).ShouldBe((true, null));
        var written = File.ReadAllText(settings);
        ClaudePermissions.Missing(written, Rules).ShouldBeEmpty();

        var modified = File.GetLastWriteTimeUtc(settings);
        (await setup.FixAsync(NodeSetup.ClaudePermissionsKey, Ct)).ShouldBeNull();
        File.ReadAllText(settings).ShouldBe(written);
        File.GetLastWriteTimeUtc(settings).ShouldBe(modified);
    }

    [Fact]
    public async Task TheFixKeepsTheFileAsItWasBesideItBeforeWriting()
    {
        var (setup, settings) = Setup(Other);

        (await setup.FixAsync(NodeSetup.ClaudePermissionsKey, Ct)).ShouldBeNull();

        File.ReadAllText(settings + ".pilot-bak").ShouldBe(Other);
        File.ReadAllText(settings).ShouldNotBe(Other);

        // Nothing left to do: no second backup over the first.
        await File.WriteAllTextAsync(settings + ".pilot-bak", "kept", Ct);
        (await setup.FixAsync(NodeSetup.ClaudePermissionsKey, Ct)).ShouldBeNull();
        File.ReadAllText(settings + ".pilot-bak").ShouldBe("kept");
    }

    [Fact]
    public async Task AMissingFileIsCreatedWithTheRulesAndNothingIsBackedUp()
    {
        var (setup, settings) = Setup(null);
        PermissionsCheck(setup).Ok.ShouldBeFalse();

        (await setup.FixAsync(NodeSetup.ClaudePermissionsKey, Ct)).ShouldBeNull();

        Allow(File.ReadAllText(settings)).ShouldBe(Rules);
        File.Exists(settings + ".pilot-bak").ShouldBeFalse();
        PermissionsCheck(setup).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task MalformedJsonIsRefusedAndTheFileIsLeftByteForByte()
    {
        const string Broken = "{ \"permissions\": { \"allow\": [ \"Bash\" ,, } ";
        var (setup, settings) = Setup(Broken);
        var bytes = File.ReadAllBytes(settings);

        var refusal = await setup.FixAsync(NodeSetup.ClaudePermissionsKey, Ct);

        refusal.ShouldNotBeNull().ShouldContain(settings);
        File.ReadAllBytes(settings).ShouldBe(bytes);
        File.Exists(settings + ".pilot-bak").ShouldBeFalse();
        File.Exists(settings + ".pilot.tmp").ShouldBeFalse();
        var check = PermissionsCheck(setup);
        (check.Ok, check.Line).ShouldBe((false, check.Line));
        check.Line.ShouldContain(settings);
    }

    [Fact]
    public async Task TheSetupKeyIsListedAmongTheOnesSetupTakes()
    {
        var (setup, _) = Setup(Other);

        (await setup.FixAsync("nonsense", Ct)).ShouldNotBeNull().ShouldContain(NodeSetup.ClaudePermissionsKey);
    }
}
