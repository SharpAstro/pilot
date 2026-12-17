using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The data every page is drawn from in <see cref="PageTextOverlapTests"/>, one set per state: <b>sample</b> is what the GUI shows
/// from the contract's fixtures (<see cref="SessionsCapture"/>), <b>long</b> has titles, paths and reports far past a column,
/// <b>many</b> has rows enough to scroll, and <b>empty</b> has nothing.
/// </summary>
internal sealed partial class PageData
{
    /// <summary>
    /// How many entries the chat holds in the "long" and "many" states (PIL907): a watchtower's transcript of a few days. The page lays out only
    /// the rows in view, so the sweep and the frame-time test cover a long transcript, not the sixty entries that used to stand for one.
    /// </summary>
    internal const int WatchtowerTranscript = 2000;

    public static readonly DateTimeOffset Now = new(2026, 10, 28, 3, 0, 0, TimeSpan.Zero);

    /// <summary>A design title of the longest length a design can have (#1183), made of wide letters so a narrow column cuts it.</summary>
    internal static readonly string MaxTitle = string.Concat(Enumerable.Repeat("Mw Wm ", 7))[..Pilot.Contracts.DesignTitle.MaxLength].TrimEnd();

    internal const string LongTitle = "Every page is checked for text drawn over text, in tests and live, at every width and DPI, with a title that runs on and on past any column it is given";
    internal const string LongPath = @"C:\Users\ada\src\example-org\orbit\.claude\worktrees\ORB204\src\Orbit.Lib.Tests\Fixtures\a-very-long-folder-name-that-has-no-break";
    internal const string LongWord = "Pilot.Ui.PageTextOverlapTests.EveryPageIsHeldApartAtEveryWidthAndDpiWithSampleDataThatIsVeryLong";
    /// <summary>The rest of a long leg's name: as long as <see cref="LongWord"/>, of the characters a leg's name may have.</summary>
    internal const string LongLegWords = "page-text-overlap-tests-every-page-is-held-apart-at-every-width-and-dpi-with-very-long-data";
    internal const string LongReport = "The leg is done and every step ticked. I brought the two commits of fix/chat-rows-wrap onto the branch, added the shared check in Pilot.Ui, and ran the whole Pilot.Gui.Tests suite in Release: 2891 passed, 14 skipped. Two cases fail for DIR.Lib's stack measure (SharpAstro/DIR.Lib#169) and are skipped with their fault line. Nothing was pushed; the controller lands the flight.";

    public required string State { get; init; }
    public required NodeMark[] Nodes { get; init; }
    public required SessionsScreen Sessions { get; init; }
    public required FlightsScreen Flights { get; init; }
    public required JobsScreen Jobs { get; init; }
    public required FleetScreen Fleet { get; init; }
    public required ReposScreen Repos { get; init; }
    public required PullRequestsScreen PullRequests { get; init; }
    public required CardsScreen Cards { get; init; }

    /// <summary>The same cards as <see cref="Cards"/>, each with a summary and a long detail folded under it: what the "card detail" page opens.</summary>
    public required CardsScreen CardsWithDetail { get; init; }
    public required IReadOnlyList<MachineLine>? Machines { get; init; }
    public required TranscriptEntry[] Chat { get; init; }
    public required TranscriptEntry[] Transcript { get; init; }
    public required RepoInfo[] WizardRepos { get; init; }
    public required IssueInfo[] WizardIssues { get; init; }
    public required SpendScreen Spend { get; init; }
    public required SpendFlightReport[] FlightSpend { get; init; }

    /// <summary>The Designs page's list and, with it, the page of the first design (the sample prototype, played): "designs" shows the list, "design page" opens it.</summary>
    public required DesignsScreen Designs { get; init; }

    /// <summary>The sample prototype the node's design tests use, linked into this project's output.</summary>
    internal static string SamplePrototypePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Designs", "sample.prototype.json");

    /// <summary>
    /// A design's chat as the node's design-chat feed gives it (PIL1151): three turns (the owner, the designer, the owner) and a line for each of
    /// <paramref name="versions"/> published versions, with the designer's state in words. <paramref name="lengthen"/> stretches the words.
    /// </summary>
    internal static ChatPage DesignChatPage(string status = "checking: 2 findings", int versions = 2, bool lengthen = false, bool working = true)
    {
        var at = Now.AddMinutes(-30);
        var entries = new List<TranscriptEntry>
        {
            new() { Index = 0, Id = "say:1", At = at, Kind = TranscriptKind.User, Text = lengthen ? "A home screen with two tabs. " + LongReport : "A home screen with two tabs and a settings screen." },
            new() { Index = 1, Id = "s1:a1", At = at.AddMinutes(2), Kind = TranscriptKind.Assistant, Text = lengthen ? "Drafted both screens. " + LongReport : "Drafted both screens; checking them now." },
            new() { Index = 2, Id = "version:1", At = at.AddMinutes(5), Kind = TranscriptKind.Divider, Text = "published v1: brief" },
            new() { Index = 3, Id = "say:2", At = at.AddMinutes(10), Kind = TranscriptKind.User, Text = lengthen ? "Make `$.screens[0].root.children[1]` bigger. " + LongTitle : "Make the tabs bigger." },
            new() { Index = 4, Id = "version:2", At = at.AddMinutes(15), Kind = TranscriptKind.Divider, Text = "published v2: message" },
        };
        entries.RemoveAll(e => e.Id is "version:2" && versions < 2);
        return new ChatPage { Entries = [.. entries], Total = entries.Count, Working = working, Status = status };
    }

    /// <summary>Opens the design page's chat on <paramref name="page"/> and waits until it holds it, then stops following: the sweeps draw the page with a chat that has something said.</summary>
    internal static async Task OpenDesignChat(Pilot.Ui.DesignsView<DIR.Lib.RgbaImage> designs, string id, ChatPage page)
    {
        designs.Chat.Load = (after, _) => Task.FromResult(after < 0 ? page : new ChatPage { Entries = [], Total = page.Total, Status = page.Status });
        designs.Chat.OnSend = _ => Task.FromResult<string?>(null);
        designs.Open(id);
        for (var i = 0; i < 500 && designs.Chat.Entries.Count < page.Entries.Length; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        designs.Chat.Close();
        designs.Chat.Entries.Count.ShouldBe(page.Entries.Length);
    }

    /// <summary>The designs a state lists: none when empty, forty when many, three otherwise, the long state with long titles, repos and notes; the first has two versions and plays the sample prototype.</summary>
    internal static DesignsScreen DesignsFor(string state, DateTimeOffset now)
    {
        var count = state == "empty" ? 0 : state == "many" ? 40 : 3;
        var lengthen = state == "long";
        DesignRow Row(int i) => new()
        {
            Id = $"DSN-{i + 1}",
            Title = lengthen ? MaxTitle : $"Design {i}",
            Repo = lengthen ? $"SharpAstro/{LongWord}" : "SharpAstro/pilot",
            Current = 2,
            Versions = 2,
            At = now.AddHours(-i),
            Why = "brief",
            PrototypeSha256 = "ab",
            // The first design was started from the idea I381, which the sample's ideas hold marked (PIL1152).
            FromIdea = i == 0 ? "pilot I381" : null,
            // #1185: the first design is for two ideas (I381 and I383) and the third for I381, so I381 has two designs.
            ForIdeas = i == 0 ? ["pilot I381", "pilot I383"] : i == 2 ? ["pilot I381"] : [],
        };
        var first = Row(0);
        var rows = Enumerable.Range(0, count).Select(Row).ToArray();
        var document = DIR.Lib.Prototyping.Prototype.Load(File.ReadAllText(SamplePrototypePath)).Document ?? throw new InvalidDataException("the sample prototype does not load");
        var detail = new DesignDetail
        {
            Row = first,
            Folder = "designs/DSN-1",
            Brief = lengthen ? "## 2026-11-16T09:00:00Z\n\n" + LongReport + "\n\n" + LongPath : "## 2026-11-16T09:00:00Z\n\nA home screen with two tabs and a settings screen.",
            Versions = [new DesignVersionRow { Number = 1, At = now.AddDays(-1), Why = "brief" }, new DesignVersionRow { Number = 2, At = now, Why = lengthen ? LongTitle : "fix" }],
        };
        var notes = lengthen ? "# Notes\n\n" + LongReport + "\n\n" + LongPath : "# Notes\n\n- the home screen has two tabs\n- Settings is one goto away";
        // The version's DESIGN.md (PIL1171): the design's objective and two cells, each playing one screen of the prototype, the first at Phone and the second with no size.
        var doc = new DesignDocument("Design 0", lengthen ? LongReport : "Let the owner see the home screen and change a setting.",
        [
            new DesignCell("Home", lengthen ? LongReport : "Shows the home screen with its two tabs.", [new DesignFrame("home", "Phone")], lengthen ? LongPath : "The tabs sit at the top."),
            new DesignCell("Settings", "Shows the settings, one goto away.", [new DesignFrame("settings")], ""),
        ]);
        var page = new DesignPage(detail, 2, document, notes, [.. document.Screens.Select(s => new DesignRender(s.Id, s.Title ?? s.Id, null))]) { Doc = doc };
        // The sample's ideas (PIL1152): I381 and I384 are marked and have a design, I382 is marked and waits for one, I383 is not marked. The long state adds a waiting idea with a long title.
        IdeaRow[] ideas = [.. DesignIdeas().Ideas, .. lengthen ? [new IdeaRow { Id = "I390", Repo = "pilot", Title = LongTitle, State = IdeaState.Noted, NeedsDesign = true, UpdatedAt = now }] : Array.Empty<IdeaRow>()];
        return new DesignsScreen(rows, "test", now, page) { Ideas = ideas };
    }

    /// <summary>The issue's design (#1160): a title that runs on past the column, a long brief and no version, so its page shows the no-version text.</summary>
    internal static DesignsScreen NoVersionDesigns(DateTimeOffset now)
    {
        var full = DesignsFor("sample", now);
        // The title is the longest a design can have (#1183), so the page's one line still has to be whole or end in an ellipsis; the brief stays long.
        var brief = "A card for one job: its id j6917 and the command on the first line, a line saying what it is doing and the whole of its output\n\n"
            + "## 2026-11-16T09:00:00Z\n\n" + string.Join(' ', Enumerable.Repeat("A long brief sentence about one job's card.", 30));
        var title = MaxTitle;
        var detail = full.Open.ShouldNotBeNull().Detail with
        {
            Row = full.Open.Detail.Row with { Title = title, Current = null, Versions = 0 },
            Versions = [],
            Brief = brief,
        };
        return full with { Rows = [full.Rows[0] with { Title = title, Current = null, Versions = 0 }, .. full.Rows.Skip(1)], Open = DesignPages.Load(detail) };
    }

    /// <summary>
    /// The first design with its page on v2 as PIL1153's Build this version sees it: <paramref name="repo"/> says whether the design names a repo, <paramref name="idea"/> whether it came from the
    /// idea I381, and <paramref name="flight"/> the state of a flight built from v2 (null: none). The node's repos and open milestones are listed, and the flight (when there is one) has a PR.
    /// </summary>
    internal static DesignsScreen BuildableDesigns(DateTimeOffset now, bool repo, bool idea, FlightState? flight, bool longNames = false)
    {
        var full = DesignsFor("sample", now);
        DesignRow Edit(DesignRow r) => r with { Repo = repo ? r.Repo : null, FromIdea = idea ? "pilot I381" : null, ForIdeas = idea ? ["pilot I381"] : [] };
        var row = Edit(full.Rows[0]);
        var detail = full.Open.ShouldNotBeNull().Detail with { Row = row };
        var open = full.Open with { Detail = detail };
        FlightRow[] flights = flight is { } state
            ? [new FlightRow
            {
                Code = "PIL1153", Repo = "pilot", RepoPath = "C:/repos/pilot", Issue = 1153, Branch = "flight/pil1153", Worktree = "C:/repos/pilot/.claude/worktrees/pil1153", Base = "origin/main",
                State = state, CreatedAt = now.AddHours(-2), Designs = [new FlightDesignRow { Id = row.Id, Version = 2, Sha256 = "ab" }],
                PullRequest = state == FlightState.Landed ? 1160 : 1170, PullRequestUrl = "https://github.com/SharpAstro/pilot/pull/1170",
            },
            new FlightRow
            {
                Code = "PIL9", Repo = "pilot", RepoPath = "C:/repos/pilot", Issue = 9, Branch = "flight/pil9", Worktree = "C:/repos/pilot/.claude/worktrees/pil9", Base = "origin/main",
                State = FlightState.Flying, CreatedAt = now.AddHours(-1), Designs = [new FlightDesignRow { Id = row.Id, Version = 1 }],
            }]
            : [];
        string[] repos = longNames ? ["pilot", "tianwen", LongWord] : ["pilot", "tianwen"];
        MilestoneRow[] milestones = [new MilestoneRow { Repo = "pilot", Number = 12, Title = longNames ? LongTitle : "Designs: build a version" }, new MilestoneRow { Repo = "pilot", Number = 11, Title = "Ideas" }, new MilestoneRow { Repo = "tianwen", Number = 3, Title = "Other repo" }];
        return full with { Rows = [row, .. full.Rows.Skip(1)], Open = open, Flights = flights, Repos = repos, Milestones = milestones };
    }

    internal static string TargetsPrototypePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Designs", "targets.prototype.json");

    /// <summary>One design whose prototype names Desktop and Phone and has a rail for a regular target and a bottom bar for a compact one.</summary>
    internal static DesignsScreen TargetsDesigns(DateTimeOffset now) => TargetsDesigns(now, null);

    /// <summary>As <see cref="TargetsDesigns(DateTimeOffset)"/>, with <paramref name="edit"/> applied to the prototype's JSON first (its own size, its targets).</summary>
    internal static DesignsScreen TargetsDesigns(DateTimeOffset now, Action<System.Text.Json.Nodes.JsonObject>? edit)
    {
        var row = new DesignRow { Id = "DSN-7", Title = "Targets", Repo = "SharpAstro/pilot", Current = 1, Versions = 1, At = now, Why = "brief", PrototypeSha256 = "cd" };
        var json = File.ReadAllText(TargetsPrototypePath);
        if (edit is not null)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json).ShouldNotBeNull().AsObject();
            edit(node);
            json = node.ToJsonString();
        }
        var loaded = DIR.Lib.Prototyping.Prototype.Load(json);
        var document = loaded.Document ?? throw new InvalidDataException("the targets prototype does not load: " + string.Join("; ", loaded.Problems));
        var detail = new DesignDetail
        {
            Row = row,
            Folder = "designs/DSN-7",
            Brief = "A home screen with a rail on a regular target and a bottom bar on a compact one.",
            Versions = [new DesignVersionRow { Number = 1, At = now, Why = "brief" }],
        };
        var page = new DesignPage(detail, 1, document, "# Notes", [.. document.Screens.Select(s => new DesignRender(s.Id, s.Title ?? s.Id, null))]);
        return new DesignsScreen([row], "test", now, page);
    }

    /// <summary>
    /// A design made at 1920 x 1080 in the shape of DSN-3's first screen (PIL1166): a dock whose top is a 52 high header hstack of texts and star spacers, and under it an
    /// hstack holding a padded vstack with a 48 high toolbar hstack of fixed-width size buttons, then a row ending in a label of the design's own ('640 x 240 at 2x').
    /// At a smaller target the player lays it out wider than the frame. <paramref name="blank"/> keeps the same design size and an empty screen, to tell what the player painted.
    /// </summary>
    internal static DesignsScreen WideDesigns(DateTimeOffset now, bool blank = false) => TargetsDesigns(now, doc =>
    {
        static System.Text.Json.Nodes.JsonObject Text(string text, string color = "BodyText") => new() { ["kind"] = "text", ["text"] = text, ["fontSize"] = 16, ["color"] = color, ["padding"] = 6 };
        static System.Text.Json.Nodes.JsonObject Spacer() => new() { ["kind"] = "spacer", ["width"] = "star" };
        static System.Text.Json.Nodes.JsonObject Button(string key, string label) => new()
        {
            ["kind"] = "hstack", ["key"] = key, ["width"] = 150, ["height"] = 32, ["padding"] = 6, ["gap"] = 6, ["borderRadius"] = 4, ["border"] = "SeparatorStrong",
            ["children"] = new System.Text.Json.Nodes.JsonArray(Text(label)),
        };
        doc["width"] = 1920;
        doc["height"] = 1080;
        var header = new System.Text.Json.Nodes.JsonObject
        {
            ["kind"] = "hstack", ["side"] = "top", ["size"] = 52, ["padding"] = 10, ["gap"] = 12, ["background"] = "HeaderBg", ["border"] = "Separator",
            ["children"] = new System.Text.Json.Nodes.JsonArray(Text("← Designs"), Text("DSN-1 · Disk alert", "HeaderText"), Text("published 09:36, check clean", "DimText"), Spacer(), Text("DE1"), Text("LP1", "DimText")),
        };
        var toolbar = new System.Text.Json.Nodes.JsonObject
        {
            ["kind"] = "hstack", ["key"] = "toolbar", ["width"] = "star", ["height"] = 48, ["padding"] = 8, ["gap"] = 8, ["background"] = "PanelBg", ["border"] = "Separator", ["borderRadius"] = 6,
            ["children"] = new System.Text.Json.Nodes.JsonArray(Button("size-desktop", "Desktop"), Button("size-laptop", "Laptop"), Button("size-tablet", "Tablet"), Button("size-phone", "Phone"), Button("rotate", "Rotate"), Button("pixels", "Pixels"), Button("cells", "Cells"), Spacer(), Text("640 x 240 at 2x", "HeaderText")),
        };
        var body = new System.Text.Json.Nodes.JsonObject
        {
            ["kind"] = "hstack",
            ["children"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
            {
                ["kind"] = "vstack", ["width"] = "star", ["height"] = "star", ["padding"] = 16, ["gap"] = 12,
                ["children"] = new System.Text.Json.Nodes.JsonArray(toolbar),
            }),
        };
        var root = blank
            ? new System.Text.Json.Nodes.JsonObject { ["kind"] = "dock", ["background"] = "ContentBg", ["children"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["kind"] = "hstack" }) }
            : new System.Text.Json.Nodes.JsonObject { ["kind"] = "dock", ["background"] = "ContentBg", ["children"] = new System.Text.Json.Nodes.JsonArray(header, body) };
        doc["screens"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["id"] = "home", ["title"] = "Home", ["root"] = root });
    });

    private static readonly NodeMark Here = new("node.sock", "node.sock", "SE1", true);
    private static readonly NodeMark Other = new("10.0.0.9:47731", "10.0.0.9:47731", "LE1", false);

    public static SessionRow Row(string id, string name, SessionState state) => new()
    {
        Id = id,
        SessionId = id + "-0000-4000-8000-000000000000",
        Name = name,
        Kind = SessionKind.Background,
        Cwd = @"C:\work\pilot",
        Role = SessionRole.AdHoc,
        ContextTokens = 1000,
        ContextWindow = 200_000,
        State = state,
        SpendWeighted = 2000,
        StartedAt = Now.AddHours(-2),
        LastResponseAt = Now.AddMinutes(-3),
    };

    public static PageData For(string state) => state switch
    {
        "sample" => Sample(),
        "long" => Build(state, sessions: 8, flights: 3, legs: 4, jobs: 6, cards: 5, repos: 4, chat: WatchtowerTranscript, transcript: 12, wizard: 6, nodes: 3, lengthen: true),
        "many" => Build(state, sessions: 60, flights: 40, legs: 3, jobs: 50, cards: 14, repos: 40, chat: WatchtowerTranscript, transcript: 80, wizard: 60, nodes: 12, lengthen: false),
        "empty" => Empty(),
        _ => throw new ArgumentException($"no state '{state}'", nameof(state)),
    };

    /// <summary>The line of pairs a role range row draws, as a node sends it (<c>RoleRange.Line</c>).</summary>
    internal static readonly string[] RangeLine = ["sonnet-low", "sonnet-medium", "sonnet-high", "sonnet-xhigh", "opus-low", "opus-medium", "opus-high", "opus-xhigh"];

    /// <summary>
    /// The Settings page <paramref name="state"/> is drawn from (#770), as the node builds it: a few ordinary settings and the four role ranges (the
    /// watchtower's one built in, the worker's set on this node, the planner's with a fleet value and a node that differs, the reviewer's set by
    /// the fleet). <b>long</b> lengthens the details and the folders, <b>many</b> adds ordinary rows enough to scroll, and <b>empty</b> sends no page
    /// (null): the page as it is before the node answers.
    /// </summary>
    public static SettingsPage? SettingsFor(string state)
    {
        if (state == "empty")
        {
            return null;
        }
        var lengthen = state == "long";
        var path = lengthen ? LongPath : @"C:\work\pilot";
        string Detail(string what) => lengthen ? $"{what}. {LongReport}" : what;
        SettingRow Range(string role, string value, string source, string? saved = null, string? fleet = null, params SettingDeviation[] deviations) => new()
        {
            Key = $"{role}-range", Label = $"{char.ToUpperInvariant(role[0])}{role[1..]} range", Detail = Detail($"The {role}'s range: the pair it starts on and its max, as sonnet-high..opus-medium over the line sonnet-low to opus-xhigh"),
            Value = value, Saved = saved, Source = source, Choices = RangeLine, FleetValue = fleet, Deviations = deviations,
        };
        var settings = new List<SettingRow>
        {
            new() { Key = "lan", Label = "LAN", Detail = Detail("Whether other machines may reach this node"), Value = "off", Source = SettingSources.Default, Choices = ["on", "off"] },
            new() { Key = "update-channel", Label = "Update channel", Detail = Detail("Which releases the node updates to"), Value = "stable", Saved = "stable", Source = SettingSources.File, Choices = ["stable", "beta"] },
            new() { Key = "repo-roots", Label = "Repo roots", Detail = Detail("The folders the node looks for repos in, one a line"), Value = path, Saved = path, Source = SettingSources.File, Many = true },
            // A list of repos, offered the node's repos once LoadRepos is set: its controls row (choose, trackers, Add) is in the sweep (#770).
            new() { Key = "repo-trackers", Label = "Repo trackers", Detail = Detail("Which tracker each repo's issues are on"), Value = "pilot=github", Saved = "pilot=github", Source = SettingSources.File, Many = true },
            Range("watchtower", "sonnet-medium..sonnet-high", SettingSources.BuiltIn),
            Range("worker", "sonnet..opus-xhigh", SettingSources.ThisNode, saved: "sonnet..opus-xhigh"),
            Range("planner", "sonnet-high..opus-medium", SettingSources.ThisNode, "sonnet-high..opus-medium", "sonnet-medium..opus-xhigh", new SettingDeviation("LE1 · LAPTOP-2", "sonnet-low..opus-low")),
            Range("reviewer", "opus-medium..opus-xhigh", SettingSources.Fleet, fleet: "opus-medium..opus-xhigh"),
        };
        if (state == "many")
        {
            settings.AddRange(Enumerable.Range(0, 24).Select(i => new SettingRow
            {
                Key = $"option-{i}", Label = $"Option {i}", Detail = $"A setting with a detail of some length, number {i}", Value = i % 2 == 0 ? "on" : "off", Source = SettingSources.Default, Choices = ["on", "off"],
            }));
        }
        // The Cloud benches group (#1896): the switch, a needed setting with no value, one with a value, and a saved one that is hidden while the switch is off.
        settings.Add(new() { Key = "bench-cloud", Label = "Cloud benches", Detail = Detail("Run benches in Azure"), Value = "on", Saved = "on", Source = SettingSources.File, Choices = ["on", "off"] });
        settings.Add(new() { Key = "bench-subscription", Label = "Bench subscription", Detail = Detail("The Azure subscription the benches run in"), Value = "", Source = SettingSources.Default, Needed = true, Condition = SettingCondition.On("bench-cloud", "on") });
        settings.Add(new() { Key = "bench-resource-group", Label = "Bench resource group", Detail = Detail("The resource group the benches are made in"), Value = "pilot-benches", Saved = "pilot-benches", Source = SettingSources.File, Needed = true, Condition = SettingCondition.On("bench-cloud", "on") });
        settings.Add(new() { Key = "bench-region", Label = "Bench region", Detail = Detail("Where the benches run"), Value = "westeurope", Source = SettingSources.Default, Condition = SettingCondition.On("bench-cloud", "on") });
        // Groups: machine and models are the first rows, the ordinary options spread over jobs and flights, the Azure rows are the cloud group's.
        var group = new Dictionary<string, string>();
        foreach (var s in settings)
        {
            group[s.Key] = s.Key switch
            {
                "lan" or "update-channel" or "repo-roots" or "repo-trackers" => "machine",
                _ when s.Key.EndsWith("-range", StringComparison.Ordinal) => "models",
                _ when s.Key.StartsWith("bench-", StringComparison.Ordinal) => "cloud",
                _ when s.Key.StartsWith("option-", StringComparison.Ordinal) && int.Parse(s.Key["option-".Length..]) % 2 == 0 => "jobs",
                _ => "flights",
            };
        }
        SettingRow[] grouped = [.. settings.Select(s => s with { Group = group[s.Key], Differs = s.Source is SettingSources.File or SettingSources.ThisNode ? true : null })];
        return new SettingsPage
        {
            File = lengthen ? LongPath + @"\settings.json" : @"C:\Users\ada\AppData\Local\pilot2\settings.json",
            Groups =
            [
                new SettingGroup("machine", "This machine", Detail("how this node listens, updates and finds repos")),
                new SettingGroup("models", "Models", Detail("the range each role may use")),
                new SettingGroup("flights", "Flights", Detail("how flights are started and watched")),
                new SettingGroup("jobs", "Jobs", Detail("how builds and tests run")),
                new SettingGroup("cloud", "Cloud benches", Detail("benches that run in Azure")),
            ],
            Settings = grouped,
        };
    }

    /// <summary>
    /// A handful of every row, fixed at <see cref="Now"/>, as the pages show them at <paramref name="at"/>: the same rows a second
    /// or a minute on, for a test of what turns over with the clock alone.
    /// </summary>
    public static PageData At(DateTimeOffset at) =>
        Build("moment", sessions: 6, flights: 3, legs: 3, jobs: 6, cards: 3, repos: 3, chat: 4, transcript: 4, wizard: 0, nodes: 2, lengthen: false, at);

    private static PageData Empty() => EmptyOf(SpendFor("empty", [], _ => [], Now));

    private static PageData EmptyOf(SpendSnapshot empty) => new()
    {
        State = "empty",
        Nodes = [Here],
        Sessions = new SessionsScreen([], "test", Now),
        Flights = new FlightsScreen([], "test", Now),
        Jobs = new JobsScreen([], "test", Now),
        Fleet = new FleetScreen([], Now),
        Repos = new ReposScreen([], "test", Now),
        PullRequests = PullRequestsFor("empty"),
        Cards = CardsScreen.Empty,
        CardsWithDetail = CardsScreen.Empty,
        Machines = null,
        Chat = [],
        Transcript = [],
        WizardRepos = [],
        WizardIssues = [],
        Spend = new SpendScreen("today", empty.Reports[0] with { Flights = [], Roles = [], Messages = 0, Tokens = 0, Weighted = 0 }, empty.Waste[0] with { Rows = [], WasteTokens = 0, WasteWeighted = 0, WasteShare = 0 }, "test", Now),
        FlightSpend = [],
        Designs = DesignsFor("empty", Now),
    };

    private static PageData Sample()
    {
        var snapshot = SessionsCapture.LoadSnapshot(SessionsCapture.SamplePath);
        var repos = SessionsCapture.LoadRepos(SessionsCapture.ReposSamplePath);
        var sessions = SessionsCapture.ScreenFor(snapshot, "sample");
        var built = Build("sample", sessions: 0, flights: 4, legs: 3, jobs: 0, cards: 3, repos: 0, chat: 8, transcript: 10, wizard: 5, nodes: 2, lengthen: false);
        return new PageData
        {
            State = "sample",
            Nodes = [Here, Other],
            Sessions = sessions,
            // The sample snapshot has no flights or cards: the generated ones stand in, beside its sessions and jobs.
            Flights = built.Flights,
            Jobs = new JobsScreen(JobLine.Build(snapshot.Jobs, snapshot.At), "sample", snapshot.At),
            Fleet = built.Fleet,
            Repos = SessionsCapture.ReposScreenFor(snapshot, repos, "sample"),
            PullRequests = PullRequestsFor("sample"),
            Cards = built.Cards,
            CardsWithDetail = built.CardsWithDetail,
            Machines = null,
            Chat = built.Chat,
            Transcript = built.Transcript,
            WizardRepos = built.WizardRepos,
            WizardIssues = built.WizardIssues,
            Spend = SpendScreen.From(snapshot.Spend.ShouldNotBeNull(), "today", "sample", snapshot.At),
            FlightSpend = built.FlightSpend,
            Designs = DesignsFor("sample", snapshot.At),
        };
    }

    // Row i of a list, its words stretched when `lengthen` is on: a title past a column, a path with no break to wrap at, a report of a paragraph.
    private static PageData Build(string state, int sessions, int flights, int legs, int jobs, int cards, int repos, int chat, int transcript, int wizard, int nodes, bool lengthen, DateTimeOffset? at = null)
    {
        string Title(string what, int i) => lengthen ? $"{what} {i}: {LongTitle}" : $"{what} {i}";
        var path = lengthen ? LongPath : @"C:\work\pilot";

        var sessionRows = Enumerable.Range(0, sessions).Select(i => Row($"s{i:0000}0000", lengthen ? $"se1-pil380-{LongWord}-{i}" : $"se1-pil380-worker-{i}", (SessionState)(i % 3)) with
        {
            Cwd = path,
            Repo = lengthen ? LongWord : "pilot",
            Role = (SessionRole)(i % 6),
            Flight = $"PIL{380 + i % 5}",
            Leg = lengthen ? "overlap-check-with-a-leg-name-that-is-long" : "overlap-check",
            Model = "claude-opus-5-5",
            Effort = "xhigh",
            WaitingFor = i % 3 == 1 ? (lengthen ? LongTitle : "the controller") : null,
            Asking = i % 3 == 1 ? (lengthen ? LongReport : "Merge PR #390?") : null,
            ApiError = lengthen && i % 4 == 3 ? "API Error: 529 overloaded_error: " + LongTitle : null,
        }).ToList();
        var now = Now;
        // The rows are fixed at Now; the screens are as of `at`, a later moment at which the same rows are shown.
        var asOf = at ?? Now;
        var sessionsScreen = new SessionsScreen(SessionLine.Build(sessionRows, asOf), "test", asOf);

        var flightRows = Enumerable.Range(0, flights).Select(i => new FlightRow
        {
            Code = $"PIL{380 + i}",
            Repo = lengthen ? LongWord : "pilot",
            RepoPath = path,
            Issue = 380 + i,
            Title = Title("Flight", i),
            Branch = lengthen ? $"flight/pil{380 + i}/{LongWord}" : $"flight/pil{380 + i}",
            Worktree = lengthen ? LongPath : $@"C:\work\pilot\.claude\worktrees\pil{380 + i}",
            Base = "origin/main",
            State = (FlightState)(i % 3),
            Connections = i > 0 && i % 4 == 0 ? [$"PIL{380 + i - 1}"] : [],
            CreatedAt = now.AddHours(-i - 1),
            PullRequest = i % 2 == 0 ? 390 + i : null,
            PullRequestUrl = i % 2 == 0 ? $"https://github.com/SharpAstro/pilot/pull/{390 + i}" : null,
            LandedAt = i % 3 == 2 ? now.AddMinutes(-30) : null,
            Queued = i % 3 == 0 ? (lengthen ? "waiting for an Opus slot: 3 of 3 flying: " + LongWord + ", " + LongPath : "waiting for an Opus slot: 3 of 3 flying") : null,
            GitHubLabel = i % 9 == 0 ? "pilot: priority" : null,
            // Flights of a repo with the Priority field: Urgent (a priority flight, queued), Medium and Low (quieter levels).
            HasPriorityField = true,
            IssuePriority = (i % 3) switch { 0 => IssuePriority.Urgent, 1 => IssuePriority.Medium, _ => IssuePriority.Low },
            Review = i % 2 == 0 ? new ReviewRow
            {
                State = (ReviewState)(i % 3),
                Reviewer = lengthen ? LongWord : "reviewer",
                Report = lengthen ? LongReport + "\n\n" + LongReport : "Reviewed at head: clean.",
                StartedAt = now.AddMinutes(-20),
                FinishedAt = now.AddMinutes(-10),
                Depth = ReviewDepth.Standard,
                DepthWhy = lengthen ? LongTitle : "small diff",
            } : null,
            Overlaps = i % 2 == 1 ? [new OverlapRow { Other = $"PIL{380 + i - 1}", Why = lengthen ? LongReport : "both change TopBar.cs", Answer = OverlapAnswer.Pending, At = now.AddMinutes(-5) }] : [],
        }).ToList();
        string LegOf(string code, int j) => $"leg-{j}-{code.ToLowerInvariant()}" + (lengthen ? "-" + LongLegWords : "");
        var legRows = flightRows.SelectMany(f => Enumerable.Range(0, legs).Select(j => new LegRow
        {
            Flight = f.Code,
            // A name of its own per flight and one the node takes (lower case, digits, dashes), so a word of text that names it names one leg (#954).
            Name = LegOf(f.Code, j),
            Order = j,
            Goal = lengthen ? LongReport : $"Goal of leg {j}",
            Checklist = [.. Enumerable.Range(0, lengthen ? 4 : 2).Select(k => new CheckItem { Text = lengthen ? LongTitle : $"Step {k}", Done = k % 2 == 0 })],
            // Names the flight's next leg, as a planner's words do: a leg named in the prose of its flight's page.
            DoneWhen = (lengthen ? LongReport : "It passes") + $" Then {LegOf(f.Code, (j + 1) % legs)} starts.",
            State = (LegState)(j % 4),
            // No worker here: a session works the one leg its own row names (overlap-check, below), so a session's name finds one leg, not one per flight.
            Worker = null,
            Report = j % 4 is 2 or 3 ? (lengthen ? LongReport : "Done.") : null,
            StartedAt = now.AddMinutes(-60),
        })).ToList();
        // The leg the sessions, jobs and cards above are named after (their Leg), so the pages have a real leg name to resolve (#954): its goal is several
        // sentences in the long state, with a dot inside a name and a number that must not end the first.
        if (legs > 0)
        {
            legRows.AddRange(flightRows.Select(f => new LegRow
            {
                Flight = f.Code,
                Name = lengthen ? "overlap-check-with-a-leg-name-that-is-long" : "overlap-check",
                Order = legs,
                Goal = lengthen
                    ? "Check that PILOT.md and the 5.48 numbers in the overlap table still agree with what the node reports for every flight that touches the same file. Report each pair that disagrees. Do not change the node's own rules."
                    : "Check the overlaps.",
                Checklist = [.. Enumerable.Range(0, 6).Select(k => new CheckItem { Text = $"Step {k}", Done = k < 3 })],
                DoneWhen = "It passes",
                State = LegState.Flying,
                GoArounds = lengthen ? 2 : 0,
                Worker = sessionRows.FirstOrDefault(x => x.Flight == f.Code)?.Name,
                StartedAt = now.AddMinutes(-30),
            }));
        }
        var admission = new AdmissionRow
        {
            OpusCount = 3, OpusCap = 3, OneFlightPerRepo = true, Counted = ["pil380 worker", "pil381 reviewer", "pil383 planner on LE1"],
            PeersNotCounted = lengthen ? "peers not counted: LE1 did not answer: " + LongReport : null,
        };
        var flightsScreen = new FlightsScreen(FlightLine.Build(flightRows, sessionRows, asOf, legRows, admission), "test", asOf) { Admission = admission };

        var jobRows = Enumerable.Range(0, jobs).Select(i => new JobRow
        {
            Id = $"j{i}",
            Command = lengthen ? $"dotnet test src/Pilot.Gui.Tests -c Release --filter FullyQualifiedName~{LongWord} -- {LongTitle}" : "dotnet test src/Pilot.Gui.Tests -c Release",
            Cwd = path,
            Owner = sessionRows.ElementAtOrDefault(i)?.Id,
            OwnerName = sessionRows.ElementAtOrDefault(i)?.Name,
            Flight = $"PIL{380 + i % 5}",
            Leg = "overlap-check",
            State = (JobState)(i % 5),
            Step = lengthen ? LongTitle : "Passed Pilot.Gui.Tests",
            Error = lengthen && i % 5 == 2 ? LongReport : null,
            LogPath = path + "\\j.log",
            Timeout = TimeSpan.FromMinutes(30),
            StartedAt = now.AddMinutes(-i - 5),
            QueuedAt = now.AddMinutes(-i - 6),
            EndedAt = i % 5 is 1 or 2 or 3 ? now.AddMinutes(-i) : null,
        }).ToList();
        var jobsScreen = new JobsScreen(JobLine.Build(jobRows, asOf), "test", asOf);

        var fleetLines = Enumerable.Range(0, nodes).Select(i => FleetLine.From(i == 0 ? Here.Where : $"10.0.0.{i + 8}:47731", here: i == 0, canCommand: i % 2 == 0, null,
            new NodeSummary
            {
                Connected = i % 4 != 3,
                Status = i % 4 != 3 ? "live" : "waiting for the node on 10.0.0.9:47731; retrying every 2s",
                Stream = $"s{i}",
                Account = lengthen ? $"someone.with.a.long.name.{i}@example-organisation.org (Organisation account, max 20x, resets Friday)" : $"ada{i}@example.org",
                LiveSessions = 3 + i,
                WaitingOnYou = i % 3,
                Places = new FlightPlaceCounts(i % 4, 0, i % 2, 0, 0, 0),
                JobsRunning = i % 3,
                JobsQueued = i % 2,
                Rings = i % 3,
                Node = new NodeInfo
                {
                    WireVersion = 1, Version = "2.0.9", MachineName = lengthen ? $"DESKTOP-{LongWord}-{i}" : $"DESKTOP-{i}", MachinePrefix = $"SE{i + 1}", ProcessId = 1, StartedAt = now,
                    DataFolder = path, SocketPath = path, Stream = $"s{i}",
                },
            }, asOf)).ToList();
        var fleetScreen = new FleetScreen(fleetLines, asOf);

        var repoStatuses = Enumerable.Range(0, repos).Select(i => new RepoStatus
        {
            Name = lengthen ? $"{LongWord}-{i}" : $"repo-{i}",
            Path = path,
            GitHub = $"SharpAstro/repo-{i}",
            Tracked = i % 4 != 3,
            Flights = i % 3,
            DefaultBranch = "main",
            Branch = lengthen ? "feature/" + LongWord : "main",
            Dirty = i % 2 == 0,
            Ahead = i % 3,
            Behind = i % 2,
            Worktrees = [new WorktreeStatus { Path = path + "\\wt", Branch = lengthen ? "flight/" + LongWord : "flight/pil380", Flight = flightRows.ElementAtOrDefault(i)?.Code, Dirty = true, Files = 3, Added = 120, Removed = 40 }],
            PullRequests = [new PullRequestStatus { Number = 390 + i, Title = lengthen ? LongTitle : $"PR {i}", Head = lengthen ? "flight/" + LongWord : "flight/pil380", Draft = i % 2 == 0, Checks = "3/3 passed", Flight = flightRows.ElementAtOrDefault(i)?.Code, Labels = lengthen ? ["needs-review", LongWord] : ["needs-review"] }],
            Errors = lengthen && i % 2 == 0 ? [LongReport] : [],
            UpdatedAt = now,
        }).ToList();
        var hereRepos = RepoLine.Build(repoStatuses, flightRows, sessionRows, [], legRows, asOf);
        var reposScreen = new ReposScreen(hereRepos, "test", asOf);
        if (repos >= 4)
        {
            // A second node (PIL1849) reads clones of half the repos (long branches and a long PR title in the long state), one repo only it has, and one
            // short name under another owner, so the page joins rows, shows clone sub-rows and worktrees, and keeps a shared short name apart.
            var second = repoStatuses.Where((_, i) => i % 2 == 0).Select((r, i) => r with
            {
                Path = path + "\\de1\\" + r.Name,
                Branch = lengthen ? "feature/de1-" + LongWord : i % 3 == 0 ? "main" : "feature/other",
                Behind = (r.Behind ?? 0) + i % 4,
                Dirty = i % 3 == 1,
                Worktrees = [.. r.Worktrees.Select(w => w with { Path = path + "\\de1\\wt" + i, Flight = null })],
                PullRequests = [.. r.PullRequests.Select(p => p with { Title = lengthen ? LongTitle + " " + LongTitle : p.Title, Checks = i % 2 == 0 ? "failing" : p.Checks })],
            }).ToList();
            second.Add(repoStatuses[0] with { Name = "only-on-the-second-node", Path = path + "\\de1\\only", GitHub = "SharpAstro/only-on-the-second-node", PullRequests = [], Worktrees = [] });
            second.Add(repoStatuses[1] with { Path = path + "\\de1\\" + repoStatuses[1].Name + "-other", GitHub = "other-org/" + repoStatuses[1].Name, PullRequests = [], Worktrees = [] });
            var secondRepos = RepoLine.Build(second, [], [], [], [], asOf);
            var merged = RepoLine.Fleet([((NodeMark?)Here, hereRepos), (new NodeMark("10.0.0.9:47731", "10.0.0.9:47731", "DE1", false), secondRepos)]);
            reposScreen = new ReposScreen(merged, "test", asOf);
        }

        var cardRows = Enumerable.Range(0, cards).Select(i => new CardRow
        {
            Id = $"c{i}",
            Bin = (CardBin)(i % 3),
            Kind = CardKinds.SessionWaiting,
            Subject = $"flight/PIL{380 + i % 3}/{(lengthen ? "overlap-check-with-a-leg-name-that-is-long" : "overlap-check")}",
            Title = lengthen ? $"PIL{380 + i % 3}: {LongTitle}" : $"PIL{380 + i % 3} waits on you",
            Detail = lengthen ? LongReport : "Merge PR #390?",
            Choices = [new CardChoice { Label = lengthen ? "Merge it now with all the checks green" : "Merge", Verb = "merge", Target = "PIL380" }, new CardChoice { Label = "Not yet", Verb = "dismiss", Target = "c" }],
            At = now.AddMinutes(-i),
            State = i % 5 == 4 ? CardState.Closed : CardState.Open,
            Outcome = i % 5 == 4 ? "merged" : null,
            AskedBy = lengthen ? LongWord : "se1-pil380-worker",
            Why = lengthen ? LongReport : null,
        }).ToList();
        var cardsScreen = cards == 0 ? CardsScreen.Empty : CardsScreen.From(cardRows, sessionRows, asOf);
        // A card shows its summary as its body and folds the raw detail under a toggle; the detail is long here, whatever the state.
        var detailRows = cardRows.Select(c => c with
        {
            Summary = lengthen ? $"{LongTitle} (summary)" : "Merge PR #390 once the checks are green.",
            Detail = lengthen ? LongReport + "\n\n" + LongPath : LongReport,
        }).ToList();
        var cardsWithDetail = cards == 0 ? CardsScreen.Empty : CardsScreen.From(detailRows, sessionRows, asOf);

        var chatEntries = ChatFeed(chat, lengthen);
        var transcriptEntries = ChatFeed(transcript, lengthen);

        var wizardRepos = Enumerable.Range(0, wizard).Select(i => new RepoInfo { Name = lengthen ? $"{LongWord}-{i}" : $"repo-{i}", Path = path + $"\\r{i}", GitHub = $"SharpAstro/repo-{i}", Flights = i }).ToArray();
        var wizardIssues = Enumerable.Range(0, wizard).Select(i => new IssueInfo { Number = 100 + i, Title = lengthen ? $"{LongTitle} {LongTitle}" : $"Issue {i}", Labels = lengthen ? ["enhancement", LongWord] : ["bug"], UpdatedAt = now.AddDays(-i) }).ToArray();

        var spendData = SpendFor(state, flightRows.Select(f => f.Code).ToArray(), code => [.. legRows.Where(l => l.Flight == code).Select(l => l.Name)], now);
        return new PageData
        {
            State = state,
            Nodes = [.. Enumerable.Range(0, nodes).Select(i => i == 0 ? Here : new NodeMark($"10.0.0.{i + 8}:47731", $"10.0.0.{i + 8}:47731", $"LE{i}", false))],
            Sessions = sessionsScreen,
            Flights = flightsScreen,
            Jobs = jobsScreen,
            Fleet = fleetScreen,
            Repos = reposScreen,
            PullRequests = PullRequestsFor(state, asOf),
            Cards = cardsScreen,
            CardsWithDetail = cardsWithDetail,
            Machines = null,
            Chat = chatEntries,
            Transcript = transcriptEntries,
            WizardRepos = wizardRepos,
            WizardIssues = wizardIssues,
            Spend = SpendScreen.From(spendData, "today", "test", now),
            FlightSpend = spendData.Flights,
            Designs = OnNodes(DesignsFor(state, now), [.. Enumerable.Range(0, nodes).Select(i => i == 0 ? Here : new NodeMark($"10.0.0.{i + 8}:47731", $"10.0.0.{i + 8}:47731", $"LE{i}", false))], withNotes: state == "long"),
        };
    }

    /// <summary>
    /// The Designs page of a fleet (PIL1164): the designs spread over the nodes, each line carrying its node; with <paramref name="withNotes"/> the second node cannot be read for want of a grant
    /// and the third is away since a time, its designs as last read. One node leaves the screen as it is.
    /// </summary>
    internal static DesignsScreen OnNodes(DesignsScreen screen, IReadOnlyList<NodeMark> nodes, bool withNotes)
    {
        if (nodes.Count < 2)
        {
            return screen;
        }
        var lines = screen.Rows.Select((r, i) => new DesignLine(r, nodes[i % nodes.Count]) { Away = withNotes && nodes.Count > 2 && i % nodes.Count == 2, AwaySince = withNotes && nodes.Count > 2 && i % nodes.Count == 2 ? Now.AddMinutes(-5) : null }).ToArray();
        List<DesignNodeNote> notes = [];
        if (withNotes)
        {
            notes.Add(new DesignNodeNote(nodes[1], DesignNodeReads.NoGrant(nodes[1])));
            if (nodes.Count > 2)
            {
                notes.Add(new DesignNodeNote(nodes[2], $"{nodes[2].Name} is not answering; its designs are as last read", Now.AddMinutes(-5)));
            }
        }
        return screen with { Lines = lines, Notes = notes };
    }

    // The spend pages' data for the flights and legs a state has: a report for each window with a row a flight (and a "-" for what no flight
    // owns), the four roles, a waste row a flight, and each flight's spend per leg and round. Words are stretched in "long".
    private static SpendSnapshot SpendFor(string state, string[] flights, Func<string, string[]> legs, DateTimeOffset now)
    {
        var lengthen = state == "long";
        var codes = flights.Select(f => lengthen ? $"{f}-{LongWord}" : f).Append("-").ToArray();
        SpendRow[] Rows(string[] keys) => [.. keys.Select((k, i) => new SpendRow { Key = k, Messages = 10 + i, Tokens = 1_234_567_890L / (i + 1), Weighted = 400_000_000L / (i + 1), Share = Math.Round(100.0 / keys.Length, 1) })];
        var roles = new[] { "planner", "worker", "reviewer", "fixer", "watchtower", "adhoc" };
        SpendReport Report(string window) => new()
        {
            Window = window, From = now.AddHours(-3), To = now, Messages = 420, Tokens = 4_200_000_000L, Weighted = 1_000_000_000L,
            Flights = Rows(codes), Roles = Rows(roles),
            Bench = new SpendBench { Month = "2026-11", Runs = 3, Minutes = 41.5, Cost = 0.3125, Evictions = 1, Cap = 50 },
        };
        var waste = flights.Select((f, i) => new SpendWasteRow
        {
            Kind = i % 2 == 0 ? "round" : "base-merge-review",
            Reason = lengthen ? LongTitle : i % 2 == 0 ? "findings" : "only a base merge changed the head",
            Flight = lengthen ? $"{f}-{LongWord}" : f,
            Leg = legs(f).FirstOrDefault(),
            Role = "worker", Model = "claude-opus-5-5", Messages = 5, Tokens = 700_000_000L / (i + 1), Weighted = 90_000_000L / (i + 1), Share = 1.5,
        }).ToArray();
        SpendWasteReport Waste(string window) => new()
        {
            Window = window, From = now.AddHours(-3), To = now, WindowWeighted = 1_000_000_000L, WasteTokens = waste.Sum(w => w.Tokens),
            WasteWeighted = waste.Sum(w => w.Weighted), WasteShare = 9.0, Rows = waste,
        };
        var perFlight = flights.Select(f => new SpendFlightReport
        {
            Flight = f, From = now.AddHours(-30), To = now, Messages = 100, Tokens = 3_000_000_000L, Weighted = 700_000_000L,
            Legs = [.. legs(f).Select(l => new SpendLegRow
            {
                Leg = l, Messages = 50, Tokens = 1_000_000_000L, Weighted = 300_000_000L,
                Rounds = [new SpendRoundRow { Round = 0, Messages = 30, Tokens = 600_000_000L, Weighted = 150_000_000L }, new SpendRoundRow { Round = 1, Messages = 20, Tokens = 400_000_000L, Weighted = 150_000_000L }],
            })],
        }).ToArray();
        return new SpendSnapshot { Reports = [Report("5h"), Report("today"), Report("week")], Waste = [Waste("5h"), Waste("today"), Waste("week")], Flights = perFlight };
    }

    // The Pull requests page's read: a handful of every kind (sample), titles, repos and chips far past a column (long), rows enough to
    // scroll across many repos (many), and a read with no open PR (empty).
    private static PullRequestsScreen PullRequestsFor(string state, DateTimeOffset? at = null)
    {
        var lengthen = state == "long";
        var kinds = Enum.GetValues<PullRequestKind>();
        var (repos, perRepo) = state switch { "empty" => (0, 0), "sample" => (3, 3), "long" => (3, 3), _ => (15, 4) };
        var rows = new List<PullRequestRow>();
        for (var r = 0; r < repos; r++)
        {
            var repo = lengthen ? $"example-org/{LongWord}-{r}" : $"SharpAstro/repo-{r}";
            for (var n = 0; n < perRepo; n++)
            {
                var kind = kinds[(r * perRepo + n) % kinds.Length];
                var flight = (r + n) % 2 == 0 ? $"PIL{380 + r}" : null;
                var label = kind == PullRequestKind.ChecksRunning ? "Checks running 4/7" : kind == PullRequestKind.ChecksFailed ? "Checks failed: build" : kind.ToString();
                rows.Add(new PullRequestRow
                {
                    Repo = repo,
                    Number = 100 + r * 10 + n,
                    Title = lengthen ? LongTitle : $"A change in {repo} ({n})",
                    Url = $"https://github.com/{repo}/pull/{100 + r * 10 + n}",
                    Author = lengthen ? LongWord : "ada",
                    Draft = kind == PullRequestKind.Draft,
                    CreatedAt = Now.AddDays(-2),
                    UpdatedAt = Now.AddMinutes(-(5 + r * 7 + n)),
                    Head = lengthen ? "flight/" + LongWord : "feature/x",
                    Base = "main",
                    Kind = kind,
                    Label = lengthen ? $"{label}: {LongWord}" : label,
                    NeedsMe = kind is PullRequestKind.Ready or PullRequestKind.Conflicts or PullRequestKind.ChangesRequested,
                    Flight = flight,
                    Review = flight is null ? null : n % 3 == 0 ? PullRequestReview.Passed : n % 3 == 1 ? PullRequestReview.Changes : PullRequestReview.Reviewing,
                });
            }
        }
        // The first repo was read here (SE1), the second by DE1 two minutes ago, the third by DE1 an hour ago: the page says so of the peer's.
        var reads = rows.Select(p => p.Repo).Distinct().Select((repo, i) => new PullRequestRepoRead(repo, Now.AddMinutes(i % 3 == 1 ? -2 : i % 3 == 2 ? -65 : -1), i % 3 == 0 ? "SE1" : "DE1")).ToArray();
        var row = new PullRequestsRow { Orgs = ["SharpAstro", "example-org"], ReadAt = Now.AddSeconds(-40), Viewer = "ada", PullRequests = [.. rows], RepoReads = reads };
        return new PullRequestsScreen(row, "live from the node on node.sock", at ?? Now) { Node = "SE1" };
    }

    /// <summary>Three standing jobs as the chat's page carries them (#1858): one with a long text, one that reported, one that found nothing new.</summary>
    internal static ChatSchedule[] ChatSchedules(bool lengthen) =>
    [
        new ChatSchedule { Id = "sj1", Every = "1h", Text = lengthen ? "sweep every flight and card and tell me only what needs me: " + LongTitle + " " + LongPath : "sweep the flights", NextAt = Now.AddMinutes(37), LastAt = Now.AddMinutes(-23), LastOutcome = "nothing new" },
        new ChatSchedule { Id = "sj2", Every = "30m", Text = "check the merge queue", NextAt = Now.AddMinutes(7), LastAt = Now.AddMinutes(-23), LastOutcome = "reported" },
        new ChatSchedule { Id = "sj3", Every = "1d", Text = "summarise the day's spend", NextAt = Now.AddHours(9) },
    ];

    /// <summary>A quiet run (its tool call folded, a reply of only the quiet marker) and a run that reported, from index <paramref name="start"/>.</summary>
    internal static TranscriptEntry[] ChatJobEntries(int start)
    {
        var at = Now.AddMinutes(-23);
        return
        [
            new TranscriptEntry { Index = start, Kind = TranscriptKind.User, Note = true, Job = "sj1", Text = "sweep the flights", At = at },
            new TranscriptEntry { Index = start + 1, Kind = TranscriptKind.ToolUse, Job = "sj1", Tool = "Bash", Text = "pilot status", ToolUseId = "jt1", At = at.AddSeconds(2) },
            new TranscriptEntry { Index = start + 2, Kind = TranscriptKind.ToolResult, Job = "sj1", Text = "ok", ToolUseId = "jt1", At = at.AddSeconds(3) },
            new TranscriptEntry { Index = start + 3, Kind = TranscriptKind.Assistant, Job = "sj1", Quiet = true, Text = "", At = at.AddSeconds(4) },
            new TranscriptEntry { Index = start + 4, Kind = TranscriptKind.User, Note = true, Job = "sj2", Text = "check the merge queue", At = at.AddSeconds(30) },
            new TranscriptEntry { Index = start + 5, Kind = TranscriptKind.Assistant, Job = "sj2", Text = "PR #1858 left the queue red: the Windows leg failed.", At = at.AddSeconds(40) },
        ];
    }

    // A feed of n entries: replies, a person's messages, tool calls with their results, as the chat and a transcript show them.
    private static TranscriptEntry[] ChatFeed(int n, bool lengthen)
    {
        var entries = new List<TranscriptEntry>();
        var at = Now.AddHours(-1);
        while (entries.Count < n)
        {
            var i = entries.Count;
            switch (i % 5)
            {
                case 0:
                    entries.Add(new TranscriptEntry { Index = i, Kind = TranscriptKind.Assistant, Text = lengthen ? LongReport + "\n\n- **Rebase:** " + LongTitle + "\n- **Tests:** " + LongPath + "\n- **Next:** PIL380/overlap-check-with-a-leg-name-that-is-long" : $"Tests pass ({i}). Opening the draft PR.", At = at.AddSeconds(i) });
                    break;
                case 1:
                    entries.Add(new TranscriptEntry { Index = i, Kind = TranscriptKind.ToolUse, Tool = "Bash", Text = lengthen ? $"git push --set-upstream origin flight/{LongWord}" : "git push", Description = lengthen ? LongTitle : "Push the branch", ToolUseId = $"t{i}", At = at.AddSeconds(i) });
                    break;
                case 2:
                    entries.Add(new TranscriptEntry { Index = i, Kind = i % 10 == 2 ? TranscriptKind.ToolResult : TranscriptKind.Error, Text = lengthen ? LongReport : "ok", ToolUseId = $"t{i - 1}" });
                    break;
                case 3:
                    entries.Add(new TranscriptEntry { Index = i, Kind = TranscriptKind.User, Text = lengthen ? $"Merge PIL383's PR #390 once CI is green (my answer to: {LongTitle})" : "Merge it.", At = at.AddSeconds(i) });
                    break;
                default:
                    entries.Add(new TranscriptEntry { Index = i, Kind = TranscriptKind.Thinking, Text = lengthen ? LongReport : "Thinking it over.", At = at.AddSeconds(i) });
                    break;
            }
        }
        return [.. entries];
    }
}
