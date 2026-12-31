using System.Globalization;
using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Updates;

namespace Pilot.Node;

/// <summary>
/// The Settings page's side of the node: the page itself (<see cref="PageAsync"/>), <c>set node &lt;key&gt; [value…]</c>,
/// which saves a setting and restarts the node to run with it, and <c>setup node &lt;check&gt;</c>, which makes a setup
/// check's fix. Both verbs are this machine's alone: a grant from the LAN never reaches them, but for <c>set node maintenance
/// on|off</c> (<see cref="NodeApp.MaintenanceSwitch"/>).
/// </summary>
public sealed class NodeSettingsCommands(NodeOptions options, NodeState state, NodeRestarter restarter, NodeSetup setup, TimeProvider time, Flights.JobRunner jobs, RoleModels roles, GitHubSignIn signIn, Flights.AdmissionGate? slots = null)
{
    private int _checksGeneration;

    // The checks run netsh and gh: a page looked at every few seconds runs them at most this often.
    private static readonly TimeSpan ChecksFor = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _checking = new(1, 1);
    private volatile SetupChecks? _checks;

    /// <summary>The settings page: <c>settings.json</c> and the node's own state, no setup check (they run programs).</summary>
    public Task<SettingsPage> PageAsync(CancellationToken cancellationToken)
    {
        var saved = NodeSettings.Read(options.SettingsFile);
        return Task.FromResult(new SettingsPage
        {
            // By group, then by the order of the keys inside it (the sort is stable).
            Settings = [.. NodeSettings.Keys.Select(key => Row(key, saved)).OrderBy(row => SettingGroups.Order(row.Group))],
            Groups = [.. SettingGroups.All],
            File = options.SettingsFile,
        });
    }

    /// <summary>
    /// The setup checks as last measured, run again once they are older than the cache age or when <paramref name="refresh"/> asks. With <paramref name="only"/> the one check of that key where it is known without running
    /// anything, as the sign-in's is: a window that waits for its person looks at it every few seconds.
    /// </summary>
    public async Task<SetupChecks> SetupChecksAsync(bool refresh, CancellationToken cancellationToken, string? only = null)
    {
        if (only == SignInKeys.Check)
        {
            return new SetupChecks { Checks = [signIn.Check()], CheckedAt = time.GetUtcNow() };
        }
        // The sign-in's is as it stands now, and never of an earlier measurement. It comes first, as its button is the one that a person looks for.
        var signedIn = signIn.CheckAsync(cancellationToken);
        var measured = await ChecksAsync(refresh, cancellationToken);
        return measured with { Checks = [await signedIn, .. measured.Checks] };
    }

    /// <summary>
    /// The setup checks as last measured, however long ago that was and before a restart too: at once, with nothing run. A page stands on them until <see cref="SetupChecksAsync"/> has answered, which takes seconds.
    /// No checks where this node never measured them.
    /// </summary>
    public SetupChecks HeldChecks() => (_checks ?? ReadChecks()) is { Checks.Length: > 0 } last
        ? last with { Checks = [signIn.Check(), .. last.Checks] }
        : new SetupChecks { Checks = [], CheckedAt = time.GetUtcNow() };

    /// <summary>Runs the setup checks again now and keeps them as the page's cache, as a fix does; <c>setup-repo</c> calls it after its machine fixes.</summary>
    public async Task RefreshChecksAsync(CancellationToken cancellationToken) => await ChecksAsync(fresh: true, cancellationToken);

    /// <summary><c>label-node node key=value|key-…</c> (#255): sets and removes labels, in force at once; the answer says the labels as they are now.</summary>
    public CommandResult LabelNode(CommandRequest command)
    {
        var args = command.Args ?? [];
        if (args.Length == 0)
        {
            return state.Complete(command, $"label-node takes one or more labels, each {NodeLabels.LabelForm}");
        }
        var saved = NodeSettings.Read(options.SettingsFile);
        var labels = NodeLabels.ReadLabels(saved.Labels);
        var notes = new List<string>();
        foreach (var arg in args)
        {
            if (NodeLabels.IsRemoval(arg, out var key))
            {
                if (!NodeLabels.ValidKey(key))
                {
                    return state.Complete(command, $"'{arg}' is not a label: use {NodeLabels.LabelForm}");
                }
                notes.Add(labels.Remove(key) ? $"{key} removed" : $"{key} was not set");
            }
            else if (NodeLabels.TryParseLabel(arg, out var label, out var error))
            {
                labels[label.Key] = label.Value;
                notes.Add($"{label} set");
            }
            else
            {
                return state.Complete(command, error);
            }
        }
        var said = NodeLabels.Say(labels);
        var updated = saved with { Labels = said.Length == 0 ? null : said };
        if (Save(command, updated) is { } failed)
        {
            return failed;
        }
        return state.Complete(command, null, way: $"{string.Join("; ", notes)}, and in force now; labels: {(said.Length == 0 ? "none" : string.Join(' ', said))}");
    }

    /// <summary><c>taint-node node key[=value]:NoSchedule|key-…</c> (#255): sets and removes taints, in force at once; the answer says the taints as they are now.</summary>
    public CommandResult TaintNode(CommandRequest command)
    {
        var args = command.Args ?? [];
        if (args.Length == 0)
        {
            return state.Complete(command, $"taint-node takes one or more taints, each {NodeLabels.TaintForm}");
        }
        var saved = NodeSettings.Read(options.SettingsFile);
        var taints = NodeLabels.ReadTaints(saved.Taints).ToDictionary(t => t.Key, StringComparer.Ordinal);
        var notes = new List<string>();
        foreach (var arg in args)
        {
            if (NodeLabels.IsRemoval(arg, out var key))
            {
                if (!NodeLabels.ValidKey(key))
                {
                    return state.Complete(command, $"'{arg}' is not a taint: use {NodeLabels.TaintForm}");
                }
                notes.Add(taints.Remove(key) ? $"{key} removed" : $"{key} was not set");
            }
            else if (NodeLabels.TryParseTaint(arg, out var taint, out var error))
            {
                taints[taint.Key] = taint;
                notes.Add($"{taint} set");
            }
            else
            {
                return state.Complete(command, error);
            }
        }
        var said = NodeLabels.Say([.. taints.Values]);
        var updated = saved with { Taints = said.Length == 0 ? null : said };
        if (Save(command, updated) is { } failed)
        {
            return failed;
        }
        return state.Complete(command, null, way: $"{string.Join("; ", notes)}, and in force now; taints: {(said.Length == 0 ? "none" : string.Join(' ', said))}");
    }

    // Writes the file and puts it in force at once (no restart): the node's row and info read them from the role models.
    private CommandResult? Save(CommandRequest command, NodeSettings updated)
    {
        try
        {
            updated.Write(options.SettingsFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return state.Complete(command, $"{options.SettingsFile} could not be written: {ex.Message}");
        }
        roles.Apply(updated);
        return null;
    }

    /// <summary><c>set node &lt;key&gt; [value…]</c>: saves it, then restarts the node to run with it.</summary>
    public CommandResult Set(CommandRequest command)
    {
        var args = command.Args ?? [];
        if (args.Length == 0)
        {
            return state.Complete(command, $"set takes a setting ({string.Join(", ", NodeSettings.Keys)}), then its value; none, or default, takes it out");
        }
        var key = args[0].Trim().ToLowerInvariant();
        // A role range set for the fleet: saved here as the fleet layer (this node's own value still wins), and sent to every peer reached.
        if (args.Contains("--fleet", StringComparer.OrdinalIgnoreCase))
        {
            return SetFleet(command, key, [.. args[1..].Where(a => !a.Equals("--fleet", StringComparison.OrdinalIgnoreCase))]);
        }
        var (updated, error) = NodeSettings.With(NodeSettings.Read(options.SettingsFile), key, args[1..]);
        if (updated is null)
        {
            return state.Complete(command, error);
        }
        if (key == NodeSettings.SignInKeyKey)
        {
            var given = args[1..].Select(a => a.Trim()).FirstOrDefault(a => a.Length > 0 && a != "default");
            return signIn.KeepKey(given) is { } why
                ? state.Complete(command, why)
                : state.Complete(command, null, setting: Row(key, updated), way: $"{key} {(given is null ? "removed" : "saved")}, and in force now");
        }
        try
        {
            updated.Write(options.SettingsFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return state.Complete(command, $"{options.SettingsFile} could not be written: {ex.Message}");
        }
        var value = updated.Get(key) is { } values ? (NodeSettings.IsSecret(key) ? "set" : string.Join(' ', values)) : "the default";
        if (options.CommandLineKeys?.Contains(key) == true)
        {
            return state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {value}, but this node's command line gives it, and wins: take it off the command line (pilot-node autostart install) for the setting to count");
        }
        // A live setting is applied below whatever it read before: its running value may be read from the very file just
        // written (priority-repos was, and was taken as in force while the node still ran without it).
        if (key == NodeSettings.ShortcutTokenKey)
        {
            roles.Apply(updated);
            return state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {value}, and in force now");
        }
        // A bench reads these when it is handed over, from the file: in force at once, and the answer says whether they turn cloud benches on.
        if (NodeSettings.IsBenchKey(key))
        {
            var (cloud, why) = updated.BenchCloudOrWhy();
            return state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {value}, and in force now; {(cloud is null ? why : "cloud benches are on")}");
        }
        // On installs the skills now, off takes out the ones pilot wrote and nobody changed; the node start does the same.
        if (key == NodeSettings.UserSkillsKey)
        {
            var (lines, problem) = setup.ApplyUserSkills(updated.UserSkills ?? true);
            return problem is not null
                ? state.Complete(command, $"{key} saved as {value}, but {problem}")
                : state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {value}, and in force now{(lines.Count > 0 ? ": " + string.Join("; ", lines) : "")}");
        }
        if (!Live(key) && Running(key) == (updated.Get(key) is { } now ? Join(key, now) : Default(key)))
        {
            return state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {value}; the node runs with it already");
        }
        // A role's range is read when a session of it starts: in force for the next one, no restart.
        if (NodeSettings.IsLayeredKey(key) || key is NodeSettings.MergeMethodKey or NodeSettings.ToastsKey or NodeSettings.McpTransportKey or NodeSettings.StartLimitKey or NodeSettings.FiveHourPaceKey or NodeSettings.PriorityStartLimitKey or NodeSettings.PriorityReposKey or NodeSettings.WeekLimitKey or NodeSettings.WeekPaceKey or NodeSettings.SpendAlertKey or NodeSettings.WatchtowerCompactShareKey or NodeSettings.WatchtowerChatMessagesKey or NodeSettings.WatchtowerCompactIdleKey or NodeSettings.WatchtowerCompactAboveKey
            or NodeSettings.MaintenanceKey or NodeSettings.AcceptFleetFlightsKey or NodeSettings.AutopilotKey or NodeSettings.ReviewDeepFirstKey or NodeSettings.DeleteLandedBranchesKey or NodeSettings.RepoTrackersKey or NodeSettings.NoAutoMergeReposKey or NodeSettings.SubTaskReposKey or NodeSettings.MergeBatchKey or NodeSettings.WorkerLadderKey or NodeSettings.OpusCapKey or NodeSettings.ReviewLimitKey or NodeSettings.DoingLinesPerHourKey or NodeSettings.OneFlightPerRepoKey or NodeSettings.PrWatchIdleKey or NodeSettings.AdoptAfterKey or NodeSettings.ArchiveLandedAfterKey or NodeSettings.ForgetEndedAfterKey or NodeSettings.MaintenanceEveryKey or NodeSettings.MaintenanceIdleKey or NodeSettings.RebootBoundKey or NodeSettings.PackageAgeDaysKey or NodeSettings.GitPruneDaysKey or NodeSettings.MaintenancePruneHoursKey or NodeSettings.MaxGoAroundsKey or NodeSettings.ScratchDaysKey or NodeSettings.DesignerKeepKey or NodeSettings.DiskAlertGbKey or NodeSettings.FlightCiRedRunsKey or NodeSettings.FlightCiJobsKey or NodeSettings.AutopilotCiGrantsKey or NodeSettings.AutopilotStallMinutesKey or NodeSettings.AutopilotInvestigationsKey || NodeSettings.StaleKeys.Contains(key))
        {
            roles.Apply(updated);
            // The cap and the repo mode are one value for the fleet, held by the node that keeps the Opus count: a set here goes there too (one sent from there is not sent back).
            var held = key is NodeSettings.OpusCapKey or NodeSettings.OneFlightPerRepoKey && command.Grant is null ? slots?.PushSetting(key, args[1..]) : null;
            if (held is not null)
            {
                return state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {value}, and in force now; {held}");
            }
            return state.Complete(command, null, setting: Row(key, updated), way: key == NodeSettings.MergeMethodKey ? $"{key} saved as {value}; the next merge uses it"
                : key == NodeSettings.ToastsKey ? $"{key} saved as {value}, and in force now; a toast already shown stays until it is dismissed or its card closes"
                : key == NodeSettings.SummaryModelKey ? $"{key} saved as {value}, and in force now; the next summary runs on it"
                : key is NodeSettings.RepoTrackersKey or NodeSettings.NoAutoMergeReposKey or NodeSettings.SubTaskReposKey or NodeSettings.PrWatchIdleKey or NodeSettings.AdoptAfterKey or NodeSettings.ArchiveLandedAfterKey or NodeSettings.ForgetEndedAfterKey or NodeSettings.MaintenanceEveryKey or NodeSettings.MaintenanceIdleKey or NodeSettings.RebootBoundKey or NodeSettings.PackageAgeDaysKey or NodeSettings.GitPruneDaysKey or NodeSettings.MaintenancePruneHoursKey or NodeSettings.MaxGoAroundsKey or NodeSettings.ScratchDaysKey or NodeSettings.DesignerKeepKey or NodeSettings.DiskAlertGbKey or NodeSettings.FlightCiRedRunsKey or NodeSettings.FlightCiJobsKey or NodeSettings.AutopilotCiGrantsKey or NodeSettings.AutopilotStallMinutesKey or NodeSettings.AutopilotInvestigationsKey || NodeSettings.StaleKeys.Contains(key) ? $"{key} saved as {value}, and in force now"
                : key is NodeSettings.MaintenanceKey or NodeSettings.AcceptFleetFlightsKey or NodeSettings.AutopilotKey or NodeSettings.ReviewDeepFirstKey or NodeSettings.DeleteLandedBranchesKey or NodeSettings.MergeBatchKey or NodeSettings.WorkerLadderKey or NodeSettings.OpusCapKey or NodeSettings.ReviewLimitKey or NodeSettings.DoingLinesPerHourKey or NodeSettings.OneFlightPerRepoKey ? $"{key} saved as {value}, and in force now"
                : key is NodeSettings.StartLimitKey or NodeSettings.FiveHourPaceKey or NodeSettings.PriorityStartLimitKey or NodeSettings.PriorityReposKey or NodeSettings.WeekLimitKey or NodeSettings.WeekPaceKey or NodeSettings.SpendAlertKey ? $"{key} saved as {value}; the next start the node makes by itself weighs it"
                : $"{key} saved as {value}; the next session of that kind starts with it");
        }
        if (key == NodeSettings.JobPlaneOutputKey)
        {
            jobs.PlaneOutput = updated.JobPlaneOutput ?? NodeSettings.JobPlaneOutputDefault;
            jobs.Pump();
            return state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {value}, and in force now; the next job starts with it");
        }
        if (key == NodeSettings.JobBuildCacheKey)
        {
            jobs.BuildCache = updated.JobBuildCache ?? NodeSettings.JobBuildCacheDefault;
            return state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {value}, and in force now; the next job starts with it");
        }
        if (key == NodeSettings.JobPriorityKey)
        {
            jobs.Priority = updated.JobPriority ?? options.JobPriority;
            return state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {value}, and in force now; the next job or check runs at it");
        }
        // The job limits apply at once: a restart for them would wait for the very queue they are meant to clear.
        if (key == NodeSettings.JobsPerRepoKey)
        {
            var perRepo = updated.JobsPerRepo ?? new JobLimit(NodeSettings.JobsPerRepoDefault);
            jobs.JobsPerRepo = perRepo.Count;
            jobs.AutoJobsPerRepo = perRepo.IsAuto;
            jobs.Pump();
            return state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {value}, and in force now");
        }
        if (key == NodeSettings.GuiSlotsKey)
        {
            jobs.GuiSlots = updated.GuiSlots ?? NodeSettings.GuiSlotsDefault;
            jobs.Pump();
            return state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {value}, and in force now");
        }
        if (key == NodeSettings.HeavyMemoryKey)
        {
            jobs.HeavyMemoryFloor = (long)((updated.HeavyMemoryGigabytes ?? NodeSettings.HeavyMemoryDefault) * (1L << 30));
            jobs.Pump();
            return state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {value}, and in force now");
        }
        if (key is NodeSettings.MaxJobsKey or NodeSettings.JobMemoryKey)
        {
            var maxJobs = updated.MaxJobs ?? options.Jobs;
            jobs.MaxRunning = maxJobs.Count;
            jobs.AutoJobs = maxJobs.IsAuto;
            jobs.MinFreeMemory = (long)((updated.JobMemoryGigabytes ?? options.JobMemoryGigabytes) * (1L << 30));
            jobs.Pump();
            return state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {value}, and in force now");
        }
        var carrying = NodeRestarter.JobsCarryOn(state) is { } jobsLeft ? $" ({jobsLeft} under the next node)" : "";
        var restart = restarter.Request($"{key} = {value}");
        var firewall = key == NodeSettings.LanPortKey && OperatingSystem.IsWindows()
            ? "; the firewall's TCP rule follows on 'pilot-node setup' or the Settings page's Firewall fix (until then the check reads not ok)"
            : "";
        var way = restart.Refused
            ?? (restart.Already ? $"{key} saved as {value}; {NodeRestarter.AlreadyRestarting}"
                : $"{key} saved as {value}; the node restarts to run with it{(restart.After is { } after ? $" {after}" : "")}{carrying}");
        return state.Complete(command, null, setting: Row(key, updated), way: way + firewall);
    }

    /// <summary>
    /// <c>watchtower-model watchtower &lt;pair&gt;</c> (PIL1859): saves this node's own watchtower-range as the pair up to the higher of it and the
    /// current max, through the write and <see cref="RoleModels.Apply"/> path <see cref="Set"/> takes, so every start and resume reads it; no node
    /// restart. The way says what the watchtower runs on now and when it switches (<see cref="Flights.Watchtower.SwitchWay"/>).
    /// </summary>
    public CommandResult WatchtowerModel(CommandRequest command, Flights.Watchtower tower)
    {
        var args = command.Args ?? [];
        if (command.Target != Verbs.WatchtowerTarget || args.Length != 1)
        {
            return state.Complete(command, $"{Verbs.WatchtowerModel} takes the watchtower and one pair, as opus-high, sonnet-medium or a bare model (pilot chat model <pair>)");
        }
        var text = args[0].Trim();
        if (text.Equals("max", StringComparison.OrdinalIgnoreCase) || text.EndsWith("-max", StringComparison.OrdinalIgnoreCase))
        {
            return state.Complete(command, $"{Verbs.WatchtowerModel} never takes effort max: {string.Join(", ", RoleRange.Efforts)} or the bare model");
        }
        if (!RoleRange.TryParsePair(text, out var pair))
        {
            return state.Complete(command, $"'{text}' is not a pair: {Verbs.WatchtowerModel} takes {string.Join(", ", RoleRange.Models)} with an effort of {string.Join(", ", RoleRange.Efforts)}, or the bare model, as opus-high");
        }
        var key = RoleModels.RangeKey(RoleModels.Watchtower);
        var max = roles.Range(RoleModels.Watchtower).Max;
        var (updated, error) = NodeSettings.With(NodeSettings.Read(options.SettingsFile), key, [$"{pair}..{(max.Order > pair.Order ? max : pair)}"]);
        if (updated is null)
        {
            return state.Complete(command, error);
        }
        try
        {
            updated.Write(options.SettingsFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return state.Complete(command, $"{options.SettingsFile} could not be written: {ex.Message}");
        }
        roles.Apply(updated);
        var pinned = options.CommandLineKeys?.Contains(key) == true
            ? $"; this node's command line gives {key}, and wins: take it off the command line for the switch to count"
            : "";
        return state.Complete(command, null, setting: Row(key, updated), way: $"{key} saved as {updated.Get(key)?.FirstOrDefault()}: {tower.SwitchWay(pair, command.Who)}{pinned}");
    }

    private CommandResult SetFleet(CommandRequest command, string key, string[] values)
    {
        var (updated, error) = NodeSettings.WithFleet(NodeSettings.Read(options.SettingsFile), key, values);
        if (updated is null)
        {
            return state.Complete(command, error);
        }
        try
        {
            updated.Write(options.SettingsFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return state.Complete(command, $"{options.SettingsFile} could not be written: {ex.Message}");
        }
        roles.Apply(updated);
        var value = updated.FleetRoles?.GetValueOrDefault(key) ?? "removed";
        var way = $"{key} saved for the fleet as {value}, and in force now where this node has no value of its own";
        // One sent from another node (a grant) is not sent on.
        if (command.Grant is null && slots is not null)
        {
            var sent = slots.PushFleet(key, values);
            if (sent.Count > 0)
            {
                way += "; " + string.Join("; ", sent);
            }
        }
        return state.Complete(command, null, setting: Row(key, updated), way: way);
    }

    /// <summary>
    /// <c>restart-node node [why…]</c>: the node starts its successor and stops, as a saved setting makes it; jobs run
    /// detached and are not waited for (running commands are, off the reply), so the answer (and a Handled card naming the caller) says how many carry on under the next node.
    /// </summary>
    public CommandResult RestartNode(CommandRequest command)
    {
        var why = string.Join(' ', command.Args ?? []).Trim();
        var carrying = NodeRestarter.JobsCarryOn(state) is { } jobsLeft ? $"; {jobsLeft} under the next node" : "";
        var line = $"the node restarts for {command.Who}{(why.Length > 0 ? $": {why}" : "")}{carrying}";
        var restart = restarter.Restart(why.Length > 0 ? $"{command.Who}: {why}" : command.Who,
            () => state.RaiseCard(CardBin.Handled, "restart", Verbs.NodeTarget, line));
        return state.Complete(command, restart.Refused, way: restart.Refused is not null ? null
            : restart.Already ? NodeRestarter.AlreadyRestarting
            : restart.After is { } after ? $"{line}; {after}" : line);
    }

    /// <summary><c>setup node &lt;check&gt;</c>: the fix the checklist offers for it.</summary>
    public async Task<CommandResult> SetupAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var key = (command.Args ?? []).FirstOrDefault()?.Trim().ToLowerInvariant() ?? "";
        if (key == NodeSetup.LanKey)
        {
            return Set(command with { Args = [NodeSettings.LanKey, "on"] });
        }
        // The user-skills check's Turn on is the setting itself, as the LAN's is.
        if (key == NodeSetup.UserSkillsKey && !(NodeSettings.Read(options.SettingsFile).UserSkills ?? true))
        {
            return Set(command with { Args = [NodeSettings.UserSkillsKey, "on"] });
        }
        if (key is SignInKeys.Check or SignInKeys.End)
        {
            var refused = key == SignInKeys.Check ? await signIn.StartAsync(Standing.SessionOf(command), cancellationToken) : signIn.End(Standing.SessionOf(command));
            return state.Complete(command, refused, way: refused is null ? signIn.Check().Line : null);
        }
        var rest = (command.Args ?? []).Skip(1).Select(a => a.Trim()).ToList();
        var folder = rest.FirstOrDefault(a => a.Length > 0 && !a.StartsWith("--", StringComparison.Ordinal));
        var error = await setup.FixAsync(key, cancellationToken, processes: rest.Any(a => a.Equals("--processes", StringComparison.OrdinalIgnoreCase)), folder: folder);
        // The watch would close its card at the next look; the press that started the watchdog says so at once.
        if (error is null && key == NodeSetup.WatchdogKey)
        {
            state.CloseCardsAbout(Verbs.NodeTarget, "a watchdog was started", WatchdogWatch.Kind);
        }
        await ChecksAsync(fresh: true, cancellationToken);
        return state.Complete(command, error, way: error is null ? $"{key}: done" : null);
    }

    // The last measurement outlives the node: after a restart, as every update is one, a page has its rows at once as well.
    private string ChecksFile => Path.Combine(options.DataFolder, "setup-checks.json");

    private SetupChecks? ReadChecks()
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(ChecksFile), PilotJsonContext.Default.SetupChecks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // None yet, or none to read: a page waits for the checks to run.
            return null;
        }
    }

    private void WriteChecks(SetupChecks measured)
    {
        try
        {
            var temp = ChecksFile + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(measured, PilotJsonContext.Default.SetupChecks));
            AtomicFile.Replace(temp, ChecksFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only the first page after a restart misses it.
        }
    }

    private async Task<SetupChecks> ChecksAsync(bool fresh, CancellationToken cancellationToken)
    {
        await _checking.WaitAsync(cancellationToken);
        try
        {
            var now = time.GetUtcNow();
            // An elevated fix that starts or ends waiting for Windows moves the generation: the checks are measured again, so the row says so at once.
            var generation = setup.FixGeneration;
            if (!fresh && _checks is { } cached && now - cached.CheckedAt < ChecksFor && generation == _checksGeneration)
            {
                return cached;
            }
            return await Task.Run(() =>
            {
                var measured = new SetupChecks { Checks = [.. setup.Checks().Select(check => check with { Runs = NodeSetup.RunsOf(check.Key) })], CheckedAt = now };
                (_checks, _checksGeneration) = (measured, generation);
                WriteChecks(measured);
                return measured;
            }, cancellationToken);
        }
        finally
        {
            _checking.Release();
        }
    }

    /// <summary>The row of <paramref name="key"/> as it stands, for the answer to a command that changed it elsewhere (<see cref="Remote.RemoteSettings"/>).</summary>
    internal SettingRow RowOf(string key) => Row(key, NodeSettings.Read(options.SettingsFile));

    private SettingRow Row(string key, NodeSettings saved)
    {
        var running = Running(key);
        // The sign-in's key is saved too, though not in the file. One that is built in is the default.
        var file = key == NodeSettings.SignInKeyKey ? (signIn.KeySaid == "set" ? "set" : null)
            : saved.Get(key) is { } values ? (NodeSettings.IsSecret(key) ? "set" : Join(key, values)) : null;
        var pinned = options.CommandLineKeys?.Contains(key) == true;
        var started = options.Saved?.Get(key) is { } before ? (NodeSettings.IsSecret(key) ? "set" : Join(key, before)) : null;
        var (label, detail, choices) = Describe(key);
        var role = RoleOf(key);
        var (deviations, fleetValue) = role is not null && slots is not null ? slots.DeviationsOf(role) : ([], null);
        return new SettingRow
        {
            Key = key,
            Label = label,
            Detail = detail,
            Value = running,
            Saved = file,
            // A live setting runs with what the file says now; any other with what it said at the start.
            Source = pinned ? SettingSources.CommandLine
                : role is not null ? roles.RangeWithSource(role).Source
                : key == NodeSettings.SummaryModelKey ? roles.SummaryModelWithSource().Source
                : (Live(key) ? file : started) is not null ? SettingSources.File : SettingSources.Default,
            Choices = choices,
            Chosen = ChosenOf(key, running, choices),
            Many = Many(key),
            Pending = !pinned && !Live(key) && (file ?? Default(key)) != running,
            Deviations = deviations,
            FleetValue = fleetValue,
            Group = GroupOf(key),
            Condition = ConditionOf(key),
            Needed = NeededOf(key) ? true : null,
            Differs = DiffersFrom(key, running, saved),
            Secret = NodeSettings.IsSecret(key) ? true : null,
        };
    }

    /// <summary>
    /// Whether the running value differs from the key's default, by what they mean (the comparison <see cref="ChosenOf"/> makes: 22:00-06:00 is 22-06,
    /// 0.3 is 0.30). A secret differs when it is set; the Cloud benches switch, when the file leaves it unset, stands at what the saved subscription and
    /// resource group make of it, so it differs only when the file says the other.
    /// </summary>
    private static bool DiffersFrom(string key, string running, NodeSettings saved)
    {
        if (NodeSettings.IsSecret(key))
        {
            return running == "set";
        }
        if (key == NodeSettings.BenchCloudKey)
        {
            return saved.BenchCloudOn is { } switched && switched != (saved.BenchSubscription is { Length: > 0 } && saved.BenchResourceGroup is { Length: > 0 });
        }
        return Meant(key, running) is { } now && Meant(key, Default(key)) is { } built ? !now.SequenceEqual(built) : running != Default(key);
    }

    /// <summary>
    /// The choice that <paramref name="running"/> is, or null when it is none. The value and each choice go through the parser a press goes
    /// through (<see cref="NodeSettings.With"/> on empty settings, then <see cref="NodeSettings.Get"/>, null meaning the key's default), so
    /// the comparison is on what they mean: 22:00-06:00 is the choice 22-06, an empty window is off, 0.3 is 0.30. One place for every key.
    /// </summary>
    internal static string? ChosenOf(string key, string running, string[] choices)
    {
        if (choices.Length == 0 || Many(key) || NodeSettings.IsSecret(key))
        {
            return null;
        }
        var meant = Meant(key, running);
        return meant is null ? null : choices.FirstOrDefault(choice => Meant(key, choice) is { } other && other.SequenceEqual(meant));
    }

    // What a value means for a key: what the settings hold after it is set, the key's default when that is nothing, null when the key will not take it.
    private static string[]? Meant(string key, string text)
    {
        var (set, error) = NodeSettings.With(new NodeSettings(), key, [text]);
        if (error is not null || set is null)
        {
            return null;
        }
        var held = set.Get(key);
        if (held is not null)
        {
            return [.. held];
        }
        // Nothing held: the default stands. A default that is itself a value to hold (0.3) is read the same way, so it meets its choice (0.30).
        var (made, madeError) = NodeSettings.With(new NodeSettings(), key, [Default(key)]);
        return madeError is null && made?.Get(key) is { } inForce ? [.. inForce] : [];
    }

    // The value the node runs with, as set node spells it.
    private string Running(string key) => key switch
    {
        NodeSettings.LanKey => options.Lan ? "on" : "off",
        NodeSettings.LanLoopbackKey => options.LanLoopbackOnly ? "on" : "off",
        NodeSettings.MaintenanceKey => roles.Maintenance ? "on" : "off",
        NodeSettings.OneFlightPerRepoKey => roles.OneFlightPerRepo ? "on" : "off",
        NodeSettings.OpusCapKey => roles.OpusCap.ToString(CultureInfo.InvariantCulture),
        NodeSettings.DoingLinesPerHourKey => roles.DoingLinesPerHour.ToString(CultureInfo.InvariantCulture),
        NodeSettings.ReviewLimitKey => roles.ReviewLimit.ToString(CultureInfo.InvariantCulture),
        NodeSettings.AcceptFleetFlightsKey => roles.AcceptsFleetFlights ? "on" : "off",
        NodeSettings.RemoteConnectionsKey => NodeSettings.Read(options.SettingsFile).RemoteConnections ?? false ? "on" : "off",
        NodeSettings.RemoteInClaudeKey => NodeSettings.Read(options.SettingsFile).RemoteApproveInClaude ?? false ? "on" : "off",
        NodeSettings.AutopilotKey => roles.Autopilot ? "on" : "off",
        NodeSettings.ReviewDeepFirstKey => roles.ReviewDeepFirst ? "on" : "off",
        NodeSettings.DeleteLandedBranchesKey => roles.DeleteLandedBranches ? "on" : "off",
        NodeSettings.UserSkillsKey => NodeSettings.Read(options.SettingsFile).UserSkills ?? true ? "on" : "off",
        NodeSettings.MergeBatchKey => roles.MergeBatch ? "on" : "off",
        NodeSettings.WorkerLadderKey => roles.WorkerLadder ? "on" : "off",
        // Never the token itself: present or absent.
        NodeSettings.ShortcutTokenKey => roles.ShortcutToken is { Length: > 0 } ? "set" : "",
        NodeSettings.SignInKeyKey => signIn.KeySaid,
        NodeSettings.BenchSpSecretKey => NodeSettings.Read(options.SettingsFile).BenchSpSecret is { Length: > 0 } ? "set" : "",
        NodeSettings.BenchCloudKey => NodeSettings.Read(options.SettingsFile).BenchCloudEffective ? "on" : "off",
        _ when NodeSettings.IsBenchKey(key) => NodeSettings.Read(options.SettingsFile).Get(key) is { } benchValue ? string.Join(' ', benchValue) : Default(key),
        NodeSettings.LanPortKey => options.LanPort.ToString(CultureInfo.InvariantCulture),
        NodeSettings.MachineKey => options.Machine,
        NodeSettings.RepoRootsKey => Join(key, options.RepoRoots),
        NodeSettings.UpdatePolicyKey => options.UpdatePolicy.Name(),
        NodeSettings.UpdateChannelKey => options.UpdateChannel.Name(),
        NodeSettings.MaxJobsKey => new JobLimit(jobs.MaxRunning, jobs.AutoJobs).Text(JobLimit.MaxJobsAutoCeiling),
        NodeSettings.JobsPerRepoKey => new JobLimit(jobs.JobsPerRepo, jobs.AutoJobsPerRepo).Text(JobLimit.JobsPerRepoAutoCeiling),
        NodeSettings.GuiSlotsKey => jobs.GuiSlots.ToString(CultureInfo.InvariantCulture),
        NodeSettings.JobPriorityKey => Pilot.Node.Flights.JobPriorities.Name(jobs.Priority),
        NodeSettings.JobPlaneOutputKey => jobs.PlaneOutput ? "on" : "off",
        NodeSettings.JobBuildCacheKey => jobs.BuildCache ? "on" : "off",
        NodeSettings.JobMemoryKey => (jobs.MinFreeMemory / (double)(1L << 30)).ToString(CultureInfo.InvariantCulture),
        NodeSettings.HeavyMemoryKey => (jobs.HeavyMemoryFloor / (double)(1L << 30)).ToString(CultureInfo.InvariantCulture),
        NodeSettings.MergeMethodKey => roles.MergeMethod,
        NodeSettings.ToastsKey => roles.Toasts,
        NodeSettings.McpTransportKey => roles.McpTransport,
        NodeSettings.PrWatchIdleKey => NodeSettings.DurationText(roles.PrWatchIdle),
        NodeSettings.AdoptAfterKey => NodeSettings.DurationText(roles.AdoptAfter),
        NodeSettings.MaintenanceEveryKey => roles.MaintenanceEvery is { } every ? NodeSettings.ArchiveDurationText(every) : "off",
        NodeSettings.MaintenanceIdleKey => NodeSettings.DurationText(roles.MaintenanceIdle),
        NodeSettings.RebootBoundKey => NodeSettings.DurationText(roles.RebootBound),
        NodeSettings.ArchiveLandedAfterKey => roles.ArchiveLandedAfter is { } archiveAfter ? NodeSettings.DurationText(archiveAfter) : "off",
        NodeSettings.ForgetEndedAfterKey => roles.ForgetEndedAfter is { } forgetAfter ? NodeSettings.DurationText(forgetAfter) : "off",
        NodeSettings.MaxGoAroundsKey => roles.MaxGoArounds.ToString(CultureInfo.InvariantCulture),
        NodeSettings.ScratchDaysKey => roles.ScratchDays.ToString(CultureInfo.InvariantCulture),
        NodeSettings.DesignerKeepKey => roles.DesignerKeep.ToString(CultureInfo.InvariantCulture),
        NodeSettings.PackageAgeDaysKey => roles.PackageAgeDays.ToString(CultureInfo.InvariantCulture),
        NodeSettings.GitPruneDaysKey => roles.GitPruneDays.ToString(CultureInfo.InvariantCulture),
        NodeSettings.MaintenancePruneHoursKey => roles.MaintenancePruneHours ?? "",
        NodeSettings.DiskAlertGbKey => roles.DiskAlertGb.ToString(CultureInfo.InvariantCulture),
        NodeSettings.FlightCiRedRunsKey => roles.FlightCiRedRuns.ToString(CultureInfo.InvariantCulture),
        NodeSettings.FlightCiJobsKey => roles.FlightCiJobs.ToString(CultureInfo.InvariantCulture),
        NodeSettings.AutopilotCiGrantsKey => roles.AutopilotCiGrants.ToString(CultureInfo.InvariantCulture),
        NodeSettings.AutopilotStallMinutesKey => roles.AutopilotStallMinutes.ToString(CultureInfo.InvariantCulture),
        NodeSettings.AutopilotInvestigationsKey => roles.AutopilotInvestigations.ToString(CultureInfo.InvariantCulture),
        _ when NodeSettings.StaleKeys.Contains(key) => roles.Stale.Value(key).ToString(CultureInfo.InvariantCulture),
        NodeSettings.StartLimitKey => roles.StartLimit.ToString(CultureInfo.InvariantCulture),
        NodeSettings.FiveHourPaceKey => roles.FiveHourPace ? "on" : "off",
        NodeSettings.PriorityStartLimitKey => (NodeSettings.Read(options.SettingsFile).PriorityStartLimit ?? 98).ToString(CultureInfo.InvariantCulture),
        // The row showed no value at all for this key (it fell to ""), so no choice was ever the lit one.
        NodeSettings.WeekLimitKey => roles.WeekLimit.ToString(CultureInfo.InvariantCulture),
        NodeSettings.WeekPaceKey => NodeSettings.Read(options.SettingsFile).WeekPace is { } pace ? pace.ToString(CultureInfo.InvariantCulture) : "off",
        NodeSettings.SpendAlertKey => (NodeSettings.Read(options.SettingsFile).SpendAlert ?? 3).ToString(CultureInfo.InvariantCulture),
        NodeSettings.WatchtowerCompactShareKey => roles.WatchtowerCompactShare.ToString(CultureInfo.InvariantCulture),
        NodeSettings.WatchtowerChatMessagesKey => roles.WatchtowerChatMessages.ToString(CultureInfo.InvariantCulture),
        NodeSettings.WatchtowerCompactIdleKey => ((int)roles.WatchtowerCompactIdle.TotalMinutes).ToString(CultureInfo.InvariantCulture),
        NodeSettings.WatchtowerCompactAboveKey => (roles.WatchtowerCompactAbove / 1000).ToString(CultureInfo.InvariantCulture),
        NodeSettings.PriorityReposKey => string.Join('\n', NodeSettings.Read(options.SettingsFile).PriorityRepos ?? []),
        NodeSettings.RepoTrackersKey => string.Join('\n', NodeSettings.Read(options.SettingsFile).RepoTrackers ?? []),
        NodeSettings.NoAutoMergeReposKey => string.Join('\n', NodeSettings.Read(options.SettingsFile).NoAutoMergeRepos ?? []),
        NodeSettings.SubTaskReposKey => string.Join('\n', NodeSettings.Read(options.SettingsFile).SubTaskRepos ?? []),
        NodeSettings.SummaryModelKey => roles.SummaryModel,
        _ when RoleOf(key) is { } role => roles.Range(role).ToString(),
        _ => "",
    };

    // The role a range key is for.
    private static string? RoleOf(string key) => RoleModels.Roles.FirstOrDefault(r => key == RoleModels.RangeKey(r));

    /// <summary>
    /// Every setting key's meaning, one row a key (#937): its label, detail and choices, its default, whether it is in force as soon as it is
    /// saved (with no restart), and whether it holds a list whose items are a line each (a folder may hold a space). They were four switches
    /// over the same keys; <c>SettingKeysTests</c> holds the rows to the golden table they were moved from, so a key keeps what it was. A role's
    /// range, a model key, a stale bound and a cloud bench's key are live by their group (<see cref="NodeSettings.IsLayeredKey"/>,
    /// <see cref="NodeSettings.StaleKeys"/>, <see cref="NodeSettings.IsBenchKey"/>), whatever their row says. Read lazily: a default or a detail
    /// that reads the machine or the built-in models reads it at each call, as the switches did.
    /// </summary>
    private sealed record KeyRow(string Key, string Group, Func<(string Label, string Detail, string[] Choices)> Said, Func<string> Default, bool Live, bool Many, SettingCondition? When, bool Needed);

    private static readonly Dictionary<string, KeyRow> Rows = BuildRows();

    private static Dictionary<string, KeyRow> BuildRows()
    {
        // The group is required, so a setting without one does not compile (PIL1896); the condition and whether it is needed are optional.
        static KeyRow Row(string key, string group, Func<(string Label, string Detail, string[] Choices)> said, Func<string> made, bool live = false, bool many = false, SettingCondition? when = null, bool needed = false) =>
            new(key, group, said, made, live || NodeSettings.IsLayeredKey(key) || NodeSettings.StaleKeys.Contains(key) || NodeSettings.IsBenchKey(key), many, when, needed);

        List<KeyRow> rows =
        [
            Row(NodeSettings.LanKey, SettingGroups.Machine, () => ("On the LAN", "Listen on the LAN and announce it: only a machine paired with this one, which you allow, sees anything there or commands it", ["on", "off"]),
                () => "off"),
            Row(NodeSettings.MaintenanceKey, SettingGroups.Machine, () => ("Maintenance", "While on, this node takes no new flight: a create-flight is refused with the reason; flights in the air, held ones, legs, reviews, landings and jobs carry on", ["on", "off"]),
                () => "off", live: true),
            Row(NodeSettings.ReviewLimitKey, SettingGroups.Usage, () => ("Review limit", "The most reviews and PR fixers this node runs at once, whatever their model: each builds and tests in its own worktree. A start past it waits for a slot, and starts nothing while free memory is under the floor. 0 for no limit", ["1", "2", "3", "0"]),
                () => "2", live: true),
            Row(NodeSettings.DoingLinesPerHourKey, SettingGroups.Usage, () => ("Doing lines per hour", "The most one-line summaries of what a flight is doing (written by Haiku, the one model call a change starts by itself) the node writes in any hour, 20 unless set. Whole numbers from 0 to 120: 0 turns the lines off and takes the kept ones away. They are written only while a window is open (a client attached), never during a usage hold", ["10", "20", "40", "0"]),
                () => "20", live: true),
            Row(NodeSettings.OpusCapKey, SettingGroups.Usage, () => ("Opus cap", "The most Opus sessions (workers, planners, fixers, reviewers; a role left to Claude Code's default counts) the fleet runs at once; a start past it waits for a slot. An idle session waiting on a person (an open card) or on a job of its own queued or running holds no slot; pilot status lists them as not counted. 0 for no cap. One value for the fleet: held by the node that keeps the count, the lowest-named one this fleet reaches, and a set on any node is sent there", ["0", "2", "3", "4"]),
                () => "3", live: true),
            Row(NodeSettings.OneFlightPerRepoKey, SettingGroups.Flights, () => ("One flight per repo", "While on, a repo has one flight in the air at a time, on any node of the fleet; the others wait, those the rest depend on first. A flight marked priority goes ahead. One value for the fleet: held by the node that keeps the Opus count (the lowest-named one this fleet reaches), and a set on any node is sent there", ["on", "off"]),
                () => "off", live: true),
            Row(NodeSettings.AcceptFleetFlightsKey, SettingGroups.Flights, () => ("Accept fleet flights", "Whether this node is willing to take a flight another node of the fleet routes to it, when a new flight is made", ["on", "off"]),
                () => "off", live: true, when: SettingCondition.On(NodeSettings.LanKey, "on")),
            Row(NodeSettings.AutopilotKey, SettingGroups.Autopilot, () => ("Autopilot", "While on, the watchtower runs with a standing goal: it keeps the fleet moving on its own account, Sonnet keeping watch and Opus thinking, and asks you only as a last resort. Off by default. Only you can change it, never a session", ["on", "off"]),
                () => "off", live: true),
            Row(NodeSettings.DeleteLandedBranchesKey, SettingGroups.CleanUp, () => ("Delete landed branches", "While on, the node deletes a landed flight's branch locally and on origin, but only when its tip is the merged head: a branch with a commit past it, checked out elsewhere, or of a flight with a live session is kept and says why. Off keeps branches as they are", ["on", "off"]),
                () => "on", live: true),
            Row(NodeSettings.ReviewDeepFirstKey, SettingGroups.Flights, () => ("Deep first review", "While on, the first review of a large diff runs on the reviewer's max; a re-review always runs on the leg model (the worker's) and reads only what changed. Off, the first review runs on the reviewer model too", ["on", "off"]),
                () => "on", live: true),
            Row(NodeSettings.UserSkillsKey, SettingGroups.Machine, () => ("User skills", "While on, the node installs the Claude Code skills it carries (merge-queue, flight-watch) into the profile's skills folder at setup and at every start, so a release that changes one reaches this machine with its update; a skill changed by hand, or a folder of the same name pilot did not write, is kept. Off takes out the ones pilot wrote and nobody changed", ["on", "off"]),
                () => "on", live: true),
            Row(NodeSettings.MergeBatchKey, SettingGroups.Flights, () => ("Merge batches", "While on, a repo's merge queue entries that are ready (review passed at their head, checks green, nothing GitHub would refuse) are merged into one batch branch (pilot/batch/repo-machine-start-n: its base plus each PR, plain git), its CI run once on a draft PR from it, and landed together on green by a plain push of the base to the batch head. Only where the node may push the base: entries merged by merge, a base with no merge queue and no branch protection or rules (a queue repo batches by its own ruleset's group size). A red or conflicting batch, or one whose CI never starts, falls back to one entry at a time. A batch forms only from merges that overlap (asked while another merge of the repo is under way); an armed merge or one the node asks itself is asked one at a time and merges alone. Off by default", ["on", "off"]),
                () => "off", live: true),
            Row(NodeSettings.WorkerLadderKey, SettingGroups.Models, () => ("Worker ladder", "While on, a leg redone steps its fresh worker up by attempt: attempts 1 and 2 on the leg's model and effort, attempt 3 on opus, attempt 4 on opus at xhigh, never below the leg's plan nor past the worker range's max; off keeps the leg's model", ["on", "off"]),
                () => "on"),
            Row(NodeSettings.SignInKeyKey, SettingGroups.Machine, () => ("Sign-in key", "The Web API key of pilot's Firebase project, which signing in with GitHub needs (see the setup checklist). pilot's downloads have it built in, so enter one only in a pilot that you built yourself, or to use another. It is kept with your user's secrets and not in the settings file. Only whether there is one is shown", []),
                () => "", live: true),
            Row(NodeSettings.ShortcutTokenKey, SettingGroups.Trackers, () => ("Shortcut token", "The Shortcut API token that reads a story's title when a flight is made on one (sc-N); the SHORTCUT_API_TOKEN variable wins over it. Only whether it is set is shown", []),
                () => "", live: true),
            Row(NodeSettings.BenchCloudKey, SettingGroups.Cloud, () => ("Cloud benches", "Whether a bench may go to Azure. Off: every bench runs on this machine and none of the Azure settings below count, whatever is saved (the values are kept for next time). Unset, it is on exactly when bench-subscription and bench-resource-group are both saved, so nobody's benches change. A bench already on a VM when it is turned off still ends and is cleaned up", ["on", "off"]),
                () => "off"),
            Row(NodeSettings.BenchSubscriptionKey, SettingGroups.Cloud, () => ("Bench subscription", "The Azure subscription id (a GUID) a cloud bench's spot VM is made in. With the resource group it turns cloud benches on; left out, every bench runs on this machine as before. pilot bench --local keeps one local", []),
                () => "", when: SettingCondition.On(NodeSettings.BenchCloudKey, "on"), needed: true),
            Row(NodeSettings.BenchResourceGroupKey, SettingGroups.Cloud, () => ("Bench resource group", "The Azure resource group a cloud bench's VM and its disks are made in, and deleted from again. With the subscription it turns cloud benches on", []),
                () => "", when: SettingCondition.On(NodeSettings.BenchCloudKey, "on"), needed: true),
            Row(NodeSettings.BenchRegionKey, SettingGroups.Cloud, () => ("Bench region", "The Azure region of the bench VM, as az account list-locations names it. Fixed, so two bench runs compare", ["westeurope", "northeurope", "uksouth", "eastus2"]),
                () => NodeSettings.DefaultBenchRegion, when: SettingCondition.On(NodeSettings.BenchCloudKey, "on")),
            Row(NodeSettings.BenchVmSizeKey, SettingGroups.Cloud, () => ("Bench VM size", "The Azure VM size of the bench VM, a compute-optimised one with a fixed clock for steady numbers. Fixed, so two bench runs compare", ["Standard_F8s_v2", "Standard_F16s_v2", "Standard_D8s_v5"]),
                () => NodeSettings.DefaultBenchVmSize, when: SettingCondition.On(NodeSettings.BenchCloudKey, "on")),
            Row(NodeSettings.BenchImageKey, SettingGroups.Cloud, () => ("Bench image", "The marketplace image of the bench VM, a URN publisher:offer:sku:version (Ubuntu by default). Name a version instead of latest to pin it", []),
                () => NodeSettings.DefaultBenchImage, when: SettingCondition.On(NodeSettings.BenchCloudKey, "on")),
            Row(NodeSettings.BenchSpotPriceKey, SettingGroups.Cloud, () => ("Bench spot price", "The most to pay per VM hour, in USD. A spot VM is evicted when the market passes it, and the bench is queued again once", ["0.15", "0.30", "0.50"]),
                () => NodeSettings.DefaultBenchSpotPrice.ToString(CultureInfo.InvariantCulture), when: SettingCondition.On(NodeSettings.BenchCloudKey, "on")),
            Row(NodeSettings.BenchMonthlyCapKey, SettingGroups.Cloud, () => ("Bench monthly cap", "The most cloud benches may cost in a calendar month, in USD. Once the month has reached it, a bench stays on this machine and says why", ["25", "50", "100"]),
                () => NodeSettings.DefaultBenchMonthlyCap.ToString(CultureInfo.InvariantCulture), when: SettingCondition.On(NodeSettings.BenchCloudKey, "on")),
            Row(NodeSettings.BenchAuthKey, SettingGroups.Cloud, () => ("Bench Azure sign-in", "How the node signs in to Azure: az-login uses this machine's own az login (nothing is stored), service-principal uses the app id, tenant and secret below", [NodeSettings.AuthAzLogin, NodeSettings.AuthServicePrincipal]),
                () => NodeSettings.AuthAzLogin, when: SettingCondition.On(NodeSettings.BenchCloudKey, "on")),
            Row(NodeSettings.BenchSpAppIdKey, SettingGroups.Cloud, () => ("Bench service principal app id", "The service principal's application (client) id, a GUID; used when the sign-in is service-principal", []),
                () => "", when: SettingCondition.On(NodeSettings.BenchAuthKey, NodeSettings.AuthServicePrincipal), needed: true),
            Row(NodeSettings.BenchSpTenantKey, SettingGroups.Cloud, () => ("Bench service principal tenant", "The service principal's tenant, a GUID or its domain; used when the sign-in is service-principal", []),
                () => "", when: SettingCondition.On(NodeSettings.BenchAuthKey, NodeSettings.AuthServicePrincipal), needed: true),
            Row(NodeSettings.BenchSpSecretKey, SettingGroups.Cloud, () => ("Bench service principal secret", "The service principal's secret, kept only in this node's settings file. Only whether it is set is shown", []),
                () => "", when: SettingCondition.On(NodeSettings.BenchAuthKey, NodeSettings.AuthServicePrincipal), needed: true),
            Row(NodeSettings.RemoteConnectionsKey, SettingGroups.Remote, () => ("Allow remote connections", "Your paired devices can connect from any network. The connection is end-to-end encrypted. Can only be changed at this computer", ["on", "off"]),
                () => "off", live: true),
            Row(NodeSettings.RemoteInClaudeKey, SettingGroups.Remote, () => ("Approve in the Claude app", "What needs your approval is also asked in the Claude app, by the watchtower. Whoever is signed in to your Claude account can approve it there. Can only be changed at this computer", ["on", "off"]),
                () => "off", live: true),
            Row(NodeSettings.LanPortKey, SettingGroups.Machine, () => ("LAN port", "The TCP port other machines reach this node on", []),
                () => NodeWire.DefaultLanPort.ToString(CultureInfo.InvariantCulture), when: SettingCondition.On(NodeSettings.LanKey, "on")),
            Row(NodeSettings.LanLoopbackKey, SettingGroups.Machine, () => ("LAN loopback only", "Listen on this machine's loopback only and announce nothing, for a node reached over SSH (pilot nodes add --ssh), as on a cloud VM", ["on", "off"]),
                () => "off", when: SettingCondition.On(NodeSettings.LanKey, "on")),
            Row(NodeSettings.MachineKey, SettingGroups.Machine, () => ("Machine name", "What this machine is called on other nodes and at the front of its session names (DE1-watchtower): two letters and a number. The machines of its fleet take a new one from it by themselves", []),
                () => (MachinePrefixes.Normalise(Environment.GetEnvironmentVariable("PILOT_MACHINE")) ?? MachinePrefixes.FromName(Environment.MachineName))),
            Row(NodeSettings.RepoRootsKey, SettingGroups.Machine, () => ("Repo roots", "Folders of git clones the new-flight wizard offers, beside the flights' own repos", []),
                () => "", many: true),
            Row(NodeSettings.UpdatePolicyKey, SettingGroups.Machine, () => ("Updates", "auto installs a newer pilot at once (jobs carry on under the new node); ask raises a card; off does not look", [.. UpdatePolicies.Names]),
                () => UpdatePolicy.Auto.Name()),
            Row(NodeSettings.UpdateChannelKey, SettingGroups.Machine, () => ("Update channel", "stable follows the tagged releases; beta follows main's every push (a Debug build, needs the .NET runtime)", [.. UpdateChannels.Names]),
                () => UpdateChannel.Stable.Name()),
            Row(NodeSettings.MaxJobsKey, SettingGroups.Jobs, () => ("Jobs at once", "How many background tasks run at once; the rest wait their turn. auto starts the next one when what its kind of command needs (memory and cores, from its past runs) fits the free memory and the cores left after a margin, up to 8 at once; auto:<n> sets another ceiling (pilot settings set max-jobs auto:4). Jobs per repo, Job memory and Heavy memory still apply", ["1", "2", "3", "4", "auto"]),
                () => "1", live: true),
            Row(NodeSettings.GuiSlotsKey, SettingGroups.Jobs, () => ("GUI jobs at once", "How many jobs that open a window (pilot run --gui) run at once on this machine, across repos; they take an ordinary slot too. 0 turns the GUI lane off", ["1", "2", "0"]),
                () => "1"),
            Row(NodeSettings.JobsPerRepoKey, SettingGroups.Jobs, () => ("Jobs per repo", "The most jobs of one repo that run at once, so two heavy builds or test runs of the same repo never share the machine; jobs of other repos take the other slots beside them. 0 for no limit. auto lets a second heavy job of a repo run beside the first when both kinds of command have history and fit the free memory and cores, up to 3 of one repo (auto:<n> for another ceiling); it needs Jobs at once on auto too to start more than the fixed slots", ["1", "2", "3", "0", "auto"]),
                () => "1", live: true, when: SettingCondition.Not(NodeSettings.MaxJobsKey, "1")),
            Row(NodeSettings.JobMemoryKey, SettingGroups.Jobs, () => ("Job memory", "The least free memory, in GB, a second job waits for: a floor under the measured need of its kind of command, never a cap; 0 for the measured need alone. Under auto it is only the floor for a kind of command with no history yet (8 GB when this is 0); a kind that has run before needs what it measured", ["0", "2", "4", "8"]),
                () => "0", live: true, when: SettingCondition.Not(NodeSettings.MaxJobsKey, "1")),
            Row(NodeSettings.HeavyMemoryKey, SettingGroups.Jobs, () => ("Heavy memory", "Below this much free memory, in GB, one heavy job (a test run or a solution build) runs on the whole machine, not one per repo. 4 by default; 0 turns it off", ["4", "8", "0"]),
                () => NodeSettings.HeavyMemoryDefault.ToString(CultureInfo.InvariantCulture), live: true, when: SettingCondition.Not(NodeSettings.MaxJobsKey, "1")),
            Row(NodeSettings.JobPriorityKey, SettingGroups.Jobs, () => ("Job priority", "How much CPU the builds and tests the node starts yield to other work on the machine: below-normal (default) and idle give way, normal is the old behaviour. Claude sessions stay normal", [.. Pilot.Node.Flights.JobPriorities.Names]),
                () => "below-normal", live: true),
            Row(NodeSettings.JobBuildCacheKey, SettingGroups.Jobs, () => ("Job build cache (trial)", "Off by default; a trial (PIL860). While on, a 'dotnet build' a job runs in a plane is run as a restore and Visual Studio's x64 MSBuild with Microsoft.MSBuildCache.Local, which keys each project's outputs on what its build read, so a fresh plane gets the unchanged projects from the cache. The cache root is <data folder>\\build-cache (also holding the cache's logs); it needs Visual Studio, and a machine without it builds as before. docs/build-cache.md has the trial. A job outside a plane, and CI, are untouched", ["on", "off"]),
                () => NodeSettings.JobBuildCacheDefault ? "on" : "off", live: true),
            Row(NodeSettings.JobPlaneOutputKey, SettingGroups.Jobs, () => ("Job plane output", "Off by default: a plane builds on the published packages, so it compiles no sibling and needs no sibling lock; only a 'pilot: sibling source' flight holds clones. While on, a job the node runs in a plane builds every project, sibling clones included, into <plane>/artifacts (MSBuild artifacts output: UseArtifactsOutput and ArtifactsPath in the job's environment), so two planes never write the same sibling obj and such a job takes no sibling lock. A worker's own build outside the node lands in the normal obj, so a later 'test --no-build' through the node must follow a node build. A repo whose .gitignore lacks artifacts/ shows the folder as untracked in its planes", ["on", "off"]),
                () => NodeSettings.JobPlaneOutputDefault ? "on" : "off", live: true),
            Row(NodeSettings.PriorityReposKey, SettingGroups.Usage, () => ("Priority repos", "Repos whose flights keep going past the start limit, up to the priority limit", []),
                () => "", live: true, many: true),
            Row(NodeSettings.RepoTrackersKey, SettingGroups.Trackers, () => ("Repo trackers", "The tracker a bare number means when a flight is made in the repo; a repo not listed means GitHub issues", []),
                () => "", live: true, many: true),
            Row(NodeSettings.NoAutoMergeReposKey, SettingGroups.Flights, () => ("No auto-merge repos", "Repos whose PRs the node never merges by itself; only your own merge lands them", []),
                () => "", live: true, many: true),
            Row(NodeSettings.SubTaskReposKey, SettingGroups.Trackers, () => ("Sub-task repos", "Repos whose flights keep their legs as sub-tasks of the work item: a sub-issue of the GitHub issue, a task on the Shortcut story, one per leg. A repo not listed writes nothing to its tracker", []),
                () => "", live: true, many: true),
            Row(NodeSettings.PriorityStartLimitKey, SettingGroups.Usage, () => ("Priority start limit", "How far into the 5-hour window a priority repo's flight still goes on by itself, in percent", ["95", "98", "100"]),
                () => "98", live: true, when: SettingCondition.Any(NodeSettings.PriorityReposKey)),
            Row(NodeSettings.StartLimitKey, SettingGroups.Usage, () => ("Start limit", "A session the node starts by itself (a leg, a planner, a reviewer, the watchtower, a compaction) goes ahead until the account's 5-hour window is this spent, or at its last 15 minutes' pace is heading past it before the reset (from 2.5 h into the window until its last hour, only if its average since it began heads past it too), in percent; then it waits (for the reset, or a slower pace). With 5-hour pace off, the pace no longer holds a start: only this share spent does", ["80", "90", "95", "100"]),
                () => "90", live: true),
            Row(NodeSettings.FiveHourPaceKey, SettingGroups.Usage, () => ("5-hour pace", $"On by default: a start the node makes by itself also waits while the 5-hour window, at its last {(int)Pilot.Node.Flights.StartGate.RateLooksBack.TotalMinutes} minutes' pace, is heading past the start limit before its reset (and, for up to {(int)Pilot.Node.Flights.StartGate.BlindFor.TotalMinutes} minutes after the node starts, while it has no pace yet and the window is within {(int)Pilot.Node.Flights.StartGate.BlindMargin} points of the limit). Off, it waits only once the window is spent to the start limit, so a burst early in a window holds nothing; the window can then run out before its reset", ["on", "off"]),
                () => NodeSettings.FiveHourPaceDefault ? "on" : "off", live: true),
            Row(NodeSettings.WeekLimitKey, SettingGroups.Usage, () => ("Week limit", "How far into the 7-day window the node rings, once per window, as it starts sessions; it rings and does not wait, in percent", ["80", "90", "95", "100"]),
                () => "90", live: true),
            Row(NodeSettings.PrWatchIdleKey, SettingGroups.Flights, () => ("Pull requests idle read", "How long the node waits between reads of the open PRs while no window shows the Pull requests page (it reads every minute while one does, and at once when one opens it)", ["5m", "15m", "30m", "1h"]),
                () => NodeSettings.DurationText(NodeSettings.DefaultPrWatchIdle), live: true),
            Row(NodeSettings.MaintenanceEveryKey, SettingGroups.CleanUp, () => ("Idle disk sweep every", "How often the node, once it has been idle (maintenance-idle), prunes and collects what gets disk space back (git, LFS, old packages, job folders) and reports the bytes freed on one Handled line. off never runs it. Not the reboot mode, which is the maintenance setting", ["12h", "1d", "7d", "off"]),
                () => NodeSettings.ArchiveDurationText(NodeSettings.DefaultMaintenanceEvery), live: true),
            Row(NodeSettings.MaintenanceIdleKey, SettingGroups.CleanUp, () => ("Idle time before the disk sweep", "How long nothing may be flying, running, queued or under review before the idle-time disk sweep (maintenance-every) starts; work arriving stops it at once", ["5m", "15m", "30m", "1h"]),
                () => NodeSettings.DurationText(NodeSettings.DefaultMaintenanceIdle), live: true, when: SettingCondition.Not(NodeSettings.MaintenanceEveryKey, "off")),
            Row(NodeSettings.RebootBoundKey, SettingGroups.Machine, () => ("Reboot save bound", "How long a session told to save itself for a reboot (pilot node reboot request) has to write its file before the node writes one from what it knows and ends the session", ["2m", "5m", "10m", "30m"]),
                () => NodeSettings.DurationText(NodeSettings.DefaultRebootBound), live: true),
            Row(NodeSettings.ArchiveLandedAfterKey, SettingGroups.Flights, () => ("Archive landed flights after", "How long a landed flight stays in the live state and the lists before the node archives it (nothing open about it, its plane folder gone; its branch is deleted by its own sweep and archiving does not wait for it); the archive keeps it readable (pilot status --archived). off keeps landed flights where they are", ["1d", "3d", "7d", "30d", "off"]),
                () => NodeSettings.DurationText(NodeSettings.DefaultArchiveLandedAfter), live: true),
            Row(NodeSettings.ForgetEndedAfterKey, SettingGroups.CleanUp, () => ("Forget ended jobs, closed cards and PR reviews after", "How long an ended job, a closed card or a closed PR review stays in the live state, the snapshot and the lists before the node takes it out. A job's row, log and artifacts and a card stay on disk, and pilot job <id> and pilot card show <id> still read them; their ids are never used again. A PR review stays on disk too and comes back when its PR is open again. Jobs and cards of a flight still in the state, jobs a live leg or review names, cards a hold still reads, and reviews of a PR that is open stay. At least 1d, the longest hold on a closed card (a dismissal holds a day). off keeps every one", ["1d", "3d", "7d", "off"]),
                () => NodeSettings.DurationText(NodeSettings.DefaultForgetEndedAfter), live: true),
            Row(NodeSettings.AdoptAfterKey, SettingGroups.Flights, () => ("Adopt after", "How long a peer node must have been unheard before this node may take over a flight it flew from the pushed branch (pilot flight adopt); the old node stands down when it returns", ["30m", "1h", "2h", "6h"]),
                () => NodeSettings.DurationText(NodeSettings.DefaultAdoptAfter), live: true, when: SettingCondition.On(NodeSettings.LanKey, "on")),
            Row(NodeSettings.MaxGoAroundsKey, SettingGroups.Flights, () => ("Go-around cap", "How many times a leg may go around, whatever the reason (a failed check, a conflict, red CI, a review). Past it the watchtower and the node send it round no more and a card lists what each round said; only you can send it round again or accept it as it stands", ["3", "5", "8", "12"]),
                () => NodeSettings.DefaultMaxGoArounds.ToString(CultureInfo.InvariantCulture), live: true),
            Row(NodeSettings.DiskAlertGbKey, SettingGroups.CleanUp, () => ("Disk alert", "Free gigabytes on the repos' drive below which the node rings, naming the biggest reclaimable items by unique bytes", ["10", "20", "50"]),
                () => NodeSettings.DefaultDiskAlertGb.ToString(CultureInfo.InvariantCulture), live: true),
            Row(NodeSettings.FlightCiRedRunsKey, SettingGroups.Jobs, () => ("Flight CI red runs", "How many finished runs of one workflow in a row, all red with the same failing tests, stop a flight's pushes: the node rings you with the failures and the runs (continue, land what is green, or split). A PR red for more than 3 hours in a row stops it too. Runner-hours are shown and stop nothing", ["2", "3", "5", "8"]),
                () => NodeSettings.DefaultFlightCiRedRuns.ToString(CultureInfo.InvariantCulture), live: true),
            Row(NodeSettings.FlightCiJobsKey, SettingGroups.Jobs, () => ("Flight CI jobs", "How many of GitHub's 20 CI jobs at once (for the whole owner, shared by every PR, main's pushes and the merge queue) flights may use. The rest stays for the merge queue and main. A flight's push that starts CI (an open PR's push, a new PR, a go-around, a review-notes leg) and a leg's check sent to CI take room from it first, and with none left wait for it by themselves, in priority order, saying so on the flight's line. Applies only while Jobs at once is auto", ["8", "12", "16", "20"]),
                () => Flights.CiCapacity.DefaultFlightShare.ToString(CultureInfo.InvariantCulture), live: true, when: SettingCondition.On(NodeSettings.MaxJobsKey, "auto")),
            Row(NodeSettings.AutopilotCiGrantsKey, SettingGroups.Autopilot, () => ("Autopilot CI grants", "How many times a day (local time) the watchtower may let one CI-stopped flight go on on its own while autopilot is on; it must name the evidence. A further grant that day is yours and rings you. 0 leaves every grant to you", ["0", "1", "2"]),
                () => NodeSettings.DefaultAutopilotCiGrants.ToString(CultureInfo.InvariantCulture), live: true, when: SettingCondition.On(NodeSettings.AutopilotKey, "on")),
            Row(NodeSettings.AutopilotStallMinutesKey, SettingGroups.Autopilot, () => ("Autopilot stall minutes", "Minutes a flight in the air may show no progress (no leg, job, PR or state change) before the watchtower is woken for it while autopilot is on. Woken once per stall", ["30", "60", "120"]),
                () => NodeSettings.DefaultAutopilotStallMinutes.ToString(CultureInfo.InvariantCulture), live: true, when: SettingCondition.On(NodeSettings.AutopilotKey, "on")),
            Row(NodeSettings.AutopilotInvestigationsKey, SettingGroups.Autopilot, () => ("Autopilot investigations", "How many investigator runs (Opus, short, one subject each) the node may start per local day while autopilot is on. Past it the one ring that would have waited says the bound is reached. 0 sends every ring to you as before", ["4", "8", "16"]),
                () => NodeSettings.DefaultAutopilotInvestigations.ToString(CultureInfo.InvariantCulture), live: true, when: SettingCondition.On(NodeSettings.AutopilotKey, "on")),
            Row(NodeSettings.PackageAgeDaysKey, SettingGroups.CleanUp, () => ("Package age days", "How many days a NuGet package version in the global packages folder may go unread (newest last access over the files a build reads, the write time as the floor) before the idle-time disk sweep removes it, when no project.assets.json under a tracked repo, a sibling clone or a live plane and no open PR's pins use it. The newest version of every package always stays", ["7", "14", "30", "90"]),
                () => NodeSettings.DefaultPackageAgeDays.ToString(CultureInfo.InvariantCulture), live: true),
            Row(NodeSettings.MaintenancePruneHoursKey, SettingGroups.CleanUp, () => ("Prune hours", "The local-time window (like 22-06, may wrap midnight) in which the sweep's git gc may prune at the short git-prune-days age; outside it the gc keeps two weeks. Off by default: a repo with a flying flight or a live session in it is never pruned short anyway", ["22-06", "off"]),
                () => "", live: true, when: SettingCondition.Not(NodeSettings.GitPruneDaysKey, "14")),
            Row(NodeSettings.GitPruneDaysKey, SettingGroups.CleanUp, () => ("Git prune days", "How many days an unreachable git object may sit before the idle-time sweep's git gc removes it (a squash-merged landed branch leaves all its commits unreachable). The sweep also sets gc.auto=0 in each repo, so a fetch starts no auto gc", ["1", "3", "7", "14"]),
                () => NodeSettings.DefaultGitPruneDays.ToString(CultureInfo.InvariantCulture), live: true),
            Row(NodeSettings.ScratchDaysKey, SettingGroups.CleanUp, () => ("Scratch days", "How many days a job's scratch folder (~/.claude/jobs/<id>/tmp) may sit, by its newest write, before the node's disk sweep deletes it. The scratch of a landed flight's ended sessions goes at once; state.json and the timeline are kept", ["1", "2", "7", "14"]),
                () => NodeSettings.DefaultScratchDays.ToString(CultureInfo.InvariantCulture), live: true),
            Row(NodeSettings.DesignerKeepKey, SettingGroups.CleanUp, () => ("Designer keep", "Minutes a design's designer stays up, idle and warm, after its last turn before the node ends it (recorded in the session ledger as designer-idle); the owner's next words resume it with its context. 0 ends it at once", ["0", "10", "30", "120"]),
                () => NodeSettings.DefaultDesignerKeep.ToString(CultureInfo.InvariantCulture), live: true),
            Row(NodeSettings.StaleFlightHoursKey, SettingGroups.Stale, () => ("Stale flight hours", "Hours a flight may stay open before the digest and the brief lead with it as stale, saying what it waits on and the one action that moves it. Half the bound is the nearing reading", ["6", "12", "24", "48"]),
                () => NodeSettings.StaleDefault(NodeSettings.StaleFlightHoursKey).ToString(CultureInfo.InvariantCulture)),
            Row(NodeSettings.StalePrHoursKey, SettingGroups.Stale, () => ("Stale PR hours", "Hours a flight's PR may sit open with green CI before it is called stale", ["6", "12", "24", "48"]),
                () => NodeSettings.StaleDefault(NodeSettings.StalePrHoursKey).ToString(CultureInfo.InvariantCulture)),
            Row(NodeSettings.StaleRecheckHoursKey, SettingGroups.Stale, () => ("Stale recheck hours", "Hours a leg may sit rechecking its check (a leg finish waiting on the rerun) before it is called stale", ["1", "2", "4", "8"]),
                () => NodeSettings.StaleDefault(NodeSettings.StaleRecheckHoursKey).ToString(CultureInfo.InvariantCulture)),
            Row(NodeSettings.StaleCardHoursKey, SettingGroups.Stale, () => ("Stale card hours", "Hours a ringing card may stay open before it is called stale", ["1", "2", "4", "8"]),
                () => NodeSettings.StaleDefault(NodeSettings.StaleCardHoursKey).ToString(CultureInfo.InvariantCulture)),
            Row(NodeSettings.StaleUnreachableHoursKey, SettingGroups.Stale, () => ("Stale unreachable hours", "Hours a flight may be held on a flight of a node that cannot be asked before it is called stale, naming the node (#753). The same bound is how long a peer may fail to answer before it is away: every read skips it and a probe tries it every 10 minutes (PIL1312). One setting for both, since either way it says how long a silent node is tolerated", ["1", "2", "4", "8"]),
                () => NodeSettings.StaleDefault(NodeSettings.StaleUnreachableHoursKey).ToString(CultureInfo.InvariantCulture)),
            Row(NodeSettings.StaleHoldsKey, SettingGroups.Stale, () => ("Stale holds", "How many times a flight's hold may pass its timeout (a holding-timeout card raised) before it is called stale; 2 means a repeat", ["2", "3", "4"]),
                () => NodeSettings.StaleDefault(NodeSettings.StaleHoldsKey).ToString(CultureInfo.InvariantCulture)),
            Row(NodeSettings.WeekPaceKey, SettingGroups.Usage, () => ("Week pace", "While set, a start the node makes by itself waits while the 7-day window is spent faster than an even pace: used % above elapsed % plus this margin, in points (on means 10). Priority repos and the watchtower go ahead; the 5-hour rules stay as they are. Off by default", ["off", "5", "10", "20"]),
                () => "off", live: true),
            Row(NodeSettings.SpendAlertKey, SettingGroups.Usage, () => ("Spend alert", "A leg whose rounds have spent more than this share of the 7-day window, in percent, rings with its spend before another round starts. The share is of what this node's ledger holds for the window, so early in a window or on a quiet node one leg is a large share", ["1", "3", "5", "10"]),
                () => "3", live: true),
            Row(NodeSettings.WatchtowerCompactShareKey, SettingGroups.Autopilot, () => ("Watchtower compaction share", "A live watchtower that is idle with more than this share of its context window, in percent, is compacted, once until its context has grown past the share again", ["40", "60", "70", "80"]),
                () => "60", live: true),
            Row(NodeSettings.WatchtowerChatMessagesKey, SettingGroups.Autopilot, () => ("Watchtower chat length", "A watchtower chat of this many person messages since the last compaction is compacted at the next idle look; 0 is off", ["0", "20", "40", "80"]),
                () => "40", live: true),
            Row(NodeSettings.WatchtowerCompactIdleKey, SettingGroups.Autopilot, () => ("Watchtower idle compaction", "Minutes the watchtower sits idle, with more than the context below, before the node writes /compact to it, so it never fills up mid-turn. Kept inside the prompt cache's hour", ["20", "30", "50"]),
                () => "50", live: true),
            Row(NodeSettings.WatchtowerCompactAboveKey, SettingGroups.Autopilot, () => ("Watchtower idle compaction context", "Thousands of tokens of context the idle watchtower must hold for the idle compaction to be worth its turn", ["50", "100", "150"]),
                () => "100", live: true),
            Row(NodeSettings.MergeMethodKey, SettingGroups.Flights, () => ("Merge method", "How a flight's PR is merged: rebase keeps every commit's subject (docs may cite them), squash makes one commit", [.. NodeSettings.MergeMethods]),
                () => "rebase", live: true),
            Row(NodeSettings.ToastsKey, SettingGroups.Machine, () => ("Desktop toasts", "Which Ring cards show a Windows toast: all of them, only the urgent ones (burning, losing work, pilot blind), or none. While the desktop cat (or the GUI) shows the cards, normal toasts are skipped and the cat shows them; urgent ones still toast. A sleeping or hidden cat shows nothing, so toasts come back", [.. NodeSettings.ToastModes]),
                () => NodeSettings.ToastModes[0], live: true),
            Row(NodeSettings.McpTransportKey, SettingGroups.Machine, () => ("MCP transport", "How the sessions the node starts reach pilot's tools: http (the default) has them call the node's own loopback endpoint (no process per session; stdio when the node serves none, and where others have an account on this computer); stdio starts a pilot mcp process for each session. Read when a session starts, so a session already running keeps what it had", [.. NodeSettings.McpTransports]),
                () => NodeSettings.McpTransports[0], live: true),
            Row(NodeSettings.SummaryModelKey, SettingGroups.Models, () => ("Summary model", $"The model of the one call that writes the summary (pilot summary, the Summary card), read at each call. Sonnet, opus or haiku, or a full model id; set for the fleet with --fleet, and this node's own value wins. Built in: {RoleModels.BuiltInSummaryModel}, {RoleModels.SummaryModelWhy}", ["sonnet", "opus", "haiku"]),
                () => RoleModels.BuiltInSummaryModel),
        ];
        // A role's range: its title, what the role is for and the line it may step on, and the built-in range it starts with.
        rows.AddRange(RoleModels.Roles.Select(role => Row(RoleModels.RangeKey(role), SettingGroups.Models,
            () => ($"{Title(role)} range", RangeDetail(role), [.. RoleRange.Line]),
            () => RoleModels.BuiltIn(role).ToString(),
            when: role == RoleModels.Investigator ? SettingCondition.On(NodeSettings.AutopilotKey, "on") : null)));
        return rows.ToDictionary(r => r.Key, StringComparer.Ordinal);
    }

    /// <summary>Whether a setting is in force as soon as it is saved, with no restart: a role's range, the merge
    /// method, the start limits, the priority repos, the job limits, maintenance and whether fleet flights are accepted.</summary>
    internal static bool Live(string key) => Rows.TryGetValue(key, out var row) ? row.Live : NodeSettings.IsLayeredKey(key);

    // A value as a row carries it: a list's items a line each (a folder may hold a space), else the one value.
    private static string Join(string key, IReadOnlyList<string> values) => string.Join(Many(key) ? '\n' : ' ', values);

    // Whether a key holds a list whose items are a line each (a folder may hold a space).
    internal static bool Many(string key) => Rows.TryGetValue(key, out var row) && row.Many;

    // What a key is when neither the command line nor the file says.
    internal static string Default(string key) => Rows.TryGetValue(key, out var row) ? row.Default() : "";

    /// <summary>The key of the group a setting is in (<see cref="SettingGroups"/>); a key that is none has no group.</summary>
    internal static string GroupOf(string key) => Rows.TryGetValue(key, out var row) ? row.Group : "";

    /// <summary>What a setting depends on, or null when it applies whatever the others say.</summary>
    internal static SettingCondition? ConditionOf(string key) => Rows.TryGetValue(key, out var row) ? row.When : null;

    /// <summary>Whether a setting must be given for what it belongs to to work, once it applies.</summary>
    internal static bool NeededOf(string key) => Rows.TryGetValue(key, out var row) && row.Needed;

    internal static (string Label, string Detail, string[] Choices) Describe(string key) => Rows.TryGetValue(key, out var row) ? row.Said() : (key, "", []);

    private static string Title(string role) => char.ToUpperInvariant(role[0]) + role[1..];

    private static string RoleDetail(string role) => role switch
    {
        RoleModels.Watchtower => "The watchtower (the brain) reads cards and runs pilot for hours: the longest-lived session, so the costliest per turn. Its model and effort are passed on every start, crash restart and compaction, never the person's default; a change restarts it on the new ones, in the same conversation, at its next idle",
        RoleModels.Worker => "A leg's worker, unless its plan names a model (leg plan --model), which wins",
        RoleModels.Planner => "Plans a flight's legs from its issue: short-lived, and decides everything after it",
        RoleModels.Designer => "Makes a design in its draft folder from the brief and publishes a version once the check is clean: one session per design, started again with its context on each brief piece",
        RoleModels.Investigator => "The thinking tier of the standing goal: a short session the node starts with the evidence in its brief (a repeat, a stale flight, a card bound for the ring, the digest) that ends with one decision: an issue and a flight, an action, or one ring to you",
        _ => "Reviews a flight's PR before its merge card",
    };

    private static string RangeDetail(string role)
    {
        var built = RoleModels.BuiltIn(role);
        var max = role switch
        {
            RoleModels.Worker => "the max is the highest the worker ladder steps a redone leg to",
            RoleModels.Reviewer => "the max is what a deep review runs on",
            _ => "the max is the highest a session of the role may step to",
        };
        return $"{RoleDetail(role)}. A range: the pair it starts on and its max, as sonnet-high..opus-medium over the line {RoleRange.Line[0]} to {RoleRange.Line[^1]}; {max}; effort max is never allowed; a bare model leaves the effort to Claude Code. Built in: {built}, {RoleModels.BuiltInWhy(role)}";
    }
}
