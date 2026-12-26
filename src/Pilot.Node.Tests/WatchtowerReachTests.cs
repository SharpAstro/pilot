using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The watchtower's reach (#1862): what it can do as a dev session can, what this flight closed, and what stays the person's. One test per
/// item of the list in <c>src/README.md</c> ("### Reach (#1862)"), each asserting through the code that sets the item (the arguments of the
/// watchtower's own start, the session rules, <see cref="Standing"/>, the guards, the rules text and the helpers of the two legs before), so the
/// list cannot drift from the code. Where another class already proves an item, the same code is called again here, so this class is the one
/// index. All in memory, on fakes: no real process and no wall-clock wait (only the rules file the start writes goes to a temp folder, removed).
/// </summary>
public sealed class WatchtowerReachTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-reach-" + Guid.NewGuid().ToString("N"));
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);

    public void Dispose()
    {
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    private const string Lookout = "du1-watchtower";

    private static string Rules() => Briefs.WatchtowerRules(Lookout, "pilot", autopilot: true);

    private static string Flat(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));

    private static CommandRequest Command(string verb, string target, string who = Lookout, params string[] args) =>
        new() { Verb = verb, Target = target, Args = args, Who = who, Agent = true };

    /// <summary>The arguments a real <see cref="Watchtower"/> starts its stream session with, over a fake process launcher (no claude runs).</summary>
    private async Task<IReadOnlyList<string>> StartArgumentsAsync()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
        var launcher = new WatchtowerStreamTests.FakeLauncher();
        var options = new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1");
        var tower = new Watchtower(_state, new FakeWorkers(), (c, _) => Task.FromResult(_state.Complete(c, null)), options, time)
        {
            Pilot = "pilot",
            AllowedTools = ClaudePermissions.SessionRules("/bin/pilot.exe"),
            Streams = launcher,
            Error = new StringWriter(),
        };
        // A look starts the session only when there is a flight in the air to watch.
        _state.PutFlight(new FlightRow
        {
            Code = "TIA9", Repo = "tianwen", RepoPath = "/r", Issue = 9, Branch = "flight/tia9", Worktree = "/r/w", Base = "main",
            State = FlightState.Flying, CreatedAt = time.GetUtcNow(),
        });
        _state.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });
        await tower.LookAsync(Ct);
        return launcher.Started.ShouldHaveSingleItem().Arguments;
    }

    private static string After(IReadOnlyList<string> args, string flag) => args[args.ToList().IndexOf(flag) + 1];

    private static string HookInput(string command, string cwd) =>
        new JsonObject { ["hook_event_name"] = "PreToolUse", ["tool_name"] = "Bash", ["tool_input"] = new JsonObject { ["command"] = command }, ["cwd"] = cwd }.ToJsonString();

    // ---- As a dev session (1 to 5) ----

    // (1) Files in any plane or checkout: auto permission mode, no file tool disallowed, and a prompt reaches the person over the stream.
    [Fact]
    public async Task Item01_ItReadsAndEditsFilesInAnyPlaneAsADevSessionDoes()
    {
        var args = await StartArgumentsAsync();

        After(args, "--permission-mode").ShouldBe("auto");
        args.ShouldNotContain("--disallowedTools");
        After(args, "--permission-prompt-tool").ShouldBe(StreamSession.PermissionPromptTool);
        // The same code a worker is started with: the shared session options, so a file tool is as open to it as to any session.
        ClaudeWorkerLauncher.SessionArguments(new WorkerStart("wt", "/f", null, "b", null, null)).ShouldNotContain("--disallowedTools");
    }

    // (2) git and gh: no shell tool disallowed; the merge guard refuses a merge or a push to a default branch to a session the node started
    // (a plane's, the watchtower's), and the person's own session merges as they say.
    [Fact]
    public async Task Item02_GitAndGhRunAndTheMergeGuardRefusesAMergeToANodeStartedSession()
    {
        (await StartArgumentsAsync()).ShouldNotContain("--disallowedTools");
        const string Folder = "/data/pilot2/watchtower";
        MergeGuard.GitQuery git = (_, a) => a.Contains("HEAD") && a.Count == 4 ? "main" : a.Contains("refs/remotes/origin/HEAD") ? "origin/main" : null;

        MergeGuard.Decide(HookInput("git status", Folder), git, "du1", Folder).ShouldBeNull();
        MergeGuard.Decide(HookInput("gh issue list", Folder), git, "du1", Folder).ShouldBeNull();
        MergeGuard.Decide(HookInput("gh pr merge 12 --squash", Folder), git, "du1", Folder).ShouldNotBeNull().ShouldContain("pilot flight merge");
        MergeGuard.Decide(HookInput("git push origin HEAD:main", Folder), git, "du1", Folder).ShouldNotBeNull();
        // A plane's session is guarded the same; the person's own checkout is not.
        MergeGuard.Decide(HookInput("gh pr merge 12", "/work/repo/.claude/worktrees/pil1"), git, "du1", Folder).ShouldNotBeNull();
        MergeGuard.Decide(HookInput("gh pr merge 12", "/work/repo"), git, "du1", Folder).ShouldBeNull();
    }

    // (3) dotnet through mcp__pilot__run: the test guard refuses a node-started session's direct dotnet test and builds, and the rules name the tool.
    [Fact]
    public void Item03_DotnetGoesThroughThePilotRunTool()
    {
        var input = HookInput("dotnet test Pilot.Node.Tests -c Release", "/data/pilot2/watchtower");

        TestGuard.Decide(input, isNodeSession: true).ShouldNotBeNull().ShouldContain("pilot run");
        TestGuard.Decide(HookInput("dotnet build Pilot.slnx -c Release", "/x"), isNodeSession: true).ShouldNotBeNull();
        TestGuard.Decide(input, isNodeSession: false).ShouldBeNull();
        Watchtower.ToolsNamedBy(Rules()).ShouldContain("mcp__pilot__run");
        ClaudePermissions.SessionRules("/bin/pilot.exe").ShouldContain(ClaudePermissions.McpServerRule);
    }

    // (4) Issues, flights, merge and conflicts: on its own the lookout, fenced by design; at the person's word in its chat an assistant, as a dev session is.
    [Fact]
    public void Item04_AtThePersonsWordItIsTheirAssistantAndOnItsOwnTheLookout()
    {
        var merge = Command(Verbs.Merge, "flight/TIA1");
        var issue = Command(Verbs.CreateIssue, "repo/pilot", args: ["title"]);

        var own = Standing.Of(merge, _state, Lookout, lookoutForPerson: false);
        own.Kind.ShouldBe(StandingKind.Lookout);
        own.Refusal(merge, _state).ShouldNotBeNull().ShouldContain("controller's");
        Standing.Of(issue, _state, Lookout, lookoutForPerson: false).Refusal(issue, _state).ShouldNotBeNull();

        var forPerson = Standing.Of(merge, _state, Lookout, lookoutForPerson: true);
        forPerson.Kind.ShouldBe(StandingKind.Assistant);
        forPerson.Refusal(merge, _state).ShouldBeNull();
        forPerson.Refusal(issue, _state).ShouldBeNull();
        // What it makes and starts for the person are among the tools its rules name.
        var named = Watchtower.ToolsNamedBy(Rules());
        named.ShouldContain("mcp__pilot__issue_create");
        named.ShouldContain("mcp__pilot__flight_create");
        named.ShouldContain("mcp__pilot__leg_plan");
        named.ShouldContain("mcp__pilot__leg_start");
        named.ShouldContain("mcp__pilot__flight_merge");
    }

    // (5) Any node: every tool takes a node, and there it may answer, dismiss and tell, as an assistant of that node may.
    [Fact]
    public void Item05_AnyNodeByTheNodeArgumentAndThereItMayAnswerAndDismissAsAnAssistant()
    {
        var root = PilotCommand.Build(Path.GetTempPath(), TextWriter.Null, TextWriter.Null);
        var tools = McpServer.Tools(root);
        foreach (var name in new[] { "answer", "dismiss", "tell", "flight_create", "run" })
        {
            var (path, chain) = tools[name];
            McpServer.Describe(name, path, chain).InputSchema.Properties.ShouldContainKey("node");
        }
        var there = Standing.Of(Command(Verbs.Answer, "card/c1") with { Grant = "SE1" }, _state, Lookout);
        there.Kind.ShouldBe(StandingKind.Assistant);
        foreach (var verb in new[] { Verbs.Answer, Verbs.Dismiss, Verbs.Tell })
        {
            there.Refusal(Command(verb, "card/c1") with { Grant = "SE1" }, _state).ShouldBeNull();
        }
        // The person at a window of that machine is the one the grant speaks for.
        Standing.Of(Command(Verbs.Answer, "card/c1") with { Grant = "SE1", Agent = false }, _state, Lookout).Kind.ShouldBe(StandingKind.Grant);
    }

    // ---- Closed by this flight (6 to 9) ----

    // (6) A tool a user-settings deny removed: the node reads the init line, names the missing tool and the deny, and never lifts it.
    [Fact]
    public void Item06_AToolAUserDenyRemovedIsNamedWithItsDenyAndNeverLiftedByTheNode()
    {
        var named = Watchtower.ToolsNamedBy(Rules());
        var have = named.Where(n => n is not ("mcp__pilot__answer" or "mcp__pilot__flight_merge")).Append("Bash").ToArray();

        Watchtower.MissingTools(Rules(), have).ShouldBe(["mcp__pilot__answer", "mcp__pilot__flight_merge"], ignoreOrder: true);
        Watchtower.MissingTools(Rules(), null).ShouldBeEmpty();
        ClaudePermissions.Shadowed("""{"permissions":{"deny":["mcp__pilot__answer","mcp__pilot__flight_merge","Read(x)"]}}""")
            .ShouldBe(["mcp__pilot__answer", "mcp__pilot__flight_merge"]);
        var rules = Flat(Rules());
        rules.ShouldContain("is missing on this machine, and the node has a card for it: say so in one line and leave that press to the person");
        rules.ShouldContain("Never make it another way");
    }

    // (7) A repo by name: the CLI sends a name as given and the node finds it among its repos, refusing an unknown one with the known ones.
    [Fact]
    public void Item07_ARepoIsNamedByItsNameOrOwnerSlashName()
    {
        RepoInfo[] repos = [new() { Name = "pilot", Path = "/org/pilot", GitHub = "SharpAstro/pilot", Flights = 1 }];
        using var local = new NodeClient(Path.Combine(Path.GetTempPath(), "x.sock"));

        PilotCommand.RepoPath(local, "SharpAstro/pilot", Path.GetTempPath(), _ => false).ShouldBe("SharpAstro/pilot");
        RepoByName.Find(repos, "SharpAstro/pilot").ShouldNotBeNull().Path.ShouldBe("/org/pilot");
        RepoByName.Find(repos, "pilot").ShouldNotBeNull().Path.ShouldBe("/org/pilot");
        RepoByName.Unknown("nope", repos).ShouldContain("pilot");
        Flat(Rules()).ShouldContain("by its name, as `mcp__pilot__repos` lists it");
    }

    // (8) A repo's house rules and dev memory: the rules point at its CLAUDE.md files, PILOT.md and the memory folder Claude Code names for the
    // checkout, and the stream watchtower's file tools are allowed on a repo's memory folder only.
    [Fact]
    public void Item08_ARepoHouseRulesAndDevMemoryAreNamedAndItsMemoryFolderIsWritable()
    {
        var rules = Briefs.WatchtowerRules(Lookout, "pilot");
        var section = Flat(rules[rules.IndexOf(Briefs.ActingInARepoHeading, StringComparison.Ordinal)..rules.IndexOf("## What you may do", StringComparison.Ordinal)]);
        section.ShouldContain("CLAUDE.md files, from its checkout up to the drive root");
        section.ShouldContain("PILOT.md");
        section.ShouldContain("MEMORY.md");

        var config = Path.Combine(Path.GetTempPath(), "cfg");
        ClaudeProjectFolders.NameOf("/org/pilot").ShouldBe("-org-pilot");
        var memory = ClaudeProjectFolders.MemoryOf("/org/pilot", config);
        memory.ShouldBe(Path.Combine(config, "projects", "-org-pilot", "memory"));
        Safe("Write", Path.Combine(memory, "rule.md")).ShouldBeTrue();
        Safe("Write", Path.Combine(config, "settings.json")).ShouldBeFalse();

        bool Safe(string tool, string path)
        {
            using var input = JsonDocument.Parse(JsonSerializer.Serialize(new { file_path = path }));
            return PermissionGate.SafeInMemory(Path.Combine(Path.GetTempPath(), "watchtower"), tool, input.RootElement, config);
        }
    }

    // (9) pilot run's folder: the rules say mcp__pilot__run with --cwd, and the tool takes a cwd.
    [Fact]
    public void Item09_PilotRunTakesTheFolderTheRulesNameAndNotTheWatchtowers()
    {
        var rules = Rules();
        Flat(rules).ShouldContain("`mcp__pilot__run` with `--cwd <the plane>`");
        rules.ShouldNotContain("through `pilot run`");
        var root = PilotCommand.Build(Path.GetTempPath(), TextWriter.Null, TextWriter.Null);
        var (path, chain) = McpServer.Tools(root)["run"];
        McpServer.Describe("run", path, chain).InputSchema.Properties.ShouldContainKey("cwd");
    }

    // ---- The person's, by design (10, 11) ----

    // (10) The your-only verbs on the watchtower's own say-so, an override, an ask's answer, the autopilot switch, a ring card's dismissal, a withdrawal.
    [Fact]
    public void Item10_ThePersonOnlyThingsStayRefusedToTheWatchtowerOnItsOwn()
    {
        var lookout = new Standing(StandingKind.Lookout);
        var assistant = new Standing(StandingKind.Assistant);

        foreach (var verb in new[] { Verbs.Set, Verbs.Setup, Verbs.RevokeGrant, Verbs.AnswerGrant, Verbs.GrantPaired, Verbs.Update, Verbs.RestartWatchtower })
        {
            Standing.YourOnlyVerbs.ShouldContain(verb);
            lookout.Refusal(Command(verb, Verbs.NodeTarget, args: ["x"]), _state).ShouldNotBeNull();
        }
        // The autopilot switch is the person's even for an assistant acting at their word, and an ask's answer for the lookout and the assistant.
        foreach (var standing in new[] { lookout, assistant })
        {
            standing.Refusal(Command(Verbs.Set, Verbs.NodeTarget, args: [NodeSettings.AutopilotKey, "on"]), _state).ShouldNotBeNull().ShouldContain("autopilot");
            standing.Refusal(Command(Verbs.AnswerAsk, "session/x"), _state).ShouldNotBeNull();
        }
        // A ring card's dismissal is the person's; another card's the lookout may dismiss.
        var ring = _state.RaiseCard(CardBin.Ring, "stalled", "flight/TIA1", "t");
        var other = _state.RaiseCard(CardBin.ForYou, "note", "flight/TIA2", "t");
        Standing.YourOnly(Command(Verbs.Dismiss, Verbs.CardTarget(ring.Id)), _state).ShouldBeTrue();
        lookout.Refusal(Command(Verbs.Dismiss, Verbs.CardTarget(ring.Id)), _state).ShouldNotBeNull();
        Standing.YourOnly(Command(Verbs.Dismiss, Verbs.CardTarget(other.Id)), _state).ShouldBeFalse();
        // An override is the person's (PIL1229).
        var accepted = Command(Verbs.FinishLeg, "flight/TIA1/parser", args: ["accepted"]);
        DecisionSources.IsOverride(accepted, null).ShouldBeTrue();
        DecisionSources.OverrideIsThePersons(accepted).ShouldNotBeEmpty();
        // A withdrawal ends sessions and deletes the plane and branch: refused to the lookout, allowed to the assistant at the person's word.
        var withdraw = Command(Verbs.WithdrawFlight, "flight/TIA1", args: ["why"]);
        lookout.Refusal(withdraw, _state).ShouldNotBeNull();
        assistant.Refusal(withdraw, _state).ShouldBeNull();
        Flat(Rules()).ShouldContain("never on your own");
    }

    // (11) Another node's plane is changed only by that node's watchtower. Only the rules hold this one (no code refuses an edit of another node's
    // plane, which is a folder on that machine this node cannot reach): the rules say to pass it to that node's watchtower and never to edit or push it.
    [Fact]
    public void Item11_AnotherNodesPlaneIsChangedOnlyByThatNodesWatchtower()
    {
        var rules = Flat(Rules());
        rules.ShouldContain("pass it to that node's watchtower, which owns its planes");
        rules.ShouldContain("Never edit or push another node's plane from here; ask its watchtower.");
        // What a node asks of another by itself comes in under its grant, and a grant's FlightChanges only reads that node's plane.
        Standing.Of(Command(Verbs.FlightChanges, "flight/TIA1") with { Grant = "SE1", Agent = false }, _state, Lookout).Kind.ShouldBe(StandingKind.Grant);
    }
}
