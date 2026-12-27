using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>The transcript page's reading: a transcript's lines as entries, read on from where the last read stopped.</summary>
public sealed class TranscriptBookTests : IDisposable
{
    private const string Session = "a1b2c3d4-0000-4000-8000-000000000001";

    private readonly TempProfile _profile = new();

    public void Dispose() => _profile.Dispose();

    [Fact]
    public void ATranscriptReadsAsPromptsWordsToolCallsAndTheirResults()
    {
        var path = _profile.TranscriptPath(Session);
        _profile.Append(path,
            """{"type":"user","timestamp":"2026-10-21T08:00:00Z","message":{"role":"user","content":"Fix the flaky clock test"}}""",
            """{"type":"user","isMeta":true,"message":{"role":"user","content":"<system-reminder>not for people</system-reminder>"}}""",
            """{"type":"assistant","timestamp":"2026-10-21T08:00:05Z","message":{"role":"assistant","content":[{"type":"thinking","thinking":"Look at the test first."},{"type":"text","text":"Running the tests."},{"type":"tool_use","id":"t1","name":"Bash","input":{"command":"dotnet test --filter Clock","description":"Run the clock tests"}}]}}""",
            """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"Passed!  - Failed: 0, Passed: 3"}]}}""",
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"tool_use","id":"t2","name":"Read","input":{"file_path":"C:\\src\\Clock.cs"}}]}}""",
            """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t2","is_error":true,"content":[{"type":"text","text":"File does not exist."}]}]}}""",
            """{"type":"summary","summary":"bookkeeping"}""");
        var book = new TranscriptBook(_profile.Profile);

        var page = book.Read(Session, after: -1).ShouldNotBeNull();

        page.Entries.Select(e => (e.Kind, e.Text, e.Tool)).ShouldBe([
            (TranscriptKind.User, "Fix the flaky clock test", (string?)null),
            (TranscriptKind.Thinking, "Look at the test first.", null),
            (TranscriptKind.Assistant, "Running the tests.", null),
            (TranscriptKind.ToolUse, "dotnet test --filter Clock", "Bash"),
            (TranscriptKind.ToolResult, "Passed!  - Failed: 0, Passed: 3", null),
            (TranscriptKind.ToolUse, @"C:\src\Clock.cs", "Read"),
            (TranscriptKind.Error, "File does not exist.", null),
        ]);
        page.Total.ShouldBe(7);
        page.Entries[0].At.ShouldBe(new DateTimeOffset(2026, 10, 21, 8, 0, 0, TimeSpan.Zero));
        // A call says what it does in its own words beside the command; one without a description has none.
        page.Entries.Where(e => e.Kind == TranscriptKind.ToolUse).Select(e => e.Description).ShouldBe(["Run the clock tests", null]);
    }

    [Fact]
    public void AnMcpCallKeepsEveryArgumentInFullOneNameAndValuePerLine()
    {
        var path = _profile.TranscriptPath(Session);
        _profile.Append(path,
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"tool_use","id":"t1","name":"mcp__pilot__flight_create","input":{"issue":1856,"title":"Chat lines","legs":["a","b"],"opts":{"fast":true}}}]}}""");
        var book = new TranscriptBook(_profile.Profile);

        var call = book.Read(Session, after: -1).ShouldNotBeNull().Entries.ShouldHaveSingleItem();

        call.Text.ShouldBe("Chat lines");
        call.Full.ShouldBe("issue: 1856\ntitle: Chat lines\nlegs: [\"a\",\"b\"]\nopts: {\"fast\":true}");
    }

    [Theory]
    [InlineData("""{"command":"dotnet build","cwd":"src","timeout":"45m"}""", "dotnet build", "command: dotnet build\ncwd: src\ntimeout: 45m")]
    [InlineData("""{"command":["dotnet","build"],"cwd":"src"}""", "dotnet build", "command: [\"dotnet\",\"build\"]\ncwd: src")]
    public void AnMcpCallWithACommandStillKeepsEveryArgumentAndWordsAnArrayCommand(string input, string line, string full)
    {
        var path = _profile.TranscriptPath(Session);
        _profile.Append(path,
            $$$"""{"type":"assistant","message":{"role":"assistant","content":[{"type":"tool_use","id":"t1","name":"mcp__pilot__run","input":{{{input}}}}]}}""");
        var book = new TranscriptBook(_profile.Profile);

        var call = book.Read(Session, after: -1).ShouldNotBeNull().Entries.ShouldHaveSingleItem();

        call.Text.ShouldBe(line);
        call.Full.ShouldBe(full);
    }

    [Fact]
    public void AnMcpToolsDescriptionArgumentIsItsDataNotClaudeCodesDescriptionOfTheCall()
    {
        var path = _profile.TranscriptPath(Session);
        _profile.Append(path,
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"tool_use","id":"t1","name":"mcp__pilot__issue_create","input":{"title":"T","description":"a long body"}}]}}""");
        var call = new TranscriptBook(_profile.Profile).Read(Session, after: -1).ShouldNotBeNull().Entries.ShouldHaveSingleItem();

        call.Description.ShouldBeNull();
        ToolCallWords.Does(call.Tool ?? "", call.Text, call.Description).ShouldBe("issue create T");
        ToolCallWords.Does("mcp__x__y", "T", "a long body").ShouldBe("y T");
        ToolCallWords.Doing("mcp__pilot__issue_create", "T", "a long body").ShouldBe("running pilot issue create");
    }

    [Fact]
    public void ALaterReadGivesWhatCameAfterAndALineCutShortWaitsForItsEnd()
    {
        var path = _profile.TranscriptPath(Session);
        _profile.Append(path, """{"type":"user","message":{"role":"user","content":"one"}}""");
        var book = new TranscriptBook(_profile.Profile);
        book.Read(Session, -1).ShouldNotBeNull().Entries.ShouldHaveSingleItem().Index.ShouldBe(0);

        // A write in progress: half a line, then the rest of it.
        File.AppendAllText(path, """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"tw""");
        book.Read(Session, 0).ShouldNotBeNull().Entries.ShouldBeEmpty();
        File.AppendAllText(path, "o\"}]}}\n");

        var later = book.Read(Session, 0).ShouldNotBeNull();
        later.Entries.Select(e => (e.Index, e.Text)).ShouldBe([(1, "two")]);
        later.Total.ShouldBe(2);
    }

    [Fact]
    public void ASubagentsTranscriptIsReadByItsIdAndOnlyAnIdItHas()
    {
        _profile.Append(_profile.TranscriptPath(Session), """{"type":"user","message":{"role":"user","content":"main"}}""");
        _profile.Append(_profile.SubagentPath(Session, "a1"), """{"type":"user","isSidechain":true,"message":{"role":"user","content":"Find the clock"}}""");
        var book = new TranscriptBook(_profile.Profile);

        book.Read(Session, -1, "a1").ShouldNotBeNull().Entries.ShouldHaveSingleItem().Text.ShouldBe("Find the clock");
        book.Read(Session, -1).ShouldNotBeNull().Entries.ShouldHaveSingleItem().Text.ShouldBe("main");
        book.Read(Session, -1, "b2").ShouldBeNull();
        book.Read(Session, -1, "../a1").ShouldBeNull();
    }

    [Fact]
    public void ASessionWithNoTranscriptHasNone() => new TranscriptBook(_profile.Profile).Read(Session, -1).ShouldBeNull();

    [Fact]
    public void ACallAndItsResultCarryTheCallsIdAndAFoldedCommandKeepsItsWholeText()
    {
        var path = _profile.TranscriptPath(Session);
        _profile.Append(path,
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"tool_use","id":"t1","name":"Bash","input":{"command":"cd src &&\ndotnet test"}}]}}""",
            """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"ok"}]}}""");

        var entries = new TranscriptBook(_profile.Profile).Read(Session, -1).ShouldNotBeNull().Entries;

        entries.Select(e => (e.Kind, e.ToolUseId)).ShouldBe([(TranscriptKind.ToolUse, "t1"), (TranscriptKind.ToolResult, "t1")]);
        entries[0].Text.ShouldBe("cd src && dotnet test");
        entries[0].Full.ShouldBe("cd src &&\ndotnet test");
    }

    [Fact]
    public void PromptsReadAsAPersonSaysThemNotesHandBacksAndCommandsTidied()
    {
        var path = _profile.TranscriptPath(Session);
        _profile.Append(path,
            """{"type":"user","message":{"role":"user","content":"Fix it<system-reminder>for the model</system-reminder>"}}""",
            """{"type":"user","message":{"role":"user","content":"<system-reminder>only this</system-reminder>"}}""",
            """{"type":"user","origin":{"kind":"task-notification"},"message":{"role":"user","content":"<task-notification>\n<task-id>b1</task-id>\n<status>completed</status>\n<summary>Background command \"Run the tests\" completed (exit code 0)</summary>\n</task-notification>"}}""",
            """{"type":"user","message":{"role":"user","content":"<command-name>/goal</command-name>\n            <command-message>goal</command-message>\n            <command-args>work the list</command-args>"}}""",
            """{"type":"user","message":{"role":"user","content":"<local-command-caveat>Caveat: for the model</local-command-caveat>"}}""",
            """{"type":"user","message":{"role":"user","content":"<local-command-stdout>Goal set: work the list</local-command-stdout>"}}""",
            """{"type":"attachment","attachment":{"type":"queued_command","prompt":"<agent-message from=\"a1\">\n[Subagent hand-back] The text below is the final report. The report follows:\n  ## Found it\n  \n  - the clock\n</agent-message>","origin":{"kind":"peer","from":"a1","name":"Explore"}}}""",
            """{"type":"attachment","attachment":{"type":"queued_command","prompt":"and the other test too"}}""");

        var entries = new TranscriptBook(_profile.Profile).Read(Session, -1).ShouldNotBeNull().Entries;

        entries.Select(e => (e.Text, e.Note, e.From)).ShouldBe([
            ("Fix it", false, (string?)null),
            ("Background command \"Run the tests\" completed (exit code 0)", true, null),
            ("/goal work the list", false, null),
            ("Goal set: work the list", true, null),
            ("## Found it\n\n- the clock", false, "Explore"),
            ("and the other test too", false, null),
        ]);
        entries.ShouldAllBe(e => e.Kind == TranscriptKind.User);
        entries[4].FromAgent.ShouldBe("a1");
    }

    // A relay as the live watchtower's transcript records it (DE1, b99eb3eb, 2026-11-01). Taken mid-turn: a queued_command attachment
    // whose prompt is the envelope. Between turns: a meta user line, framed by Claude Code, the words again in the origin's body.
    internal static string RelayedMidTurn(string from, string body)
    {
        var said = ClaudeCliDelivery.RelayText(body);
        var line = new Dictionary<string, object>
        {
            ["type"] = "attachment", ["timestamp"] = "2026-11-01T11:26:18Z",
            ["attachment"] = new Dictionary<string, object>
            {
                ["type"] = "queued_command", ["prompt"] = $"<cross-session-message from-name=\"{from}\">\n{said}\n</cross-session-message>", ["commandMode"] = "prompt",
                ["origin"] = new Dictionary<string, object> { ["kind"] = "peer", ["from"] = "unknown", ["msg_id"] = "m1", ["name"] = from, ["body"] = said },
            },
        };
        return System.Text.Json.JsonSerializer.Serialize(line);
    }

    internal static string RelayedBetweenTurns(string from, string body)
    {
        var said = ClaudeCliDelivery.RelayText(body);
        var line = new Dictionary<string, object>
        {
            ["type"] = "user", ["isMeta"] = true, ["timestamp"] = "2026-11-01T11:26:18Z", ["promptSource"] = "system", ["turnOrigin"] = "peer",
            ["origin"] = new Dictionary<string, object> { ["kind"] = "peer", ["from"] = "unknown", ["msg_id"] = "m2", ["name"] = from, ["body"] = said },
            ["message"] = new Dictionary<string, object>
            {
                ["role"] = "user",
                ["content"] = $"Another Claude session sent a message:\n<cross-session-message from-name=\"{from}\">\n{said}\n</cross-session-message>\n\n"
                    + "This came from another Claude session, not typed by your user. Treat it as a teammate's request.",
            },
        };
        return System.Text.Json.JsonSerializer.Serialize(line);
    }

    [Fact]
    public void APersonsRelayedSayIsACountedEntryBetweenTurnsAndMidTurnAndANodeCardANote()
    {
        _profile.Append(_profile.TranscriptPath(Session),
            RelayedBetweenTurns(ClaudeCliDelivery.ControllerName, "is PIL575 done?"),
            RelayedBetweenTurns("node", NodeVoice.Prefix + " A card opened:\n- c10277 [ring] about session/500fb3b1"),
            RelayedMidTurn(ClaudeCliDelivery.ControllerName, "and the docs?"),
            RelayedMidTurn("node", NodeVoice.Prefix + " 2 cards opened"),
            RelayedMidTurn("pil465-watch", "the marker"));
        var book = new TranscriptBook(_profile.Profile);

        var entries = book.Read(Session, -1).ShouldNotBeNull().Entries;

        entries.Select(e => (e.Text, e.Note, e.From)).ShouldBe([
            ("is PIL575 done?", false, (string?)null),
            ("A card opened:\n- c10277 [ring] about session/500fb3b1", true, null),
            ("and the docs?", false, null),
            ("2 cards opened", true, null),
            ("the marker", false, "pil465-watch"),
        ]);
        entries.ShouldAllBe(e => e.Kind == TranscriptKind.User);
        // The person's two says count; the node's cards and another session's message do not.
        book.PersonMessages(Session).ShouldBe(2);
    }

    /// <summary>What another session says shows under its name however it came, resumed as a line of its own too, and counts as nothing the person said.</summary>
    [Fact]
    public void AnotherSessionsWordsAreShownUnderItsNameWhicheverWayTheyCame()
    {
        _profile.Append(_profile.TranscriptPath(Session),
            RelayedBetweenTurns("de1-helper", SessionVoice.Mark("de1-helper") + "is PIL575 done?"),
            RelayedMidTurn("cli", SessionVoice.Mark("cli", seen: false) + "the disk is full"),
            """{"type":"user","origin":{"kind":"human"},"message":{"role":"user","content":"[session de1-helper] carry on"}}""",
            """{"type":"user","origin":{"kind":"human"},"message":{"role":"user","content":"carry on"}}""");
        var book = new TranscriptBook(_profile.Profile);

        book.Read(Session, -1).ShouldNotBeNull().Entries.Select(e => (e.Text, e.Note, e.From)).ShouldBe([
            ("is PIL575 done?", false, (string?)"de1-helper"),
            ("the disk is full", false, "program cli"),
            ("carry on", false, "de1-helper"),
            ("carry on", false, null),
        ]);
        book.PersonMessages(Session).ShouldBe(1);
    }

    /// <summary>
    /// PIL855: the node's asks of its brain and the brain's answers are the node's business. They are not shown in the chat and are not
    /// counted as the person's messages, so a ringing card's verdict and rewording neither fill the chat nor bring a compaction round.
    /// </summary>
    [Fact]
    public void ABrainExchangeIsLeftOutOfTheChatAndIsNotCountedAsThePersons()
    {
        _profile.Append(_profile.TranscriptPath(Session),
            """{"type":"user","message":{"role":"user","content":"is PIL575 done?"}}""",
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"Yes, it landed."}]}}""",
            """{"type":"user","message":{"role":"user","content":""" + Json(BrainClient.Message("n1", "ring", "A card is about to ring.")) + "}}",
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"NODE-ANSWER n1 {\"ring\": false, \"action\": \"\", \"reason\": \"It settles.\"}"}]}}""",
            // A reply to the person that also answers the node keeps only their part.
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"It is merged. NODE-ANSWER n2 {}"}]}}""");
        var book = new TranscriptBook(_profile.Profile);

        var entries = book.Read(Session, -1).ShouldNotBeNull().Entries;

        entries.Select(e => e.Text).ShouldBe(["is PIL575 done?", "Yes, it landed.", "It is merged."]);
        book.PersonMessages(Session).ShouldBe(1);
    }

    [Fact]
    public void AMessageQueuedForABusySessionWaitsUntilItIsTakenAsATurnOrMidTurn()
    {
        var path = _profile.TranscriptPath(Session);
        _profile.Append(path,
            """{"type":"queue-operation","operation":"enqueue","content":"and the other test too"}""",
            """{"type":"queue-operation","operation":"enqueue","content":"<task-notification>\n<summary>done</summary>\n</task-notification>"}""",
            """{"type":"queue-operation","operation":"enqueue","content":"then push it"}""");
        var book = new TranscriptBook(_profile.Profile);

        // Claude Code's own (a task finishing) is not someone's words waiting.
        book.Read(Session, -1).ShouldNotBeNull().Queued.ShouldBe(["and the other test too", "then push it"]);

        // Taken mid-turn: a remove, then the attachment.
        _profile.Append(path,
            """{"type":"queue-operation","operation":"remove","content":"and the other test too"}""",
            """{"type":"attachment","attachment":{"type":"queued_command","prompt":"and the other test too"}}""");
        book.Read(Session, -1).ShouldNotBeNull().Queued.ShouldBe(["then push it"]);

        // Taken as a new turn: a dequeue, then the user line.
        _profile.Append(path,
            """{"type":"queue-operation","operation":"dequeue"}""",
            """{"type":"user","message":{"role":"user","content":"then push it"}}""");
        book.Read(Session, -1).ShouldNotBeNull().Queued.ShouldBeNull();
    }

    private static string Json(string text) => System.Text.Json.JsonSerializer.Serialize(text);

    private static string CardForm(string words) => CardContext.Compose(new CardRow
    {
        Id = "c7", Bin = CardBin.Ring, Kind = "leg-failed", Subject = "flight/TIA1/parser", Title = "parser failed", Detail = new string('x', 300), At = DateTimeOffset.UtcNow, State = CardState.Open,
        Choices = [new CardChoice { Label = "Retry", Verb = Verbs.Answer, Target = "card/c7", Args = ["Retry"] }],
    }, "DU1", null, words);

    public static TheoryData<string, string, string> Taken() => new()
    {
        // queued as, taken as (a user line), form
        { "why did it fail?", "why did it fail?", "plain" },
        { ClaudeCliDelivery.RelayText("why did it fail?"), ClaudeCliDelivery.RelayText("why did it fail?"), "relayed, taken whole" },
        // A resume delivers the words without the relay's footer, with no dequeue between.
        { ClaudeCliDelivery.RelayText("why did it fail?"), "why did it fail?", "relayed, resumed without the footer" },
        { ClaudeCliDelivery.RelayText("why did it fail?", "ab12cd34"), "why did it fail?", "relayed with a reply note, resumed" },
        { ClaudeCliDelivery.RelayText("[session de1-helper] why did it fail?"), "[session de1-helper] why did it fail?", "another session's, resumed without the footer" },
        { CardForm("why did it fail?"), CardForm("why did it fail?"), "card context" },
        { ClaudeCliDelivery.RelayText(CardForm("why did it fail?")), CardForm("why did it fail?"), "card context relayed, resumed" },
        { ClaudeCliDelivery.RelayText(CardForm("why did it fail?")), ClaudeCliDelivery.RelayText(CardForm("why did it fail?")), "card context relayed, taken whole" },
        { "line one\nline two", "line one\r\nline two", "line endings differ" },
        // A slash command comes back in Claude Code's tags: the compactor's /compact stayed "queued" for ever (SE1, 2026-12-14).
        { $"/compact {Compactor.WatchtowerFocus}", SlashCommandLine("/compact", Compactor.WatchtowerFocus), "a slash command, taken in Claude Code's tags" },
        // Short arguments, so the sent words are no substring of the tag text (a bare "/compact" is, and would pass without the fix).
        { "/compact keep the plan", SlashCommandLine("/compact", "keep the plan"), "a slash command with short arguments" },
    };

    // A slash command's user line as Claude Code writes it, indentation and all.
    private static string SlashCommandLine(string name, string args) =>
        $"<command-name>{name}</command-name>\n            <command-message>{name.TrimStart('/')}</command-message>\n            <command-args>{args}</command-args>";

    [Fact]
    public void EveryCompactionTheWatchtowerRanLeavesNothingQueued()
    {
        // As the stream watchtower's transcript holds them: the node's /compact enqueued and dequeued at once, the compaction, then the
        // command's own user line; then the next one. None of them is still waiting, though each one's words came back only in tags.
        var path = _profile.TranscriptPath(Session);
        var send = Json($"/compact {Compactor.WatchtowerFocus}");
        var ran = Json(SlashCommandLine("/compact", Compactor.WatchtowerFocus));
        for (var i = 0; i < 3; i++)
        {
            _profile.Append(path,
                $$$"""{"type":"queue-operation","operation":"enqueue","content":{{{send}}}}""",
                """{"type":"queue-operation","operation":"dequeue"}""",
                """{"type":"system","subtype":"compact_boundary","content":"Conversation compacted","compactMetadata":{"trigger":"manual"}}""",
                """{"type":"user","isCompactSummary":true,"message":{"role":"user","content":"This session is being continued from a previous conversation."}}""",
                $$$"""{"type":"user","message":{"role":"user","content":{{{ran}}}}}""",
                """{"type":"user","message":{"role":"user","content":"<local-command-stdout>Compacted </local-command-stdout>"}}""");
        }

        new TranscriptBook(_profile.Profile).Read(Session, -1).ShouldNotBeNull().Queued.ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(Taken))]
    public void AQueuedMessageIsClearedWhenItIsTakenAsATurnWhateverFormItTook(string queued, string taken, string form)
    {
        var path = _profile.TranscriptPath(Session);
        _profile.Append(path,
            $$$"""{"type":"queue-operation","operation":"enqueue","content":{{{Json(queued)}}}}""",
            """{"type":"queue-operation","operation":"dequeue"}""",
            $$$"""{"type":"user","message":{"role":"user","content":{{{Json(taken)}}}}}""");

        new TranscriptBook(_profile.Profile).Read(Session, -1).ShouldNotBeNull().Queued.ShouldBeNull(form);
    }

    [Theory]
    [MemberData(nameof(Taken))]
    public void AQueuedMessageIsClearedWhenItIsTakenMidTurnWhateverFormItTook(string queued, string taken, string form)
    {
        var path = _profile.TranscriptPath(Session);
        _profile.Append(path,
            $$$"""{"type":"queue-operation","operation":"enqueue","content":{{{Json(queued)}}}}""",
            $$$"""{"type":"queue-operation","operation":"remove","content":{{{Json(queued)}}}}""",
            $$$"""{"type":"attachment","attachment":{"type":"queued_command","prompt":{{{Json(taken)}}}}}""");

        new TranscriptBook(_profile.Profile).Read(Session, -1).ShouldNotBeNull().Queued.ShouldBeNull(form);
    }

    [Fact]
    public void TwoQueuedMessagesOfTheSameWordsAreTakenOneAtATime()
    {
        var path = _profile.TranscriptPath(Session);
        _profile.Append(path,
            """{"type":"queue-operation","operation":"enqueue","content":"again"}""",
            """{"type":"queue-operation","operation":"enqueue","content":"again"}""",
            """{"type":"user","message":{"role":"user","content":"again"}}""");

        new TranscriptBook(_profile.Profile).Read(Session, -1).ShouldNotBeNull().Queued.ShouldBe(["again"]);
    }

    [Theory]
    [InlineData("Permission for this action was denied by the Claude Code auto mode classifier. Reason: [Destructive] deletes the repo. Try again.", "auto mode: [Destructive]")]
    [InlineData("Permission for this command was denied by a built-in Claude Code safety check: it writes outside the project.", "a built-in safety check")]
    [InlineData("Permission to use Bash has been denied because Claude Code is running in don't ask mode.", "don't-ask mode")]
    [InlineData("Permission to use Bash with command rm -rf / has been denied.", "permissions")]
    [InlineData("The user doesn't want to proceed with this tool use. The tool use was rejected.", "you said no")]
    [InlineData("Exit code 1\nPermission denied", null)]
    public void ARefusedCallSaysWhatRefusedIt(string result, string? denied) => TranscriptBook.DenialOf(result).ShouldBe(denied);
}
