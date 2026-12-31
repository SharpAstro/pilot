using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Updates;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The settings file, laid under the command line; the Settings page's verbs on a real node; and the setup
/// checklist's reading of netsh and Claude Code's trust.</summary>
public sealed class SettingsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2s-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            TestDirs.DeleteTree(_root);
        }
    }

    [Fact]
    public void ASettingsFileReadsBackWhatWasWritten()
    {
        var file = Path.Combine(_root, NodeSettings.FileName);
        var settings = new NodeSettings
        {
            Lan = true,
            Machine = "DE1",
            RepoRoots = [_root],
            UpdateChannel = UpdateChannel.Beta,
            UpdatePolicy = UpdatePolicy.Ask,
            MaxJobs = 3,
            JobMemoryGigabytes = 1.5,
            LanPort = 47800,
        };
        settings.Write(file);

        NodeSettings.Read(file).ShouldSatisfyAllConditions(
            s => s.Lan.ShouldBe(true),
            s => s.Machine.ShouldBe("DE1"),
            s => s.RepoRoots.ShouldBe([_root]),
            s => s.UpdateChannel.ShouldBe(UpdateChannel.Beta),
            s => s.UpdatePolicy.ShouldBe(UpdatePolicy.Ask),
            s => s.MaxJobs.ShouldBe(3),
            s => s.JobMemoryGigabytes.ShouldBe(1.5),
            s => s.LanPort.ShouldBe(47800));
    }

    [Fact]
    public void HeavyMemoryIsNullableRoundTripsAndTakesZeroToTurnItOff()
    {
        var file = Path.Combine(_root, NodeSettings.FileName);
        new NodeSettings().Write(file);
        NodeSettings.Read(file).HeavyMemoryGigabytes.ShouldBeNull();

        var set = NodeSettings.With(new NodeSettings(), NodeSettings.HeavyMemoryKey, ["6"]).Settings.ShouldNotBeNull();
        set.Write(file);
        NodeSettings.Read(file).HeavyMemoryGigabytes.ShouldBe(6);

        NodeSettings.With(set, NodeSettings.HeavyMemoryKey, ["0"]).Settings.ShouldNotBeNull().HeavyMemoryGigabytes.ShouldBe(0);
        NodeSettings.With(set, NodeSettings.HeavyMemoryKey, ["lots"]).Settings.ShouldBeNull();
    }

    [Fact]
    public void TheWatchtowerCompactionKeysRoundTripAndTakeTheirValues()
    {
        var file = Path.Combine(_root, NodeSettings.FileName);
        var settings = NodeSettings.With(new NodeSettings(), "watchtower-compact-share", ["50"]).Settings.ShouldNotBeNull();
        settings = NodeSettings.With(settings, "watchtower-chat-messages", ["25"]).Settings.ShouldNotBeNull();
        settings.Write(file);

        var read = NodeSettings.Read(file);
        (string.Join(' ', read.Get("watchtower-compact-share").ShouldNotBeNull()), string.Join(' ', read.Get("watchtower-chat-messages").ShouldNotBeNull())).ShouldBe(("50", "25"));
        var roles = new RoleModels(read);
        (roles.WatchtowerCompactShare, roles.WatchtowerChatMessages).ShouldBe((50.0, 25));
        var defaults = new RoleModels(null);
        (defaults.WatchtowerCompactShare, defaults.WatchtowerChatMessages).ShouldBe((60.0, 40));
        NodeSettings.With(read, "watchtower-compact-share", ["0"]).Error.ShouldNotBeNull();
        NodeSettings.With(read, "watchtower-chat-messages", ["-1"]).Error.ShouldNotBeNull();
        NodeSettings.With(read, "watchtower-chat-messages", ["default"]).Settings.ShouldNotBeNull().WatchtowerChatMessages.ShouldBeNull();
    }

    [Fact]
    public void TheWorkerRangeAndLadderKeysRoundTripAndTakeTheirValues()
    {
        var file = Path.Combine(_root, NodeSettings.FileName);
        var settings = new NodeSettings();
        foreach (var (key, value) in new[] { ("worker-range", "sonnet-low..opus-xhigh"), ("worker-ladder", "off") })
        {
            settings = NodeSettings.With(settings, key, [value]).Settings.ShouldNotBeNull();
        }
        settings.Write(file);

        var read = NodeSettings.Read(file);
        (string.Join(' ', read.Get("worker-range").ShouldNotBeNull()), string.Join(' ', read.Get("worker-ladder").ShouldNotBeNull())).ShouldBe(("sonnet-low..opus-xhigh", "off"));
        read.WorkerLadder.ShouldBe(false);
        var roles = new RoleModels(read);
        (roles.Range(RoleModels.Worker).ToString(), roles.WorkerLadder).ShouldBe(("sonnet-low..opus-xhigh", false));
        var defaults = new RoleModels(null);
        (defaults.Range(RoleModels.Worker).ToString(), defaults.WorkerLadder).ShouldBe(("sonnet..opus-xhigh", true));
        NodeSettings.With(read, "worker-ladder", ["default"]).Settings.ShouldNotBeNull().WorkerLadder.ShouldBeNull();
        NodeSettings.With(read, "worker-range", ["loud"]).Error.ShouldNotBeNull().ShouldStartWith("worker-range takes pairs of sonnet, opus");
        NodeSettings.With(read, "worker-ladder", ["maybe"]).Error.ShouldBe("worker-ladder takes on or off");
    }

    [Fact]
    public void AValueTheFileCannotReadIsPassedOverNotFatal()
    {
        var file = Path.Combine(_root, NodeSettings.FileName);
        File.WriteAllText(file, """{ "lan": true, "machine": "nonsense", "max-jobs": "many", "update-channel": "beta", }""");

        var read = NodeSettings.Read(file);

        (read.Lan, read.Machine, read.MaxJobs, read.UpdateChannel).ShouldBe((true, (string?)null, (JobLimit?)null, UpdateChannel.Beta));
        File.WriteAllText(file, "not json");
        NodeSettings.Read(file).ShouldBe(new NodeSettings());
        NodeSettings.Read(Path.Combine(_root, "none.json")).ShouldBe(new NodeSettings());
    }

    [Fact]
    public void DesignerKeepTakesMinutesFromZeroToADayAndAClearReturnsTheDefault()
    {
        var set = NodeSettings.With(new NodeSettings(), NodeSettings.DesignerKeepKey, ["45"]).Settings.ShouldNotBeNull();
        set.DesignerKeep.ShouldBe(45);
        new RoleModels(set).DesignerKeep.ShouldBe(45);
        NodeSettings.With(new NodeSettings(), NodeSettings.DesignerKeepKey, ["0"]).Settings.ShouldNotBeNull().DesignerKeep.ShouldBe(0);
        NodeSettings.With(new NodeSettings(), NodeSettings.DesignerKeepKey, ["1441"]).Error.ShouldStartWith("designer-keep takes the minutes");
        NodeSettings.With(new NodeSettings(), NodeSettings.DesignerKeepKey, ["soon"]).Error.ShouldStartWith("designer-keep takes the minutes");
        var cleared = NodeSettings.With(set, NodeSettings.DesignerKeepKey, ["default"]).Settings.ShouldNotBeNull();
        new RoleModels(cleared).DesignerKeep.ShouldBe(30);
        NodeSettings.Keys.ShouldContain(NodeSettings.DesignerKeepKey);
    }

    [Theory]
    [InlineData("lan", "maybe", "lan takes on or off")]
    [InlineData("machine", "DESKTOP", "machine takes two letters and a number of up to three digits, as in DE1")]
    [InlineData("update-channel", "nightly", "update-channel takes stable or beta")]
    [InlineData("max-jobs", "0", "max-jobs takes a number, 1 to 64, auto, or auto:<n> for a ceiling of n, 1 to 64")]
    [InlineData("colour", "blue", "there is no setting colour; there are lan, machine, repo-roots, update-channel, update-policy, max-jobs, jobs-per-repo, gui-slots, job-memory, heavy-memory, job-priority, job-plane-output, job-build-cache, lan-port, lan-loopback, remote-connections, remote-approve-in-claude, start-limit, five-hour-pace, priority-repos, priority-start-limit, week-limit, week-pace, spend-alert, watchtower-compact-share, watchtower-chat-messages, watchtower-compact-idle, watchtower-compact-above, merge-method, toasts, mcp-transport, maintenance, accept-fleet-flights, autopilot, review-deep-first, user-skills, sign-in-key, shortcut-token, repo-trackers, no-auto-merge-repos, opus-cap, review-limit, doing-lines-per-hour, one-flight-per-repo, sub-task-repos, merge-batch, pr-watch-idle, adopt-after, archive-landed-after, forget-ended-after, maintenance-every, maintenance-idle, reboot-bound, package-age-days, git-prune-days, maintenance-prune-hours, delete-landed-branches, max-go-arounds, scratch-days, designer-keep, disk-alert-gb, flight-ci-red-runs, ci-flight-jobs, autopilot-ci-grants, autopilot-stall-minutes, autopilot-investigations, stale-flight-hours, stale-pr-hours, stale-recheck-hours, stale-card-hours, stale-holds, stale-unreachable-hours, bench-cloud, bench-subscription, bench-resource-group, bench-region, bench-vm-size, bench-image, bench-spot-price, bench-monthly-cap, bench-auth, bench-sp-app-id, bench-sp-tenant, bench-sp-secret, watchtower-range, worker-range, planner-range, reviewer-range, designer-range, investigator-range, summary-model, worker-ladder")]
    // Invariant: the "colour" case spells out every key, so a filtered check that adds a setting runs it too.
    [Trait("Category", InvariantTraitTests.Invariant)]
    public void ASettingRefusesWhatItDoesNotTake(string key, string value, string error)
        => NodeSettings.With(new NodeSettings(), key, [value]).ShouldBe((null, error));

    [Fact]
    public void DeleteLandedBranchesIsOnUnsetAndSavesOnOffAndRefusesOther()
    {
        new RoleModels(new NodeSettings()).DeleteLandedBranches.ShouldBeTrue();
        var off = NodeSettings.With(new NodeSettings(), "delete-landed-branches", ["off"]).Settings.ShouldNotBeNull();
        off.Get("delete-landed-branches").ShouldBe(["off"]);
        new RoleModels(off).DeleteLandedBranches.ShouldBeFalse();
        var on = NodeSettings.With(off, "delete-landed-branches", ["on"]).Settings.ShouldNotBeNull();
        new RoleModels(on).DeleteLandedBranches.ShouldBeTrue();
        NodeSettings.With(off, "delete-landed-branches", ["default"]).Settings.ShouldNotBeNull().DeleteLandedBranches.ShouldBeNull();
        NodeSettings.With(new NodeSettings(), "delete-landed-branches", ["maybe"]).Error.ShouldNotBeNull();
    }

    [Fact]
    public void MaintenanceEveryReadsAsADayUnsetTakesHoursAndDaysAndOffAndRefusesOutOfBoundsAndIsNotTheRebootMode()
    {
        new RoleModels(new NodeSettings()).MaintenanceEvery.ShouldBe(TimeSpan.FromDays(1));
        NodeSettings.With(new NodeSettings(), "maintenance-every", ["12h"]).Settings.ShouldNotBeNull().MaintenanceEvery.ShouldBe(TimeSpan.FromHours(12));
        var days = NodeSettings.With(new NodeSettings(), "maintenance-every", ["7d"]).Settings.ShouldNotBeNull();
        days.Get("maintenance-every").ShouldBe(["7d"]);
        new RoleModels(days).MaintenanceEvery.ShouldBe(TimeSpan.FromDays(7));
        var off = NodeSettings.With(days, "maintenance-every", ["off"]).Settings.ShouldNotBeNull();
        off.Get("maintenance-every").ShouldBe(["off"]);
        new RoleModels(off).MaintenanceEvery.ShouldBeNull();
        NodeSettings.With(off, "maintenance-every", ["default"]).Settings.ShouldNotBeNull().MaintenanceEvery.ShouldBeNull();
        NodeSettings.With(new NodeSettings(), "maintenance-every", ["5m"]).Error.ShouldNotBeNull();
        NodeSettings.With(new NodeSettings(), "maintenance-every", ["soon"]).Error.ShouldNotBeNull();
        NodeSettings.With(new NodeSettings(), "maintenance-every", ["off"]).Settings.ShouldNotBeNull().Maintenance.ShouldBeNull();
    }

    [Fact]
    public void MaintenanceIdleReadsAsFifteenMinutesUnsetTakesMinutesAndHoursAndRefusesOutOfBounds()
    {
        new RoleModels(new NodeSettings()).MaintenanceIdle.ShouldBe(TimeSpan.FromMinutes(15));
        var set = NodeSettings.With(new NodeSettings(), "maintenance-idle", ["30m"]).Settings.ShouldNotBeNull();
        set.Get("maintenance-idle").ShouldBe(["30m"]);
        new RoleModels(set).MaintenanceIdle.ShouldBe(TimeSpan.FromMinutes(30));
        NodeSettings.With(new NodeSettings(), "maintenance-idle", ["1h"]).Settings.ShouldNotBeNull().MaintenanceIdle.ShouldBe(TimeSpan.FromHours(1));
        NodeSettings.With(set, "maintenance-idle", ["default"]).Settings.ShouldNotBeNull().MaintenanceIdle.ShouldBeNull();
        NodeSettings.With(new NodeSettings(), "maintenance-idle", ["10s"]).Error.ShouldNotBeNull();
        NodeSettings.With(new NodeSettings(), "maintenance-idle", ["off"]).Error.ShouldNotBeNull();
    }

    [Fact]
    public void PackageAgeDaysReadsAsFourteenUnsetTakesDaysAndRefusesOutOfBoundsAndWords()
    {
        new RoleModels(new NodeSettings()).PackageAgeDays.ShouldBe(14);
        var set = NodeSettings.With(new NodeSettings(), "package-age-days", ["30"]).Settings.ShouldNotBeNull();
        set.Get("package-age-days").ShouldBe(["30"]);
        new RoleModels(set).PackageAgeDays.ShouldBe(30);
        NodeSettings.With(new NodeSettings(), "package-age-days", ["1"]).Settings.ShouldNotBeNull().PackageAgeDays.ShouldBe(1);
        NodeSettings.With(new NodeSettings(), "package-age-days", ["365"]).Settings.ShouldNotBeNull().PackageAgeDays.ShouldBe(365);
        NodeSettings.With(set, "package-age-days", ["default"]).Settings.ShouldNotBeNull().PackageAgeDays.ShouldBeNull();
        NodeSettings.With(new NodeSettings(), "package-age-days", ["0"]).Error.ShouldNotBeNull();
        NodeSettings.With(new NodeSettings(), "package-age-days", ["366"]).Error.ShouldNotBeNull();
        NodeSettings.With(new NodeSettings(), "package-age-days", ["soon"]).Error.ShouldNotBeNull();
    }

    [Fact]
    public void MaintenancePruneHoursIsUnsetByDefaultParsesBothFormsWrapsPastMidnightAndOffClearsIt()
    {
        new RoleModels(new NodeSettings()).MaintenancePruneHours.ShouldBeNull();
        var set = NodeSettings.With(new NodeSettings(), "maintenance-prune-hours", ["22-06"]).Settings.ShouldNotBeNull();
        set.Get("maintenance-prune-hours").ShouldBe(["22:00-06:00"]);
        new RoleModels(set).MaintenancePruneHours.ShouldBe("22:00-06:00");
        PruneWindow.TryParse("22-06", out var wrap).ShouldBeTrue();
        wrap.Contains(TimeSpan.FromHours(23)).ShouldBeTrue();
        wrap.Contains(TimeSpan.FromHours(5.5)).ShouldBeTrue();
        wrap.Contains(TimeSpan.FromHours(6)).ShouldBeFalse();
        wrap.Contains(TimeSpan.FromHours(12)).ShouldBeFalse();
        NodeSettings.With(new NodeSettings(), "maintenance-prune-hours", ["01:30-04:15"]).Settings.ShouldNotBeNull().MaintenancePruneHours.ShouldBe("01:30-04:15");
        PruneWindow.TryParse("01:30-04:15", out var day).ShouldBeTrue();
        day.Contains(TimeSpan.FromHours(2)).ShouldBeTrue();
        day.Contains(TimeSpan.FromHours(5)).ShouldBeFalse();
        NodeSettings.With(set, "maintenance-prune-hours", ["off"]).Settings.ShouldNotBeNull().MaintenancePruneHours.ShouldBeNull();
        NodeSettings.With(set, "maintenance-prune-hours", ["default"]).Settings.ShouldNotBeNull().MaintenancePruneHours.ShouldBeNull();
        NodeSettings.With(new NodeSettings(), "maintenance-prune-hours", ["25-06"]).Error.ShouldNotBeNull();
        NodeSettings.With(new NodeSettings(), "maintenance-prune-hours", ["6-6"]).Error.ShouldNotBeNull();
        NodeSettings.With(new NodeSettings(), "maintenance-prune-hours", ["night"]).Error.ShouldNotBeNull();
    }

    [Fact]
    public void GitPruneDaysReadsAsOneUnsetTakesDaysAndRefusesOutOfBoundsAndWords()
    {
        new RoleModels(new NodeSettings()).GitPruneDays.ShouldBe(1);
        var set = NodeSettings.With(new NodeSettings(), "git-prune-days", ["3"]).Settings.ShouldNotBeNull();
        set.Get("git-prune-days").ShouldBe(["3"]);
        new RoleModels(set).GitPruneDays.ShouldBe(3);
        NodeSettings.With(new NodeSettings(), "git-prune-days", ["365"]).Settings.ShouldNotBeNull().GitPruneDays.ShouldBe(365);
        NodeSettings.With(set, "git-prune-days", ["default"]).Settings.ShouldNotBeNull().GitPruneDays.ShouldBeNull();
        NodeSettings.With(new NodeSettings(), "git-prune-days", ["0"]).Error.ShouldNotBeNull();
        NodeSettings.With(new NodeSettings(), "git-prune-days", ["366"]).Error.ShouldNotBeNull();
        NodeSettings.With(new NodeSettings(), "git-prune-days", ["soon"]).Error.ShouldNotBeNull();
        NodeSettings.Keys.ShouldContain("git-prune-days");
    }

    [Fact]
    public void ArchiveLandedAfterReadsAsThreeDaysUnsetTakesDaysAndHoursAndOffAndRefusesOutOfBounds()
    {
        var none = new RoleModels(null);
        none.ArchiveLandedAfter.ShouldBe(TimeSpan.FromDays(3));
        // A landed flight holds its jobs and cards in the state, so it is kept no longer than they are (#2280).
        none.ArchiveLandedAfter.ShouldBe(none.ForgetEndedAfter);

        var days = NodeSettings.With(new NodeSettings(), "archive-landed-after", ["7d"]).Settings.ShouldNotBeNull();
        days.ArchiveLandedAfter.ShouldBe(TimeSpan.FromDays(7));
        days.Get("archive-landed-after").ShouldBe(["7d"]);
        NodeSettings.With(new NodeSettings(), "archive-landed-after", ["12h"]).Settings.ShouldNotBeNull().ArchiveLandedAfter.ShouldBe(TimeSpan.FromHours(12));
        NodeSettings.With(new NodeSettings(), "archive-landed-after", ["30"]).Error.ShouldNotBeNull();

        var off = NodeSettings.With(new NodeSettings(), "archive-landed-after", ["off"]).Settings.ShouldNotBeNull();
        off.Get("archive-landed-after").ShouldBe(["off"]);
        new RoleModels(off).ArchiveLandedAfter.ShouldBeNull();
        new RoleModels(days).ArchiveLandedAfter.ShouldBe(TimeSpan.FromDays(7));

        NodeSettings.With(days, "archive-landed-after", ["default"]).Settings.ShouldNotBeNull().ArchiveLandedAfter.ShouldBeNull();
        NodeSettings.With(new NodeSettings(), "archive-landed-after", ["30m"]).Error.ShouldNotBeNull();
        NodeSettings.With(new NodeSettings(), "archive-landed-after", ["400d"]).Error.ShouldNotBeNull();
        NodeSettings.With(new NodeSettings(), "archive-landed-after", ["soon"]).Error.ShouldNotBeNull();
    }

    [Fact]
    public void TheOpusCapAndTheOneFlightPerRepoModeAreSettingsWithDefaults()
    {
        var none = new RoleModels(null);
        (none.OpusCap, none.OneFlightPerRepo).ShouldBe((3, false));
        var set = NodeSettings.With(NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull(), "one-flight-per-repo", ["on"]).Settings.ShouldNotBeNull();
        var models = new RoleModels(set);
        (models.OpusCap, models.OneFlightPerRepo).ShouldBe((0, true));
        set.Get("opus-cap").ShouldBe(["0"]);
        set.Get("one-flight-per-repo").ShouldBe(["on"]);
        NodeSettings.With(set, "opus-cap", ["default"]).Settings.ShouldNotBeNull().OpusCap.ShouldBeNull();
        NodeSettings.With(set, "one-flight-per-repo", ["default"]).Settings.ShouldNotBeNull().OneFlightPerRepo.ShouldBeNull();
        NodeSettings.With(new NodeSettings(), "opus-cap", ["many"]).Error.ShouldNotBeNull();
        NodeSettings.With(new NodeSettings(), "one-flight-per-repo", ["maybe"]).Error.ShouldBe("one-flight-per-repo takes on or off");
        var file = Path.Combine(_root, NodeSettings.FileName);
        set.Write(file);
        var read = NodeSettings.Read(file);
        (read.OpusCap, read.OneFlightPerRepo).ShouldBe((0, true));
    }

    [Fact]
    public void DefaultOrNothingTakesASettingOut()
    {
        var on = new NodeSettings { Lan = true, Machine = "DE1" };

        NodeSettings.With(on, "lan", ["default"]).Settings.ShouldBe(new NodeSettings { Machine = "DE1" });
        NodeSettings.With(on, "machine", []).Settings.ShouldBe(new NodeSettings { Lan = true });
        NodeSettings.With(on, "machine", ["de2"]).Settings.ShouldNotBeNull().Machine.ShouldBe("DE2");
        NodeSettings.With(on, "repo-roots", [Path.Combine(_root, "missing")]).Error.ShouldBe($"{Path.Combine(_root, "missing")} is not a folder on this machine");
    }

    [Fact]
    public void TheCommandLineWinsOverTheFileAndTheFileOverTheDefaults()
    {
        var saved = new NodeSettings { Lan = true, Machine = "DE1", UpdateChannel = UpdateChannel.Beta, MaxJobs = 4 };
        var commandLine = new NodeOptions("/tmp/n.sock", _root, MachinePrefix: "SE1", MaxJobs: 1, UpdatePolicy: UpdatePolicy.Auto);

        var options = saved.Over(commandLine, new HashSet<string> { NodeSettings.MachineKey });

        options.ShouldSatisfyAllConditions(
            o => o.Machine.ShouldBe("SE1"),
            o => o.Lan.ShouldBeTrue(),
            o => o.UpdateChannel.ShouldBe(UpdateChannel.Beta),
            o => o.MaxJobs.ShouldBe(4),
            o => o.UpdatePolicy.ShouldBe(UpdatePolicy.Auto),
            o => o.Saved.ShouldBe(saved),
            o => o.CommandLineKeys.ShouldNotBeNull().ShouldContain(NodeSettings.MachineKey));
    }

    /// <summary>PIL802: a node with nothing saved has job-plane-output off (planes build on the packages) and the page says off (default); a saved on or off is in force at once.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task JobPlaneOutputIsOffByDefaultAndASetIsInForceAtOnce()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var runner = node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();

        // Off by default since planes build on the packages (PIL802).
        runner.PlaneOutput.ShouldBeFalse();
        (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.Single(s => s.Key == NodeSettings.JobPlaneOutputKey).ShouldSatisfyAllConditions(
            s => s.Value.ShouldBe("off"), s => s.Saved.ShouldBeNull(), s => s.Source.ShouldBe(SettingSources.Default), s => s.Pending.ShouldBeFalse(),
            s => s.Choices.ShouldBe(["on", "off"]), s => s.Detail.ShouldContain("Off by default"));

        var first = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["job-plane-output", "on"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        first.Way.ShouldNotBeNull().ShouldStartWith("job-plane-output saved as on, and in force now");
        runner.PlaneOutput.ShouldBeTrue();

        var off = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["job-plane-output", "off"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        off.Way.ShouldNotBeNull().ShouldStartWith("job-plane-output saved as off, and in force now");
        runner.PlaneOutput.ShouldBeFalse();
        NodeSettings.Read(node.Options.SettingsFile).JobPlaneOutput.ShouldBe(false);
        (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.Single(s => s.Key == NodeSettings.JobPlaneOutputKey).ShouldSatisfyAllConditions(
            s => s.Value.ShouldBe("off"), s => s.Saved.ShouldBe("off"), s => s.Source.ShouldBe(SettingSources.File), s => s.Pending.ShouldBeFalse());

        var on = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["job-plane-output", "on"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        on.Way.ShouldNotBeNull().ShouldStartWith("job-plane-output saved as on, and in force now");
        runner.PlaneOutput.ShouldBeTrue();
    }

    /// <summary>PIL1396: a node with nothing saved holds the heavy-memory floor at 4 GB; a set is in force at once and saved.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task HeavyMemoryDefaultsToFourGigabytesAndASetIsInForceAtOnce()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var runner = node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        runner.HeavyMemoryFloor.ShouldBe(4L << 30);

        var set = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["heavy-memory", "8"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        set.Way.ShouldNotBeNull().ShouldStartWith("heavy-memory saved as 8, and in force now");
        runner.HeavyMemoryFloor.ShouldBe(8L << 30);
        NodeSettings.Read(node.Options.SettingsFile).HeavyMemoryGigabytes.ShouldBe(8);
        (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.Single(s => s.Key == NodeSettings.HeavyMemoryKey).Saved.ShouldNotBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task SettingTheLanPortSaysTheFirewallRuleFollowsOnSetup()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the firewall rule is Windows only");
        await using var node = await NodeHarness.StartAsync(Ct);

        var result = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["lan-port", "47801"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();

        result.Ok.ShouldBeTrue();
        result.Way.ShouldNotBeNull().ShouldContain("pilot-node setup");
    }

    /// <summary>
    /// designer-keep reaches the node's own designers through its wiring, not only when a test sets <c>Designers.Keep</c>: a saved value is in
    /// force at the next sweep (#1162 R1.8).
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task DesignerKeepSetOnTheNodeIsTheKeepItsDesignersUse()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var designers = node.App.Services.GetRequiredService<Pilot.Node.Designs.Designers>();
        designers.Keep().ShouldBe(TimeSpan.FromMinutes(NodeSettings.DefaultDesignerKeep));

        var set = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [NodeSettings.DesignerKeepKey, "45"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();

        set.Ok.ShouldBeTrue(set.Error);
        designers.Keep().ShouldBe(TimeSpan.FromMinutes(45));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task SetSavesASettingAndThePageShowsItSavedForTheNextStart()
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        var result = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["update-channel", "beta"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();

        result.Ok.ShouldBeTrue();
        // A test host is not pilot-node, so it does not restart itself: the change waits for the next start.
        result.Way.ShouldNotBeNull().ShouldStartWith("saved; it applies at the node's next start");
        NodeSettings.Read(node.Options.SettingsFile).UpdateChannel.ShouldBe(UpdateChannel.Beta);
        var page = (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull();
        var channel = page.Settings.Single(s => s.Key == NodeSettings.UpdateChannelKey);
        (channel.Value, channel.Saved, channel.Pending, channel.Source).ShouldBe(("stable", "beta", true, SettingSources.Default));
        channel.Choices.ShouldBe(["stable", "beta"]);
        page.Settings.Select(s => s.Key).ShouldBe(NodeSettings.Keys.OrderBy(k => SettingGroups.Order(NodeSettingsCommands.GroupOf(k))), ignoreOrder: false); // by group, then by the order of the keys (PIL1896)
        // The page carries no checklist: it has its own route.
        page.Checks.ShouldBeEmpty();
        (await node.Client.GetSetupChecksAsync(Ct)).Response.ShouldNotBeNull().Checks.Select(c => c.Key).ShouldContain(NodeSetup.AutostartKey);

        // A running job does not hold a restart: the answer is the same with one running (jobs carry on under the next node).
        node.State.PutJob(new JobRow
        {
            Id = "j1", Command = "dotnet test", Cwd = _root, State = JobState.Running, LogPath = Path.Combine(_root, "j1.log"),
            Timeout = TimeSpan.FromHours(1), StartedAt = DateTimeOffset.UtcNow,
        });
        var withJob = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["update-channel", "beta"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        withJob.Way.ShouldNotBeNull().ShouldStartWith("saved; it applies at the node's next start");
        withJob.Way.ShouldNotContain("once no job runs");
        (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Restart.ShouldBeNull();

        // The job limits are in force at once, no restart.
        var jobs = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["max-jobs", "3"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        jobs.Way.ShouldBe("max-jobs saved as 3, and in force now");
        node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>().MaxRunning.ShouldBe(3);
        (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.Single(s => s.Key == NodeSettings.MaxJobsKey).ShouldSatisfyAllConditions(
            s => s.Value.ShouldBe("3"), s => s.Pending.ShouldBeFalse());

        // auto turns the runner's switches on at once, is saved as a string, and shows on the page; a number turns them off again.
        var runner = node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["max-jobs", "auto"], Who = "tests" }, Ct)).Response.ShouldNotBeNull().Way.ShouldBe("max-jobs saved as auto, and in force now");
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["jobs-per-repo", "auto:2"], Who = "tests" }, Ct)).Response.ShouldNotBeNull().Way.ShouldBe("jobs-per-repo saved as auto:2, and in force now");
        (runner.AutoJobs, runner.MaxRunning, runner.AutoJobsPerRepo, runner.JobsPerRepo).ShouldBe((true, JobLimit.MaxJobsAutoCeiling, true, 2));
        var autoPage = (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings;
        (autoPage.Single(s => s.Key == NodeSettings.MaxJobsKey).Value, autoPage.Single(s => s.Key == NodeSettings.JobsPerRepoKey).Value).ShouldBe(("auto", "auto:2"));
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["max-jobs", "2"], Who = "tests" }, Ct)).Response.ShouldNotBeNull().Way.ShouldBe("max-jobs saved as 2, and in force now");
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["jobs-per-repo", "1"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        (runner.AutoJobs, runner.MaxRunning, runner.AutoJobsPerRepo, runner.JobsPerRepo).ShouldBe((false, 2, false, 1));

        var refused = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["max-jobs", "lots"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        refused.Error.ShouldBe("max-jobs takes a number, 1 to 64, auto, or auto:<n> for a ceiling of n, 1 to 64");
        // The job priority is in force at once, is read back, is refused when bad, and is on the page with its label and choices.
        var priority = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["job-priority", "idle"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        priority.Way.ShouldNotBeNull().ShouldStartWith("job-priority saved as idle, and in force now");
        node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>().Priority.ShouldBe(Pilot.Node.Flights.JobPriority.Idle);
        NodeSettings.Read(node.Options.SettingsFile).JobPriority.ShouldBe(Pilot.Node.Flights.JobPriority.Idle);
        (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.Single(s => s.Key == NodeSettings.JobPriorityKey).ShouldSatisfyAllConditions(
            s => s.Value.ShouldBe("idle"), s => s.Saved.ShouldBe("idle"), s => s.Label.ShouldBe("Job priority"),
            s => s.Choices.ShouldBe(["below-normal", "idle", "normal"]), s => s.Pending.ShouldBeFalse());
        var badPriority = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["job-priority", "high"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        badPriority.Error.ShouldBe("job-priority takes below-normal, idle, normal");

        var watchtower = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["lan", "on"], Who = $"{node.Options.Machine.ToLowerInvariant()}-watchtower" }, Ct)).Response.ShouldNotBeNull();
        watchtower.Error.ShouldNotBeNull().ShouldContain("is the controller's");
    }

    // The settings commands over a node's own parts, with a setup whose every program run is counted, and a clock a test moves.
    private (NodeSettingsCommands Commands, Func<int> Runs, Pilot.Node.Tests.Sessions.ManualTime Time) CountingSettings(NodeHarness node, Func<string, IReadOnlyList<string>, TimeSpan, (int Exit, string Output)>? run = null)
    {
        var runs = 0;
        var time = new Pilot.Node.Tests.Sessions.ManualTime(new DateTimeOffset(2026, 10, 27, 9, 0, 0, TimeSpan.Zero));
        var setup = new NodeSetup(node.Options, Path.Combine(_root, "pilot-node.exe"), _root)
        {
            Run = (program, args, budget) =>
            {
                Interlocked.Increment(ref runs);
                return run?.Invoke(program, args, budget) ?? (1, "");
            },
        };
        var services = node.App.Services;
        var commands = new NodeSettingsCommands(node.Options, node.State, services.GetRequiredService<NodeRestarter>(), setup, time,
            services.GetRequiredService<Pilot.Node.Flights.JobRunner>(), services.GetRequiredService<RoleModels>(), FakeSignIn.None);
        return (commands, () => Volatile.Read(ref runs), time);
    }

    /// <summary><c>setup node trust [folder]</c> (PIL191): the folder is recorded as given, none keeps the watchtower folder, and a folder the node starts no session in is refused.</summary>
    [Fact]
    public async Task SetupNodeTrustTakesAFolderAndRefusesOneTheNodeStartsNoSessionIn()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var checkout = Directory.CreateDirectory(Path.Combine(_root, "checkout")).FullName;
        var claudeJson = Path.Combine(_root, "trust-test.claude.json");
        File.WriteAllText(claudeJson, """{ "projects": { } }""");
        var setup = new NodeSetup(node.Options, Path.Combine(_root, "pilot-node.exe"), _root)
        {
            Run = (_, _, _) => (1, ""),
            Trust = new Pilot.Node.Sessions.ClaudeTrust(claudeJson),
            OpenWindow = (_, _) => false,
            IsRepoCheckout = folder => string.Equals(Path.TrimEndingDirectorySeparator(folder), checkout, StringComparison.OrdinalIgnoreCase),
        };
        var services = node.App.Services;
        var commands = new NodeSettingsCommands(node.Options, node.State, services.GetRequiredService<NodeRestarter>(), setup, TimeProvider.System,
            services.GetRequiredService<Pilot.Node.Flights.JobRunner>(), services.GetRequiredService<RoleModels>(), FakeSignIn.None);
        Task<CommandResult> Trust(params string[] args) => commands.SetupAsync(new CommandRequest { Verb = Verbs.Setup, Target = Verbs.NodeTarget, Args = ["trust", .. args], Who = "tests" }, Ct);

        (await Trust(checkout)).Error.ShouldBeNull();
        setup.Trusted(checkout).ShouldNotBeNull();

        var stranger = Path.Combine(_root, "stranger");
        (await Trust(stranger)).Error.ShouldNotBeNull().ShouldContain("not a folder the node starts a session in");
        setup.Trusted(stranger).ShouldBeNull();

        (await Trust()).Error.ShouldBeNull();
        setup.Trusted(node.Options.WatchtowerFolder).ShouldNotBeNull();
    }

    /// <summary>
    /// user-skills is applied live, so the setup check follows the file, never the node's start-time snapshot (options.Saved):
    /// the review of #849 found the checklist offering "Install skills" right after set node user-skills off had taken them out.
    /// </summary>
    [Fact]
    public async Task UserSkillsSetLiveIsWhatTheSetupCheckReads()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var skills = Path.Combine(_root, "skills");
        var setup = new NodeSetup(node.Options, Path.Combine(_root, "pilot-node.exe"), _root)
        {
            Run = (_, _, _) => (1, ""),
            SkillsFolder = skills,
            CarriedSkills = () => [new UserSkills.Skill("demo", new Dictionary<string, byte[]> { ["SKILL.md"] = "v1"u8.ToArray() })],
        };
        var services = node.App.Services;
        var commands = new NodeSettingsCommands(node.Options, node.State, services.GetRequiredService<NodeRestarter>(), setup, TimeProvider.System,
            services.GetRequiredService<Pilot.Node.Flights.JobRunner>(), services.GetRequiredService<RoleModels>(), FakeSignIn.None);
        SetupCheck Check() => setup.Checks().Single(c => c.Key == NodeSetup.UserSkillsKey);
        CommandResult Set(string value) => commands.Set(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [NodeSettings.UserSkillsKey, value], Who = "tests" });

        Set("on").Error.ShouldBeNull();
        Directory.Exists(Path.Combine(skills, "demo")).ShouldBeTrue();
        (Check().Ok, Check().Fix).ShouldBe((true, null));

        Set("off").Error.ShouldBeNull();
        Directory.Exists(Path.Combine(skills, "demo")).ShouldBeFalse();
        var off = Check();
        (off.Ok, off.Optional, off.Fix).ShouldBe((false, true, "Turn on"));
        off.Line.ShouldContain("off");

        Set("on").Error.ShouldBeNull();
        (Check().Ok, Check().Fix).ShouldBe((true, null));
    }

    [Fact]
    public async Task TheSettingsPageRunsNoSetupCheck()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var (commands, runs, _) = CountingSettings(node);

        var page = await commands.PageAsync(Ct);

        page.Settings.Select(s => s.Key).ShouldBe(NodeSettings.Keys.OrderBy(k => SettingGroups.Order(NodeSettingsCommands.GroupOf(k))), ignoreOrder: false); // by group, then by the order of the keys (PIL1896)
        page.Checks.ShouldBeEmpty();
        runs().ShouldBe(0);
    }

    [Fact]
    public async Task TheChecksRouteAnswersFromItsCacheWithTheTimeMeasuredAndRunsAgainOnRefreshOrAge()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        // Where reading a check runs a program (gh, and netsh on Windows), it is counted.
        var (commands, runs, time) = CountingSettings(node);
        var measuredAt = time.GetUtcNow();

        var first = await commands.SetupChecksAsync(refresh: false, Ct);
        var afterFirst = runs();
        first.CheckedAt.ShouldBe(measuredAt);
        first.Checks.Select(c => c.Key).ShouldContain(NodeSetup.GhKey);
        first.Checks.Single(c => c.Key == NodeSetup.GhKey).Runs.ShouldBe("runs gh, which asks GitHub");
        first.Checks.Single(c => c.Key == NodeSetup.AutostartKey).Runs.ShouldBeNull();
        afterFirst.ShouldBeGreaterThan(0);

        // Looked at again within the cache age: the same answer, measured then, with nothing run.
        time.Advance(TimeSpan.FromSeconds(3));
        var cached = await commands.SetupChecksAsync(refresh: false, Ct);
        cached.CheckedAt.ShouldBe(measuredAt);
        runs().ShouldBe(afterFirst);

        // A refresh runs them again and says when.
        var refreshed = await commands.SetupChecksAsync(refresh: true, Ct);
        refreshed.CheckedAt.ShouldBe(measuredAt.AddSeconds(3));
        runs().ShouldBe(afterFirst * 2);

        // Older than the cache age: run again without being asked.
        time.Advance(TimeSpan.FromSeconds(11));
        (await commands.SetupChecksAsync(refresh: false, Ct)).CheckedAt.ShouldBe(measuredAt.AddSeconds(14));
        runs().ShouldBe(afterFirst * 3);
    }

    [Fact]
    public async Task TheHeldChecksAreThoseOfTheLastMeasurementWithNothingRunAndAfterARestartToo()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var (commands, runs, time) = CountingSettings(node);
        commands.HeldChecks().Checks.ShouldBeEmpty("this node never measured them");
        runs().ShouldBe(0);

        var measured = await commands.SetupChecksAsync(refresh: false, Ct);
        var after = runs();
        time.Advance(TimeSpan.FromHours(3));
        var held = commands.HeldChecks();
        held.CheckedAt.ShouldBe(measured.CheckedAt);
        held.Checks.Select(c => (c.Key, c.Line)).ShouldBe(measured.Checks.Select(c => (c.Key, c.Line)));
        runs().ShouldBe(after);

        // Another start on the same data folder.
        var (restarted, runsThen, _) = CountingSettings(node);
        restarted.HeldChecks().ShouldSatisfyAllConditions(h => h.CheckedAt.ShouldBe(measured.CheckedAt), h => h.Checks.Select(c => c.Key).ShouldBe(measured.Checks.Select(c => c.Key)));
        runsThen().ShouldBe(0);

        // A file that is cut short is none.
        await File.WriteAllTextAsync(Path.Combine(node.Options.DataFolder, "setup-checks.json"), "{ \"checks\": [", Ct);
        CountingSettings(node).Commands.HeldChecks().Checks.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheChecksRouteAnswersOverTheWire()
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        var before = DateTimeOffset.UtcNow;
        var checks = (await node.Client.GetSetupChecksAsync(Ct)).Response.ShouldNotBeNull();
        checks.CheckedAt.ShouldBeGreaterThanOrEqualTo(before.AddSeconds(-1));
        checks.Checks.Select(c => c.Key).ShouldContain(NodeSetup.UsageKey);
        (await node.Client.GetHeldSetupChecksAsync(Ct)).Response.ShouldNotBeNull().ShouldSatisfyAllConditions(h => h.CheckedAt.ShouldBe(checks.CheckedAt), h => h.Checks.Length.ShouldBe(checks.Checks.Length));

        // The CLI and the pages that show both read the page with the checks filled in from their route.
        var both = (await node.Client.GetSettingsWithChecksAsync(Ct)).Response.ShouldNotBeNull();
        both.Checks.Select(c => c.Key).ShouldBe(checks.Checks.Select(c => c.Key));
        both.Settings.Select(s => s.Key).ShouldBe(NodeSettings.Keys.OrderBy(k => SettingGroups.Order(NodeSettingsCommands.GroupOf(k))), ignoreOrder: false); // by group, then by the order of the keys (PIL1896)
    }

    [Fact]
    public async Task SetNodeAnswersWithTheChangedSettingsNewRow()
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        // Pending until the node restarts: the row says what the file holds, and what the node runs with.
        var channel = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["update-channel", "beta"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        channel.Setting.ShouldNotBeNull().ShouldSatisfyAllConditions(
            s => s.Key.ShouldBe(NodeSettings.UpdateChannelKey),
            s => s.Saved.ShouldBe("beta"),
            s => s.Value.ShouldBe("stable"),
            s => s.Pending.ShouldBeTrue());

        // A live setting: the row is read after it is applied, so its running value is the new one.
        var jobs = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["max-jobs", "3"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        jobs.Setting.ShouldNotBeNull().ShouldSatisfyAllConditions(
            s => s.Key.ShouldBe(NodeSettings.MaxJobsKey),
            s => s.Value.ShouldBe("3"),
            s => s.Saved.ShouldBe("3"),
            s => s.Pending.ShouldBeFalse());
        var maintenance = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["maintenance", "on"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        maintenance.Setting.ShouldNotBeNull().Value.ShouldBe("on");

        // The row is the page's own row for it.
        var page = (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull();
        var onPage = page.Settings.Single(s => s.Key == NodeSettings.MaxJobsKey);
        var answered = jobs.Setting.ShouldNotBeNull();
        (answered.Key, answered.Label, answered.Value, answered.Saved, answered.Source, answered.Pending).ShouldBe((onPage.Key, onPage.Label, onPage.Value, onPage.Saved, onPage.Source, onPage.Pending));
        answered.Choices.ShouldBe(onPage.Choices);

        // A refusal carries none.
        var refused = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["max-jobs", "lots"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        refused.Setting.ShouldBeNull();
    }

    private static string FirewallRule(string name, string protocol, int port, string profiles = "Private,Domain", string program = "Any", string enabled = "Yes") =>
        $"\r\nRule Name:                            {name}\r\n----------\r\nEnabled:                              {enabled}\r\nDirection:                            In\r\nProfiles:                             {profiles}\r\n"
        + $"Program:                              {program}\r\nAction:                               Allow\r\nProtocol:                             {protocol}\r\nLocalPort:                            {port}\r\n\r\n";

    private NodeSetup FirewallSetup(Func<string, string?> netshFor, bool lan = true, int port = 47731, bool localOnly = false) =>
        new(new NodeOptions("/tmp/n.sock", _root, Lan: lan, LanPort: port, LocalOnly: localOnly), Path.Combine(_root, "pilot-node.exe"), _root)
        {
            Run = (_, args, _) => netshFor(args.First(a => a.StartsWith("name=", StringComparison.Ordinal))[5..]) is { } text ? (0, text) : (1, ""),
        };

    [Fact]
    public void TheFirewallCheckReadsBothPortRulesAndSaysWhatIsWrong()
    {
        var discovery = LAN.Lib.LanProtocol.DiscoveryPort;
        string? udp = null, tcp = null;
        var setup = FirewallSetup(name => name == NodeSetup.DiscoveryRule ? udp : tcp);

        setup.FirewallAllows().Line.ShouldContain($"no rule {NodeSetup.DiscoveryRule}");
        setup.FirewallAllows().Allows.ShouldBeFalse();

        udp = FirewallRule(NodeSetup.DiscoveryRule, "UDP", discovery);
        tcp = FirewallRule(NodeSetup.NodeRule, "TCP", 47731);
        setup.FirewallAllows().ShouldBe((true, $"rules pilot2 LAN discovery and pilot2 node allow UDP {discovery} and TCP 47731 in, on Private and Domain networks"));

        // A rule of an earlier install's, named for a program.
        tcp = FirewallRule(NodeSetup.NodeRule, "TCP", 47731, program: @"C:\old\pilot-node.exe");
        var named = setup.FirewallAllows();
        named.Allows.ShouldBeFalse();
        named.Line.ShouldContain("names a program");

        // The Public profile.
        tcp = FirewallRule(NodeSetup.NodeRule, "TCP", 47731, profiles: "Private,Domain,Public");
        setup.FirewallAllows().Line.ShouldContain("includes the Public profile");
    }

    [Fact]
    public void ARuleWithAnotherPortThanTheNodesReadsNotOkNamingBoth()
    {
        var udp = FirewallRule(NodeSetup.DiscoveryRule, "UDP", LAN.Lib.LanProtocol.DiscoveryPort);
        var setup = FirewallSetup(name => name == NodeSetup.DiscoveryRule ? udp : FirewallRule(NodeSetup.NodeRule, "TCP", 47000), port: 47731);
        var (ok, line) = setup.FirewallAllows();
        ok.ShouldBeFalse();
        line.ShouldContain("port 47000, wanted 47731");
    }

    [Fact]
    public void ADisabledRuleReadsNotOk()
    {
        var udp = FirewallRule(NodeSetup.DiscoveryRule, "UDP", LAN.Lib.LanProtocol.DiscoveryPort, enabled: "No");
        var setup = FirewallSetup(name => name == NodeSetup.DiscoveryRule ? udp : FirewallRule(NodeSetup.NodeRule, "TCP", 47731));
        setup.FirewallAllows().Line.ShouldContain("disabled");
    }

    [Fact]
    public async Task TheFirewallFixDeletesTheOldRulesAndAddsTheTwoPortRulesWithNoProgramOrPublic()
    {
        string? elevated = null;
        var setup = new NodeSetup(new NodeOptions("/tmp/n.sock", _root, Lan: true, LanPort: 47800), Path.Combine(_root, "pilot-node.exe"), _root)
        {
            Run = (_, _, _) => (1, ""),
            RunElevated = (_, args) => { elevated = ElevatedScriptTests.TextOf(args); return true; },
        };

        var script = setup.FirewallScript().ShouldNotBeNull();
        script.ShouldBe(string.Join('\n',
            "netsh advfirewall firewall delete rule name=pilot-node | Out-Null",
            "netsh advfirewall firewall delete rule name=\"pilot2 LAN discovery\" | Out-Null",
            "netsh advfirewall firewall delete rule name=\"pilot2 node\" | Out-Null",
            $"netsh --% advfirewall firewall add rule name=\"pilot2 LAN discovery\" dir=in action=allow protocol=UDP localport={LAN.Lib.LanProtocol.DiscoveryPort} profile=private,domain enable=yes",
            "netsh --% advfirewall firewall add rule name=\"pilot2 node\" dir=in action=allow protocol=TCP localport=47800 profile=private,domain enable=yes"));
        script.ShouldNotContain("program=");
        script.ShouldNotContain("public");
        script.ShouldNotContain("-EncodedCommand");

        Assert.SkipUnless(OperatingSystem.IsWindows(), "the node makes a firewall rule on Windows only");
        // Still not right afterwards (the fake Run finds no rules), but the script went to the one elevated run.
        (await setup.FixAsync(NodeSetup.FirewallKey, Ct)).ShouldBe("the rules are still not right");
        elevated.ShouldNotBeNull().ShouldContain("add rule name=\"pilot2 node\"");
    }

    [Fact]
    public async Task ALocalOnlyNodeOrOneWithTheLanOffMakesNoRuleAndElevatesNothing()
    {
        var elevations = 0;
        foreach (var options in new[]
        {
            new NodeOptions("/tmp/n.sock", _root, Lan: true, LocalOnly: true),
            new NodeOptions("/tmp/n.sock", _root, Lan: false),
        })
        {
            var setup = new NodeSetup(options, Path.Combine(_root, "pilot-node.exe"), _root)
            {
                Run = (_, _, _) => throw new InvalidOperationException("netsh must not run"),
                RunElevated = (_, _) => { elevations++; return true; },
            };
            setup.FirewallScript().ShouldBeNull();
            var (ok, line) = setup.FirewallAllows();
            ok.ShouldBeTrue();
            line.ShouldContain("needs no firewall rule");
            if (OperatingSystem.IsWindows())
            {
                (await setup.FixAsync(NodeSetup.FirewallKey, Ct)).ShouldNotBeNull().ShouldContain("needs no firewall rule");
            }
        }
        elevations.ShouldBe(0);
    }

    /// <summary>
    /// <c>setup --check</c> over a setup on fakes, with the LAN on and netsh finding both port rules missing and one leftover rule: the
    /// checklist says so, and nothing is written, elevated or opened. On the real setup this test ran netsh three times, pwsh, gh and dotnet, and took 31 s
    /// on the Windows runner; the guard now fails a unit test that reaches any of them.
    /// </summary>
    [Fact]
    public async Task SetupCheckChangesNothingAndAsksForNoElevation()
    {
        var data = Path.Combine(_root, "check-data");
        Directory.CreateDirectory(data);
        // The LAN on, so the firewall check is wanted and finds what a full setup would elevate for.
        var settingsFile = NodeSettings.PathIn(data);
        new NodeSettings { Lan = true }.Write(settingsFile);
        var saved = File.ReadAllText(settingsFile);
        var leftover = Path.Combine(data, "jobs", "j1", "pilot-node.exe");
        var claudeSettings = Path.Combine(_root, ".claude", "settings.json");
        var skills = Path.Combine(_root, "skills");
        var runs = new List<string>();
        var elevations = 0;
        var windows = 0;
        NodeSetup? made = null;
        NodeSetup SetupFor(NodeOptions options) => made = new NodeSetup(options, Path.Combine(_root, "pilot-node.exe"), _root)
        {
            SettingsFile = claudeSettings,
            SkillsFolder = skills,
            MachineFolder = Path.Combine(_root, "home"),
            FindRunawayAgent = () => null,
            AutostartEntry = () => null,
            UnitText = () => null,
            ShortcutToken = () => null,
            DefenderFolders = () => [],
            ProgramExists = _ => false,
            Run = (program, args, _) =>
            {
                lock (runs)
                {
                    runs.Add($"{program} {string.Join(' ', args)}");
                }
                return program == "netsh" && args.Contains("name=all")
                    ? (0, $"Rule Name:                            pilot-node\r\n----------\r\nEnabled:                              Yes\r\nDirection:                            In\r\nProfiles:                             Private\r\nProgram:                              {leftover}\r\nAction:                               Allow\r\n\r\n")
                    : (1, "No rules match the specified criteria.");
            },
            RunElevated = (_, _) => { Interlocked.Increment(ref elevations); return true; },
            OpenWindow = (_, _) => { Interlocked.Increment(ref windows); return true; },
        };

        var output = new StringWriter();
        var code = await NodeSetupCommand.RunAsync(Path.Combine(_root, "n.sock"), data, null, null, null, true, Path.Combine(_root, "pilot-node.exe"),
            output, TextWriter.Null, Ct, checkOnly: true, setupFor: (options, _) => SetupFor(options), shared: false);

        code.ShouldBe(0);
        made.ShouldNotBeNull("--check reads the checklist through the setup it was given");
        var text = output.ToString();
        text.ShouldContain("nothing changed");
        if (OperatingSystem.IsWindows())
        {
            text.ShouldContain($"no rule {NodeSetup.DiscoveryRule}");
            text.ShouldContain("1 firewall rules for programs that no longer exist (worktree builds)");
        }
        // Every program it ran only reads: netsh's show, gh's status and version, dotnet's SDK list and pwsh's Defender query.
        runs.ShouldNotBeEmpty();
        runs.ShouldAllBe(r => r.StartsWith("netsh advfirewall firewall show rule ") || r.StartsWith("gh auth status") || r == "gh --version" || r == "dotnet --list-sdks" || r.StartsWith("pwsh -NoLogo -NoProfile -NonInteractive -EncodedCommand "));
        (elevations, windows).ShouldBe((0, 0));
        File.ReadAllText(settingsFile).ShouldBe(saved, "--check writes no settings");
        File.Exists(claudeSettings).ShouldBeFalse("--check installs no hooks");
        Directory.Exists(skills).ShouldBeFalse("--check installs no skills");
    }

    /// <summary>
    /// <c>pilot-node setup</c> itself (#1811): it builds its options with the default hooks port, so it writes HTTP hooks, not
    /// the <c>pilot-node hook</c> command on every event, and its own <c>--check</c> then passes for hooks and the merge guard.
    /// The whole setup runs, its start-at-logon step included, so the setup is on fake Run values with the Run key applying on every
    /// OS and no node started now: on the real ones this test wrote the person's HKCU Run value on Windows, and on Linux a systemd
    /// unit, systemctl and a 15 s wait for a node that never answered.
    /// </summary>
    [Fact]
    public async Task SetupWritesHttpHooksAndItsCheckPassesAfterwards()
    {
        var data = Path.Combine(_root, "http-data");
        Directory.CreateDirectory(data);
        var claudeSettings = Path.Combine(_root, ".claude", "http-settings.json");
        new NodeSettings { ShortcutToken = "the-token" }.Write(NodeSettings.PathIn(data));
        var runs = new AutostartTests.FakeRuns();
        NodeSetup SetupFor(NodeOptions options) => new(options, Path.Combine(_root, "pilot-node.exe"), _root)
        {
            SettingsFile = claudeSettings,
            SkillsFolder = Path.Combine(_root, "http-skills"),
            MachineFolder = Path.Combine(_root, "home"),
            FindRunawayAgent = () => null,
            AutostartEntry = () => null,
            Runs = runs,
            RunKeyApplies = true,
            StartsNodeNow = false,
            BuddyBesideNode = () => null,
            UnitText = () => null,
            ShortcutToken = () => null,
            DefenderFolders = () => [],
            ProgramExists = _ => false,
            Run = (_, _, _) => (1, ""),
            RunElevated = (_, _) => true,
            OpenWindow = (_, _) => true,
        };

        var output = new StringWriter();
        var code = await NodeSetupCommand.RunAsync(Path.Combine(_root, "n.sock"), data, null, null, null, true, Path.Combine(_root, "pilot-node.exe"),
            output, TextWriter.Null, Ct, setupFor: (options, _) => SetupFor(options), shared: false);

        code.ShouldBe(0);
        output.ToString().ShouldContain("shortcut-token set", customMessage: "a saved secret is said to be there, never what it is");
        output.ToString().ShouldNotContain("the-token");
        string.Join(", ", runs.Values.Keys).ShouldBe(Autostart.Name, "the start at logon went to the fake Run values, and only the node's");
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(claudeSettings)).ShouldNotBeNull()["hooks"].ShouldNotBeNull().AsObject();
        var commands = root.SelectMany(e => e.Value.ShouldNotBeNull().AsArray().SelectMany(m => m.ShouldNotBeNull()["hooks"].ShouldNotBeNull().AsArray()))
            .Where(h => h.ShouldNotBeNull()["type"].ShouldNotBeNull().GetValue<string>() == "command").ToList();
        commands.Count.ShouldBe(1, "only SessionStart keeps the pilot-node hook command");
        root["SessionStart"].ShouldNotBeNull().ToJsonString().ShouldContain("\"command\"");
        root.ToJsonString().ShouldContain(NodeWire.HooksRoute);
        root.ToJsonString().ShouldContain(NodeWire.HooksGuardRoute);

        var checks = SetupFor(new NodeOptions(Path.Combine(_root, "n.sock"), data, HooksPort: NodeWire.DefaultHooksPort)).Checks();
        foreach (var key in new[] { NodeSetup.HooksKey, NodeSetup.MergeGuardKey })
        {
            checks.Single(c => c.Key == key).Ok.ShouldBeTrue(key);
        }
    }

    [Fact]
    public void TheWatchtowerFolderIsTrustedByItsOwnRecordNotByAFolderAbove()
    {
        var profile = Directory.CreateDirectory(Path.Combine(_root, ".claude")).FullName;
        var watchtower = Directory.CreateDirectory(Path.Combine(_root, "data", "watchtower")).FullName;
        var setup = new NodeSetup(new NodeOptions("/tmp/n.sock", _root), "pilot-node", profile);
        string Key(string path) => path.Replace('\\', '/');

        setup.Trusted(watchtower).ShouldBeNull();
        // As SE1's file has it: the folder above trusted, the watchtower's own record not. Claude Code goes by the folder's
        // own record, so setup still has the watchtower's trust to give.
        File.WriteAllText(Path.Combine(_root, ".claude.json"), $$"""{ "projects": { "{{Key(watchtower)}}": { "hasTrustDialogAccepted": false }, "{{Key(_root)}}": { "hasTrustDialogAccepted": true } } }""");
        setup.Trusted(watchtower).ShouldBeNull();
        File.WriteAllText(Path.Combine(_root, ".claude.json"), $$"""{ "projects": { "{{Key(watchtower)}}": { "hasTrustDialogAccepted": true } } }""");
        setup.Trusted(watchtower).ShouldBe(watchtower);
    }

    [Fact]
    public void EachRoleHasItsRangeAndTheDefaultPairIsWhatASessionStartsOn()
    {
        var defaults = new RoleModels(null);
        RoleModels.Roles.Select(defaults.Model).ShouldBe(["sonnet", "sonnet", "opus", "opus", "opus", "opus"]);
        // Every role leaves the effort to Claude Code except the watchtower, which always starts at an effort inside its range (#1654).
        RoleModels.Roles.Where(r => r != RoleModels.Watchtower).Select(defaults.Effort).ShouldAllBe(e => e == null);
        defaults.Effort(RoleModels.Watchtower).ShouldBe(RoleModels.DefaultWatchtowerEffort);
        // What the settings page shows is what a session starts at.
        RoleModels.BuiltIn(RoleModels.Watchtower).Default.Effort.ShouldBe(defaults.Effort(RoleModels.Watchtower));
        RoleModels.Unset.Model(RoleModels.Worker).ShouldBeNull();

        var saved = NodeSettings.With(new NodeSettings(), "worker-range", ["opus"]).Settings.ShouldNotBeNull();
        saved = NodeSettings.With(saved, "watchtower-range", ["sonnet", "sonnet-high"]).Settings.ShouldNotBeNull();
        saved = NodeSettings.With(saved, "reviewer-range", ["opus-medium..opus-xhigh"]).Settings.ShouldNotBeNull();
        var chosen = new RoleModels(saved);
        (chosen.Model(RoleModels.Worker), chosen.Model(RoleModels.Watchtower), chosen.Effort(RoleModels.Reviewer)).ShouldBe(("opus", "sonnet", "medium"));

        var file = Path.Combine(_root, NodeSettings.FileName);
        saved.Write(file);
        NodeSettings.Read(file).Get("worker-range").ShouldBe(["opus..opus"]);
        NodeSettings.With(saved, "worker-range", ["Opus 5"]).Error.ShouldNotBeNull().ShouldStartWith("worker-range takes pairs");
        NodeSettings.With(saved, "planner-range", ["opus-huge"]).Error.ShouldNotBeNull().ShouldStartWith("planner-range takes pairs");
    }

    [Fact]
    public async Task ARolesRangeIsInForceForItsNextSessionWithNoRestart()
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        var result = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["worker-range", "opus-low..opus-high"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();

        result.Way.ShouldBe("worker-range saved as opus-low..opus-high; the next session of that kind starts with it");
        node.App.Services.GetRequiredService<RoleModels>().Model(RoleModels.Worker).ShouldBe("opus");
        var page = (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull();
        page.Settings.Single(s => s.Key == "worker-range").ShouldSatisfyAllConditions(s => s.Value.ShouldBe("opus-low..opus-high"), s => s.Source.ShouldBe(SettingSources.ThisNode), s => s.Pending.ShouldBeFalse());
        page.Settings.Single(s => s.Key == "planner-range").ShouldSatisfyAllConditions(s => s.Value.ShouldBe("opus..opus-high"), s => s.Source.ShouldBe(SettingSources.BuiltIn));
        page.Settings.Single(s => s.Key == "watchtower-range").Value.ShouldBe("sonnet-medium..sonnet-high");
    }

    [Fact]
    public void ADeepReviewRunsOnTheReviewersMaxAndNeverOnEffortMax()
    {
        var range = new RoleModels(new NodeSettings { Roles = new Dictionary<string, string> { ["reviewer-range"] = "sonnet-high..opus-medium" } });
        (range.ReviewerModel(ReviewDepth.Deep), range.ReviewerEffort(ReviewDepth.Deep)).ShouldBe(("opus", "medium"));
        (range.ReviewerModel(ReviewDepth.Standard), range.ReviewerEffort(ReviewDepth.Standard)).ShouldBe(("sonnet", "high"));
        NodeSettings.With(new NodeSettings(), "reviewer-range", ["sonnet-high..opus-max"]).Error.ShouldNotBeNull().ShouldContain("effort max");
    }

    [Fact]
    public async Task AFlightsPrIsMergedByRebaseUnlessTheSettingsSayOtherwise()
    {
        new RoleModels(null).MergeMethod.ShouldBe("rebase");
        RoleModels.Unset.MergeMethod.ShouldBe("squash");
        NodeSettings.With(new NodeSettings(), "merge-method", ["octopus"]).Error.ShouldBe("merge-method takes rebase, squash, merge");
        await using var node = await NodeHarness.StartAsync(Ct);

        var result = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["merge-method", "squash"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();

        result.Way.ShouldBe("merge-method saved as squash; the next merge uses it");
        node.App.Services.GetRequiredService<RoleModels>().MergeMethod.ShouldBe("squash");
        (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.Single(s => s.Key == "merge-method").Choices.ShouldBe(["rebase", "squash", "merge"]);
    }

    [Fact]
    public async Task ToastsTakeAllUrgentOrOffAndAllIsTheDefaultAlsoForANullStoredMember()
    {
        new RoleModels(null).Toasts.ShouldBe("all");
        RoleModels.Unset.Toasts.ShouldBe("all");
        NodeSettings.With(new NodeSettings(), "toasts", ["loud"]).Error.ShouldBe("toasts takes all, urgent, off");
        await using var node = await NodeHarness.StartAsync(Ct);
        var roles = node.App.Services.GetRequiredService<RoleModels>();

        foreach (var mode in new[] { "urgent", "off", "all" })
        {
            var result = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["toasts", mode], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
            result.Error.ShouldBeNull();
            roles.Toasts.ShouldBe(mode);
        }
        var bad = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["toasts", "loud"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        bad.Error.ShouldBe("toasts takes all, urgent, off");
        roles.Toasts.ShouldBe("all");
        (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.Single(s => s.Key == "toasts").Choices.ShouldBe(["all", "urgent", "off"]);
    }

    /// <summary>A repo list keeps every entry through the file: priority-repos was written as its first entry alone, so a second repo was lost on save.</summary>
    [Theory]
    [InlineData("priority-repos")]
    [InlineData("no-auto-merge-repos")]
    [InlineData("sub-task-repos")]
    [InlineData("repo-trackers")]
    public void ARepoListKeepsEveryEntryThroughTheFile(string key)
    {
        var file = Path.Combine(_root, $"{key}.json");
        string[] entries = key == "repo-trackers" ? ["tianwen=github", "pilot=shortcut"] : ["tianwen", "pilot"];
        NodeSettings.With(new NodeSettings(), key, entries).Settings.ShouldNotBeNull().Write(file);

        NodeSettings.Read(file).Get(key).ShouldBe(entries);
    }

    /// <summary>A list entry that names a folder by path must be one, and stands for the folder's name; a repo-trackers entry must be repo=tracker.</summary>
    [Fact]
    public async Task SetRefusesAListEntryThatIsNotAFolderAndTakesAFolderByItsName()
    {
        var clone = Directory.CreateDirectory(Path.Combine(_root, "my-clone")).FullName;
        var missing = Path.Combine(_root, "missing");

        foreach (var key in new[] { "priority-repos", "no-auto-merge-repos", "sub-task-repos" })
        {
            NodeSettings.With(new NodeSettings(), key, ["tianwen", missing]).ShouldBe((null, $"{missing} is not a folder on this machine"));
        }
        NodeSettings.With(new NodeSettings(), "repo-trackers", [$"{missing}=shortcut"]).ShouldBe((null, $"{missing} is not a folder on this machine"));
        NodeSettings.With(new NodeSettings(), "repo-trackers", ["tianwen=jira"]).Error.ShouldNotBeNull().ShouldContain("repo=tracker");
        NodeSettings.With(new NodeSettings(), "repo-trackers", ["tianwen"]).Error.ShouldNotBeNull().ShouldContain("repo=tracker");
        NodeSettings.With(new NodeSettings(), "repo-trackers", [clone]).Error.ShouldNotBeNull().ShouldContain("repo=tracker");

        NodeSettings.With(new NodeSettings(), "no-auto-merge-repos", ["tianwen", clone, "TIANWEN"]).Settings.ShouldNotBeNull().NoAutoMergeRepos.ShouldBe(["tianwen", "my-clone"]);
        NodeSettings.With(new NodeSettings(), "repo-trackers", [$"{clone}=Shortcut"]).Settings.ShouldNotBeNull().RepoTrackers.ShouldBe(["my-clone=shortcut"]);

        // Through the node: the refusal's reason is the reply's, and nothing is written.
        await using var node = await NodeHarness.StartAsync(Ct);
        var refused = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["no-auto-merge-repos", missing], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldBe($"{missing} is not a folder on this machine");
        (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.Single(s => s.Key == "no-auto-merge-repos").Saved.ShouldBeNull();
    }

    /// <summary>sub-task-repos opts repos in to their legs being kept as sub-tasks of the work item: set, shown as a list, and in force at once.</summary>
    [Fact]
    public async Task SubTaskReposIsSetShownAsAListAndInForceAtOnce()
    {
        NodeSettings.With(new NodeSettings(), "sub-task-repos", ["tianwen", "TIANWEN", "bullclip"]).Settings.ShouldNotBeNull().SubTaskRepos.ShouldBe(["tianwen", "bullclip"]);
        NodeSettings.With(new NodeSettings { SubTaskRepos = ["tianwen"] }, "sub-task-repos", ["default"]).Settings.ShouldNotBeNull().SubTaskRepos.ShouldBeNull();

        await using var node = await NodeHarness.StartAsync(Ct);
        var models = node.App.Services.GetRequiredService<RoleModels>();
        models.SubTasks("tianwen").ShouldBeFalse();
        (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.Single(s => s.Key == "sub-task-repos").Many.ShouldBeTrue();

        var saved = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["sub-task-repos", "tianwen", "bullclip"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        saved.Ok.ShouldBeTrue();
        models.SubTasks("tianwen").ShouldBeTrue();
        models.SubTasks("BULLCLIP").ShouldBeTrue();
        models.SubTasks("pilot").ShouldBeFalse();
        var row = (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.Single(s => s.Key == "sub-task-repos");
        row.Saved.ShouldBe("tianwen\nbullclip");
        row.Value.ShouldBe("tianwen\nbullclip");

        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["sub-task-repos", "default"], Who = "tests" }, Ct)).Response.ShouldNotBeNull().Ok.ShouldBeTrue();
        models.SubTasks("tianwen").ShouldBeFalse();
    }

    /// <summary>A role's model and effort rows say "default leaves the choice to Claude Code" where the wire value is still none.</summary>
    [Fact]
    public async Task ARoleRowsHelpSaysDefaultLeavesTheChoiceToClaudeCode()
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        var rows = (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.Where(s => NodeSettings.IsRoleKey(s.Key)).ToArray();

        rows.Length.ShouldBe(RoleModels.Roles.Count);
        rows.ShouldAllBe(r => !r.Choices.Contains("none"));
        rows.ShouldAllBe(r => r.Detail.Contains("a bare model leaves the effort to Claude Code"));
    }

    private const string Guid1 = "11111111-2222-3333-4444-555555555555";
    private const string Guid2 = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    /// <summary>Each bench-cloud key (#823) takes its value, stored as the setting reads it back.</summary>
    [Theory]
    [InlineData("bench-subscription", Guid1, Guid1)]
    [InlineData("bench-subscription", "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE", Guid2)]
    [InlineData("bench-resource-group", "pilot-bench_rg.(1)", "pilot-bench_rg.(1)")]
    [InlineData("bench-region", "WestEurope", "westeurope")]
    [InlineData("bench-region", "eastus2", "eastus2")]
    [InlineData("bench-vm-size", "Standard_F8s_v2", "Standard_F8s_v2")]
    [InlineData("bench-vm-size", "Standard_NC6s_v3", "Standard_NC6s_v3")]
    [InlineData("bench-vm-size", "Standard_B2ms", "Standard_B2ms")]
    [InlineData("bench-image", "Canonical:ubuntu-24_04-lts:server:latest", "Canonical:ubuntu-24_04-lts:server:latest")]
    [InlineData("bench-image", "Canonical:0001-com-ubuntu-server-jammy:22_04-lts-gen2:22.04.202401010", "Canonical:0001-com-ubuntu-server-jammy:22_04-lts-gen2:22.04.202401010")]
    [InlineData("bench-spot-price", "0.30", "0.3")]
    [InlineData("bench-spot-price", "1", "1")]
    [InlineData("bench-monthly-cap", "50", "50")]
    [InlineData("bench-monthly-cap", "12.5", "12.5")]
    [InlineData("bench-auth", "az-login", "az-login")]
    [InlineData("bench-auth", "Service-Principal", "service-principal")]
    [InlineData("bench-sp-app-id", Guid1, Guid1)]
    [InlineData("bench-sp-tenant", Guid2, Guid2)]
    [InlineData("bench-sp-tenant", "Contoso.OnMicrosoft.com", "contoso.onmicrosoft.com")]
    [InlineData("bench-sp-secret", "s3cr3t~value.1", "s3cr3t~value.1")]
    public void ABenchCloudKeyTakesItsValueAndReadsItBack(string key, string value, string stored)
    {
        var (settings, error) = NodeSettings.With(new NodeSettings(), key, [value]);

        error.ShouldBeNull();
        settings.ShouldNotBeNull().Get(key).ShouldBe([stored]);
        // default (or nothing) takes it out again.
        NodeSettings.With(settings, key, ["default"]).Settings.ShouldNotBeNull().Get(key).ShouldBeNull();
        NodeSettings.With(settings, key, []).Settings.ShouldNotBeNull().Get(key).ShouldBeNull();
    }

    [Theory]
    [InlineData("bench-subscription", "not-a-guid")]
    [InlineData("bench-subscription", "my subscription")]
    [InlineData("bench-resource-group", "bad group!")]
    [InlineData("bench-resource-group", "ends-with-a-period.")]
    [InlineData("bench-region", "West Europe")]
    [InlineData("bench-region", "we")]
    [InlineData("bench-region", "1europe")]
    [InlineData("bench-vm-size", "F8s_v2")]
    [InlineData("bench-vm-size", "Standard_")]
    [InlineData("bench-vm-size", "Standard_8s")]
    [InlineData("bench-vm-size", "Standard_F8s v2")]
    [InlineData("bench-image", "ubuntu")]
    [InlineData("bench-image", "Canonical:ubuntu:server")]
    [InlineData("bench-image", "Canonical::server:latest")]
    [InlineData("bench-spot-price", "0")]
    [InlineData("bench-spot-price", "-0.3")]
    [InlineData("bench-spot-price", "free")]
    [InlineData("bench-spot-price", "NaN")]
    [InlineData("bench-spot-price", "5000")]
    [InlineData("bench-monthly-cap", "0")]
    [InlineData("bench-monthly-cap", "-50")]
    [InlineData("bench-monthly-cap", "Infinity")]
    [InlineData("bench-monthly-cap", "lots")]
    [InlineData("bench-auth", "password")]
    [InlineData("bench-auth", "sp")]
    [InlineData("bench-sp-app-id", "abc")]
    [InlineData("bench-sp-tenant", "not a tenant")]
    [InlineData("bench-sp-tenant", "-bad.example.com")]
    public void ABenchCloudKeyRefusesWhatItDoesNotTake(string key, string value)
    {
        var (settings, error) = NodeSettings.With(new NodeSettings(), key, [value]);

        settings.ShouldBeNull();
        error.ShouldNotBeNull().ShouldStartWith($"{key} takes ");
    }

    [Fact]
    public void AResourceGroupNameTakesNinetyCharactersAtMost()
    {
        NodeSettings.With(new NodeSettings(), "bench-resource-group", [new string('r', 90)]).Error.ShouldBeNull();
        NodeSettings.With(new NodeSettings(), "bench-resource-group", [new string('r', 91)]).Error.ShouldNotBeNull().ShouldStartWith("bench-resource-group takes ");
    }

    [Fact]
    public void TheBenchCloudSecretTakesOneWordAndNothingElse()
    {
        NodeSettings.With(new NodeSettings(), "bench-sp-secret", ["two", "words"]).Error.ShouldBe("bench-sp-secret takes the service principal's secret, one word");
        NodeSettings.With(new NodeSettings(), "bench-subscription", [Guid1, Guid2]).Error.ShouldNotBeNull().ShouldStartWith("bench-subscription takes ");
    }

    [Fact]
    public void TheBenchCloudKeysSurviveTheFileAndAreListedAfterTheStaleKeys()
    {
        var file = Path.Combine(_root, NodeSettings.FileName);
        var settings = new NodeSettings();
        foreach (var (key, value) in new[]
        {
            ("bench-cloud", "on"), ("bench-subscription", Guid1), ("bench-resource-group", "pilot-bench"), ("bench-region", "northeurope"), ("bench-vm-size", "Standard_F16s_v2"),
            ("bench-image", "Canonical:ubuntu-24_04-lts:server:24.04.202601010"), ("bench-spot-price", "0.42"), ("bench-monthly-cap", "75"), ("bench-auth", "service-principal"),
            ("bench-sp-app-id", Guid2), ("bench-sp-tenant", "contoso.onmicrosoft.com"), ("bench-sp-secret", "s3cr3t"),
        })
        {
            settings = NodeSettings.With(settings, key, [value]).Settings.ShouldNotBeNull();
        }
        settings.Write(file);

        var read = NodeSettings.Read(file);

        foreach (var key in NodeSettings.BenchKeys)
        {
            read.Get(key).ShouldBe(settings.Get(key), key);
            read.Get(key).ShouldNotBeNull(key);
        }
        (read.BenchSpotPrice, read.BenchMonthlyCap).ShouldBe((0.42, 75d));
        // Prices are numbers in the file, not strings: a person editing it reads and writes them as numbers.
        File.ReadAllText(file).ShouldContain("\"bench-spot-price\": 0.42");
        NodeSettings.Keys.SkipWhile(k => k != NodeSettings.StaleUnreachableHoursKey).Skip(1).Take(NodeSettings.BenchKeys.Count).ShouldBe(NodeSettings.BenchKeys);
        // The secret is a key like any other to the file, and the one the settings output never shows.
        NodeSettings.BenchKeys.Where(NodeSettings.IsSecret).ShouldBe(["bench-sp-secret"]);
    }

    [Fact]
    public void CloudBenchesAreOffUntilASubscriptionAndAResourceGroupAreBothSet()
    {
        var none = new NodeSettings();
        var (off, why) = none.BenchCloudOrWhy();
        off.ShouldBeNull();
        why.ShouldBe("cloud benches are off: bench-subscription and bench-resource-group are not set, so a bench runs on this machine");

        var onlySubscription = NodeSettings.With(none, "bench-subscription", [Guid1]).Settings.ShouldNotBeNull();
        onlySubscription.BenchCloudOrWhy().ShouldBe((null, "cloud benches are off: bench-resource-group is not set, so a bench runs on this machine"));
        var onlyGroup = NodeSettings.With(none, "bench-resource-group", ["pilot-bench"]).Settings.ShouldNotBeNull();
        onlyGroup.BenchCloudOrWhy().ShouldBe((null, "cloud benches are off: bench-subscription is not set, so a bench runs on this machine"));
        // Region, size, image, price and the cap alone never turn it on.
        NodeSettings.With(none, "bench-vm-size", ["Standard_F4s_v2"]).Settings.ShouldNotBeNull().BenchCloudOrWhy().Cloud.ShouldBeNull();
    }

    [Fact]
    public void WithASubscriptionAndAResourceGroupTheCloudTakesTheDefaultsForTheRest()
    {
        var settings = NodeSettings.With(NodeSettings.With(new NodeSettings(), "bench-subscription", [Guid1]).Settings.ShouldNotBeNull(), "bench-resource-group", ["pilot-bench"]).Settings.ShouldNotBeNull();

        var (cloud, why) = settings.BenchCloudOrWhy();

        why.ShouldBeNull();
        cloud.ShouldNotBeNull().ShouldSatisfyAllConditions(
            c => c.Subscription.ShouldBe(Guid1),
            c => c.ResourceGroup.ShouldBe("pilot-bench"),
            c => c.Region.ShouldBe("westeurope"),
            c => c.VmSize.ShouldBe("Standard_F8s_v2"),
            c => c.Image.ShouldBe("Canonical:ubuntu-24_04-lts:server:latest"),
            c => c.SpotPricePerHour.ShouldBe(0.30),
            c => c.MonthlyCap.ShouldBe(50),
            c => c.ServicePrincipal.ShouldBeFalse(),
            c => c.Secret.ShouldBeNull());

        var chosen = NodeSettings.With(NodeSettings.With(NodeSettings.With(settings, "bench-region", ["uksouth"]).Settings.ShouldNotBeNull(), "bench-vm-size", ["Standard_D8s_v5"]).Settings.ShouldNotBeNull(), "bench-monthly-cap", ["10"]).Settings.ShouldNotBeNull();
        chosen.BenchCloudOrWhy().Cloud.ShouldNotBeNull().ShouldSatisfyAllConditions(c => c.Region.ShouldBe("uksouth"), c => c.VmSize.ShouldBe("Standard_D8s_v5"), c => c.MonthlyCap.ShouldBe(10));
    }

    [Fact]
    public void AServicePrincipalNeedsItsAppIdItsTenantAndItsSecretBeforeCloudBenchesTurnOn()
    {
        var settings = NodeSettings.With(NodeSettings.With(new NodeSettings(), "bench-subscription", [Guid1]).Settings.ShouldNotBeNull(), "bench-resource-group", ["pilot-bench"]).Settings.ShouldNotBeNull();
        settings = NodeSettings.With(settings, "bench-auth", ["service-principal"]).Settings.ShouldNotBeNull();

        settings.BenchCloudOrWhy().ShouldBe((null, "cloud benches are off: bench-auth is service-principal but bench-sp-app-id, bench-sp-tenant, bench-sp-secret are not set, so a bench runs on this machine"));
        settings = NodeSettings.With(settings, "bench-sp-app-id", [Guid2]).Settings.ShouldNotBeNull();
        settings = NodeSettings.With(settings, "bench-sp-tenant", [Guid1]).Settings.ShouldNotBeNull();
        settings.BenchCloudOrWhy().Why.ShouldBe("cloud benches are off: bench-auth is service-principal but bench-sp-secret is not set, so a bench runs on this machine");
        settings = NodeSettings.With(settings, "bench-sp-secret", ["s3cr3t"]).Settings.ShouldNotBeNull();

        var cloud = settings.BenchCloudOrWhy().Cloud.ShouldNotBeNull();
        (cloud.ServicePrincipal, cloud.AppId, cloud.Tenant, cloud.Secret).ShouldBe((true, Guid2, Guid1, "s3cr3t"));
        // The cloud's own text never carries the secret.
        cloud.ToString().ShouldNotContain("s3cr3t");
        cloud.ToString().ShouldContain("Secret = set");
        // az-login ignores a saved service principal.
        var azLogin = NodeSettings.With(settings, "bench-auth", ["default"]).Settings.ShouldNotBeNull().BenchCloudOrWhy().Cloud.ShouldNotBeNull();
        (azLogin.ServicePrincipal, azLogin.AppId, azLogin.Secret).ShouldBe((false, null, null));
    }

    /// <summary>The bench-cloud keys are live (#823): saved, answered with whether they turn cloud benches on, never restarting the node, and the secret shown as set.</summary>
    [Fact]
    public async Task TheBenchCloudKeysAreInForceAtOnceAndTheSecretShowsOnlyAsSet()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        async Task<CommandResult> Set(params string[] args) => (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = args, Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        async Task<SettingsPage> Page() => (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull();

        // Nothing saved: the rows show the defaults, and the subscription and group none, which is off.
        var before = (await Page()).Settings.ToDictionary(s => s.Key);
        (before["bench-region"].Value, before["bench-region"].Source, before["bench-region"].Saved).ShouldBe(("westeurope", SettingSources.Default, null));
        (before["bench-vm-size"].Value, before["bench-spot-price"].Value, before["bench-monthly-cap"].Value, before["bench-auth"].Value).ShouldBe(("Standard_F8s_v2", "0.3", "50", "az-login"));
        (before["bench-subscription"].Value, before["bench-resource-group"].Value, before["bench-sp-secret"].Value).ShouldBe(("", "", ""));

        var subscription = await Set("bench-subscription", Guid1);
        subscription.Ok.ShouldBeTrue(subscription.Error);
        subscription.Way.ShouldBe($"bench-subscription saved as {Guid1}, and in force now; cloud benches are off: bench-resource-group is not set, so a bench runs on this machine");
        (subscription.Setting.ShouldNotBeNull().Saved, subscription.Setting.Value, subscription.Setting.Pending).ShouldBe((Guid1, Guid1, false));
        var group = await Set("bench-resource-group", "pilot-bench");
        group.Way.ShouldBe("bench-resource-group saved as pilot-bench, and in force now; cloud benches are on");
        (await Set("bench-region", "northeurope")).Setting.ShouldNotBeNull().ShouldSatisfyAllConditions(r => r.Value.ShouldBe("northeurope"), r => r.Source.ShouldBe(SettingSources.File));

        // A refusal says why and changes nothing.
        var refused = await Set("bench-spot-price", "free");
        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldBe("bench-spot-price takes the most to pay per VM hour in USD, above 0 and up to 1000, as in 0.30");

        // The secret: saved in the settings file, shown as set, and never in an answer, a row or a help text.
        const string Secret = "s3cr3t-never-shown";
        var secret = await Set("bench-sp-secret", Secret);
        secret.Ok.ShouldBeTrue(secret.Error);
        secret.Way.ShouldBe("bench-sp-secret saved as set, and in force now; cloud benches are on");
        (secret.Setting.ShouldNotBeNull().Saved, secret.Setting.Value, secret.Setting.Pending).ShouldBe(("set", "set", false));
        var page = await Page();
        page.Settings.Single(s => s.Key == "bench-sp-secret").ShouldSatisfyAllConditions(r => r.Saved.ShouldBe("set"), r => r.Value.ShouldBe("set"));
        page.Settings.ShouldAllBe(r => !$"{r.Label}|{r.Detail}|{r.Value}|{r.Saved}|{string.Join(',', r.Choices)}".Contains(Secret, StringComparison.Ordinal));
        System.Text.Json.JsonSerializer.Serialize(secret, PilotJsonContext.Default.CommandResult).ShouldNotContain(Secret);
        NodeSettings.Read(page.File).BenchSpSecret.ShouldBe(Secret);

        // default takes it out again: the row reads unset.
        var cleared = await Set("bench-sp-secret", "default");
        cleared.Way.ShouldBe("bench-sp-secret saved as the default, and in force now; cloud benches are on");
        (cleared.Setting.ShouldNotBeNull().Saved, cleared.Setting.Value).ShouldBe((null, ""));
    }

    [Fact]
    public async Task APriorityRepoIsInForceTheMomentItIsSaved()
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        var result = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["priority-repos", "tianwen"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();

        result.Way.ShouldBe("priority-repos saved as tianwen; the next start the node makes by itself weighs it");
        node.App.Services.GetRequiredService<RoleModels>().StartLimitFor("tianwen").ShouldBe(98);
        var row = (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.Single(s => s.Key == "priority-repos");
        (row.Value, row.Source, row.Pending).ShouldBe(("tianwen", SettingSources.File, false));
    }

    [Theory]
    [InlineData(NodeSettings.AutopilotCiGrantsKey, "2")]
    [InlineData(NodeSettings.AutopilotStallMinutesKey, "30")]
    [InlineData(NodeSettings.AutopilotInvestigationsKey, "4")]
    [Trait("Category", "Slow")]
    public async Task AnAutopilotBoundIsInForceAtOnceWithNoRestart(string key, string value)
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        var result = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [key, value], Who = "tests" }, Ct)).Response.ShouldNotBeNull();

        result.Error.ShouldBeNull();
        result.Way.ShouldBe($"{key} saved as {value}, and in force now");
        (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Restart.ShouldBeNull();
    }
}
