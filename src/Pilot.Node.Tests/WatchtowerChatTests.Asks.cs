using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What the stream watchtower waits on the person for (PIL855), over a fake claude process: each permission prompt and question is on the
/// chat page, is a card in For you whose buttons answer it, is answered once whichever the person uses, and a safe tool is answered by the node.
/// </summary>
public sealed partial class WatchtowerChatTests
{
    private static string CanUse(string id, string tool, string input) =>
        $$$"""{"type":"control_request","request_id":"{{{id}}}","request":{"subtype":"can_use_tool","tool_name":"{{{tool}}}","input":{{{input}}},"tool_use_id":"toolu_{{{id}}}"}}""";

    private const string RepoQuestion =
        """{"questions":[{"question":"Which repo?","header":"Repo","multiSelect":false,"options":[{"label":"tianwen","description":"the sky"},{"label":"pilot","description":"this one"}]}]}""";

    private const string ManyQuestion =
        """{"questions":[{"question":"Which flights?","header":"Flights","multiSelect":true,"options":[{"label":"PIL1","description":"a"},{"label":"PIL2","description":"b"}]}]}""";

    private static string[] ResponsesTo(WatchtowerStreamTests.FakeProcess process, string id) =>
        [.. process.Lines.Where(l => l.Contains("control_response") && JsonDocument.Parse(l).RootElement.GetProperty("response").GetProperty("request_id").GetString() == id)];

    [Fact]
    public async Task AMultiSelectQuestionIsAnsweredInTheChatWithSeveralLabelsAndItsCardOffersOnlyToDecline()
    {
        var process = await StreamIdleAsync();
        process.Emit(CanUse("m1", "AskUserQuestion", ManyQuestion));
        await UntilAsync(() => StreamChat().Page(-1).Asks is { Length: 1 }, "the question");

        // The page lists the ask as the session has it; its card is raised by the node's handler a moment later.
        await UntilAsync(() => _state.Cards(openOnly: true).Any(c => c.Kind == "watchtower-ask"), "the ask's card");
        var card = _state.Cards(openOnly: true).Single(c => c.Kind == "watchtower-ask");
        card.Choices.Select(c => c.Label).ShouldBe([Watchtower.DeclineLabel]);
        card.Detail.ShouldNotBeNull().ShouldContain("answer it in the chat");
        StreamChat().Page(-1).Asks.ShouldNotBeNull()[0].Questions.ShouldNotBeNull()[0].MultiSelect.ShouldBeTrue();

        // An answer with an array of labels is several, joined by a comma; one that is no JSON object is refused and the ask stays.
        (await _tower.AnswerAskAsync(["m1", "answer", "not json"], Ct)).ShouldNotBeNull();
        StreamChat().Page(-1).Asks.ShouldNotBeNull();
        (await _tower.AnswerAskAsync(["m1", "answer", """{"Which flights?":["PIL1","PIL2"]}"""], Ct)).ShouldBeNull();

        JsonDocument.Parse(ResponsesTo(process, "m1").Single()).RootElement.GetProperty("response").GetProperty("response").GetProperty("updatedInput")
            .GetProperty("answers").GetProperty("Which flights?").GetString().ShouldBe("PIL1, PIL2");
    }

    [Fact]
    public async Task ADeclinedQuestionAndAnAskTheProcessCallsOffCloseTheirCardsAndAToolInsideTheWatchtowersFolderIsAnsweredByTheNode()
    {
        var process = await StreamIdleAsync();
        var inside = Path.Combine(_options.WatchtowerFolder, "notes.md").Replace("\\", "\\\\");

        process.Emit(CanUse("safe", "Read", $$"""{"file_path":"{{inside}}"}"""));
        await UntilAsync(() => ResponsesTo(process, "safe").Length == 1, "the node's own answer to a read inside its folder");
        StreamChat().Page(-1).Asks.ShouldBeNull();
        _state.Cards(openOnly: true).Where(c => c.Kind == "watchtower-ask").ShouldBeEmpty();

        // The same read outside it is a prompt for the person.
        process.Emit(CanUse("outside", "Read", """{"file_path":"/somewhere/else.md"}"""));
        process.Emit(CanUse("q2", "AskUserQuestion", RepoQuestion));
        await UntilAsync(() => StreamChat().Page(-1).Asks is { Length: 2 } && _state.Cards(openOnly: true).Count(c => c.Kind == "watchtower-ask") == 2, "the prompt and the question, and their cards");
        (await _tower.AnswerAskAsync(["q2", "deny"], Ct)).ShouldBeNull();
        JsonDocument.Parse(ResponsesTo(process, "q2").Single()).RootElement.GetProperty("response").GetProperty("response").GetProperty("behavior").GetString().ShouldBe("deny");

        // The turn ends with the prompt unanswered: claude waits on nothing now, so its card goes too.
        process.Emit(ResultLine);
        // The session clears its asks under its lock and then raises the change the chat closes the cards on: waited for both, as a client
        // can read the asks gone a moment before their cards close (pilot #1474: a hosted runner asserted the card in that moment).
        await UntilAsync(() => StreamChat().Page(-1).Asks is null && !_state.Cards(openOnly: true).Any(c => c.Kind == "watchtower-ask"),
            "the unanswered prompt to be called off and its card closed");
        _state.Cards().Single(c => c.Subject == Watchtower.AskSubject("outside")).Outcome.ShouldBe("cancelled");
    }

    /// <summary>The card of a permission prompt carries the whole command it allows: nothing past 1,500 characters is cut (PIL855's review).</summary>
    [Fact]
    public async Task APromptsCardCarriesTheWholeCommandItAllows()
    {
        var process = await StreamIdleAsync();
        var command = "echo " + new string('x', 2000) + " TAIL";
        process.Emit(CanUse("big", "Bash", JsonSerializer.Serialize(new { command })));
        await UntilAsync(() => _state.Cards(openOnly: true).Any(c => c.Subject == Watchtower.AskSubject("big")), "its card");

        _state.Cards(openOnly: true).Single(c => c.Subject == Watchtower.AskSubject("big")).Detail.ShouldNotBeNull().ShouldContain(" TAIL");
    }

    /// <summary>
    /// PIL855's review: an ask nobody answers leaves the watchtower blocked with nothing else to show it. Its card waits in For you while
    /// the person may be at the chat, and rings once the wait passes the ring time, as any session waiting on them does.
    /// </summary>
    [Fact]
    public async Task AnAskNobodyAnswersRingsOnceItHasWaitedPastTheRingTime()
    {
        var process = await StreamIdleAsync();
        process.Emit(CanUse("long", "Read", """{"file_path":"/somewhere/else.md"}"""));
        await UntilAsync(() => _state.Cards(openOnly: true).Any(c => c.Subject == Watchtower.AskSubject("long")), "its card");

        _time.Advance(TimeSpan.FromMinutes(5));
        await _tower.LookAsync(Ct);
        _state.Cards(openOnly: true).Single(c => c.Subject == Watchtower.AskSubject("long")).Bin.ShouldBe(CardBin.ForYou);

        _time.Advance(_tower.AskRingAfter);
        await _tower.LookAsync(Ct);
        var card = _state.Cards(openOnly: true).Single(c => c.Subject == Watchtower.AskSubject("long"));
        card.Bin.ShouldBe(CardBin.Ring);
        card.Detail.ShouldNotBeNull().ShouldStartWith("It has waited on you for over");
    }

    // Claude Code's dialog writes a prefix as "git push *"; "git push:*" is its other spelling.
    private static string CanUseBash(string id, string command, string? suggestedPrefix = null, string ending = " *") =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "control_request",
            ["request_id"] = id,
            ["request"] = new Dictionary<string, object?>
            {
                ["subtype"] = "can_use_tool",
                ["tool_name"] = "Bash",
                ["input"] = new { command },
                ["tool_use_id"] = "toolu_" + id,
                ["permission_suggestions"] = suggestedPrefix is null ? Array.Empty<object>()
                    : [new { type = "addRules", behavior = "allow", destination = "localSettings", rules = new[] { new { toolName = "Bash", ruleContent = suggestedPrefix + ending } } }],
            },
        });

    private static string BehaviourOf(string line) =>
        JsonDocument.Parse(line).RootElement.GetProperty("response").GetProperty("response").GetProperty("behavior").GetString() ?? "";

    private async Task<WatchtowerStreamTests.FakeProcess> AskedAsync(string id, string command, string? suggestedPrefix = null, string ending = " *")
    {
        var process = await StreamIdleAsync();
        process.Emit(CanUseBash(id, command, suggestedPrefix, ending));
        await UntilAsync(() => _state.Cards(openOnly: true).Any(c => c.Subject == Watchtower.AskSubject(id)), "its card");
        return process;
    }

    [Fact]
    public async Task AllowOnceAnswersThatCallOnlyAndTheSameCallAsksAgain()
    {
        var process = await AskedAsync("p1", "git push origin main", "git push");
        var card = _state.Cards(openOnly: true).Single(c => c.Subject == Watchtower.AskSubject("p1"));
        card.Choices.Select(c => c.Label).ShouldBe(["Allow once", "Always allow", "Deny it"]);
        card.Detail.ShouldNotBeNull().ShouldContain("run commands starting git push (Bash)");

        (await _tower.AnswerAskAsync(["p1", "allow"], Ct)).ShouldBeNull();
        BehaviourOf(ResponsesTo(process, "p1").Single()).ShouldBe("allow");
        File.Exists(_tower.AllowedFile).ShouldBeFalse();

        process.Emit(CanUseBash("p2", "git push origin main", "git push"));
        await UntilAsync(() => StreamChat().Page(-1).Asks is { Length: 1 }, "the same call asking again");
        ResponsesTo(process, "p2").ShouldBeEmpty();
    }

    [Theory]
    [InlineData(" *")]
    [InlineData(":*")]
    public async Task AlwaysWritesOneAllowKeepsTheRuleInTheFileAndTheNextMatchingCallIsAnsweredByTheNodeAlone(string ending)
    {
        var process = await AskedAsync("p1", "git push origin main", "git push", ending);

        (await _tower.AnswerAskAsync(["p1", "always"], Ct)).ShouldBeNull();
        BehaviourOf(ResponsesTo(process, "p1").Single()).ShouldBe("allow");
        _state.Cards().Single(c => c.Subject == Watchtower.AskSubject("p1")).Outcome.ShouldBe("always allowed: run commands starting git push (Bash)");
        var stored = JsonDocument.Parse(await File.ReadAllTextAsync(_tower.AllowedFile, Ct)).RootElement.GetProperty("rules");
        stored.GetArrayLength().ShouldBe(1);
        stored[0].GetProperty("value").GetString().ShouldBe("git push");

        // The next matching call is answered by the node: on no page, on no card.
        process.Emit(CanUseBash("p2", "git push origin feature", "git push", ending));
        await UntilAsync(() => ResponsesTo(process, "p2").Length == 1, "the node's own answer");
        BehaviourOf(ResponsesTo(process, "p2").Single()).ShouldBe("allow");
        StreamChat().Page(-1).Asks.ShouldBeNull();
        _state.Cards(openOnly: true).Where(c => c.Kind == "watchtower-ask").ShouldBeEmpty();

        // A command that does not match, and a compound one that starts as it does, still ask.
        process.Emit(CanUseBash("p3", "git reset --hard"));
        process.Emit(CanUseBash("p4", "git push origin main; rm -rf x", "git push"));
        await UntilAsync(() => StreamChat().Page(-1).Asks is { Length: 2 } && _state.Cards(openOnly: true).Count(c => c.Kind == "watchtower-ask") == 2, "both asking");
        ResponsesTo(process, "p3").ShouldBeEmpty();
        ResponsesTo(process, "p4").ShouldBeEmpty();
    }

    /// <summary>A pattern with a star inside it is not the start of a command: the whole line is kept.</summary>
    [Fact]
    public async Task ASuggestedPatternWithAStarInsideItIsNotReadAsAPrefix()
    {
        await AskedAsync("p1", "git -C x push", "git * push");

        StreamChat().Page(-1).Asks.ShouldNotBeNull().Single().AlwaysSays.ShouldBe("run: git -C x push (Bash)");
    }

    [Fact]
    public async Task AlwaysWhoseRuleCannotBeWrittenAllowsTheCallOnceAndSaysTheRuleWasNotKept()
    {
        // A folder where the copy beside the rules file would be written: that write fails at once, on any OS.
        Directory.CreateDirectory(_tower.AllowedFile + ".new");
        var process = await AskedAsync("p1", "git push origin main", "git push");

        (await _tower.AnswerAskAsync(["p1", "always"], Ct)).ShouldNotBeNull().ShouldStartWith("the call was allowed once, but the rule was not kept");

        BehaviourOf(ResponsesTo(process, "p1").Single()).ShouldBe("allow");
        var page = StreamChat().Page(-1);
        page.Allowed.ShouldBeNull();
        page.Asks.ShouldBeNull();
        var said = page.Answered.ShouldNotBeNull().Single().Outcome;
        said.ShouldStartWith(ChatAnswer.RuleNotKept);
        said.ShouldContain(_tower.AllowedFile);
        _state.Cards().Single(c => c.Subject == Watchtower.AskSubject("p1")).Outcome.ShouldBe(said);

        process.Emit(CanUseBash("p2", "git push origin main", "git push"));
        await UntilAsync(() => StreamChat().Page(-1).Asks is { Length: 1 }, "the same call asking again");
    }

    [Fact]
    public async Task DenyRefusesTheCallAndKeepsNoRule()
    {
        var process = await AskedAsync("p1", "git push origin main", "git push");

        (await _tower.AnswerAskAsync(["p1", "deny", "not now"], Ct)).ShouldBeNull();
        BehaviourOf(ResponsesTo(process, "p1").Single()).ShouldBe("deny");
        File.Exists(_tower.AllowedFile).ShouldBeFalse();
    }

    [Fact]
    public async Task AlwaysOnAQuestionIsRefusedWithNothingWrittenAndASecondAnswerIsRefused()
    {
        var process = await StreamIdleAsync();
        process.Emit(CanUse("q1", "AskUserQuestion", RepoQuestion));
        await UntilAsync(() => StreamChat().Page(-1).Asks is { Length: 1 }, "the question");

        (await _tower.AnswerAskAsync(["q1", "always"], Ct)).ShouldBe("a question is answered, not always allowed");
        ResponsesTo(process, "q1").ShouldBeEmpty();
        File.Exists(_tower.AllowedFile).ShouldBeFalse();
        StreamChat().Page(-1).Asks.ShouldNotBeNull();

        process.Emit(CanUseBash("p1", "dotnet --info"));
        await UntilAsync(() => _state.Cards(openOnly: true).Any(c => c.Subject == Watchtower.AskSubject("p1")), "the prompt's card");
        (await _tower.AnswerAskAsync(["p1", "always"], Ct)).ShouldBeNull();
        (await _tower.AnswerAskAsync(["p1", "always"], Ct)).ShouldNotBeNull();
        (await _tower.AnswerAskAsync(["p1", "allow"], Ct)).ShouldNotBeNull();
        ResponsesTo(process, "p1").Length.ShouldBe(1);
        JsonDocument.Parse(await File.ReadAllTextAsync(_tower.AllowedFile, Ct)).RootElement.GetProperty("rules").GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task ThePageCarriesTheRulesWhereTheyAreKeptWhatAlwaysWouldKeepAndAnAnsweredLineForEachChoice()
    {
        var process = await AskedAsync("p1", "git push origin main", "git push");
        var chat = StreamChat();

        // Before any rule: nothing kept, the file's place said, and the prompt says what Always allow would keep.
        var first = chat.Page(-1);
        first.Allowed.ShouldBeNull();
        first.AllowedKeptIn.ShouldNotBeNull().ShouldContain(_tower.AllowedFile);
        first.AllowedKeptIn.ShouldContain("for its watchtower only");
        first.Asks.ShouldNotBeNull().Single().AlwaysSays.ShouldBe("run commands starting git push (Bash)");
        first.Answered.ShouldBeNull();

        (await _tower.AnswerAskAsync(["p1", "always"], Ct)).ShouldBeNull();
        process.Emit(CanUseBash("p2", "git push origin feature", "git push"));
        await UntilAsync(() => ResponsesTo(process, "p2").Length == 1, "the kept rule's own answer");
        process.Emit(CanUseBash("p3", "dotnet --info"));
        await UntilAsync(() => chat.Page(-1).Asks is { Length: 1 }, "an unmatched call asking");
        (await _tower.AnswerAskAsync(["p3", "allow"], Ct)).ShouldBeNull();
        process.Emit(CanUseBash("p4", "dotnet --list-sdks"));
        await UntilAsync(() => chat.Page(-1).Asks is { Length: 1 }, "a second unmatched call asking");
        (await _tower.AnswerAskAsync(["p4", "deny", "not now"], Ct)).ShouldBeNull();
        process.Emit(CanUseBash("p5", "dotnet --version"));
        await UntilAsync(() => chat.Page(-1).Asks is { Length: 1 }, "a third unmatched call asking");
        process.Emit(ResultLine);
        await UntilAsync(() => chat.Page(-1).Asks is null, "the turn ending and calling p5 off");
        // The ask leaves the pending list before its change is delivered and ledgered, so wait for the answered line itself.
        await UntilAsync(() => chat.Page(-1).Answered is { } lines && lines.Any(a => a.Id == "p5"), "p5's cancelled line");

        var page = chat.Page(-1);
        var rule = page.Allowed.ShouldNotBeNull().Single();
        rule.Says.ShouldBe("run commands starting git push (Bash)");
        rule.Rule.ShouldBe("git push");
        rule.Tool.ShouldBe("Bash");
        page.Answered.ShouldNotBeNull().Select(a => (a.Id, a.Outcome)).ShouldBe([
            ("p1", "always allowed: run commands starting git push (Bash)"),
            ("p2", "allowed by a kept rule: run commands starting git push (Bash)"),
            ("p3", "allowed"),
            ("p4", "denied: not now"),
            ("p5", "cancelled"),
        ]);
        page.Answered.ShouldAllBe(a => a.Summary.Length > 0);
    }

    [Fact]
    public async Task RevokingARuleDropsItFromThePageAndTheFileAndTheSameCallAsksAgain()
    {
        var process = await AskedAsync("p1", "git push origin main", "git push");
        (await _tower.AnswerAskAsync(["p1", "always"], Ct)).ShouldBeNull();
        var id = StreamChat().Page(-1).Allowed.ShouldNotBeNull().Single().Id;

        // An unknown id is refused naming the kept ones; the rule stays.
        (await _tower.RevokeAllowAsync(["nope"], Ct)).ShouldNotBeNull().ShouldContain($"{id} (run commands starting git push (Bash))");
        (await _tower.RevokeAllowAsync([], Ct)).ShouldNotBeNull();
        StreamChat().Page(-1).Allowed.ShouldNotBeNull();

        (await _tower.RevokeAllowAsync([id], Ct)).ShouldBeNull();
        StreamChat().Page(-1).Allowed.ShouldBeNull();
        JsonDocument.Parse(await File.ReadAllTextAsync(_tower.AllowedFile, Ct)).RootElement.GetProperty("rules").GetArrayLength().ShouldBe(0);

        process.Emit(CanUseBash("p2", "git push origin feature", "git push"));
        await UntilAsync(() => StreamChat().Page(-1).Asks is { Length: 1 }, "the same call asking again");
        ResponsesTo(process, "p2").ShouldBeEmpty();
    }
}
