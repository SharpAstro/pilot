using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1895 point 6: no setup row tells the person to run or add something by hand without a button. A row in a failing state whose line asks for
/// something and has no Fix is named on a short list with its reason, so a new row cannot slip in as text only.
/// </summary>
public sealed class SetupByHandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"pilot-byhand-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>The rows that ask something of the person and cannot have a button, each with why.</summary>
    private static readonly Dictionary<string, string> Reasons = new()
    {
        [NodeSetup.GuardHooksKey] = "the scripts come from a runaway-agent clone, which is the person's to make: the node does not pick a folder or clone from the network",
        [NodeSetup.BuildRspKey] = "the file comes from a runaway-agent clone, which is the person's to make",
        [NodeSetup.ShortcutKey] = "the token is a secret only the person has: it is entered in its setting on this page",
        [NodeSetup.UsageKey] = "the file is written by a status line of the person's own, not by the node",
    };

    private static bool Asks(string line) =>
        new[] { ": run ", "run once", "show the commands", ": add that", "get it from", "enter it", "pull it", "clone it" }.Any(p => line.Contains(p, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void EveryRowThatAsksForSomethingByHandHasAButtonOrIsOnTheListWithItsReason()
    {
        Directory.CreateDirectory(_root);
        var setup = new NodeSetup(new NodeOptions("sock", _root, HooksPort: 47999), @"C:\bin\pilot-node.exe", _root)
        {
            SettingsFile = Path.Combine(_root, "settings.json"),
            MachineFolder = _root,
            FindRunawayAgent = () => null,
            CrashDumpsApply = true,
            CrashDumpSetting = () => (null, null),
            CanPrompt = () => true,
            DefenderApplies = false,
            ToastsApply = false,
            RunKeyApplies = false,
            AutostartEntry = () => null,
            Run = (_, _, _) => (1, "not logged in"),
        };
        File.WriteAllText(setup.SettingsFile, """{ "allowedHttpHookUrls": ["http://example.test/*"] }""");

        var checks = setup.Checks().Where(c => !c.Ok).ToList();
        checks.ShouldContain(c => c.Key == NodeSetup.CrashDumpsKey);

        foreach (var check in checks.Where(c => Asks(c.Line) && c.Fix is null))
        {
            Reasons.ShouldContainKey(check.Key, $"{check.Key} asks the person for something by hand ('{check.Line}') and has no button: give it one, or list it with its reason");
        }
        foreach (var (key, reason) in Reasons)
        {
            reason.ShouldNotBeNullOrWhiteSpace(key);
        }
    }

    [Fact]
    public void TheRowsWithAButtonShowTheCommandsThatDoTheSameByHand()
    {
        Directory.CreateDirectory(_root);
        var setup = new NodeSetup(new NodeOptions("sock", _root, HooksPort: 47999), @"C:\bin\pilot-node.exe", _root)
        {
            SettingsFile = Path.Combine(_root, "settings.json"),
            Run = (_, _, _) => (1, "not logged in"),
            CanPrompt = () => true,
        };
        File.WriteAllText(setup.SettingsFile, """{ "allowedHttpHookUrls": ["http://example.test/*"] }""");

        var checks = setup.Checks().ToDictionary(c => c.Key);

        checks[NodeSetup.GhKey].Fix.ShouldNotBeNull();
        checks[NodeSetup.GhKey].ByHand.ShouldBe(["gh auth login"]);
        // The file holds neither the URL nor the hooks, so the button says both of the things it does.
        checks[NodeSetup.HooksKey].Fix.ShouldBe("Allow and install hooks");
        checks[NodeSetup.HooksKey].ByHand.ShouldNotBeNull()[0].ShouldContain("allowedHttpHookUrls");
        checks[NodeSetup.MergeGuardKey].Fix.ShouldBe("Allow and install guard");
    }

    [Theory]
    [InlineData("gh version 2.108.0 (2026-12-16)\nhttps://github.com/cli/cli/releases/tag/v2.108.0", true)]
    [InlineData("gh version 2.99.0 (2026-09-01)", true)]
    [InlineData("gh version 2.97.0 (2026-07-31)", false)]
    // Too old as well to say who built an update, so the row says that none is installed.
    [InlineData("gh version 2.67.0 (2025-02-11)", false, true)]
    public async Task AGhTooOldToAttachPicturesIsSaidWithAButtonThatUpdatesIt(string says, bool recent, bool noUpdates = false)
    {
        Directory.CreateDirectory(_root);
        var windows = new List<string>();
        var setup = new NodeSetup(new NodeOptions("sock", _root, HooksPort: 47999), @"C:\bin\pilot-node.exe", _root)
        {
            SettingsFile = Path.Combine(_root, "settings.json"),
            Run = (_, args, _) => args[0] == "--version" ? (0, says) : (1, ""),
            OpenShell = (_, command) => { windows.Add(command); return true; },
            CanPrompt = () => true,
            UpdatesWithWinget = true,
        };

        var check = setup.Checks().Single(c => c.Key == NodeSetup.GhVersionKey);

        check.Ok.ShouldBe(recent);
        check.Fix.ShouldBe(recent ? null : "Update (opens a window)");
        check.Line.Contains("no update is installed", StringComparison.Ordinal).ShouldBe(noUpdates);
        if (!recent)
        {
            check.Line.ShouldStartWith($"gh {says.Split(' ')[2]} is older than 2.99.0");
            (await setup.FixAsync(NodeSetup.GhVersionKey, TestContext.Current.CancellationToken)).ShouldBeNull();
            windows.ShouldBe(["winget upgrade --id GitHub.cli"]);
        }
    }

    [Fact]
    public async Task TheFixAllowsThisNodesUrlInstallsWhatIsMissingAndItsButtonSaysWhich()
    {
        Directory.CreateDirectory(_root);
        var windows = new List<string>();
        var setup = new NodeSetup(new NodeOptions("sock", _root, HooksPort: 47999), @"C:\bin\pilot-node.exe", _root)
        {
            SettingsFile = Path.Combine(_root, "settings.json"),
            OpenShell = (title, command) => { windows.Add(command); return true; },
            // The checks read below ask netsh and gh: answered here, so no program starts.
            Run = (_, _, _) => (1, ""),
            CanPrompt = () => true,
        };
        File.WriteAllText(setup.SettingsFile, """{ "allowedHttpHookUrls": ["http://example.test/*"] }""");

        (await setup.FixAsync(NodeSetup.MergeGuardKey, TestContext.Current.CancellationToken)).ShouldBeNull();

        var text = File.ReadAllText(setup.SettingsFile);
        text.ShouldContain("http://example.test/*");
        text.ShouldContain("127.0.0.1");
        SetupCheck Guard() => setup.Checks().Single(c => c.Key == NodeSetup.MergeGuardKey);
        Guard().Ok.ShouldBeTrue("the guard was missing too, and the same press installed it");

        // Installed, and only the URL taken out of the list: the button names the one thing it then does, and the hooks stay as they were.
        var settings = HookCommands.Parse(text);
        settings["allowedHttpHookUrls"] = new System.Text.Json.Nodes.JsonArray("http://example.test/*");
        File.WriteAllText(setup.SettingsFile, settings.ToJsonString());
        Guard().Fix.ShouldBe("Allow the URL");
        var hooks = settings["hooks"].ShouldNotBeNull().ToJsonString();
        (await setup.FixAsync(NodeSetup.MergeGuardKey, TestContext.Current.CancellationToken)).ShouldBeNull();
        Guard().Ok.ShouldBeTrue();
        HookCommands.Parse(File.ReadAllText(setup.SettingsFile))["hooks"].ShouldNotBeNull().ToJsonString().ShouldBe(hooks);

        (await setup.FixAsync(NodeSetup.GhKey, TestContext.Current.CancellationToken)).ShouldBeNull();
        windows.ShouldBe(["gh auth login"]);
    }
}
