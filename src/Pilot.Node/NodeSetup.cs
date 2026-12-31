using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Pilot.Node.Updates;
using SessionMcpConfig = Pilot.Node.Flights.SessionMcpConfig;

namespace Pilot.Node;

/// <summary>
/// What it takes for this machine's node to be part of the fleet, as a checklist, and the fixes the node can make
/// itself: started at logon, pilot's hooks in Claude Code's settings, on the LAN, let through the firewall, its
/// build folders (and, on request, build processes) excluded from Windows Defender's scans, its watchtower's folder trusted, gh signed in, and usage figures to show. The Settings page shows it (<see cref="Checks"/>),
/// its buttons are <c>setup node &lt;key&gt;</c> (<see cref="FixAsync"/>), and <c>pilot-node setup</c> makes every fix a
/// command line can.
/// </summary>
/// <remarks>
/// Some fixes need a person, and say so rather than going around them: the firewall rule, the Defender exclusions and the crash-dump setting
/// ask for elevation (one prompt each, on this machine's screen, and only on the person's press), the trust prompt is Claude Code's own, so the
/// fix opens <c>claude</c> in the folder in a window that says what it is for, and gh's login opens a window that runs <c>gh auth login</c>.
/// </remarks>
public sealed partial class NodeSetup(NodeOptions options, string nodePath, string profileRoot)
{
    public const string AutostartKey = "autostart";
    public const string NoAutostartKey = "no-autostart";
    /// <summary>The desktop cat's start at logon: its own Run value, beside the node's, so the cat can be off while the node still starts.</summary>
    public const string BuddyAutostartKey = "buddy-autostart";
    public const string NoBuddyAutostartKey = "no-buddy-autostart";
    public const string HooksKey = "hooks";
    public const string LanKey = "lan";
    public const string FirewallKey = "firewall";
    public const string FirewallLeftoversKey = "firewall-leftovers";
    public const string DefenderKey = "defender";
    public const string TrustKey = "trust";
    public const string GhKey = "gh";
    public const string GhVersionKey = "gh-version";
    public const string UsageKey = "usage";
    public const string MergeGuardKey = "merge-guard";
    public const string GuardHooksKey = "guard-hooks";
    public const string BuildRspKey = "build-rsp";
    public const string ClaudePermissionsKey = "claude-permissions";
    /// <summary>Whether Claude Code has pilot's MCP server registered at user scope for this node's own pilot binary (for sessions a person starts).</summary>
    public const string McpKey = "mcp";
    public const string ShortcutKey = "shortcut";
    public const string UserSkillsKey = "user-skills";
    /// <summary>The desktop toasts check (#1376): read from the toaster's last outcome, its fix sends a test toast.</summary>
    public const string ToastsKey = "toasts";

    /// <summary>The response file that turns MSBuild node reuse off, as runaway-agent's <c>machine/</c> folder and install.sh name it.</summary>
    public const string BuildRsp = "Directory.Build.rsp";

    /// <summary>The earlier installs' per-program rule name: the fix deletes every rule of it.</summary>
    public const string OldFirewallRule = "pilot-node";

    /// <summary>The UDP rule on the discovery port: the Fleet page and <c>pilot nodes</c> hear other nodes' beacons through it, in any binary at any path.</summary>
    public const string DiscoveryRule = "pilot2 LAN discovery";

    /// <summary>The TCP rule on the node's LAN port, no program named.</summary>
    public const string NodeRule = "pilot2 node";

    /// <summary>The Claude Code settings file the hook checks read and the fixes write; a test points it elsewhere.</summary>
    public string SettingsFile { get; init; } = HookCommands.DefaultSettings();

    /// <summary>The Claude Code skills folder the user skills go in (<see cref="UserSkills"/>); a test points it elsewhere.</summary>
    public string SkillsFolder { get; init; } = UserSkills.RootIn(profileRoot);

    /// <summary>The skills the node carries; a test gives its own.</summary>
    public Func<IReadOnlyList<UserSkills.Skill>> CarriedSkills { get; init; } = UserSkills.Carried;

    /// <summary>A runaway-agent clone to take the guard scripts from, or null when there is none; a test replaces it.</summary>
    public Func<string?> FindRunawayAgent { get; init; } = RunawayAgentClone;

    /// <summary>The folder the response file goes in: the user's home, where install.sh puts it; a test points it elsewhere.</summary>
    public string MachineFolder { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>The kind setup's real starts (<see cref="Run"/>, <see cref="RunElevated"/>, <see cref="OpenWindow"/>) are told to <see cref="ProcessStarts"/> as.</summary>
    public const string SetupStartKind = "setup";

    /// <summary>Runs a program and gives its exit code and output; a test replaces it.</summary>
    public Func<string, IReadOnlyList<string>, TimeSpan, (int Exit, string Output)> Run { get; init; } = RunProcess;

    /// <summary>Starts a program elevated (Windows' UAC prompt) and waits for it; false when the prompt was refused. A test replaces it.</summary>
    public Func<string, string, bool> RunElevated { get; init; } = RunElevatedProcess;

    /// <summary>Whether Windows Defender's exclusions apply on this machine: Windows only. A test replaces it, to try both on either.</summary>
    public bool DefenderApplies { get; init; } = OperatingSystem.IsWindows();

    /// <summary>The folders the defender check wants excluded; null takes <see cref="WantedFolders"/>. A test gives its own.</summary>
    public Func<IReadOnlyList<string>>? DefenderFolders { get; init; }

    /// <summary>The processes <c>--processes</c> wants excluded; null takes <see cref="DefenderExclusions.WantedProcesses"/> over the repo roots. A test gives its own.</summary>
    public Func<IReadOnlyList<string>>? DefenderProcesses { get; init; }

    /// <summary>Opens a window for a person (the trust prompt); false when it did not open. A test replaces it.</summary>
    public Func<string, string, bool> OpenWindow { get; init; } = OpenConsoleWindow;

    /// <summary>What starts the node at logon; null reads it as <see cref="Autostart.Entry(Autostart.IRunValues, bool)"/> says, from <see cref="Runs"/>. A test's seam.</summary>
    public Func<string?>? AutostartEntry { get; init; }

    /// <summary>
    /// The user's Run values, the node's (<c>pilot-node</c>) and the cat's (<c>pilot-buddy</c>): read and written by both setup keys, the
    /// node's install and remove included. The real registry; a test gives a fake, so no registry is touched.
    /// </summary>
    public Autostart.IRunValues Runs { get; init; } = Autostart.RealRuns;

    /// <summary>Whether the start at logon is a Run value: Windows only. The cat's start at logon applies only there. A test replaces it.</summary>
    public bool RunKeyApplies { get; init; } = OperatingSystem.IsWindows();

    /// <summary>Whether a fix of the node's start at logon also starts the node now when none answers; a test that proves only the entry turns it off.</summary>
    public bool StartsNodeNow { get; init; } = true;

    /// <summary>The toaster's last outcome; the node gives the live one, a test its own. Null reads as no attempt yet.</summary>
    public Toasts.ToastHealth? ToastHealth { get; init; }

    /// <summary>The toaster the test toast goes through, so its outcome is recorded and the toasts-broken card closes; null (a node with no toasts) makes the fix refuse.</summary>
    public Toasts.Toaster? Toaster { get; init; }

    /// <summary>Whether desktop toasts apply here: Windows only. A test replaces it.</summary>
    public bool ToastsApply { get; init; } = OperatingSystem.IsWindows();

    /// <summary>Whether gh is updated with winget here: Windows only. A test replaces it.</summary>
    public bool UpdatesWithWinget { get; init; } = OperatingSystem.IsWindows();

    private const string UpdateGh = "winget upgrade --id GitHub.cli";

    private string? NodeEntry() => AutostartEntry is { } seam ? seam() : Autostart.Entry(Runs, RunKeyApplies);

    private string? BuddyPath() => BuddyBesideNode is { } seam ? seam() : Autostart.BuddyBeside(nodePath);

    /// <summary>The cat's binary beside the node, or null when there is none; a test's seam.</summary>
    public Func<string?>? BuddyBesideNode { get; init; }

    /// <summary>The systemd unit's text, null when there is none (always, off Linux); a test's seam.</summary>
    public Func<string?> UnitText { get; init; } = Autostart.UnitText;

    /// <summary>The Shortcut token in force (the environment's, else the saved one); the node gives the live setting, a test replaces it.</summary>
    public Func<string?> ShortcutToken { get; init; } = () => Flights.ShortcutTracker.TokenFrom(NodeSettings.Read(options.SettingsFile).ShortcutToken);

    /// <summary>What reading the check <paramref name="key"/> runs or asks, for a page's "checking…" line; null when it only reads files.</summary>
    public static string? RunsOf(string key) => key switch
    {
        FirewallKey or FirewallLeftoversKey => "runs netsh",
        GhKey => "runs gh, which asks GitHub",
        GhVersionKey => "runs gh",
        _ => null,
    };

    /// <summary>
    /// The one check <paramref name="key"/> read on its own, for the checks that only read files (hooks, merge-guard, claude-permissions, mcp):
    /// <see cref="Checks"/> also runs netsh and gh. Null for a key this does not read singly.
    /// </summary>
    public SetupCheck? Check(string key) => key switch
    {
        HooksKey => HooksCheck(),
        MergeGuardKey => MergeGuardCheck(),
        ClaudePermissionsKey => ClaudePermissionsCheck(),
        McpKey => McpCheck(),
        _ => null,
    };

    /// <summary>The On the LAN line of the checklist; runs no process.</summary>
    public SetupCheck LanCheck()
    {
        var lanWanted = options.Saved?.Lan ?? options.Lan;
        return options.Lan && options.LanLoopbackOnly
            ? new SetupCheck { Key = LanKey, Title = "On the LAN", Ok = true, Line = $"listening on port {options.LanPort} on this machine's loopback only, for SSH, announcing nothing" }
            : options.Lan
            ? new SetupCheck { Key = LanKey, Title = "On the LAN", Ok = true, Line = $"listening on port {options.LanPort} and announcing itself as {options.Machine}" }
            : options.LocalOnly
                ? new SetupCheck { Key = LanKey, Title = "On the LAN", Ok = false, Line = "this node was started local-only (by a GUI, or for an agent): the node that starts at logon is the one on the LAN" }
                : new SetupCheck { Key = LanKey, Title = "On the LAN", Ok = false, Line = lanWanted ? "saved as on; it applies when the node restarts" : "off: other machines cannot see this node", Fix = lanWanted ? null : "Turn on" };
    }

    /// <summary>The checklist as it stands now.</summary>
    public IReadOnlyList<SetupCheck> Checks()
    {
        var checks = new List<SetupCheck>();
        var entry = NodeEntry();
        checks.Add(entry is null
            ? new SetupCheck { Key = AutostartKey, Title = "Starts at logon", Ok = false, Line = "nothing starts the node at logon: the fleet loses this machine until someone opens pilot", Fix = "Start at logon" }
            : UnitText() is { } unitText && !Autostart.UnitIsCurrent(unitText)
                ? new SetupCheck { Key = AutostartKey, Title = "Starts at logon", Ok = false, Line = $"the unit is out of date (it differs from the one this node writes, so a restart may take jobs down): {entry}", Fix = "Rewrite" }
                : RunKeyApplies && Autostart.ParseWindowsCommand(entry) is not null && !Autostart.RunEntryIsCurrent(entry)
                    ? new SetupCheck { Key = AutostartKey, Title = "Starts at logon", Ok = false, Line = $"the Run entry is out of date (it starts the node with no watchdog, so a node that dies stays down): {entry}", Fix = "Rewrite" }
                    : new SetupCheck { Key = AutostartKey, Title = "Starts at logon", Ok = true, Line = entry, Fix = null });

        if (WatchdogCheck() is { } watchdog)
        {
            checks.Add(watchdog);
        }

        checks.Add(BuddyAutostartCheck());

        checks.Add(HooksCheck());
        checks.Add(MergeGuardCheck());
        checks.Add(ClaudePermissionsCheck());
        checks.Add(McpCheck());
        checks.Add(GuardHooksCheck());
        checks.Add(BuildRspCheck());
        checks.Add(UserSkillsCheck());

        var lanWanted = options.Saved?.Lan ?? options.Lan;
        checks.Add(LanCheck());

        if (OperatingSystem.IsWindows())
        {
            var (rule, why) = FirewallAllows();
            checks.Add(new SetupCheck
            {
                Key = FirewallKey,
                Title = "Firewall",
                Ok = rule,
                Line = why,
                Fix = rule ? null : "Allow (asks for elevation)",
                Optional = !lanWanted,
            });
            checks.Add(FirewallLeftoversCheck());
        }

        if (DefenderApplies)
        {
            checks.Add(DefenderCheck());
        }

        if (ToastsApply)
        {
            checks.Add(ToastsCheck());
        }

        if (CrashDumpsApply)
        {
            checks.Add(CrashDumpsCheck());
        }

        var trusted = Trusted(options.WatchtowerFolder);
        checks.Add(new SetupCheck
        {
            Key = TrustKey,
            Title = "Watchtower folder trusted",
            Ok = trusted is not null,
            Line = trusted is { } by ? (by == options.WatchtowerFolder ? options.WatchtowerFolder : $"{options.WatchtowerFolder}, through {by}") : $"Claude Code starts no background session in {options.WatchtowerFolder} until someone accepts its trust prompt there once",
            Fix = trusted is null ? "Trust it" : null,
        });

        var (gh, ghLine) = GhSignedIn();
        // gh signs in in a console window of its own (a browser or a code to type); with gh missing there is nothing to open, and
        // with nobody at the desktop nobody to answer it.
        var ghCanOpen = !gh && !ghLine.StartsWith("gh is not on PATH", StringComparison.Ordinal) && CanPrompt();
        checks.Add(new SetupCheck
        {
            Key = GhKey,
            Title = "GitHub CLI signed in",
            Ok = gh,
            Line = gh ? ghLine : $"{ghLine} (updates, PRs and issues go through it)" + (ghCanOpen ? ": Sign in opens a window that runs gh auth login" : ""),
            Fix = ghCanOpen ? "Sign in (opens a window)" : null,
            Prompts = ghCanOpen ? true : null,
            ByHand = gh ? null : ["gh auth login"],
        });

        // Not a row with gh missing: the one above says that.
        if (Flights.GhCli.VersionOf(Run("gh", ["--version"], TimeSpan.FromSeconds(15)).Item2) is { } version)
        {
            var recent = version >= Flights.GhCli.AttachSince;
            var canUpdate = !recent && UpdatesWithWinget && CanPrompt();
            checks.Add(new SetupCheck
            {
                Key = GhVersionKey,
                Title = "GitHub CLI attaches pictures",
                Ok = recent,
                Line = recent
                    ? $"gh {version}"
                    : $"gh {version} is older than {Flights.GhCli.AttachSince}: captures do not show in PRs and an idea's pictures do not reach GitHub"
                        + (version < Updates.ReleaseBuilder.GhSince ? ", and no update is installed, since this gh cannot say who built one" : "")
                        + (canUpdate ? ". Update opens a window that runs winget" : UpdatesWithWinget ? "" : ". A newer one is at https://cli.github.com"),
                Fix = canUpdate ? "Update (opens a window)" : null,
                Prompts = canUpdate ? true : null,
                ByHand = recent || !UpdatesWithWinget ? null : [UpdateGh],
            });
        }

        var shortcut = ShortcutToken() is { Length: > 0 };
        checks.Add(new SetupCheck
        {
            Key = ShortcutKey,
            Title = "Shortcut token",
            Ok = shortcut,
            Line = shortcut ? "set: a flight on a Shortcut story (sc-N) takes its title from the card" : "no token: a Shortcut flight needs its title given. The token is a secret only you have: enter it in the Shortcut token setting on this page, or give the node SHORTCUT_API_TOKEN, to read the title from the card",
            Optional = true,
        });

        var usage = Path.Combine(profileRoot, "rate-limits.json");
        var hasUsage = File.Exists(usage);
        checks.Add(new SetupCheck
        {
            Key = UsageKey,
            Title = "Usage figures",
            Ok = hasUsage,
            Line = hasUsage ? $"from {usage}, as of {File.GetLastWriteTime(usage).ToString("g", CultureInfo.CurrentCulture)}" : $"no {usage}: a status line that writes it gives the fleet this machine's 5-hour and 7-day usage",
            Optional = true,
        });
        return checks;
    }

    /// <summary>
    /// Makes the fix of the check <paramref name="key"/>; null when it is done, else why not. <paramref name="processes"/> is
    /// the defender fix's <c>--processes</c>: the build processes are excluded as well as the folders.
    /// </summary>
    public async Task<string?> FixAsync(string key, CancellationToken cancellationToken, bool processes = false, string? folder = null)
    {
        switch (key)
        {
            case AutostartKey:
            {
                // The node's options are the settings file's now, so the entry carries none but a socket that is not the default.
                IReadOnlyList<string> args = options.SocketPath == NodeSocket.Resolve(null) ? Array.Empty<string>() : ["--node-socket", options.SocketPath];
                var path = nodePath;
                // A stale unit is rewritten from its own ExecStart, so the options it carries (--data, --release-feed, ...)
                // survive; only the missing entry is made from this node's path.
                if (NodeEntry() is not null && UnitText() is { } unitText && Autostart.ExecOf(unitText) is { } own)
                {
                    (path, args) = own;
                }
                // A stale Run entry is rewritten from its own node path and options, as a unit is.
                if (RunKeyApplies && NodeEntry() is { } runEntry && Autostart.ParseWindowsCommand(runEntry) is { } runOwn)
                {
                    (path, args) = (runOwn.NodePath, runOwn.Args);
                }
                var output = new StringWriter();
                var existed = NodeEntry() is not null;
                var exit = await Autostart.InstallAsync(path, args, options.SocketPath, output, output, cancellationToken, Runs, RunKeyApplies, StartsNodeNow);
                if (exit == 0)
                {
                    await Autostart.InstallFreshBuddyAsync(existed, BuddyPath(), Runs, output, RunKeyApplies);
                }
                return exit == 0 ? null : output.ToString().Trim();
            }
            case WatchdogKey:
                return await Task.Run(StartWatchdog, cancellationToken);
            case NoAutostartKey:
                return await Autostart.RemoveAsync(TextWriter.Null, cancellationToken, Runs, RunKeyApplies) == 0 ? null : "the logon entry could not be taken out";
            case BuddyAutostartKey:
                if (!RunKeyApplies)
                {
                    return "the desktop cat starts at logon on Windows only";
                }
                return Autostart.InstallBuddyAt(BuddyPath(), Runs, out var buddyLine) ? null : buddyLine;
            case NoBuddyAutostartKey:
                if (!RunKeyApplies)
                {
                    return "the desktop cat starts at logon on Windows only";
                }
                Autostart.RemoveBuddy(Runs);
                return null;
            case CrashDumpsKey:
                return await Task.Run(() => FixCrashDumps(install: true), cancellationToken);
            case NoCrashDumpsKey:
                return await Task.Run(() => FixCrashDumps(install: false), cancellationToken);
            case GhKey:
                if (!CanPrompt())
                {
                    return "this node runs where nobody can answer a window: run gh auth login in a terminal on this machine";
                }
                return OpenShell("pilot: sign in to GitHub", "gh auth login") ? null : "no window opened: run gh auth login in a terminal";
            case GhVersionKey:
                if (!UpdatesWithWinget || !CanPrompt())
                {
                    return UpdatesWithWinget ? $"this node runs where nobody can answer a window: run {UpdateGh} in a terminal on this machine" : "update gh the way it was installed; a newer one is at https://cli.github.com";
                }
                return OpenShell("pilot: update the GitHub CLI", UpdateGh) ? null : $"no window opened: run {UpdateGh} in a terminal";
            case HooksKey:
            {
                if (AllowHookUrl(NodeWire.HooksRoute) is { } notAllowed)
                {
                    return notAllowed;
                }
                var output = new StringWriter();
                return HookCommands.Hooks(install: true, SettingsFile, HookSocket(), nodePath, output, output, HttpPort, HttpToken) == 0 ? null : output.ToString().Trim();
            }
            case MergeGuardKey:
                return AllowHookUrl(NodeWire.HooksGuardRoute) ?? InstallMergeGuard();
            case ClaudePermissionsKey:
                return InstallClaudePermissions();
            case McpKey:
                return InstallMcp();
            case GuardHooksKey:
                return InstallGuardHooks();
            case BuildRspKey:
                return InstallBuildRsp();
            case UserSkillsKey:
                return ApplyUserSkills(on: true).Problem;
            case FirewallKey:
            {
                if (!OperatingSystem.IsWindows())
                {
                    return "the node makes a firewall rule on Windows only";
                }
                if (FirewallScript() is not { } netsh)
                {
                    return FirewallWhyNone();
                }
                if (!ElevatedScript.Run(netsh, RunElevated))
                {
                    return "the elevation prompt was refused or did not open";
                }
                return FirewallAllows() is (true, _) ? null : "the rules are still not right";
            }
            case FirewallLeftoversKey:
            {
                if (!OperatingSystem.IsWindows())
                {
                    return "the node makes a firewall rule on Windows only";
                }
                if (FirewallLeftoversScript() is not { } remove)
                {
                    return null;
                }
                if (!ElevatedScript.Run(remove, RunElevated))
                {
                    return "the elevation prompt was refused or did not open";
                }
                var left = FirewallLeftoverPrograms().Count;
                return left == 0 ? null : $"{left} rules are still there";
            }
            case DefenderKey:
                // The walk over the repo roots is slow on a cold disk: off the command thread.
                return await Task.Run(() => FixDefender(processes), cancellationToken);
            case TrustKey:
            {
                // Recorded in Claude Code's file, carefully (ClaudeTrust); the prompt in a window only when that cannot be.
                // A folder is given by a card or a person: only one the node starts a session in is trusted, so a typo cannot trust an arbitrary folder.
                var asked = folder is { Length: > 0 };
                var target = folder is { Length: > 0 } givenFolder ? Path.GetFullPath(givenFolder) : options.WatchtowerFolder;
                if (asked && WhyNoTrust(target) is { } refusal)
                {
                    return refusal;
                }
                if (!asked)
                {
                    Directory.CreateDirectory(target);
                }
                if (Trust.Ensure(target) is null)
                {
                    return null;
                }
                return OpenWindow(target, asked && !SameFolder(target, options.WatchtowerFolder) ? $"pilot: trust {Path.GetFileName(Path.TrimEndingDirectorySeparator(target))}" : "pilot: trust the watchtower folder")
                    ? null
                    : $"no window opened: run claude in {target} and accept its trust prompt";
            }
            case ToastsKey:
                return await SendTestToastAsync(cancellationToken);
            default:
                return $"setup takes {string.Join(", ", new[] { AutostartKey, NoAutostartKey, WatchdogKey, BuddyAutostartKey, NoBuddyAutostartKey, HooksKey, MergeGuardKey, ClaudePermissionsKey, McpKey, GuardHooksKey, BuildRspKey, UserSkillsKey, LanKey, FirewallKey, FirewallLeftoversKey, DefenderKey, TrustKey, GhKey, GhVersionKey, ToastsKey, CrashDumpsKey, NoCrashDumpsKey })}, not {key}";
        }
    }

    /// <summary>
    /// Adds the node's own loopback hooks URL for <paramref name="route"/> to <c>allowedHttpHookUrls</c> in Claude Code's settings when the person
    /// has such a list that leaves it out (Claude Code would skip the hook); null when it is there or was added, else why not. Nothing else in the
    /// list is touched.
    /// </summary>
    private string? AllowHookUrl(string route)
    {
        if (HttpPort <= 0)
        {
            return null;
        }
        try
        {
            var text = File.Exists(SettingsFile) ? File.ReadAllText(SettingsFile) : "";
            var url = HookCommands.HooksUrl(HttpPort, route);
            if (!HookCommands.UrlNotAllowed(text, url))
            {
                return null;
            }
            var root = HookCommands.Parse(text);
            if (root["allowedHttpHookUrls"] is not JsonArray allowed)
            {
                return $"{SettingsFile}: allowedHttpHookUrls is not a list";
            }
            allowed.Add((JsonNode?)url);
            var temp = SettingsFile + ".pilot.tmp";
            File.WriteAllText(temp, root.ToJsonString(), new System.Text.UTF8Encoding(false));
            AtomicFile.Replace(temp, SettingsFile);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return $"{SettingsFile}: {ex.Message}";
        }
    }

    /// <summary>
    /// The user skills put in line with the <c>user-skills</c> setting: installed (each missing or outdated one written, a hand
    /// edit or a folder pilot did not write kept) when <paramref name="on"/>, else the ones pilot wrote and nobody changed taken
    /// out. The lines say what changed or was kept; the problem is why it could not be done.
    /// </summary>
    public (IReadOnlyList<string> Lines, string? Problem) ApplyUserSkills(bool on)
    {
        try
        {
            return (on ? UserSkills.Install(SkillsFolder, CarriedSkills()) : UserSkills.Remove(SkillsFolder, CarriedSkills()), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], $"{SkillsFolder}: {ex.Message}");
        }
    }

    // Optional: a machine may do without them, and the setting can turn them off.
    private SetupCheck UserSkillsCheck()
    {
        const string Title = "User skills";
        // The file, not options.Saved: set node user-skills is applied live, and Saved is the file as the node started with it.
        if (!(NodeSettings.Read(options.SettingsFile).UserSkills ?? true))
        {
            return new SetupCheck { Key = UserSkillsKey, Title = Title, Ok = false, Optional = true, Line = "user-skills is off: the node installs none", Fix = "Turn on" };
        }
        try
        {
            var states = CarriedSkills().Select(s => (s.Name, State: UserSkills.StateOf(SkillsFolder, s))).ToList();
            var due = states.Where(s => s.State is UserSkills.State.Missing or UserSkills.State.Outdated).Select(s => s.Name).ToList();
            var kept = states.Where(s => s.State is UserSkills.State.Edited or UserSkills.State.NotOurs).Select(s => $"{s.Name} (kept: {(s.State == UserSkills.State.Edited ? "changed by hand" : "not pilot's")})").ToList();
            var line = due.Count > 0 ? $"not current in {SkillsFolder}: {string.Join(", ", due)}" : $"in {SkillsFolder}: {string.Join(", ", states.Select(s => s.Name))}";
            return new SetupCheck
            {
                Key = UserSkillsKey,
                Title = Title,
                Ok = due.Count == 0,
                Optional = true,
                Line = kept.Count > 0 ? $"{line}; {string.Join(", ", kept)}" : line,
                Fix = due.Count > 0 ? "Install skills" : null,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SetupCheck { Key = UserSkillsKey, Title = Title, Ok = false, Optional = true, Line = $"{SkillsFolder}: {ex.Message}" };
        }
    }

    /// <summary>
    /// Whether the node's desktop toasts work (#1376), as the toaster last saw: no attempt yet, shown at a time, or failed with the error.
    /// Optional: the node runs without toasts. Its fix sends a test toast.
    /// </summary>
    public SetupCheck ToastsCheck()
    {
        var health = ToastHealth ?? new Toasts.ToastHealth();
        return new SetupCheck { Key = ToastsKey, Title = "Desktop toasts", Ok = health.Working, Optional = true, Line = health.Line(), Fix = "Send a test toast" };
    }

    /// <summary>Shows a test toast through the toaster, which records the outcome; null when it showed, else the runner's error.</summary>
    private async Task<string?> SendTestToastAsync(CancellationToken cancellationToken)
    {
        if (!ToastsApply || Toaster is not { } toaster)
        {
            return "desktop toasts are on Windows only";
        }
        return await toaster.SendTest(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The setup check's key for the crash-dump setting; its press asks Windows for administrator rights, once, for both registry values.</summary>
    public const string CrashDumpsKey = "crash-dumps";

    /// <summary>The key that takes <see cref="CrashDumpsKey"/>'s two values out again, through the same prompt. Named like no-autostart.</summary>
    public const string NoCrashDumpsKey = "no-crash-dumps";

    /// <summary>What a refused administrator prompt says: the row stays as it was.</summary>
    public const string WindowsRefused = "Windows was not given permission; nothing was changed";

    /// <summary>Where the elevated script leaves why it failed, in the data folder, for the node to read (as Defender's script leaves its record).</summary>
    public const string CrashDumpErrorFile = "crash-dumps-setup.error";

    /// <summary>Whether Windows Error Reporting's LocalDumps applies here: Windows only. A test replaces it.</summary>
    public bool CrashDumpsApply { get; init; } = OperatingSystem.IsWindows();

    /// <summary>The LocalDumps setting for pilot-node.exe as HKLM holds it: its DumpType and DumpFolder, null for each that is not set. A test replaces it; the real one only reads.</summary>
    public Func<(int? DumpType, string? Folder)> CrashDumpSetting { get; init; } = ReadCrashDumpSetting;

    /// <summary>
    /// Whether somebody can answer a Windows prompt on this node's machine: false for a node that runs as a service or with no interactive
    /// desktop, where the prompt would wait for nobody. A press that puts a prompt on the screen is not offered then. A test replaces it.
    /// </summary>
    public Func<bool> CanPrompt { get; init; } = () => Environment.UserInteractive;

    /// <summary>Opens a console window that runs a command for a person (the title says what for); false when it did not open. A test replaces it.</summary>
    public Func<string, string, bool> OpenShell { get; init; } = OpenShellWindow;

    /// <summary>The registry key WER reads a per-application dump setting from.</summary>
    public const string LocalDumpsKey = @"SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\pilot-node.exe";

    // Set while an elevated fix waits for Windows: the check says so itself (SetupCheck.Waiting) so a second window and the terminal say the
    // same, and the generation moves at its start and its end so the node's cached checks are measured again at both.
    private int _waiting;
    private int _generation;
    private volatile string? _crashSaid;

    /// <summary>Moves when an elevated fix starts waiting for Windows and when it ends; the node measures the checks again when it differs from the cached one's.</summary>
    public int FixGeneration => Volatile.Read(ref _generation);

    private string CrashDumpFolder() => Path.Combine(options.DataFolder, "crash-dumps");

    private static (int? DumpType, string? Folder) ReadCrashDumpSetting()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (null, null);
        }
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(LocalDumpsKey);
            return (key?.GetValue("DumpType") as int?, key?.GetValue("DumpFolder") as string);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return (null, null);
        }
    }

    /// <summary>The reg commands that make WER write a dump of pilot-node.exe when it crashes, for someone who runs them by hand as an administrator.</summary>
    public string[] CrashDumpCommands() =>
    [
        $"reg add \"HKLM\\{LocalDumpsKey}\" /v DumpFolder /t REG_EXPAND_SZ /d \"{CrashDumpFolder()}\" /f",
        $"reg add \"HKLM\\{LocalDumpsKey}\" /v DumpType /t REG_DWORD /d 1 /f",
    ];

    /// <summary>The reg command that takes the setting out again: only the key for pilot-node.exe, which is all Install writes.</summary>
    public string[] CrashDumpRemoveCommands() => [$"reg delete \"HKLM\\{LocalDumpsKey}\" /f"];

    /// <summary>
    /// A crash that leaves a dump: WER LocalDumps set for pilot-node.exe. Missing, the row says in words what Install does and carries the
    /// commands behind "show the commands"; installed, it names the folder and offers Remove. Both go through one administrator prompt on this
    /// machine's screen, so with nobody to answer it (<see cref="CanPrompt"/>) no button is offered and the line says why.
    /// </summary>
    public SetupCheck CrashDumpsCheck()
    {
        const string Title = "Crash dumps";
        var (type, folder) = CrashDumpSetting();
        var waiting = Volatile.Read(ref _waiting) != 0;
        var said = _crashSaid;
        var canPrompt = CanPrompt();
        if (waiting)
        {
            return new SetupCheck { Key = CrashDumpsKey, Title = Title, Ok = false, Optional = true, Waiting = true, Prompts = true, Line = "waiting for Windows: answer its administrator prompt; the setting is read again when it ends" };
        }
        if (type is not null && !string.IsNullOrEmpty(folder))
        {
            return new SetupCheck
            {
                Key = CrashDumpsKey,
                Title = Title,
                Ok = true,
                Optional = true,
                Line = $"Windows keeps a crash dump of pilot-node in {folder} (dump type {type}). Remove asks Windows for administrator rights again",
                Said = said,
                Prompts = canPrompt ? true : null,
                ByHand = CrashDumpRemoveCommands(),
                Also = canPrompt ? new SetupAction { Label = "Remove it", Key = NoCrashDumpsKey } : null,
            };
        }
        return new SetupCheck
        {
            Key = CrashDumpsKey,
            Title = Title,
            Ok = false,
            Optional = true,
            Line = canPrompt
                ? $"Keep a crash dump when pilot-node crashes: Windows Error Reporting then writes one to {CrashDumpFolder()}. Install asks Windows once for administrator rights to set that"
                : $"Keep a crash dump when pilot-node crashes: Windows Error Reporting would write one to {CrashDumpFolder()}. This node runs where nobody can answer Windows' administrator prompt, so there is no button: show the commands and run them as an administrator",
            Said = said,
            ByHand = CrashDumpCommands(),
            Fix = canPrompt ? "Install it" : null,
            Prompts = canPrompt ? true : null,
        };
    }

    private static string PsQuoted(string text) => ElevatedScript.Quoted(text);

    /// <summary>The one elevated script for both values (install) or the key (remove); on a failure it leaves its message in <paramref name="errorFile"/> and exits 1.</summary>
    internal string CrashDumpScript(bool install, string errorFile)
    {
        var key = PsQuoted(@"HKLM:\" + LocalDumpsKey);
        var body = install
            ? $"New-Item -ItemType Directory -Force -Path {PsQuoted(CrashDumpFolder())} | Out-Null\nNew-Item -Path {key} -Force | Out-Null\nNew-ItemProperty -Path {key} -Name DumpFolder -PropertyType ExpandString -Value {PsQuoted(CrashDumpFolder())} -Force | Out-Null\nNew-ItemProperty -Path {key} -Name DumpType -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath {key}) {{ Remove-Item -LiteralPath {key} -Recurse -Force }}";
        return $"$ErrorActionPreference = 'Stop'\ntry {{\n{body}\n}} catch {{\nSet-Content -LiteralPath {PsQuoted(errorFile)} -Value $_.Exception.Message\nexit 1\n}}\n";
    }

    /// <summary>
    /// Writes (<paramref name="install"/>) or takes out the LocalDumps setting with one elevated script, so one prompt; null when it now reads
    /// as asked, else why not. The answer is the registry read afterwards, never the press. A refused prompt (nothing ran) is told apart
    /// from a script that ran and failed, which leaves its message in a file the node reads.
    /// </summary>
    private string? FixCrashDumps(bool install)
    {
        if (!CrashDumpsApply)
        {
            return "Windows Error Reporting's dump setting applies on Windows only";
        }
        if (!CanPrompt())
        {
            return "this node runs where nobody can answer Windows' administrator prompt: show the commands and run them as an administrator";
        }
        _crashSaid = null;
        var errorFile = Path.Combine(options.DataFolder, CrashDumpErrorFile);
        try
        {
            Directory.CreateDirectory(options.DataFolder);
            File.Delete(errorFile);
            Interlocked.Exchange(ref _waiting, 1);
            Interlocked.Increment(ref _generation);
            bool ran;
            try
            {
                ran = ElevatedScript.Run(CrashDumpScript(install, errorFile), RunElevated);
            }
            finally
            {
                Interlocked.Exchange(ref _waiting, 0);
                Interlocked.Increment(ref _generation);
            }
            string? problem;
            if (!ran)
            {
                problem = WindowsRefused;
            }
            else if (File.Exists(errorFile))
            {
                problem = $"Windows ran the script and it failed: {File.ReadAllText(errorFile).Trim()}";
            }
            else
            {
                var (type, folder) = CrashDumpSetting();
                var set = type is not null && !string.IsNullOrEmpty(folder);
                problem = install == set ? null
                    : install ? "Windows ran the script, but the registry still shows no crash-dump setting for pilot-node.exe"
                    : "Windows ran the script, but the registry still holds the crash-dump setting for pilot-node.exe";
            }
            _crashSaid = problem;
            return problem;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _crashSaid = $"the setup script could not be written or read: {e.Message}";
            return _crashSaid;
        }
        finally
        {
            try
            {
                File.Delete(errorFile);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A temp file left behind is harmless; the answer is already given.
            }
        }
    }

    /// <summary>
    /// Whether the desktop cat starts at logon: its own Run value (HKCU Run pilot-buddy), read apart from the node's. Optional: the
    /// node runs without the cat. Windows only; elsewhere it says so. With no pilot-buddy beside the node there is nothing to start.
    /// </summary>
    public SetupCheck BuddyAutostartCheck()
    {
        const string Title = "Desktop cat starts at logon";
        if (!RunKeyApplies)
        {
            return new SetupCheck { Key = BuddyAutostartKey, Title = Title, Ok = false, Optional = true, Line = "does not apply here: the desktop cat starts at logon on Windows only" };
        }
        var entry = Autostart.BuddyEntry(Runs);
        if (entry is not null)
        {
            return new SetupCheck { Key = BuddyAutostartKey, Title = Title, Ok = true, Optional = true, Line = entry };
        }
        return BuddyPath() is null
            ? new SetupCheck { Key = BuddyAutostartKey, Title = Title, Ok = false, Optional = true, Line = "no pilot-buddy beside the node, so there is no desktop cat to start at logon" }
            : new SetupCheck { Key = BuddyAutostartKey, Title = Title, Ok = false, Optional = true, Line = "the desktop cat is not started at logon; the node still is", Fix = "Start at logon" };
    }

    private string? HookSocket() => options.SocketPath == NodeSocket.Resolve(null) ? null : options.SocketPath;

    /// <summary>Whether the node bound its hooks port, as <see cref="HookHttp.Serving"/> says; a test's seam, true by default.</summary>
    public Func<bool> HooksServing { get; init; } = () => true;

    /// <summary>The hooks port the settings are written for: the node's, or 0 (the <c>pilot-node hook</c> command) when the node serves none, so no hook is left pointing at a port nobody answers, or somebody else.</summary>
    private int HttpPort => options.HooksPort > 0 && !options.Shared && HooksServing() ? options.HooksPort : 0;

    /// <summary>
    /// The hooks token the settings carry: the running node's own (<see cref="HookHttp.Token"/>, made once), so setup writes the token
    /// the port checks even when the data folder cannot keep the token file. Null (the default) reads the file, as the setup CLI does without a node.
    /// </summary>
    public Func<string>? HooksToken { get; init; }

    private string? HttpToken => HttpPort > 0 ? HooksToken?.Invoke() ?? HookHttp.ReadOrCreateToken(options.DataFolder) : null;

    /// <summary>
    /// The Claude Code hooks check. It fails while any of pilot's handlers is a command on an event that takes HTTP (each starts
    /// pilot-node on every tool call), when the node could not bind its hooks port but the settings point at it, and when the
    /// user's <c>allowedHttpHookUrls</c> leaves the hooks URL out, since Claude Code would then skip the hook.
    /// </summary>
    private SetupCheck HooksCheck()
    {
        const string Title = "Claude Code hooks";
        try
        {
            var text = File.Exists(SettingsFile) ? File.ReadAllText(SettingsFile) : "";
            if (options.Shared && text.Length > 0 && HasHttpHooks(text))
            {
                return new SetupCheck { Key = HooksKey, Title = Title, Ok = false, Line = $"others have an account on this computer, so the hooks go by the node's socket, not by a port as in {SettingsFile}: any of them can hold it while the node is down", Fix = "Replace hooks" };
            }
            if (options.HooksPort > 0 && !options.Shared && !HooksServing())
            {
                var stuck = text.Length > 0 && HasHttpHooks(text);
                return stuck
                    ? new SetupCheck { Key = HooksKey, Title = Title, Ok = false, Line = $"the node could not bind its hooks port {options.HooksPort} (another program holds it), so the HTTP hooks in {SettingsFile} go unanswered", Fix = "Replace hooks" }
                    : HooksInstalled()
                        ? new SetupCheck { Key = HooksKey, Title = Title, Ok = true, Line = $"in {SettingsFile} as pilot-node hook commands: the node could not bind its hooks port {options.HooksPort} (another program holds it)" }
                        : NotInstalled(text);
            }
            if (HttpPort > 0 && HookCommands.HasCommandOnHttpEvent(text))
            {
                return new SetupCheck { Key = HooksKey, Title = Title, Ok = false, Line = $"{SettingsFile} runs pilot-node hook as a command on hook events that take HTTP: those hooks start pilot-node on every tool call", Fix = "Replace hooks" };
            }
            if (HttpPort > 0 && HookCommands.UrlNotAllowed(text, HookCommands.HooksUrl(HttpPort, NodeWire.HooksRoute)))
            {
                // The fix allows the URL and then installs the hooks, which changes nothing when they are in: the button names the second only when it happens.
                var url = HookCommands.HooksUrl(HttpPort, NodeWire.HooksRoute);
                var add = $"add {url} to allowedHttpHookUrls in {SettingsFile}";
                var skips = $"allowedHttpHookUrls in {SettingsFile} does not include {url}, so Claude Code skips pilot's HTTP hooks";
                return HooksInstalled()
                    ? new SetupCheck { Key = HooksKey, Title = Title, Ok = false, Line = skips, Fix = "Allow the URL", ByHand = [add] }
                    : new SetupCheck { Key = HooksKey, Title = Title, Ok = false, Line = $"{skips}; they are not installed for {nodePath} either", Fix = "Allow and install hooks", ByHand = [add, "pilot settings setup hooks"] };
            }
            return HooksInstalled()
                ? new SetupCheck { Key = HooksKey, Title = Title, Ok = true, Line = $"in {SettingsFile}" }
                : NotInstalled(text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new SetupCheck { Key = HooksKey, Title = Title, Ok = false, Line = $"{SettingsFile}: {ex.Message}" };
        }
    }

    // Why pilot's hooks do not count as installed: they are not there, or only the entry that holds a session's prompts is of an older pilot.
    private SetupCheck NotInstalled(string text) =>
        text.Length > 0 && HookCommands.OnlyHoldsTooShort(text, nodePath, HookSocket(), HttpPort, HttpToken)
            ? new SetupCheck { Key = HooksKey, Title = "Claude Code hooks", Ok = false, Line = $"the PermissionRequest hook in {SettingsFile} is an older pilot's and is cut off after seconds: until it is replaced, an answer on the card of a session's prompt or question has to restart the session's turn", Fix = "Replace hooks" }
            : new SetupCheck { Key = HooksKey, Title = "Claude Code hooks", Ok = false, Line = $"pilot's hooks are not in {SettingsFile} for {nodePath}: sessions are seen late and without their state", Fix = "Install hooks" };

    private static bool HasHttpHooks(string text) =>
        HookCommands.Parse(text)["hooks"] is JsonObject hooks && hooks.Any(p => p.Value is JsonArray entries
            && entries.OfType<JsonObject>().Select(e => e["hooks"]).OfType<JsonArray>().SelectMany(a => a).Any(h => HookCommands.IsLoopbackHttp(h, NodeWire.HooksRoute)));

    private static bool HasHttpGuard(string text) =>
        HookCommands.Parse(text)["hooks"] is JsonObject hooks && hooks.Any(p => p.Value is JsonArray entries
            && entries.OfType<JsonObject>().Select(e => e["hooks"]).OfType<JsonArray>().SelectMany(a => a).Any(h => HookCommands.IsLoopbackHttp(h, NodeWire.HooksGuardRoute)));

    /// <summary>
    /// Where others have an account on this computer: what of the person's Claude Code settings names the node's loopback ports from before (its hooks, the
    /// merge guard, pilot's MCP server) is written again to go by the node's socket, each as its own fix does. What is not there is not added, and a node off
    /// the default socket leaves them, as they are not its own. A line for each, done or why not.
    /// </summary>
    public async Task<IReadOnlyList<string>> LeavePortsAsync(CancellationToken cancellationToken)
    {
        var said = new List<string>();
        foreach (var (key, what) in options.Shared && HookSocket() is null ? NamingPorts() : [])
        {
            said.Add(await FixAsync(key, cancellationToken) is { } problem ? $"{what} still name a loopback port: {problem}" : $"{what} go by the node's socket now");
        }
        return said;
    }

    private List<(string Key, string What)> NamingPorts()
    {
        var naming = new List<(string Key, string What)>();
        try
        {
            var text = File.Exists(SettingsFile) ? File.ReadAllText(SettingsFile) : "";
            if (text.Length > 0 && HasHttpHooks(text))
            {
                naming.Add((HooksKey, "pilot's hooks in Claude Code's settings"));
            }
            if (text.Length > 0 && HasHttpGuard(text))
            {
                naming.Add((MergeGuardKey, "the merge guard's hooks"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // The setup check says why the file cannot be read.
        }
        try
        {
            var file = ClaudeAccount.FileFor(profileRoot);
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject root && root["mcpServers"] is JsonObject servers
                && HookCommands.IsLoopbackHttp(servers[SessionMcpConfig.ServerName], NodeWire.McpRoute))
            {
                naming.Add((McpKey, "the calls to pilot's MCP server from a person's session"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return naming;
    }

    /// <summary>Whether Claude Code's settings hold pilot's hook on every event, for this node's binary.</summary>
    public bool HooksInstalled()
    {
        try
        {
            var text = File.Exists(SettingsFile) ? File.ReadAllText(SettingsFile) : "";
            return text.Length > 0 && ReferenceEquals(HookCommands.Install(text, nodePath, HookSocket(), HttpPort, HttpToken), text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the merge guard (<see cref="MergeGuard"/>) is in Claude Code's user-wide settings for this node's binary: a
    /// PreToolUse hook on the tools that run a shell line, which refuses a merge made around the node, and on Grep, Glob and Read for the search rule. Not
    /// optional: without it a session can merge a PR the node never guarded. A guard for another path (the node moved), or an older one on fewer tools, fails
    /// it too, and the fix replaces it.
    /// </summary>
    private SetupCheck MergeGuardCheck()
    {
        const string Title = "Merge guard";
        try
        {
            var text = File.Exists(SettingsFile) ? File.ReadAllText(SettingsFile) : "";
            // Said on every failing line: an entry of ours that an earlier pilot wrote is not run for the three tools.
            var older = MergeGuard.HasOlderMatcher(text) ? "; it is an older entry, so wide searches by Grep, Glob and Read are not refused until the guard is installed again" : "";
            if (options.Shared && text.Length > 0 && HasHttpGuard(text))
            {
                return new SetupCheck { Key = MergeGuardKey, Title = Title, Ok = false, Line = $"others have an account on this computer, so the merge guard goes by the node's socket, not by a port as in {SettingsFile}: any of them can hold it while the node is down{older}", Fix = "Install merge guard" };
            }
            if (HttpPort > 0 && MergeGuard.HasCommand(text))
            {
                return new SetupCheck { Key = MergeGuardKey, Title = Title, Ok = false, Line = $"{SettingsFile} runs the merge guard as a pilot-node command: it starts pilot-node on every Bash call{older}", Fix = "Install merge guard" };
            }
            if (HttpPort > 0 && HookCommands.UrlNotAllowed(text, HookCommands.HooksUrl(HttpPort, NodeWire.HooksGuardRoute)))
            {
                var url = HookCommands.HooksUrl(HttpPort, NodeWire.HooksGuardRoute);
                var add = $"add {url} to allowedHttpHookUrls in {SettingsFile}";
                var skips = $"allowedHttpHookUrls in {SettingsFile} does not include {url}, so Claude Code skips the merge guard";
                return MergeGuard.Installed(text, nodePath, HttpPort, HttpToken)
                    ? new SetupCheck { Key = MergeGuardKey, Title = Title, Ok = false, Line = skips + older, Fix = "Allow the URL", ByHand = [add] }
                    : new SetupCheck { Key = MergeGuardKey, Title = Title, Ok = false, Line = $"{skips}; it is not installed for {nodePath} either{older}", Fix = "Allow and install guard", ByHand = [add, "pilot settings setup merge-guard"] };
            }
            return MergeGuard.Installed(text, nodePath, HttpPort, HttpToken)
                ? new SetupCheck { Key = MergeGuardKey, Title = Title, Ok = true, Line = $"in {SettingsFile}: gh pr merge, a merge by gh api and a push to a default branch are refused, pointing at pilot flight merge; a node session's direct dotnet test is refused, pointing at pilot run; a search that starts too wide, and a search or a Read that would download an online-only OneDrive file, is refused" }
                : older.Length > 0
                    ? new SetupCheck { Key = MergeGuardKey, Title = Title, Ok = false, Line = $"the guard in {SettingsFile} is not the one for {nodePath} on every tool it reads{older}", Fix = "Install merge guard" }
                    : new SetupCheck { Key = MergeGuardKey, Title = Title, Ok = false, Line = $"not in {SettingsFile} for {nodePath}: a session can merge a PR, or push to main, around the node", Fix = "Install merge guard" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new SetupCheck { Key = MergeGuardKey, Title = Title, Ok = false, Line = $"{SettingsFile}: {ex.Message}" };
        }
    }

    /// <summary>Wires the merge guard in Claude Code's settings; null when done, else why not. A second run changes nothing.</summary>
    private string? InstallMergeGuard()
    {
        try
        {
            var text = File.Exists(SettingsFile) ? File.ReadAllText(SettingsFile) : "";
            var updated = MergeGuard.Install(text, nodePath, HttpPort, HttpToken);
            if (updated != text)
            {
                Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(SettingsFile)));
                var temp = SettingsFile + ".pilot.tmp";
                File.WriteAllText(temp, updated, new System.Text.UTF8Encoding(false));
                AtomicFile.Replace(temp, SettingsFile);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return $"{SettingsFile}: {ex.Message}";
        }
    }

    /// <summary>The allow rules pilot wants in Claude Code's settings: its verbs, and this node's binaries by full path.</summary>
    private IReadOnlyList<string> PermissionRules() => ClaudePermissions.Rules(nodePath);

    /// <summary>
    /// Whether <c>permissions.allow</c> in Claude Code's user settings lets a session run pilot's commands
    /// (<see cref="ClaudePermissions"/>), so none stops at a permission prompt nobody answers. Not optional: an unattended
    /// worker that cannot run <c>pilot leg finish</c> never reports. The line names what is missing, and says that this is
    /// only Claude Code's prompt: the node still refuses a caller without the role, and guards merges and a person's cards.
    /// </summary>
    private SetupCheck ClaudePermissionsCheck()
    {
        const string Title = "Claude Code permissions";
        try
        {
            var text = File.Exists(SettingsFile) ? File.ReadAllText(SettingsFile) : "";
            var rules = PermissionRules();
            var missing = ClaudePermissions.Missing(text, rules);
            // A deny the person wrote removes a tool the watchtower uses from every session (PIL1862). Only said: the settings are theirs, and the fix never removes one.
            var shadowed = ClaudePermissions.Shadowed(text);
            var warning = shadowed.Count == 0 ? ""
                : $" Warning: permissions.deny of {SettingsFile} holds {string.Join(", ", shadowed)}, which removes a tool the watchtower uses: Claude Code drops a denied tool from every session, the watchtower's too, so it cannot press what that tool presses. "
                    + "Remove the deny to let it, or keep it and press those cards yourself; pilot never removes a deny.";
            if (missing.Count == 0)
            {
                return new SetupCheck
                {
                    Key = ClaudePermissionsKey, Title = Title, Ok = shadowed.Count == 0,
                    Line = $"all {rules.Count} rules are in permissions.allow of {SettingsFile}" + (warning.Length == 0 ? "" : "." + warning),
                };
            }
            return new SetupCheck
            {
                Key = ClaudePermissionsKey,
                Title = Title,
                Ok = false,
                Line = $"{missing.Count} of {rules.Count} allow rules are not in permissions.allow of {SettingsFile}, so a session may stop at a permission prompt for: {ClaudePermissions.Describe(missing)}. "
                    + "Allowing a command only lets Claude Code run it: the node still refuses a caller without the role, and merges and a person's cards stay guarded by the node and the merge guard."
                    + warning,
                Fix = "Allow pilot's commands",
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new SetupCheck { Key = ClaudePermissionsKey, Title = Title, Ok = false, Line = $"{SettingsFile}: {ex.Message}" };
        }
    }

    /// <summary>
    /// Adds the missing allow rules to Claude Code's settings; null when done, else why not. The file as it was is kept as
    /// <c>settings.json.pilot-bak</c> beside it before anything is written, and a file that is not valid JSON is left as it
    /// is. A second run changes nothing and makes no backup.
    /// </summary>
    private string? InstallClaudePermissions()
    {
        try
        {
            var exists = File.Exists(SettingsFile);
            var text = exists ? File.ReadAllText(SettingsFile) : "";
            var updated = ClaudePermissions.Install(text, PermissionRules());
            if (updated != text)
            {
                Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(SettingsFile)));
                if (exists)
                {
                    File.Copy(SettingsFile, SettingsFile + ".pilot-bak", overwrite: true);
                }
                var temp = SettingsFile + ".pilot.tmp";
                File.WriteAllText(temp, updated, new System.Text.UTF8Encoding(false));
                AtomicFile.Replace(temp, SettingsFile);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return $"{SettingsFile} left as it was: {ex.Message}";
        }
    }

    /// <summary>The pilot CLI beside the node, the binary <c>pilot mcp</c> runs from (the same path <see cref="ClaudePermissions.Rules"/> derives).</summary>
    private string McpCli() =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(nodePath)) ?? "", "pilot" + Path.GetExtension(nodePath));

    /// <summary>The args pilot's server is registered with: <c>mcp</c>, behind <c>--node-socket &lt;socket&gt;</c> for a node off the default socket.</summary>
    private IReadOnlyList<string> McpArgs() => HookSocket() is { } socket ? ["--node-socket", socket, "mcp"] : ["mcp"];

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Quoted(string arg) => arg.Contains(' ') ? $"\"{arg}\"" : arg;

    /// <summary>
    /// The node's endpoint as the user-level entry names it (PIL1385): its URL and the person's token. Null (the default) when the node serves
    /// none (<c>--local-only</c>, port taken) or <c>mcp-transport</c> is stdio, and the entry is then the stdio one.
    /// </summary>
    public Func<(string Url, string Token)?>? McpEndpoint { get; init; }

    private (string Url, string Token)? HttpEndpoint => McpEndpoint?.Invoke();

    /// <summary>The claude command that registers pilot's server, as a person would type it. Never carries the token: setup is the way to http.</summary>
    private string McpAddByHand() => HttpEndpoint is null
        ? $"claude mcp add --scope user {SessionMcpConfig.ServerName} -- {string.Join(' ', new[] { McpCli() }.Concat(McpArgs()).Select(Quoted))}"
        : "pilot-node setup (it registers the entry with the node's own token, which is not printed)";

    private string McpRemoveByHand() => $"claude mcp remove --scope user {SessionMcpConfig.ServerName}";

    /// <summary>What <c>mcpServers.pilot</c> in <c>.claude.json</c> holds: no entry, the right one, or another one (with what it runs).</summary>
    private enum McpState { Missing, Right, Other }

    /// <summary>Reads <c>mcpServers.pilot</c> of the profile's <c>.claude.json</c>; the description says what an entry for something else runs.</summary>
    private (McpState State, string Described) ReadMcp(string file)
    {
        var text = File.Exists(file) ? File.ReadAllText(file) : "";
        if (text.Length == 0)
        {
            return (McpState.Missing, "");
        }
        if (JsonNode.Parse(text) is not JsonObject root)
        {
            throw new JsonException("not a JSON object");
        }
        if (root["mcpServers"] is not JsonObject servers || servers[SessionMcpConfig.ServerName] is not JsonObject entry)
        {
            return (McpState.Missing, "");
        }
        var type = entry["type"] is JsonValue t && t.TryGetValue<string>(out var s) ? s : null;
        if (type is { Length: > 0 } && !type.Equals("stdio", StringComparison.OrdinalIgnoreCase))
        {
            var url = entry["url"] is JsonValue u && u.TryGetValue<string>(out var us) ? us : null;
            var authorization = entry["headers"] is JsonObject headers && headers["Authorization"] is JsonValue a && a.TryGetValue<string>(out var given) ? given : null;
            if (HttpEndpoint is { } wanted && type.Equals("http", StringComparison.OrdinalIgnoreCase) && url == wanted.Url && authorization == $"Bearer {wanted.Token}")
            {
                return (McpState.Right, "");
            }
            // Never the header: the line names the server, not what it is signed with.
            return (McpState.Other, url is { Length: > 0 } ? $"a {type} server at {url}" : $"a {type} server");
        }
        var command = entry["command"] is JsonValue c && c.TryGetValue<string>(out var cs) ? cs : null;
        var args = entry["args"] is JsonArray array ? array.Select(a => a is JsonValue v && v.TryGetValue<string>(out var x) ? x : a?.ToJsonString() ?? "null").ToList() : [];
        if (command is not { Length: > 0 })
        {
            return (McpState.Other, "an entry with no command");
        }
        // While the node serves the endpoint and mcp-transport is http, a stdio entry is the one to replace.
        var right = HttpEndpoint is null && SamePath(command, McpCli()) && args.SequenceEqual(McpArgs(), StringComparer.Ordinal);
        return right ? (McpState.Right, "") : (McpState.Other, string.Join(' ', new[] { command }.Concat(args).Select(Quoted)));
    }

    /// <summary>
    /// Whether Claude Code has pilot's MCP server registered at user scope (<c>mcpServers.pilot</c> in its <c>.claude.json</c>) for this
    /// node's own pilot binary, so a session a person starts has pilot's tools; the sessions the node starts get their own config, so
    /// it is optional. It only reads the file. Its fix runs <c>claude mcp add</c>.
    /// </summary>
    private SetupCheck McpCheck()
    {
        const string Title = "Claude Code MCP server";
        var file = ClaudeAccount.FileFor(profileRoot);
        var wanted = HttpEndpoint is { } endpoint
            ? $"an http server at {endpoint.Url}"
            : string.Join(' ', new[] { McpCli() }.Concat(McpArgs()).Select(Quoted));
        try
        {
            var (state, described) = ReadMcp(file);
            return state switch
            {
                McpState.Right => new SetupCheck { Key = McpKey, Title = Title, Ok = true, Optional = true, Line = $"mcpServers.pilot in {file} runs {wanted}" },
                McpState.Other => new SetupCheck { Key = McpKey, Title = Title, Ok = false, Optional = true, Line = $"mcpServers.pilot in {file} runs {described}, not {wanted}: a session you start yourself has no pilot tools from this node", Fix = "Replace the registration" },
                _ => new SetupCheck { Key = McpKey, Title = Title, Ok = false, Optional = true, Line = $"pilot's MCP server is not registered for Claude Code in {file}: a session you start yourself has no pilot tools", Fix = "Register pilot's MCP server" },
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new SetupCheck { Key = McpKey, Title = Title, Ok = false, Optional = true, Line = $"{file} cannot be read: {ex.Message}" };
        }
    }

    /// <summary>
    /// Registers pilot's MCP server with <c>claude mcp add --scope user</c> (through <see cref="Run"/>), after <c>claude mcp remove</c> when
    /// an entry for something else is there; null when the file then holds the right entry, else what happened and the command to run by
    /// hand. An entry that is already right starts nothing.
    /// </summary>
    private string? InstallMcp()
    {
        var file = ClaudeAccount.FileFor(profileRoot);
        McpState state;
        try
        {
            state = ReadMcp(file).State;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return $"{file} cannot be read, so it is left as it is: {ex.Message}";
        }
        if (state == McpState.Right)
        {
            return null;
        }
        var cli = McpCli();
        var endpoint = HttpEndpoint;
        if (endpoint is null && !ProgramExists(cli))
        {
            return $"no pilot binary beside the node ({cli}), so there is nothing to register; once it is there run: {McpAddByHand()}";
        }
        var budget = TimeSpan.FromSeconds(60);
        var notOnPath = endpoint is null
            ? $"claude is not on PATH; run: {(state == McpState.Other ? McpRemoveByHand() + " && " : "")}{McpAddByHand()}"
            : "claude is not on PATH; put it there, then run pilot-node setup again (the entry carries the node's token, which is not printed)";
        var removed = false;
        if (state == McpState.Other)
        {
            var (removeExit, removeOutput) = Run("claude", ["mcp", "remove", "--scope", "user", SessionMcpConfig.ServerName], budget);
            if (removeExit == -1)
            {
                return notOnPath;
            }
            if (removeExit != 0)
            {
                return $"claude mcp remove failed (exit {removeExit}{Detail(removeOutput)}), so the entry is as it was; run: {McpRemoveByHand()} && {McpAddByHand()}";
            }
            removed = true;
        }
        var (addExit, addOutput) = Run("claude", endpoint is { } e
            ? ["mcp", "add", "--transport", "http", "--scope", "user", SessionMcpConfig.ServerName, e.Url, "--header", $"Authorization: Bearer {e.Token}"]
            : ["mcp", "add", "--scope", "user", SessionMcpConfig.ServerName, "--", cli, .. McpArgs()], budget);
        // Whatever claude echoed, the token is never passed on.
        addOutput = endpoint is { } t ? addOutput.Replace(t.Token, "<token>", StringComparison.Ordinal) : addOutput;
        if (addExit == -1)
        {
            return notOnPath;
        }
        if (addExit != 0)
        {
            return $"claude mcp add failed (exit {addExit}{Detail(addOutput)}){(removed ? ", and the old entry is already removed" : "")}; run: {McpAddByHand()}";
        }
        try
        {
            return ReadMcp(file).State == McpState.Right ? null : $"claude mcp add finished, but {file} does not hold the right entry; run: {McpAddByHand()}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return $"claude mcp add finished, but {file} cannot be read: {ex.Message}";
        }
    }

    private static string Detail(string output) => output.Trim() is { Length: > 0 } text ? $": {(text.Length > 300 ? text[..300] + "..." : text)}" : "";

    /// <summary>
    /// Whether runaway-agent's three guards (<see cref="GuardHooks"/>) are in Claude Code's settings. Optional: the fleet
    /// runs without them, and they are another project's. When one is missing the line says where the scripts come from:
    /// a runaway-agent clone when there is one (the fix copies them, as its install.sh does), else where to get it. With a
    /// clone found, a script beside the settings file that differs from the clone's also fails it, so the fix refreshes it.
    /// </summary>
    private SetupCheck GuardHooksCheck()
    {
        const string Title = "Runaway-agent guard hooks";
        try
        {
            var text = File.Exists(SettingsFile) ? File.ReadAllText(SettingsFile) : "";
            var missing = GuardHooks.Missing(text);
            var clone = FindRunawayAgent();
            if (missing.Count == 0)
            {
                // Wired, but the scripts are copies: a clone that has moved on is not picked up until the fix copies again.
                var older = clone is null ? [] : StaleGuardScripts(clone, GuardHooks.HooksFolder(SettingsFile));
                return older.Count == 0
                    ? new SetupCheck { Key = GuardHooksKey, Title = Title, Ok = true, Line = $"{string.Join(", ", GuardHooks.Guards.Select(g => g.Script))} in {SettingsFile}", Optional = true }
                    : new SetupCheck { Key = GuardHooksKey, Title = Title, Ok = false, Line = $"{string.Join(", ", older)} in {GuardHooks.HooksFolder(SettingsFile)} older than the copy in {clone}", Fix = "Install guards", Optional = true };
            }

            var names = string.Join(", ", missing.Select(g => g.Script));
            return clone is null
                ? new SetupCheck { Key = GuardHooksKey, Title = Title, Ok = false, Line = $"{names} not in {SettingsFile}, and no runaway-agent clone found under the repo folders: get it from {GuardHooks.Home} and clone it beside the others", Optional = true }
                : new SetupCheck { Key = GuardHooksKey, Title = Title, Ok = false, Line = $"{names} not in {SettingsFile}: they refuse a whole-file read and an inline pgrep -f, and flag a fat tool result; taken from {clone}", Fix = "Install guards", Optional = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new SetupCheck { Key = GuardHooksKey, Title = Title, Ok = false, Line = $"{SettingsFile}: {ex.Message}", Optional = true };
        }
    }

    /// <summary>
    /// Copies the guard scripts from a runaway-agent clone to <c>hooks/</c> beside the settings file and wires them in it;
    /// null when done, else why not. A script already there with the same content is left alone, and so is a settings file
    /// that wires them all, so a second run changes nothing.
    /// </summary>
    private string? InstallGuardHooks()
    {
        try
        {
            var clone = FindRunawayAgent();
            if (clone is null)
            {
                return $"no runaway-agent clone found under the repo folders: get it from {GuardHooks.Home} and clone it beside the others";
            }

            var folder = GuardHooks.HooksFolder(SettingsFile);
            Directory.CreateDirectory(folder);
            foreach (var guard in GuardHooks.Guards)
            {
                var to = Path.Combine(folder, guard.Script);
                if (GuardScriptDiffers(clone, folder, guard.Script))
                {
                    File.Copy(Path.Combine(clone, guard.Script), to, overwrite: true);
                }
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(to, File.GetUnixFileMode(to) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                }
            }

            var text = File.Exists(SettingsFile) ? File.ReadAllText(SettingsFile) : "";
            var updated = GuardHooks.Install(text, folder);
            if (updated != text)
            {
                Directory.CreateDirectory(PathFolder.Of(SettingsFile));
                var temp = SettingsFile + ".pilot.tmp";
                File.WriteAllText(temp, updated, new System.Text.UTF8Encoding(false));
                AtomicFile.Replace(temp, SettingsFile);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return $"{SettingsFile}: {ex.Message}";
        }
    }

    /// <summary>The guard scripts that are not in <paramref name="folder"/> or differ from the clone's copy, by name.</summary>
    private static List<string> StaleGuardScripts(string clone, string folder) =>
        GuardHooks.Guards.Where(g => GuardScriptDiffers(clone, folder, g.Script)).Select(g => g.Script).ToList();

    private static bool GuardScriptDiffers(string clone, string folder, string script)
    {
        var to = Path.Combine(folder, script);
        return !File.Exists(to) || !File.ReadAllBytes(Path.Combine(clone, script)).AsSpan().SequenceEqual(File.ReadAllBytes(to));
    }

    /// <summary>
    /// Whether runaway-agent's <c>machine/Directory.Build.rsp</c> is in the user's home folder as its install.sh installs
    /// it. MSBuild reads one found by walking up from the project, so every build under home, a flight's included, gets
    /// <c>-nodeReuse:false</c> and its worker nodes exit with the build: idle nodes held worktree folders and gigabytes.
    /// Optional, as the guard hooks are. The copy is compared with the clone's; with no clone a file that is there passes,
    /// since there is nothing to compare it with, and a missing one says where to get runaway-agent.
    /// </summary>
    private SetupCheck BuildRspCheck()
    {
        const string Title = "MSBuild node reuse off";
        var target = Path.Combine(MachineFolder, BuildRsp);
        try
        {
            var clone = FindRunawayAgent();
            var source = clone is null ? null : Path.Combine(clone, "machine", BuildRsp);
            if (source is not null && !File.Exists(source))
            {
                // A clone older than the file: the guard hooks may still come from it, this cannot.
                return new SetupCheck { Key = BuildRspKey, Title = Title, Ok = false, Line = $"{target} not checked: {clone} has no machine/{BuildRsp}, so pull it, or get runaway-agent from {GuardHooks.Home}", Optional = true };
            }
            if (!File.Exists(target))
            {
                return source is null
                    ? new SetupCheck { Key = BuildRspKey, Title = Title, Ok = false, Line = $"no {target}, and no runaway-agent clone found under the repo folders: get it from {GuardHooks.Home} and clone it beside the others", Optional = true }
                    : new SetupCheck { Key = BuildRspKey, Title = Title, Ok = false, Line = $"no {target}: builds leave idle MSBuild nodes behind that hold folders and memory; taken from {source}", Fix = "Install response file", Optional = true };
            }
            if (source is not null && BuildRspDiffers(source, target))
            {
                return new SetupCheck { Key = BuildRspKey, Title = Title, Ok = false, Line = $"{target} differs from {source}; the fix keeps it as a .bak copy beside it", Fix = "Install response file", Optional = true };
            }
            return new SetupCheck { Key = BuildRspKey, Title = Title, Ok = true, Line = target, Optional = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SetupCheck { Key = BuildRspKey, Title = Title, Ok = false, Line = $"{target}: {ex.Message}", Optional = true };
        }
    }

    /// <summary>
    /// Copies the response file from the runaway-agent clone to the home folder; null when done, else why not. A file that
    /// differs is copied to <c>Directory.Build.rsp.bak-&lt;UTC timestamp&gt;</c> first, as install.sh does, and one that is
    /// the same is left alone, so a second run changes nothing and makes no backup.
    /// </summary>
    private string? InstallBuildRsp()
    {
        try
        {
            var clone = FindRunawayAgent();
            if (clone is null)
            {
                return $"no runaway-agent clone found under the repo folders: get it from {GuardHooks.Home} and clone it beside the others";
            }
            var source = Path.Combine(clone, "machine", BuildRsp);
            if (!File.Exists(source))
            {
                return $"{clone} has no machine/{BuildRsp}: pull runaway-agent";
            }

            var target = Path.Combine(MachineFolder, BuildRsp);
            if (File.Exists(target))
            {
                if (!BuildRspDiffers(source, target))
                {
                    return null;
                }
                var backup = $"{target}.bak-{DateTime.UtcNow:yyyyMMddTHHmmssZ}";
                File.Copy(target, backup, overwrite: false);
                File.SetLastWriteTimeUtc(backup, File.GetLastWriteTimeUtc(target));
            }
            Directory.CreateDirectory(MachineFolder);
            File.Copy(source, target, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{Path.Combine(MachineFolder, BuildRsp)}: {ex.Message}";
        }
    }

    private static bool BuildRspDiffers(string source, string target) =>
        !File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(target));

    /// <summary>The first <c>runaway-agent</c> clone under the user's <c>source/repos/*</c> that has all three guard scripts, or null.</summary>
    private static string? RunawayAgentClone()
    {
        try
        {
            var repos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "source", "repos");
            return Directory.Exists(repos)
                ? Directory.EnumerateDirectories(repos).Select(org => Path.Combine(org, "runaway-agent"))
                    .FirstOrDefault(dir => GuardHooks.Guards.All(g => File.Exists(Path.Combine(dir, g.Script))))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Why the node makes no firewall rule, or null when it wants them: a local-only node or one with the LAN off listens beyond loopback on nothing.</summary>
    public string? FirewallWhyNone() =>
        options.LocalOnly ? "this node is local-only: it listens on no LAN port, so it needs no firewall rule"
        : (options.Lan && options.LanLoopbackOnly) || (options.Saved?.Lan ?? options.Lan) && (options.Saved?.LanLoopback ?? false) ? "the node listens on this machine's loopback only (lan-loopback), so it needs no firewall rule"
        : !(options.Saved?.Lan ?? options.Lan) ? "the LAN is off: the node listens on no LAN port, so it needs no firewall rule"
        : null;

    /// <summary>
    /// The pwsh script of the firewall fix, null when none is wanted (<see cref="FirewallWhyNone"/>): the earlier per-program
    /// rules and these two out, then the UDP discovery rule and the TCP node rule in, by port, no program, Private and Domain only.
    /// </summary>
    public string? FirewallScript()
    {
        if (FirewallWhyNone() is not null)
        {
            return null;
        }
        const string profile = "profile=private,domain enable=yes";
        return string.Join('\n',
            $"netsh advfirewall firewall delete rule name={OldFirewallRule} | Out-Null",
            $"netsh advfirewall firewall delete rule name=\"{DiscoveryRule}\" | Out-Null",
            $"netsh advfirewall firewall delete rule name=\"{NodeRule}\" | Out-Null",
            $"netsh --% advfirewall firewall add rule name=\"{DiscoveryRule}\" dir=in action=allow protocol=UDP localport={LAN.Lib.LanProtocol.DiscoveryPort} {profile}",
            $"netsh --% advfirewall firewall add rule name=\"{NodeRule}\" dir=in action=allow protocol=TCP localport={options.LanPort} {profile}");
    }

    /// <summary>Whether a program file exists; a test replaces it.</summary>
    public Func<string, bool> ProgramExists { get; init; } = File.Exists;

    /// <summary>The folders whose per-path rules count as leftovers: repo roots (their worktrees lie under them), the job scratch folder and the temp folder.</summary>
    private IEnumerable<string> LeftoverFolders() =>
        [.. options.RepoRoots, Path.Combine(options.DataFolder, "jobs"), Path.GetTempPath()];

    /// <summary>The program paths of the inbound allow rules under <see cref="LeftoverFolders"/> whose file is gone: one netsh run.</summary>
    public IReadOnlyList<string> FirewallLeftoverPrograms()
    {
        var (exit, output) = Run("netsh", ["advfirewall", "firewall", "show", "rule", "name=all", "dir=in", "verbose"], TimeSpan.FromSeconds(60));
        return exit != 0 ? [] : FirewallLeftovers.Leftovers(FirewallLeftovers.Parse(output), LeftoverFolders(), ProgramExists);
    }

    /// <summary>The pwsh script that deletes the leftover rules by program path; null when there are none.</summary>
    public string? FirewallLeftoversScript() => FirewallLeftovers.Script(FirewallLeftoverPrograms());

    private SetupCheck FirewallLeftoversCheck()
    {
        var count = FirewallLeftoverPrograms().Count;
        return new SetupCheck
        {
            Key = FirewallLeftoversKey,
            Title = "Old firewall rules",
            Ok = count == 0,
            Optional = true,
            Line = count == 0 ? "none for programs that no longer exist"
                : $"{count} firewall rules for programs that no longer exist (worktree builds)",
            Fix = count == 0 ? null : "Remove (asks for elevation)",
        };
    }

    /// <summary>Whether the two port rules are in, and how they stand, in a line that says what is missing or wrong.</summary>
    public (bool Allows, string Line) FirewallAllows()
    {
        if (FirewallWhyNone() is { } why)
        {
            return (true, why);
        }
        var problems = new List<string>();
        var done = new List<string>();
        foreach (var (name, protocol, port) in new[] { (DiscoveryRule, "UDP", LAN.Lib.LanProtocol.DiscoveryPort), (NodeRule, "TCP", options.LanPort) })
        {
            var (exit, output) = Run("netsh", ["advfirewall", "firewall", "show", "rule", $"name={name}", "verbose"], TimeSpan.FromSeconds(15));
            var fields = exit != 0 ? null : output.Replace("\r", "").Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
                .Select(rule => rule.Split('\n').Select(l => l.Split(':', 2)).Where(p => p.Length == 2)
                    .GroupBy(p => p[0].Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First()[1].Trim(), StringComparer.OrdinalIgnoreCase))
                .FirstOrDefault(f => f.ContainsKey("Enabled"));
            if (fields is null)
            {
                problems.Add($"no rule {name} ({protocol} {port})");
                continue;
            }
            string Field(string key) => fields.TryGetValue(key, out var v) ? v : "";
            var wrong = new List<string>();
            if (!Field("Enabled").Equals("Yes", StringComparison.OrdinalIgnoreCase))
            {
                wrong.Add("disabled");
            }
            if (!Field("Action").Equals("Allow", StringComparison.OrdinalIgnoreCase))
            {
                wrong.Add("not Allow");
            }
            if (Field("Program") is { Length: > 0 } program && !program.Equals("Any", StringComparison.OrdinalIgnoreCase))
            {
                wrong.Add($"names a program ({program}): another path is not let in");
            }
            if (Field("Profiles").Contains("Public", StringComparison.OrdinalIgnoreCase) || Field("Profiles").Equals("Any", StringComparison.OrdinalIgnoreCase))
            {
                wrong.Add("includes the Public profile");
            }
            if (!Field("Protocol").Equals(protocol, StringComparison.OrdinalIgnoreCase))
            {
                wrong.Add($"protocol {Field("Protocol")}, wanted {protocol}");
            }
            if (Field("LocalPort") != port.ToString(CultureInfo.InvariantCulture))
            {
                wrong.Add($"port {Field("LocalPort")}, wanted {port}");
            }
            if (wrong.Count > 0)
            {
                problems.Add($"rule {name}: {string.Join(", ", wrong)}");
            }
            else
            {
                done.Add($"{protocol} {port}");
            }
        }
        return problems.Count > 0
            ? (false, $"{string.Join("; ", problems)}: other machines' connections are dropped before they reach the node")
            : (true, $"rules {DiscoveryRule} and {NodeRule} allow {string.Join(" and ", done)} in, on Private and Domain networks");
    }

    /// <summary>
    /// The folders a build machine wants Windows Defender to leave alone: each repo root, the NuGet package folder
    /// (<c>NUGET_PACKAGES</c>, else <c>.nuget\packages</c>), the node's data folder, Claude Code's <c>.claude</c> and the dotnet
    /// root, and the build cache folder (<see cref="Flights.BuildCache"/>). Only those that exist, in full, and each once.
    /// </summary>
    internal IReadOnlyList<string> WantedFolders()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = new List<string>(options.RepoRoots)
        {
            Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } packages ? packages : Path.Combine(home, ".nuget", "packages"),
            options.DataFolder,
            // The build cache (job-build-cache) is written by every build; it is under the data folder, which covers it, and named so it stays wanted if it moves.
            Flights.BuildCache.RootIn(options.DataFolder),
            Path.Combine(home, ".claude"),
        };
        var (exit, sdks) = Run("dotnet", ["--list-sdks"], TimeSpan.FromSeconds(15));
        if (exit == 0 && DefenderExclusions.SdkRoot(sdks) is { } dotnet)
        {
            folders.Add(dotnet);
        }
        return [.. folders.Select(f => Path.GetFullPath(f).TrimEnd('\\', '/')).Where(Directory.Exists)
            .GroupBy(DefenderExclusions.Normalise).Select(g => g.First())];
    }

    /// <summary>Defender's state, and the folders it was asked about; the state is null when pwsh gave no usable answer.</summary>
    private (DefenderExclusions.State? State, IReadOnlyList<string> Wanted) ReadDefender()
    {
        var wanted = (DefenderFolders ?? WantedFolders)();
        var script = DefenderExclusions.Query(wanted.Select(DefenderExclusions.Drive).OfType<char>().Distinct());
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        var (exit, output) = Run("pwsh", ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded], TimeSpan.FromSeconds(30));
        return (exit == 0 ? DefenderExclusions.Parse(output) : null, wanted);
    }

    /// <summary>
    /// Whether Defender excludes the build machine's folders (<see cref="WantedFolders"/>). Optional: it is a speed-up, builds
    /// and tests pass without it, only slower, as every file they write is scanned. Fine when Defender is not the antivirus in
    /// force, and a folder on a Dev Drive is left to its performance mode. Defender shows its exclusions to an elevated
    /// process only, so from the node they read as hidden: the elevated fix records them (<see cref="DefenderExclusions.RecordFile"/>)
    /// and the check reads that, its line saying it is as of the last fix. With no record the line says they are not known and
    /// the fix, which is idempotent, is offered.
    /// </summary>
    public SetupCheck DefenderCheck()
    {
        const string Title = "Windows Defender exclusions";
        if (!DefenderApplies)
        {
            return new SetupCheck { Key = DefenderKey, Title = Title, Ok = true, Line = "does not apply here: Windows Defender is Windows only", Optional = true };
        }
        var (state, wanted) = ReadDefender();
        if (state is null)
        {
            return new SetupCheck { Key = DefenderKey, Title = Title, Ok = false, Line = "Get-MpPreference gave no answer (is pwsh on PATH?): the exclusions are not checked", Optional = true };
        }
        if (!state.Active)
        {
            return new SetupCheck { Key = DefenderKey, Title = Title, Ok = true, Line = "Windows Defender is not the antivirus in force (off, or passive beside another one): nothing to exclude", Optional = true };
        }
        // Hidden from this process, the exclusions are what the last elevated fix recorded, if it did.
        var record = state.Readable ? null : ReadDefenderRecord();
        var known = DefenderExclusions.WithRecord(state, record);
        var missing = DefenderExclusions.MissingPaths(wanted, known);
        var devDrives = DefenderExclusions.OnDevDrive(wanted, known);
        var skipped = devDrives.Count == 0 ? "" : $"; {string.Join(", ", devDrives)} on a Dev Drive, which Defender treats on its own";
        var recorded = record is null ? "" : $", as recorded at the last fix on {record.At:yyyy-MM-dd}";
        if (missing.Count == 0)
        {
            return new SetupCheck { Key = DefenderKey, Title = Title, Ok = true, Line = $"{wanted.Count - devDrives.Count} folders excluded{recorded}{skipped}", Optional = true };
        }
        return known.Readable
            ? new SetupCheck { Key = DefenderKey, Title = Title, Ok = false, Line = $"not excluded{recorded}: {string.Join(", ", missing)}: every file a build and its tests write is scanned{skipped}", Fix = "Exclude (asks for elevation)", Optional = true }
            : new SetupCheck { Key = DefenderKey, Title = Title, Ok = false, Line = $"Defender shows its exclusions to an elevated process only, so these are not known to be excluded: {string.Join(", ", missing)}{skipped}", Fix = "Exclude (asks for elevation)", Optional = true };
    }

    /// <summary>What the last elevated fix recorded of Defender's exclusions, in the data folder; null when there is none or it cannot be read.</summary>
    private DefenderExclusions.Record? ReadDefenderRecord()
    {
        try
        {
            var file = Path.Combine(options.DataFolder, DefenderExclusions.RecordFile);
            return File.Exists(file) ? DefenderExclusions.ParseRecord(File.ReadAllText(file)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Adds the missing exclusions with one elevated pwsh script, so one prompt, then reads them again; null when done, else
    /// why not. Nothing missing asks for nothing. Read from here Defender's list stays hidden, so the elevated script records
    /// it (<see cref="DefenderExclusions.RecordFile"/>) and that record is what is read again; a refused or failed run leaves
    /// the old one.
    /// </summary>
    private string? FixDefender(bool processes)
    {
        if (!DefenderApplies)
        {
            return "Windows Defender's exclusions apply on Windows only";
        }
        var (state, wanted) = ReadDefender();
        if (state is null)
        {
            return "Get-MpPreference gave no answer: is pwsh on PATH?";
        }
        if (!state.Active)
        {
            return null;
        }
        state = DefenderExclusions.WithRecord(state, state.Readable ? null : ReadDefenderRecord());
        var paths = DefenderExclusions.MissingPaths(wanted, state);
        var wantedProcesses = processes ? (DefenderProcesses ?? (() => DefenderExclusions.WantedProcesses(options.RepoRoots)))() : [];
        var names = DefenderExclusions.MissingProcesses(wantedProcesses, state);
        if (paths.Count == 0 && names.Count == 0)
        {
            return null;
        }
        var recordPath = Path.Combine(options.DataFolder, DefenderExclusions.RecordFile);
        if (!OperatingSystem.IsWindows())
        {
            return "the node adds Defender's exclusions on Windows only";
        }
        if (!ElevatedScript.Run(DefenderExclusions.Script(paths, names, recordPath), RunElevated))
        {
            return "the elevation prompt was refused or did not open";
        }
        if (ReadDefender().State is not { } live)
        {
            return null;
        }
        var after = DefenderExclusions.WithRecord(live, live.Readable ? null : ReadDefenderRecord());
        if (!after.Readable)
        {
            return $"the elevated run left no record of the exclusions in {recordPath}, so they are not known to be excluded";
        }
        var still = DefenderExclusions.MissingPaths(wanted, after).Concat(DefenderExclusions.MissingProcesses(wantedProcesses, after)).ToList();
        return still.Count == 0 ? null : $"still not excluded: {string.Join(", ", still)}";
    }

    /// <summary>Claude Code's folder trust, in this profile's file; a test points it elsewhere.</summary>
    public ClaudeTrust Trust { get; init; } = new(ClaudeAccount.FileFor(profileRoot));

    /// <summary>The folder whose trust covers <paramref name="folder"/> (itself or one above it), or null when none does.</summary>
    public string? Trusted(string folder) => Trust.Trusted(folder);

    /// <summary>Whether a tracked repo's checkout is this folder (the node wires the repo catalog in; a test gives its own).</summary>
    public Func<string, bool>? IsRepoCheckout { get; init; }

    private static bool SameFolder(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// Why <paramref name="folder"/> may not be trusted by setup, or null when it may: the node starts sessions only in a tracked repo's
    /// checkout, the watchtower folder and the PR-review clone cache (or a clone under it), so neither a card nor a typo can trust another folder.
    /// </summary>
    public string? WhyNoTrust(string folder)
    {
        var full = Path.GetFullPath(folder);
        var cache = Path.Combine(options.DataFolder, "clones");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var inCache = SameFolder(full, cache)
            || full.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(cache)) + Path.DirectorySeparatorChar, comparison);
        return SameFolder(full, options.WatchtowerFolder) || inCache || IsRepoCheckout?.Invoke(full) == true
            ? null
            : $"{full} is not a folder the node starts a session in (a tracked repo's checkout, the watchtower folder {options.WatchtowerFolder} or the review clone cache {cache}), so it is not trusted from here";
    }

    private (bool, string) GhSignedIn()
    {
        var (exit, output) = Run("gh", ["auth", "status", "--hostname", "github.com"], TimeSpan.FromSeconds(15));
        var account = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Contains("Logged in to", StringComparison.Ordinal));
        return exit == 0 ? (true, account?.TrimStart('✓', ' ') ?? "signed in") : (false, exit == -1 ? "gh is not on PATH" : "gh is not signed in");
    }

    private static (int, string) RunProcess(string program, IReadOnlyList<string> args, TimeSpan budget)
    {
        try
        {
            var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args)
            {
                start.ArgumentList.Add(arg);
            }
            start.Environment["GH_PROMPT_DISABLED"] = "1";
            start.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
            // Seen like every other start (#933), so a unit test that reaches setup's real netsh, pwsh, gh or dotnet fails at once.
            ProcessStarts.Observe(SetupStartKind, start);
            using var process = Process.Start(start) ?? throw new InvalidOperationException($"{start.FileName} did not start");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(budget))
            {
                process.Kill(entireProcessTree: true);
                return (-2, "");
            }
            return (process.ExitCode, output.Result + error.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return (-1, ex.Message);
        }
    }

    // Through the shell's runas verb: Windows asks the person on this machine's screen, and a refusal throws.
    private static bool RunElevatedProcess(string program, string arguments)
    {
        try
        {
            var start = new ProcessStartInfo(program, arguments) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System) };
            // Before the start, so a unit test that reaches it fails instead of putting a UAC prompt on the screen.
            ProcessStarts.Observe(SetupStartKind, start);
            using var process = Process.Start(start);
            if (process is null)
            {
                return false;
            }
            process.WaitForExit(TimeSpan.FromMinutes(2));
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    // A console window that runs one command for a person (gh auth login), titled and saying what it is for first.
    private static bool OpenShellWindow(string title, string command)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            var start = new ProcessStartInfo("pwsh") { UseShellExecute = true };
            foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NoExit", "-Command" })
            {
                start.ArgumentList.Add(arg);
            }
            start.ArgumentList.Add(
                $"$Host.UI.RawUI.WindowTitle = '{title.Replace("'", "''")}';" +
                $"Write-Host 'pilot''s node opened this to run: {command.Replace("'", "''")}'; Write-Host 'Answer it here, then close this window.'; {command}");
            ProcessStarts.Observe(SetupStartKind, start);
            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    // A console window of its own, titled, saying what it is for before claude takes it over: a window a person has to
    // answer shows who opened it and why.
    private static bool OpenConsoleWindow(string folder, string title)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            var start = new ProcessStartInfo("pwsh") { UseShellExecute = true, WorkingDirectory = folder };
            foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NoExit", "-Command" })
            {
                start.ArgumentList.Add(arg);
            }
            start.ArgumentList.Add(
                $"$Host.UI.RawUI.WindowTitle = '{title.Replace("'", "''")}';" +
                "Write-Host 'pilot''s node opened this so its watchtower can run here.'; " +
                "Write-Host 'Accept Claude Code''s trust prompt, then type /exit and close this window.'; claude");
            ProcessStarts.Observe(SetupStartKind, start);
            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
