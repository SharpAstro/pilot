using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1896: every setting names its group and, where it matters, the setting and value it depends on; one function over the rows says whether a
/// setting applies and why not; the Cloud benches switch decides whether a bench may go to Azure; and <c>pilot settings</c> prints the groups.
/// </summary>
public sealed class SettingGroupsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Guid1 = "00000000-0000-0000-0000-000000000001";
    private const string Guid2 = "00000000-0000-0000-0000-000000000002";

    // The rows of a node with nothing saved, then a value put into one of them as the node would answer it.
    private static async Task<SettingsPage> DefaultPageAsync()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        return (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull();
    }

    private static SettingRow[] With(IEnumerable<SettingRow> rows, string key, string value) =>
        [.. rows.Select(r => r.Key != key ? r : r with { Value = value, Chosen = r.Choices.FirstOrDefault(c => c.Equals(value, StringComparison.OrdinalIgnoreCase)) })];

    [Fact]
    [Trait("Category", InvariantTraitTests.Invariant)]
    public void EveryKeyHasAKnownGroupAndEveryGroupHoldsAKey()
    {
        var known = SettingGroups.All.Select(g => g.Key).ToArray();
        known.ShouldBeUnique();
        SettingGroups.All.ShouldAllBe(g => g.Title.Length > 0 && g.Hint.Length > 0);
        foreach (var key in NodeSettings.Keys)
        {
            known.ShouldContain(NodeSettingsCommands.GroupOf(key), $"{key} names no known group");
        }
        foreach (var group in known)
        {
            NodeSettings.Keys.ShouldContain(key => NodeSettingsCommands.GroupOf(key) == group, $"group {group} holds no setting");
        }
    }

    [Fact]
    [Trait("Category", InvariantTraitTests.Invariant)]
    public void EveryConditionNamesARealKeyAndAValueThatKeyTakesAndNoneLoops()
    {
        foreach (var key in NodeSettings.Keys)
        {
            if (NodeSettingsCommands.ConditionOf(key) is not { } condition)
            {
                continue;
            }
            NodeSettings.Keys.ShouldContain(condition.Key, $"{key} depends on {condition.Key}, which is no setting");
            condition.Key.ShouldNotBe(key);
            new[] { condition.Is is not null, condition.IsNot is not null, condition.HasValue == true }.Count(given => given).ShouldBe(1, $"{key}: exactly one of Is, IsNot and HasValue");
            var (_, _, choices) = NodeSettingsCommands.Describe(condition.Key);
            foreach (var value in (condition.Is ?? []).Concat(condition.IsNot ?? []))
            {
                if (choices.Length > 0)
                {
                    choices.ShouldContain(value, $"{key} depends on {condition.Key} being {value}, which it never takes");
                }
                else
                {
                    NodeSettings.With(new NodeSettings(), condition.Key, [value]).Error.ShouldBeNull($"{condition.Key} does not take {value}");
                }
            }
            // The chain it follows ends: no setting is its own ancestor.
            var seen = new HashSet<string> { key };
            for (var next = NodeSettingsCommands.ConditionOf(condition.Key); next is not null; next = NodeSettingsCommands.ConditionOf(next.Key))
            {
                seen.Add(next.Key).ShouldBeTrue($"{key} depends on a loop through {next.Key}");
            }
        }
    }

    [Fact]
    public async Task TheAnswerCarriesTheOrderedGroupsAndPerRowItsGroupItsConditionNeedAndWhetherItDiffers()
    {
        var page = await DefaultPageAsync();

        page.Groups.Select(g => g.Title).ShouldBe(["This machine", "Remote connections", "Usage limits", "Models", "Flights and merging", "Trackers", "Jobs", "Autopilot and watchtower", "When something counts as stale", "Clean-up", "Cloud benches"]);
        page.Settings.Length.ShouldBe(NodeSettings.Keys.Count);
        page.Settings.ShouldAllBe(r => r.Group != null);
        // Ordered by group, and by the order of the keys inside a group.
        page.Settings.Select(r => SettingGroups.Order(r.Group)).ShouldBe(page.Settings.Select(r => SettingGroups.Order(r.Group)).Order());
        foreach (var group in page.Groups)
        {
            page.Settings.Where(r => r.Group == group.Key).Select(r => r.Key).ShouldBe(NodeSettings.Keys.Where(k => NodeSettingsCommands.GroupOf(k) == group.Key));
        }
        page.Settings.Where(r => r.Group == SettingGroups.Cloud).Select(r => r.Key).First().ShouldBe(NodeSettings.BenchCloudKey);
        var rows = page.Settings.ToDictionary(r => r.Key);
        rows["bench-sp-secret"].Condition.ShouldBe(SettingCondition.On("bench-auth", "service-principal"), SettingConditionComparer.Instance);
        rows["bench-subscription"].Needed.ShouldBe(true);
        rows["lan"].Needed.ShouldBeNull();
        // The secrets are the node's to name: no client keeps a list of them.
        page.Settings.Where(r => r.Secret == true).Select(r => r.Key).ShouldBe(NodeSettings.Keys.Where(NodeSettings.IsSecret), ignoreOrder: true);
        // Every row says whether it differs, and the ones nothing touched in the harness do not.
        page.Settings.ShouldAllBe(r => r.Differs != null);
        (rows["lan"].Differs, rows["max-jobs"].Differs, rows["bench-cloud"].Differs, rows["bench-sp-secret"].Differs).ShouldBe((false, false, false, false));
    }

    [Fact]
    public async Task WhetherAValueDiffersFromTheDefaultIsToldByWhatItMeansAndNotHowItIsSpelt()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        async Task<SettingRow> Set(string key, string value) => (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [key, value], Who = "tests" }, Ct)).Response.ShouldNotBeNull().Setting.ShouldNotBeNull();

        // heavy-memory 4.0 is the default 4, spelt otherwise; 8 is not.
        (await Set("heavy-memory", "4.0")).Differs.ShouldBe(false);
        (await Set("heavy-memory", "8")).Differs.ShouldBe(true);
        (await Set("heavy-memory", "default")).Differs.ShouldBe(false);
        (await Set("job-memory", "4")).Differs.ShouldBe(true);
        // A secret differs once it is set.
        (await Set("bench-sp-secret", "s3cr3t")).Differs.ShouldBe(true);
        (await Set("bench-sp-secret", "default")).Differs.ShouldBe(false);
    }

    [Theory]
    [InlineData("bench-region", "bench-cloud", "off", "Cloud benches is off")]
    [InlineData("bench-sp-app-id", "bench-auth", "az-login", "Bench Azure sign-in is az-login")]
    [InlineData("lan-port", "lan", "off", "On the LAN is off")]
    [InlineData("accept-fleet-flights", "lan", "off", "On the LAN is off")]
    [InlineData("adopt-after", "lan", "off", "On the LAN is off")]
    [InlineData("autopilot-ci-grants", "autopilot", "off", "Autopilot is off")]
    [InlineData("autopilot-stall-minutes", "autopilot", "off", "Autopilot is off")]
    [InlineData("autopilot-investigations", "autopilot", "off", "Autopilot is off")]
    [InlineData("investigator-range", "autopilot", "off", "Autopilot is off")]
    [InlineData("maintenance-idle", "maintenance-every", "off", "Idle disk sweep every is off")]
    [InlineData("maintenance-prune-hours", "git-prune-days", "14", "Git prune days is 14")]
    [InlineData("priority-start-limit", "priority-repos", "", "Priority repos has no entry")]
    [InlineData("jobs-per-repo", "max-jobs", "1", "Jobs at once is 1")]
    [InlineData("job-memory", "max-jobs", "1", "Jobs at once is 1")]
    [InlineData("heavy-memory", "max-jobs", "1", "Jobs at once is 1")]
    public async Task ASettingIsHiddenWhenWhatItDependsOnHasTheValueThatMakesItMeaninglessAndSaysWhy(string key, string other, string value, string why)
    {
        var rows = (await DefaultPageAsync()).Settings;
        // The cloud group below the switch needs it on for the second case to reach the sign-in; the others read their own pair.
        var base_ = other == "bench-auth" ? With(rows, "bench-cloud", "on") : rows;
        var hidden = With(base_, other, value);

        SettingApplies.Why(hidden, key).ShouldBe(why);
        SettingApplies.Applies(hidden, key).ShouldBeFalse();
    }

    [Theory]
    [InlineData("bench-region", "bench-cloud", "on")]
    [InlineData("bench-sp-app-id", "bench-auth", "service-principal")]
    [InlineData("lan-port", "lan", "on")]
    [InlineData("autopilot-ci-grants", "autopilot", "on")]
    [InlineData("maintenance-idle", "maintenance-every", "7d")]
    [InlineData("maintenance-prune-hours", "git-prune-days", "7")]
    [InlineData("priority-start-limit", "priority-repos", "tianwen")]
    [InlineData("jobs-per-repo", "max-jobs", "2")]
    // PIL986: with Jobs at once on auto (or auto with a ceiling) the three still apply.
    [InlineData("jobs-per-repo", "max-jobs", "auto")]
    [InlineData("job-memory", "max-jobs", "auto")]
    [InlineData("heavy-memory", "max-jobs", "auto")]
    [InlineData("heavy-memory", "max-jobs", "auto:4")]
    public async Task TheSameSettingAppliesOnceTheOtherHasADifferentValue(string key, string other, string value)
    {
        var rows = (await DefaultPageAsync()).Settings;
        var shown = With(other == "bench-auth" ? With(rows, "bench-cloud", "on") : rows, other, value);

        SettingApplies.Why(shown, key).ShouldBeNull();
    }

    [Fact]
    public async Task TheJobsRowsOfferAutoAndTheirHintsSayWhatAutoDoes()
    {
        var rows = (await DefaultPageAsync()).Settings.ToDictionary(r => r.Key);

        rows["max-jobs"].Choices.ShouldContain("auto");
        rows["jobs-per-repo"].Choices.ShouldContain("auto");
        rows["max-jobs"].Detail.ShouldContain("auto:<n>");
        rows["jobs-per-repo"].Detail.ShouldContain("Jobs at once");
        rows["job-memory"].Detail.ShouldContain("auto");
    }

    [Fact]
    public async Task ASettingThatPointsAtOneThatDoesNotApplyDoesNotApplyEither()
    {
        var rows = (await DefaultPageAsync()).Settings;
        // The sign-in is service-principal, but the switch is off: the three hide with the switch, and say it.
        var spOffSwitch = With(rows, "bench-auth", "service-principal");

        SettingApplies.Why(spOffSwitch, "bench-sp-tenant").ShouldBe("Cloud benches is off");
        SettingApplies.Why(With(spOffSwitch, "bench-cloud", "on"), "bench-sp-tenant").ShouldBeNull();
    }

    [Fact]
    public void ASettingThatWaitsForARestartCountsAsWhatWasSavedForTheOnesThatDependOnIt()
    {
        static SettingRow Lan(string runs, string? saved, bool pending) =>
            new() { Key = "lan", Label = "On the LAN", Detail = "", Value = runs, Chosen = runs, Saved = saved, Pending = pending, Source = SettingSources.Default, Choices = ["on", "off"] };
        var port = new SettingRow { Key = "lan-port", Label = "LAN port", Detail = "", Value = "47731", Source = SettingSources.Default, Condition = SettingCondition.On("lan", "on") };

        SettingApplies.Why([Lan("off", "on", pending: true), port], "lan-port").ShouldBeNull();
        SettingApplies.Why([Lan("on", "off", pending: true), port], "lan-port").ShouldBe("On the LAN is off");
        // The saved value taken out while on still runs: the default is the other side of the pair.
        SettingApplies.Why([Lan("on", null, pending: true), port], "lan-port").ShouldBe("On the LAN is off");
        SettingApplies.Why([Lan("on", "on", pending: false), port], "lan-port").ShouldBeNull();
    }

    [Fact]
    public void ALoopAppliesToNobodyAndARowItPointsAtThatIsNotThereAppliesToIt()
    {
        static SettingRow Row(string key, SettingCondition? condition) => new() { Key = key, Label = key.ToUpperInvariant(), Detail = "", Value = "on", Source = SettingSources.Default, Condition = condition };
        SettingRow[] loop = [Row("a", SettingCondition.On("b", "on")), Row("b", SettingCondition.On("a", "on"))];

        SettingApplies.Why(loop, "a").ShouldNotBeNull();
        SettingApplies.Applies([Row("a", SettingCondition.On("gone", "on"))], "a").ShouldBeTrue();
        SettingApplies.Applies([], "missing").ShouldBeTrue();
    }

    [Theory]
    [InlineData(NodeSettings.WatchtowerCompactShareKey)]
    [InlineData(NodeSettings.WatchtowerChatMessagesKey)]
    [InlineData(NodeSettings.GitPruneDaysKey)]
    [InlineData(NodeSettings.PackageAgeDaysKey)]
    [InlineData(NodeSettings.UpdateChannelKey)]
    [InlineData(NodeSettings.ShortcutTokenKey)]
    [InlineData(NodeSettings.SignInKeyKey)]
    public void ASettingThatStillWorksWhateverTheOthersSayHasNoCondition(string key) =>
        NodeSettingsCommands.ConditionOf(key).ShouldBeNull();

    [Fact]
    public void TheSwitchUnsetIsOnExactlyWhenASubscriptionAndAResourceGroupAreSavedAndOffTurnsEveryBenchLocalWhateverIsSaved()
    {
        var none = new NodeSettings();
        none.BenchCloudEffective.ShouldBeFalse();
        none.BenchCloudOrWhy().Cloud.ShouldBeNull();

        var saved = NodeSettings.With(NodeSettings.With(none, "bench-subscription", [Guid1]).Settings.ShouldNotBeNull(), "bench-resource-group", ["pilot-bench"]).Settings.ShouldNotBeNull();
        // Unset with both saved: on, so nobody's benches change.
        saved.BenchCloudOn.ShouldBeNull();
        saved.BenchCloudEffective.ShouldBeTrue();
        saved.BenchCloudOrWhy().Cloud.ShouldNotBeNull();

        var off = NodeSettings.With(saved, "bench-cloud", ["off"]).Settings.ShouldNotBeNull();
        off.BenchCloudEffective.ShouldBeFalse();
        off.BenchCloudOrWhy().ShouldBe((null, "cloud benches are off: bench-cloud is off"));
        // The saved values stay.
        off.Get("bench-subscription").ShouldBe([Guid1]);
        off.Get("bench-resource-group").ShouldBe(["pilot-bench"]);
        // What ends and cleans up a VM already up still finds it.
        off.BenchCloudRegardless().Cloud.ShouldNotBeNull().Subscription.ShouldBe(Guid1);

        // On without them says what is missing, as before.
        var onAlone = NodeSettings.With(none, "bench-cloud", ["on"]).Settings.ShouldNotBeNull();
        onAlone.BenchCloudEffective.ShouldBeTrue();
        onAlone.BenchCloudOrWhy().ShouldBe((null, "cloud benches are off: bench-subscription and bench-resource-group are not set, so a bench runs on this machine"));
        NodeSettings.With(onAlone, "bench-cloud", ["default"]).Settings.ShouldNotBeNull().BenchCloudOn.ShouldBeNull();
        NodeSettings.With(none, "bench-cloud", ["maybe"]).Error.ShouldNotBeNull();
    }

    [Fact]
    public void TheSwitchIsStoredAsABooleanAndReadBack()
    {
        var file = Path.Combine(Path.GetTempPath(), "pilot-groups-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            NodeSettings.With(new NodeSettings(), "bench-cloud", ["off"]).Settings.ShouldNotBeNull().Write(file);
            File.ReadAllText(file).ShouldContain("\"bench-cloud\": false");
            NodeSettings.Read(file).BenchCloudOn.ShouldBe(false);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task AHiddenKeyIsStillSetAsBeforeAndItsSavedValueIsCounted()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        async Task<CommandResult> Set(params string[] args) => (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = args, Who = "tests" }, Ct)).Response.ShouldNotBeNull();

        // Switch off, a subscription and a group saved: the Azure ones are hidden, and the saved ones are counted, not lost.
        (await Set("bench-cloud", "off")).Ok.ShouldBeTrue();
        var set = await Set("bench-region", "uksouth");
        set.Ok.ShouldBeTrue();
        set.Setting.ShouldNotBeNull().Saved.ShouldBe("uksouth");
        (await Set("bench-sp-app-id", Guid2)).Ok.ShouldBeTrue();
        var page = (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull();

        SettingApplies.Why(page.Settings, "bench-region").ShouldBe("Cloud benches is off");
        var lines = SettingsListing.Lines(page, all: false).ToArray();
        lines.ShouldContain(l => l.Contains("2 hidden settings have a saved value: bench-region (Cloud benches is off); bench-sp-app-id (Cloud benches is off)"));
        lines.ShouldNotContain(l => l.StartsWith("bench-region ", StringComparison.Ordinal));
        // Turn it on again: they are back, with their values.
        (await Set("bench-cloud", "on")).Ok.ShouldBeTrue();
        var again = (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull();
        SettingApplies.Why(again.Settings, "bench-region").ShouldBeNull();
        SettingsListing.Lines(again, all: false).ShouldContain(l => l.StartsWith("bench-region ", StringComparison.Ordinal) && l.Contains("uksouth"));
    }

    [Fact]
    public async Task PilotSettingsPrintsTheGroupsInOrderWithHowManyDifferAndLeavesOutWhatDoesNotApplyUnlessAskedForAll()
    {
        var page = await DefaultPageAsync();

        var lines = SettingsListing.Lines(page, all: false).ToArray();
        var headings = lines.Where(l => !l.StartsWith(' ') && l.Contains("differ from the default")).ToArray();
        headings.Length.ShouldBe(SettingGroups.All.Count);
        headings[0].ShouldStartWith("This machine  (");
        headings.Select(h => SettingGroups.All.Select(g => g.Title).ToList().FindIndex(t => h.StartsWith(t + "  (", StringComparison.Ordinal))).ShouldBe(Enumerable.Range(0, SettingGroups.All.Count));
        // lan is off and lan-port hangs on it; max-jobs is 1; autopilot is off; nothing is saved.
        lines.ShouldContain(l => l.StartsWith("lan ", StringComparison.Ordinal));
        lines.ShouldNotContain(l => l.StartsWith("lan-port ", StringComparison.Ordinal));
        lines.ShouldNotContain(l => l.StartsWith("bench-region ", StringComparison.Ordinal));
        lines.ShouldNotContain(l => l.Contains("hidden setting"));
        // Key and value columns are as they were.
        lines.ShouldContain(l => l.StartsWith("max-jobs         1  (default)", StringComparison.Ordinal));

        var all = SettingsListing.Lines(page, all: true).ToArray();
        foreach (var row in page.Settings)
        {
            all.ShouldContain(l => l.StartsWith($"{row.Key,-16} ", StringComparison.Ordinal), row.Key);
        }
        all.ShouldContain(l => l.Contains("hidden: On the LAN is off"));
        all.ShouldContain(l => l.Contains("hidden: Cloud benches is off"));
    }

    [Fact]
    public void ANodeThatSendsNoGroupsIsListedAsOneListAsBefore()
    {
        SettingRow[] rows = [new() { Key = "lan", Label = "On the LAN", Detail = "", Value = "off", Source = SettingSources.Default }];

        SettingsListing.Lines(new SettingsPage { Settings = rows, File = "settings.json" }, all: false).ShouldBe(["lan              off  (default)"]);
    }

    // A condition is data, so it is compared by its parts.
    private sealed class SettingConditionComparer : IEqualityComparer<SettingCondition?>
    {
        public static readonly SettingConditionComparer Instance = new();

        public bool Equals(SettingCondition? x, SettingCondition? y) =>
            x is null || y is null ? x is null && y is null
                : x.Key == y.Key && x.HasValue == y.HasValue && (x.Is ?? []).SequenceEqual(y.Is ?? []) && (x.IsNot ?? []).SequenceEqual(y.IsNot ?? []);

        public int GetHashCode(SettingCondition? obj) => obj?.Key.GetHashCode() ?? 0;
    }
}
