using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node.Updates;

/// <summary>
/// Keeps an installed release of pilot (the node, the CLI, the GUI and the TUI, one folder) on the latest release of
/// SharpAstro/pilot, by its <see cref="UpdatePolicy"/>: <c>auto</c> installs it at once, jobs running or not (a job runs
/// detached from the node and the next node follows it again), and says so on a Handled card; <c>ask</c> raises a For-you
/// card with <b>Update</b>; <c>off</c> does not look. <c>pilot update</c> installs it now whatever the policy.
/// </summary>
/// <remarks>
/// The node installs the release into the folder it runs from (<see cref="ReleaseInstall"/>), then starts the new
/// <c>pilot-node</c> with <c>--after &lt;its pid&gt;</c> and its own arguments, and stops: the new one waits for it to
/// exit and takes the socket. Before the new one is started, the commands that are running are waited for, 2 minutes at most
/// (<see cref="RunningCommands"/>): the new node waits that long for this one, so its wait must not run out during this one. The flights, legs and sessions are the store's, so they carry on; a client resumes its
/// stream; workers and the watchtower are processes of their own and keep running. A GUI or TUI open at the time runs
/// on from its renamed-aside binary until it is reopened.
/// </remarks>
public sealed class NodeUpdater(NodeState state, NodeOptions options, IReleaseFeed feed, TimeProvider time,
    IHostApplicationLifetime lifetime, ILogger<NodeUpdater> logger, RunningCommands? running = null) : BackgroundService
{
    public const string Kind = "update";
    public const string Repo = "SharpAstro/pilot";

    /// <summary>The workflow files whose builds the node installs. It asks for them by these names, so renaming one leaves the nodes that are out
    /// there without a build they take.</summary>
    public static ReleaseWorkflows Workflows { get; } = new(Release: "release.yml", Beta: "dotnet.yml");

    /// <summary>The release zips: <c>pilot-&lt;version&gt;-&lt;rid&gt;.zip</c>, each with the four binaries.</summary>
    public static ReleaseLayout Layout { get; } = new("pilot",
        [.. new[] { "pilot-node", "pilot", "pilot-gui", "pilot-tui" }.Select(Executable)]);

    /// <summary>This build's version, without the commit (<c>2.0.12</c>); a local build is <c>2.0.0</c>.</summary>
    public static string CurrentVersion { get; } = ReleaseVersions.Plain(
        typeof(NodeUpdater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0");

    /// <summary>How long after the start it first looks, and how often after that.</summary>
    public TimeSpan FirstCheckAfter { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan CheckEvery { get; init; } = TimeSpan.FromHours(6);

    /// <summary>How often a node on the beta channel looks: main moves far more often than releases are tagged.</summary>
    public TimeSpan BetaCheckEvery { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>The folder this process runs from.</summary>
    public static string DefaultInstallFolder { get; } = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    /// <summary>The folder the node runs from, which a release replaces.</summary>
    public string InstallFolder { get; init; } = DefaultInstallFolder;

    public string Version { get; init; } = CurrentVersion;

    /// <summary>The run record the update swap gives its reason to; null gives the swap no record (the node registers its own).</summary>
    internal NodeExitRecord? Exit { get; set; }

    /// <summary>Starts the installed node to take over from this one; false if it did not start. A test replaces it.</summary>
    public Func<string, bool> StartSuccessor { get; init; } = NodeRestarter.Start;

    /// <summary>Whether the node's systemd unit restarts it, so no successor is started. A test replaces it.</summary>
    public Func<string, bool> RestartedBySystemd { get; init; } = NodeRestarter.UnderSystemdUnit;

    /// <summary>Runs the staged <c>pilot-node --version</c> before it goes in: a release that does not start here is not
    /// installed. A test replaces it.</summary>
    public Func<string, string, CancellationToken, Task<string?>> Smoke { get; init; } = SmokeAsync;

    /// <summary>When GitHub's GraphQL hold ends, if one is in force; read when a refusal does not say when its limit resets. A test replaces it.</summary>
    public Func<DateTimeOffset?> HeldUntil { get; init; } = () => NodeTraffic.Shared.GhBudget.HeldUntil();

    private readonly SemaphoreSlim _installing = new(1, 1);
    // When an install refused for GitHub's rate limit is tried again; null when none waits.
    private DateTimeOffset? _retryAt;
    // The version and retry time the log last said a rate-limit wait for, so each says it once.
    private (string Version, DateTimeOffset At)? _toldWaiting;
    // The version a card was last raised for, and the one an install last failed for.
    private string? _offered;
    private string? _failed;
    // The version auto-update last declined to install again, so the log says it once.
    private string? _declined;
    // Why nobody could say who built a release, as the log last said it, so each reason is said once.
    private string? _toldUnknown;

    /// <summary>The release this folder is, when it is one; null for a build of one's own.</summary>
    public ReleaseBuild? Installed => ReleaseInstall.Installed(InstallFolder, Version);

    /// <summary>The way back from an update that does not start, for this install, data folder and version.</summary>
    private UpdateRollback Rollback => new(InstallFolder, options.DataFolder, Version);

    /// <summary>
    /// Clears what earlier installs left, before the node answers anybody: an install that is pressed as soon as it does has its own files in the folder that
    /// goes here. (All of <see cref="ExecuteAsync"/> runs beside the start of the host.)
    /// </summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (Installed is not null && ReleaseInstall.CleanAside(InstallFolder) is > 0 and var left)
        {
            logger.LogInformation("update: {Left} file(s) a former release left aside are still in use; they go at a later start", left);
        }
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            // A node that was put back on the last release says so once, with the error the new one died of.
            if (Installed is not null && Rollback.Tell(state) is { } told)
            {
                logger.LogWarning("update: {Title}", told.Title);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
        {
            logger.LogWarning(ex, "update: the card about the update that was rolled back could not be raised");
        }
        if (options.UpdatePolicy == UpdatePolicy.Off || Installed is null)
        {
            // A build of one's own never looks: pilot update installs a release over it, by hand.
            return;
        }
        var next = time.GetUtcNow() + FirstCheckAfter;
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                var now = time.GetUtcNow();
                var wait = next - now;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, time, stopping);
                }
                if (time.GetUtcNow() >= next)
                {
                    _retryAt = null;
                    next = time.GetUtcNow() + (options.UpdateChannel == UpdateChannel.Beta ? BetaCheckEvery : CheckEvery);
                    await CheckAsync(stopping);
                    next = NextCheck(next);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
            {
                // A gh pipe read that runs out of its time outside the feed's own catches must not stop the node.
                logger.LogWarning(ex, "update: one check failed; looking again at {At:HH:mm:ss}Z", next);
            }
        }
    }

    /// <summary>The next check: the retry time of an install GitHub's rate limit refused when it is sooner than <paramref name="normal"/>, else <paramref name="normal"/>.</summary>
    internal DateTimeOffset NextCheck(DateTimeOffset normal) => _retryAt is { } retry && retry < normal ? retry : normal;

    /// <summary>When an install GitHub's rate limit refused is tried again; null when none waits.</summary>
    internal DateTimeOffset? RetryAt => _retryAt;

    /// <summary>Looks for a newer release and does what the policy says with it.</summary>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (await feed.LatestAsync(cancellationToken) is not { } latest || !ReleaseVersions.IsNewer(Version, latest.Version))
        {
            return;
        }
        // A version that did not start twice here is not offered or installed again, under any policy; a newer one is, and
        // update node install by hand still installs it (RunAsync does not come through here).
        if (Rollback.IsRolledBack(latest.Version))
        {
            if (_declined != latest.Version)
            {
                _declined = latest.Version;
                logger.LogInformation("update: pilot {Latest} did not start twice on this node and it went back to {Version}; it is not installed again, a newer release or pilot update node install does", latest.Version, Version);
            }
            return;
        }
        if (options.UpdatePolicy == UpdatePolicy.Auto)
        {
            await InstallAsync(latest, "node", cancellationToken, automatic: true);
        }
        else if (options.UpdatePolicy == UpdatePolicy.Ask && _offered != latest.Version)
        {
            _offered = latest.Version;
            state.CloseCardsAbout(Verbs.NodeTarget, $"pilot {latest.Version} is out", Kind);
            state.RaiseCard(CardBin.ForYou, Kind, Verbs.NodeTarget, $"pilot {latest.Version} is out (this is {Version})",
                $"The node installs it and restarts; flights, sessions and jobs carry on.",
                [new CardChoice { Label = $"Install {latest.Version} and restart", Verb = Verbs.Update, Target = Verbs.NodeTarget, Args = [UpdateArgs.Install] }],
                latest.Url);
        }
    }

    /// <summary><c>update node [check|install] [--adopt]</c>: says whether a newer release is out, or installs it now.</summary>
    public async Task<CommandResult> RunAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var args = command.Args ?? [];
        var check = args.Contains(UpdateArgs.Check);
        var adopt = args.Contains(UpdateArgs.Adopt);
        if (Installed is null && !adopt)
        {
            return state.Complete(command,
                $"this node runs from a build of its own ({InstallFolder} has no {ReleaseInstall.MarkerName} for {Version}); "
                + $"pilot update --adopt replaces it with the latest release");
        }
        if (await feed.LatestAsync(cancellationToken) is not { } latest)
        {
            return state.Complete(command, $"no answer from {Repo}'s releases (gh api repos/{Repo}/releases/latest)");
        }
        if (!ReleaseVersions.IsNewer(Version, latest.Version) && !(adopt && Installed is null))
        {
            return state.Complete(command, null, way: $"{Version} is current");
        }
        if (check)
        {
            return state.Complete(command, null, way: $"{latest.Version} is out; this is {Version}");
        }
        var carrying = Carrying();
        var error = await InstallAsync(latest, command.Who, cancellationToken, automatic: false);
        return state.Complete(command, error, way: error is null ? $"{Version} -> {latest.Version}; the node restarts{carrying}" : null);
    }

    private const string RestartingAlready = $"{NodeRestarter.AlreadyRestarting}; run the update again once it is back";

    /// <summary>Installs <paramref name="release"/> and hands over to it, jobs running or waiting or not, once the commands
    /// running are done. Returns why not, or null once the node is stopping for its successor.</summary>
    private async Task<string?> InstallAsync(Release release, string who, CancellationToken cancellationToken, bool automatic)
    {
        if (running?.Stopping == true)
        {
            return RestartingAlready;
        }
        if (!await _installing.WaitAsync(0, cancellationToken))
        {
            return "an update is being installed already";
        }
        // The node's one stop, taken before anything is swapped and kept once the node is stopping.
        var claimed = false;
        var stopping = false;
        try
        {
            var old = Installed;
            var rid = old?.Rid ?? RuntimeInformation.RuntimeIdentifier;
            var (staging, staged) = await ReleaseInstall.StageAsync(feed, release, InstallFolder, rid, Layout, cancellationToken);
            if (await Smoke(Path.Combine(staging, Executable("pilot-node")), release.Version, cancellationToken) is { } broken)
            {
                throw new ReleaseInstallException($"the staged pilot-node did not start: {broken}");
            }
            if (running is not null && !(claimed = running.TryClaimStop()))
            {
                return RestartingAlready;
            }
            // The way back, before the swap: the release this folder is, kept whole in previous/, and the record the new node counts its
            // starts in. A build of one's own has no release to keep: it is never rolled back, and no record of an older update stays.
            var rollback = Rollback;
            if (old is not null)
            {
                rollback.KeepPrevious(old);
                rollback.Expect(release.Version);
            }
            else
            {
                rollback.Forget();
            }
            if (ReleaseInstall.Swap(staging, staged, InstallFolder, old) is { } failed)
            {
                rollback.Forget();
                throw new ReleaseInstallException($"it could not go in: {failed}");
            }
            var node = Path.Combine(InstallFolder, Executable("pilot-node"));
            if (running is not null)
            {
                // Not the caller's token: the release is in, so a caller that stops listening must not leave the node unrestarted.
                await running.WaitAsync($"update: pilot {release.Version}", lifetime.ApplicationStopping);
            }
            var line = $"pilot {Version} -> {release.Version}, installed by {who}; the node restarts{Carrying()}";
            if (!RestartedBySystemd(node) && !StartSuccessor(node))
            {
                // Installed but not running: the next start of the node (the GUI starts one) is the new one.
                state.RaiseCard(CardBin.Ring, Kind, Verbs.NodeTarget, $"pilot {release.Version} is installed but the node did not restart",
                    $"{node} did not start; this node ({Version}) runs on until it is stopped. Start pilot-node, or open pilot-gui.");
                return $"{release.Version} is installed, but {node} did not start";
            }
            state.CloseCardsAbout(Verbs.NodeTarget, $"pilot {release.Version} installed", Kind, NodeRestarter.FailedKind);
            state.RaiseCard(CardBin.Handled, Kind, Verbs.NodeTarget, line, null, null, release.Url);
            logger.LogInformation("update: {Line}", line);
            Exit?.Planned($"update swap: {line}");
            stopping = true;
            lifetime.StopApplication();
            return null;
        }
        catch (ReleaseInstallException ex) when (ex.InnerException is ReleaseRateLimitedException limited)
        {
            // GitHub's limit is a wait, not a failure: no card, _failed untouched, and the check loop comes back once it resets.
            var now = time.GetUtcNow();
            var retry = limited.ResetAt is { } reset && reset > now ? reset
                : HeldUntil() is { } held && held > now ? held
                : now + GhBudget.UnknownReset;
            if (automatic)
            {
                // Only the check loop comes back; a manual install (RunAsync) has nothing that retries, so it records no time.
                _retryAt = retry;
            }
            if (_toldWaiting != (release.Version, retry))
            {
                _toldWaiting = (release.Version, retry);
                logger.LogInformation(limited, "update: {Version} not downloaded, GitHub's rate limit is reached; trying again at {At:HH:mm:ss}Z", release.Version, retry);
            }
            return automatic
                ? $"GitHub's rate limit refused the download of {release.Version}; the node tries again at {retry:HH:mm:ss}Z"
                : $"GitHub's rate limit refused the download of {release.Version}; install again after {retry:HH:mm:ss}Z";
        }
        catch (ReleaseInstallException ex) when (ex.InnerException is ReleaseBuilderUnknownException)
        {
            // Nobody could be asked who built it, which says nothing against the release: no card, _failed untouched, and the next look asks again.
            if (_toldUnknown != ex.Message)
            {
                _toldUnknown = ex.Message;
                logger.LogWarning("update: {Version} not installed, {Why}; the next look asks again", release.Version, ex.Message);
            }
            return $"{ex.Message}; {release.Version} is not installed, run the update again later";
        }
        catch (ReleaseInstallException ex)
        {
            // The exception the reason came from goes to the log whole (type, HRESULT, stack); the card keeps the reason only.
            logger.LogWarning(ex.InnerException, "update: {Version} not installed: {Why}", release.Version, ex.Message);
            if (_failed != release.Version)
            {
                _failed = release.Version;
                state.RaiseCard(CardBin.ForYou, Kind, Verbs.NodeTarget, $"pilot {release.Version} could not be installed: {LegCommander.OneLine(ex.Message)}", ex.Message,
                    [new CardChoice { Label = $"Install pilot {release.Version} again", Verb = Verbs.Update, Target = Verbs.NodeTarget, Args = [UpdateArgs.Install] }], release.Url);
            }
            return ex.Message;
        }
        finally
        {
            if (claimed && !stopping)
            {
                running?.ReleaseStop();
            }
            _installing.Release();
        }
    }

    // The jobs running or waiting, said as what they do through the restart: ", 2 jobs carry on", or nothing.
    private string Carrying() => NodeRestarter.JobsCarryOn(state) is { } jobs ? $"; {jobs}" : "";

    private static string Executable(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    private static async Task<string?> SmokeAsync(string node, string version, CancellationToken cancellationToken)
    {
        try
        {
            var start = new ProcessStartInfo(node, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(start) ?? throw new IOException("it did not start");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            if (!await Flights.ProcessContainment.WaitForExitAsync(process, TimeSpan.FromSeconds(30), TimeProvider.System, cancellationToken))
            {
                throw new OperationCanceledException(timeout.Token);
            }
            return process.ExitCode != 0 ? $"--version exited with {process.ExitCode}"
                : ReleaseVersions.Plain(output.Trim()) != version ? $"it says it is {output.Trim()}, not {version}"
                : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return ReleaseInstall.Why(ex);
        }
    }
}

/// <summary>The arguments of <c>update node</c>.</summary>
public static class UpdateArgs
{
    /// <summary>Say whether a newer release is out, and install nothing.</summary>
    public const string Check = "check";

    /// <summary>Install it now (what the cards' buttons send; also what no argument does).</summary>
    public const string Install = "install";

    /// <summary>Install the latest release over a build of one's own, which then becomes an installed release.</summary>
    public const string Adopt = "--adopt";
}
