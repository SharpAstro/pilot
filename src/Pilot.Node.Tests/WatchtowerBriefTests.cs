using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The watchtower's brief lets it press a person-only card only on the person's own word in the chat (PIL473).</summary>
public class WatchtowerBriefTests
{
    /// <summary>The watchtower's rules (the file the node writes, PIL855) with line breaks folded to spaces, so a sentence wrapped across lines still matches.</summary>
    private static string Brief() => string.Join(' ', Briefs.WatchtowerRules("wt", "pilot").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));

    [Fact]
    public void ARulesToolItLacksIsLeftToThePersonAndNeverPressedAnotherWay()
    {
        var brief = Brief();

        brief.ShouldContain("No such tool available");
        brief.ShouldContain("is missing on this machine, and the node has a card for it: say so in one line and leave that press to the person");
        brief.ShouldContain("Never make it another way (a shell pilot command, gh)");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ALegFailedCardHasNoMarkDoneButtonAndThePersonsWordIsQuotedAsWhy(bool stream, bool autopilot)
    {
        var rules = string.Join(' ', Briefs.WatchtowerRules("wt", "pilot", stream: stream, autopilot: autopilot).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));

        rules.ShouldNotContain("Mark done anyway");
        rules.ShouldNotContain("Ready anyway");
        rules.ShouldContain("A leg-failed card has no button that marks the leg done");
        rules.ShouldContain("(#797)");
        rules.ShouldContain("mcp__pilot__leg_finish accepted --leg <code>/<leg> --why \"<their words, quoted>\"");
    }

    [Fact]
    public void ThePressesAreMcpToolsAndShellPilotIsForReading()
    {
        var brief = Brief();
        foreach (var tool in new[] { "answer", "dismiss", "say", "tell", "leg_start", "leg_plan", "leg_go-around", "flight_merge", "flight_clear", "flight_connect", "flight_allow-round", "flight_note-end", "flight_planned", "flight_review", "ring", "flag", "handled" })
        {
            brief.ShouldContain($"mcp__pilot__{tool}");
        }
        brief.ShouldContain("Shell `pilot` is for reading only");
    }

    /// <summary>The commands the brief may write as shell `pilot`: the reading ones, which press nothing. Every other MCP tool is a press.</summary>
    private static readonly HashSet<string> Reading = ["status", "cards", "sessions", "summary", "repos", "nodes", "orders", "ideas", "run", "schedules"];

    /// <summary>Each press, as the shell would spell it (<c>flight_merge</c> is <c>pilot flight merge</c>), from the MCP server's own tool list.</summary>
    internal static IReadOnlyList<string> ShellPresses()
        => Pilot.Commands.McpServer.Tools(Pilot.Commands.PilotCommand.Build(Path.GetTempPath(), TextWriter.Null, TextWriter.Null)).Keys
            .Where(t => !Reading.Contains(t)).Select(t => t.Replace('_', ' ')).ToList();

    /// <summary>The shell presses a text writes (<c>pilot answer …</c>, <c>pilot.exe leg go-around …</c>, <c>{pilot} flight ci-budget …</c>).</summary>
    internal static IReadOnlyList<string> ShellPressesIn(string text)
    {
        var verbs = string.Join('|', ShellPresses().OrderByDescending(v => v.Length).Select(System.Text.RegularExpressions.Regex.Escape));
        return System.Text.RegularExpressions.Regex.Matches(text, $@"\bpilot(?:\.exe)?`? (?:{verbs})(?![\w-])").Select(m => m.Value).ToList();
    }

    [Fact]
    public void NoPressIsWrittenAsAShellCommand()
    {
        // #1691: a shell's quoting of the path missed a permission rule, so every press, the autopilot paragraph's too, is an MCP tool.
        ShellPresses().ShouldContain("answer");
        ShellPresses().ShouldContain("flight ci-budget");
        ShellPressesIn("run `pilot leg go-around --leg A/b x` now").ShouldNotBeEmpty();
        var text = Briefs.WatchtowerRules("wt", "pilot", autopilot: true) + Briefs.Watchtower("wt", [], [], [], "pilot", machine: "DU1");
        ShellPressesIn(text).ShouldBeEmpty();
    }

    [Fact]
    public void TheRulesSayHowToActInARepoFromOutsideEveryRepo()
    {
        var rules = Briefs.WatchtowerRules("wt", "pilot");
        var section = rules[rules.IndexOf(Briefs.ActingInARepoHeading, StringComparison.Ordinal)..];
        section = section[..section.IndexOf("## What you may do", StringComparison.Ordinal)];
        var flat = string.Join(' ', section.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));

        flat.ShouldContain("CLAUDE.md files, from its checkout up to the drive root");
        flat.ShouldContain("what they import with @");
        flat.ShouldContain("PILOT.md");
        // The dev memory of that checkout: this machine's projects folder written out, with one example, and the format a new rule is written in.
        flat.ShouldContain(Path.Combine(Pilot.Node.Flights.ClaudeProjectFolders.ConfigDir(), "projects"));
        flat.ShouldContain("MEMORY.md");
        flat.ShouldContain("one fact per file");
        // Builds and tests run in the plane; a repo is named by its name.
        flat.ShouldContain("`mcp__pilot__run` with `--cwd <the plane>`");
        flat.ShouldContain("by its name, as `mcp__pilot__repos` lists it");
        rules.ShouldNotContain("through `pilot run`");
        rules.ShouldContain("--repo <the repo's name>");
        rules.ShouldNotContain("--repo <the checkout>");
        rules.ShouldNotContain("—");
    }

    [Fact]
    public void TheRepoSectionNamesNoRepoSoTheFingerprintDoesNotMoveWithWhatTheNodeHasRead()
    {
        var before = Briefs.WatchtowerFingerprint("wt", "pilot", machine: "SE1");

        Briefs.WatchtowerRules("wt", "pilot", machine: "SE1").ShouldBe(Briefs.WatchtowerRules("wt", "pilot", machine: "SE1"));
        Briefs.WatchtowerFingerprint("wt", "pilot", machine: "SE1").ShouldBe(before);
    }

    [Fact]
    public void EveryMcpToolTheBriefNamesExists()
    {
        var tools = Pilot.Commands.McpServer.Tools(Pilot.Commands.PilotCommand.Build(Path.GetTempPath(), TextWriter.Null, TextWriter.Null)).Keys.ToHashSet();
        var text = Briefs.WatchtowerRules("wt", "pilot") + Briefs.Watchtower("wt", [], [], [], "pilot", machine: "DU1");
        var named = System.Text.RegularExpressions.Regex.Matches(text, @"mcp__pilot__([a-z][a-z_-]*[a-z])").Select(m => m.Groups[1].Value).Distinct()
            .Where(n => n != "verb").ToList();
        named.ShouldNotBeEmpty();
        named.Where(n => !tools.Contains(n)).ShouldBeEmpty();
    }

    private static Pilot.Contracts.FlightRow Flight(int i, bool held) => new()
    {
        Code = $"PIL{i}", Repo = "pilot", RepoPath = "/r/pilot", Issue = i, Title = $"A flight about the thing number {i}, with a realistic long title",
        Branch = $"flight/pil{i}", Worktree = $"/w/PIL{i}", Base = "origin/main", State = held ? Pilot.Contracts.FlightState.Held : Pilot.Contracts.FlightState.Flying,
        CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private static Pilot.Contracts.LegRow Leg(int flight, int order) => new()
    {
        Flight = $"PIL{flight}", Name = $"leg-number-{order}", Order = order, Goal = "g", DoneWhen = "d", State = order == 1 ? Pilot.Contracts.LegState.Flying : Pilot.Contracts.LegState.Planned, Worker = "du1-worker",
    };

    [Fact]
    public void TheBriefHoldsAReviewLoopOnNoProgressAndNoLongerCountsRounds()
    {
        var brief = Brief();

        brief.ShouldContain("A fix round answering a review's findings is not a review round");
        brief.ShouldContain("a blocking settled point comes back");
        brief.ShouldContain($"still open after {ReviewConvergence.StuckFixRounds} fix rounds");
        brief.ShouldContain("touched none of the files its findings name");
        brief.ShouldContain($"the {ReviewConvergence.RunawayRounds}-round guard");
        brief.ShouldNotContain("refuses a fourth round");
    }

    [Fact]
    public void ThePlaybookNamesNuGetsHttpCacheForAnNu1102OnAListedVersionAndNeverRegistrationLag()
    {
        var brief = Brief();

        brief.ShouldContain("NU1102 on a version nuget.org already lists is NuGet's HTTP cache");
        brief.ShouldContain("restarting the worker does not help");
        brief.ShouldNotContain("registration lag", Case.Insensitive);
    }

    [Fact]
    public void TheBriefSaysToRingTheExistingCardNotRaiseASecond()
    {
        var brief = Brief();

        brief.ShouldContain("card/<id>");
        brief.ShouldContain("ring that card (card/<id>), never a second card about it");
    }

    [Fact]
    public void TheBriefOfAHugeStateIsAtMostSixThousandCharacters()
    {
        var flights = Enumerable.Range(1, 30).Select(i => Flight(i, held: i % 3 == 0)).ToList();
        var legs = flights.SelectMany((f, i) => Enumerable.Range(1, 4).Select(o => Leg(i + 1, o))).ToList();
        var cards = Enumerable.Range(0, 40).Select(i => Card($"c{i}", i % 4 == 0 ? Pilot.Contracts.CardBin.Ring : Pilot.Contracts.CardBin.ForYou, $"PIL{i}: a realistic card title that says what happened and what to do next about it, quite long indeed {new string('y', 80)}")).ToList();
        var orders = Enumerable.Range(0, 12).Select(i => new Pilot.Contracts.NodeNote { At = DateTimeOffset.UnixEpoch, Who = "gui", Text = $"Order {i}: " + new string('z', 400), Id = $"o{i}" }).ToList();
        var stale = Enumerable.Range(0, 15).Select(i => Stale($"PIL{i}", "19 h")).ToList();

        var brief = Briefs.Watchtower("du1-watchtower", flights, legs, cards, "pilot", "claude-sonnet-5-5", "DU1", new HashSet<string> { "c1", "c2", "c5", "c6", "c9" }, stale, orders, "C:/data/watchtower-rules.md");

        brief.Length.ShouldBeLessThanOrEqualTo(6000);
        // The rings are named; the whole lists are left to the commands that give them.
        brief.ShouldContain("- c0 [ring]");
        brief.ShouldContain("`pilot status`");
        brief.ShouldContain("`pilot cards`");
        brief.ShouldContain("30 flights not landed");
        brief.ShouldContain("40 open cards (10 ring, 30 for you, 0 handled)");
        brief.ShouldNotContain("leg-number-2");
    }

    [Fact]
    public void ThePrOutsideAFlightIsNamedByOwnerRepoAndNumberNeverByAFlightCode()
    {
        var rules = Brief();

        rules.ShouldContain("Name a PR outside a flight as owner/repo#n (or #n) with its title");
        rules.ShouldContain("A flight code such as PIL1000 names only a flight, never a PR of the same number");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheReportsRuleSaysShortPlainConsequenceFirstAndHowToWriteACardAPrAndAFile(bool stream)
    {
        var rules = string.Join(' ', Briefs.WatchtowerRules("wt", "pilot", stream: stream).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));

        // Short and plain, the consequence first, nothing they did not ask for.
        rules.ShouldContain("a reply is a few short lines in plain words");
        rules.ShouldContain("Lead with the consequence (what changed for them, what happens next, whether anything waits on them), not the steps you took");
        rules.ShouldContain("No tables, no headings, no pasted command output, no card ids or flags they did not ask for");
        // A card: a Markdown link to the card's pilot:// link, its words the title; with the node for another node's card.
        rules.ShouldContain($"[the card's title]({ToastLink.ForCard("CARDID").Replace("CARDID", "<id>")})");
        rules.ShouldContain(ToastLink.ForCard("CARDID", "NODENAME").Replace("CARDID", "<id>").Replace("NODENAME", "<name>"));
        rules.ShouldContain("its words the card's title");
        // A PR: its GitHub URL or owner/repo#n. A file: its full path, with :<line> when a line matters. Outside any code block.
        rules.ShouldContain("https://github.com/<owner>/<repo>/pull/<n>");
        rules.ShouldContain("or as owner/repo#n");
        rules.ShouldContain("a file as its full path on this machine, with `:<line>` after it when a line matters");
        rules.ShouldContain("outside any code block");
        rules.ShouldNotContain("—");
    }

    [Fact]
    public void TheRulesAreInTheFileTheBriefNamesAndNotInTheBrief()
    {
        var rules = Briefs.WatchtowerRules("wt", "pilot", "DU1");
        var brief = Briefs.Watchtower("wt", [], [], [], "pilot", machine: "DU1", rulesFile: "C:/data/watchtower-rules.md");

        brief.ShouldContain("`C:/data/watchtower-rules.md`");
        foreach (var moved in new[] { "A review loop is your job", "## What you may not do", "## Getting reviewed work in", "mcp__pilot__idea I381 plan", "you are the controller's assistant in the window too", "`du1-<flight or card>-<what>`", "## Commands" })
        {
            rules.ShouldContain(moved);
            brief.ShouldNotContain(moved);
        }
        brief.ShouldContain("the watchtower: the one session on this machine");
        brief.ShouldContain("`pilot status`");
    }

    [Fact]
    public void TheFingerprintCoversTheRulesText()
    {
        // A rule changed in the rules file changes the fingerprint, so a fresh watchtower reads it; the machine is a rule of it.
        Briefs.WatchtowerFingerprint("wt", "pilot", machine: "DU1").ShouldNotBe(Briefs.WatchtowerFingerprint("wt", "pilot", machine: "SE1"));
        Briefs.WatchtowerFingerprint("wt", "pilot").ShouldNotBe(Briefs.WatchtowerFingerprint("wt", "other"));
    }

    [Fact]
    public void TheStandingJobsAreListedWithTheirNextRunsInLocalTimeAndTheQuietRuleAndHowToKeepOne()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("plus2", TimeSpan.FromHours(2), "plus2", "plus2");
        var jobs = new[]
        {
            new StandingJob { Id = "sj1", Every = TimeSpan.FromHours(1), Text = "sweep the flights", At = DateTimeOffset.UnixEpoch, NextAt = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero) },
            new StandingJob { Id = "sj2", Every = TimeSpan.FromMinutes(30), Text = "Gone already", At = DateTimeOffset.UnixEpoch, NextAt = DateTimeOffset.UnixEpoch, StoppedAt = DateTimeOffset.UnixEpoch },
        };

        var brief = Briefs.Watchtower("wt", [], [], [], "pilot", jobs: jobs, zone: zone);

        var heading = brief.IndexOf("## Standing jobs", StringComparison.Ordinal);
        heading.ShouldBeGreaterThan(brief.IndexOf("## Standing orders", StringComparison.Ordinal));
        heading.ShouldBeLessThan(brief.IndexOf("## Where things stand", StringComparison.Ordinal));
        brief.ShouldContain("- sj1, every 1h, next 2026-12-16 12:00: sweep the flights");
        brief.ShouldNotContain("Gone already");
        brief.ShouldContain("mcp__pilot__schedule <every> <text>");
        brief.ShouldContain("mcp__pilot__schedule_stop <id>");
        brief.ShouldContain($"ends your turn with only {StandingJobs.QuietMarker}");
    }

    [Fact]
    public void NoStandingJobIsListedWhenNoneStandsButTheRuleStillIs()
    {
        var brief = Briefs.Watchtower("wt", [], [], [], "pilot");

        var part = brief[brief.IndexOf("## Standing jobs", StringComparison.Ordinal)..brief.IndexOf("## Where things stand", StringComparison.Ordinal)];
        part.ShouldContain("None stand now.");
        part.ShouldNotContain("- sj");
        part.ShouldContain(StandingJobs.QuietMarker);
    }

    [Fact]
    public void TheQuietMarkerIsNotABrainAnswerSoTheBrainsReaderLeavesItAlone()
    {
        Pilot.Node.Sessions.BrainClient.IsAnswer(StandingJobs.QuietMarker).ShouldBeFalse();
        Pilot.Node.Sessions.BrainClient.ForPerson(StandingJobs.QuietMarker).ShouldBe(StandingJobs.QuietMarker);
    }

    private static Pilot.Contracts.CardRow Card(string id, Pilot.Contracts.CardBin bin, string title = "a card") =>
        new() { Id = id, Bin = bin, Kind = "k", Subject = "flight/X", Title = title, At = DateTimeOffset.UnixEpoch, State = Pilot.Contracts.CardState.Open };

    [Fact]
    public void StandingOrdersAreListedWithTheirIdsBeforeWhereThingsStandAndTellHowToRecordOne()
    {
        var orders = new[]
        {
            new Pilot.Contracts.NodeNote { At = DateTimeOffset.UnixEpoch, Who = "gui", Text = "Hold TIA2000", Id = "o1" },
            new Pilot.Contracts.NodeNote { At = DateTimeOffset.UnixEpoch, Who = "gui", Text = "Gone already", Id = "o2", RetiredAt = DateTimeOffset.UnixEpoch },
        };
        var brief = Briefs.Watchtower("wt", [], [], [], "pilot", orders: orders);
        var heading = brief.IndexOf("## Standing orders", StringComparison.Ordinal);
        heading.ShouldBeGreaterThanOrEqualTo(0);
        heading.ShouldBeLessThan(brief.IndexOf("## Where things stand", StringComparison.Ordinal));
        brief.IndexOf("- o1 (from gui): Hold TIA2000", StringComparison.Ordinal).ShouldBeGreaterThan(heading);
        brief.ShouldNotContain("Gone already");
        brief.ShouldContain("`mcp__pilot__order \"<their words>\"`");
        brief.ShouldContain("`mcp__pilot__order_done <id>`");
    }

    [Fact]
    public void TheFingerprintIgnoresStandingOrders()
    {
        var before = Briefs.WatchtowerFingerprint("wt", "pilot");
        var order = new Pilot.Contracts.NodeNote { At = DateTimeOffset.UnixEpoch, Who = "gui", Text = "Hold TIA2000", Id = "o1" };
        Briefs.Watchtower("wt", [], [], [], "pilot", orders: [order]).ShouldContain("Hold TIA2000");
        Briefs.WatchtowerFingerprint("wt", "pilot").ShouldBe(before);
    }

    [Fact]
    public void TheHoldRuleSaysTheNodePlansTheReviewNotesLegAndOnlyTheOwnerClears()
    {
        var brief = Brief();
        brief.ShouldContain("The node plans the");
        brief.ShouldContain("review-notes leg itself");
        brief.ShouldContain("You do not clear the flight: while a note");
        brief.ShouldContain("`mcp__pilot__flight_clear` and removing the review-notes leg are refused to you");
        brief.ShouldNotContain("go to a fixer worker by default");
        brief.ShouldNotContain("make the small ones yourself");
    }

    [Fact]
    public void CardsAlreadyToldAreOneSummaryBlockApartFromTheNewOnes()
    {
        var cards = new[] { Card("c1", Pilot.Contracts.CardBin.ForYou), Card("c2", Pilot.Contracts.CardBin.Ring), Card("c3", Pilot.Contracts.CardBin.Ring) };
        var brief = Briefs.Watchtower("wt", [], [], cards, "pilot", alreadyTold: new HashSet<string> { "c1", "c2" });
        var told = brief.IndexOf("told to an earlier watchtower", StringComparison.Ordinal);
        told.ShouldBeGreaterThan(0);
        brief.ShouldContain("as if the node had just said them");
        var now = brief.IndexOf("as if the node had just said them", StringComparison.Ordinal);
        brief.IndexOf("- c3 ", StringComparison.Ordinal).ShouldBeInRange(now, told);
        brief.IndexOf("- c2 ", StringComparison.Ordinal).ShouldBeGreaterThan(told);
        brief.IndexOf("- c2 ", StringComparison.Ordinal).ShouldBeLessThan(brief.IndexOf("- c1 ", StringComparison.Ordinal));
    }

    [Fact]
    public void WhenEveryOpenCardWasToldThereIsNoAsIfJustSaidWording()
    {
        var brief = Briefs.Watchtower("wt", [], [], [Card("c1", Pilot.Contracts.CardBin.Ring)], "pilot", alreadyTold: new HashSet<string> { "c1" });
        brief.ShouldContain("told to an earlier watchtower");
        brief.ShouldNotContain("as if the node had just said them");
    }

    [Fact]
    public void TheSummaryBlockKeepsTheLineCap()
    {
        var cards = Enumerable.Range(0, 2000).Select(i => Card($"c{i}", Pilot.Contracts.CardBin.Ring, new string('x', 150))).ToArray();
        var brief = Briefs.Watchtower("wt", [], [], cards, "pilot", alreadyTold: cards.Select(c => c.Id).ToHashSet());
        brief.Length.ShouldBeLessThan(32_767);
        brief.ShouldContain("more: `pilot cards` lists them.");
    }

    [Fact]
    public void TheBriefTellsItToAnswerWithTheirWordsAsWhy()
    {
        var brief = Brief();
        brief.ShouldContain("`mcp__pilot__answer <card> <choice> --why \"<their words, quoted>\"`");
        brief.ShouldContain("press it for them in that same turn");
        brief.ShouldContain("in that same turn");
    }

    [Fact]
    public void TheBriefTellsItToSayASessionsAskWholeAndNeverToDecideOne()
    {
        var brief = Brief();
        brief.ShouldContain("A `session-ask` card is a session held at a permission prompt or a question");
        brief.ShouldContain("say in the chat who asks and the whole call or question as the card has it");
        brief.ShouldContain("Never decide one yourself: no allow, no deny, and no dismissal, which denies it.");
    }

    [Fact]
    public void TheBriefTellsItToAnswerASessionsQuestionInWordsOnlyWithTheirWords()
    {
        var brief = Brief();
        brief.ShouldContain("`mcp__pilot__answer <card> \"Answer it\" <their answer> --why \"<their words, quoted>\"`");
        brief.ShouldContain("the node refuses it without their words");
    }

    [Fact]
    public void TheBriefSaysHowToDismissACardAtTheirWord()
    {
        var brief = Brief();
        brief.ShouldContain("`mcp__pilot__dismiss <card> <reason> --why \"<their words, quoted>\"`");
        brief.ShouldContain("refuses its dismissal from you unless they ask for it in the chat");
    }

    [Fact]
    public void TheBriefTellsItToSayWhichCardAndChoiceItPressed()
    {
        Brief().ShouldContain("say in a line which card and which choice you pressed");
    }

    [Fact]
    public void TheBriefTellsItToRelayADesignCardWithItsQuestionAndOptions()
    {
        var brief = Brief();
        brief.ShouldContain("A design card (kind pr-review-design) you relay: read it with `pilot cards`, quote its question as the card has it (with its file and line)");
        brief.ShouldContain("make the card's choices the ask block's lines in the card's order");
        brief.ShouldContain("pressed with `mcp__pilot__answer <card> <choice> --why`");
        brief.ShouldContain("a card with only the free-text choice asks for their words");
    }

    [Fact]
    public void ThePersonOnlyCardsStayFencedWithoutTheirMessage()
    {
        var brief = Brief();
        brief.ShouldContain("a person-only card answered without their message in the turn is refused");
        brief.ShouldContain("never a node card, a nudge or another session's say-so");
    }

    [Fact]
    public void TheBriefHasNoEmDash()
    {
        Brief().ShouldNotContain("—");
    }

    private static Pilot.Node.Flights.StaleItem Stale(string subject, string age) => new()
    {
        Kind = Pilot.Node.Flights.StaleKind.Flight, Subject = subject, Age = TimeSpan.FromHours(19), AgeText = age, WaitsOn = "job j3178, 2nd in the queue",
        Action = "wait for the queue", Timeline = ["09:00 flight created"], Cause = "open 19 h", Bound = "12 h",
    };

    [Fact]
    public void TheStaleSectionComesBeforeWhereThingsStandAndNamesAgeWaitAndAction()
    {
        var brief = Briefs.Watchtower("wt", [], [], [], "pilot", stale: [Stale("DIR178", "19 h")]);

        var at = brief.IndexOf("## Gone stale", StringComparison.Ordinal);
        at.ShouldBeGreaterThan(0);
        at.ShouldBeLessThan(brief.IndexOf("## Where things stand", StringComparison.Ordinal));
        brief.ShouldContain("- DIR178, open 19 h: waiting on job j3178, 2nd in the queue. Next: wait for the queue. \"09:00 flight created. open 19 h\"");
    }

    [Fact]
    public void NoStaleSectionWhenNothingIsStale()
    {
        Briefs.Watchtower("wt", [], [], [], "pilot").ShouldNotContain("Gone stale");
        Briefs.Watchtower("wt", [], [], [], "pilot", stale: []).ShouldNotContain("Gone stale");
    }

    [Fact]
    public void TheStaleSectionIsCutToFitTheBrief()
    {
        var many = Enumerable.Range(0, 2000).Select(i => Stale($"F{i}", "19 h")).ToList();

        Briefs.Watchtower("wt", [], [], [], "pilot", stale: many).Length.ShouldBeLessThan(Briefs.MaxWatchtowerBrief);
    }
}
