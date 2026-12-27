using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The conversation with the watchtower as one chat feed: across the watchtowers there have been, with a divider where a fresh one began, and what it waits on.</summary>
public sealed partial class WatchtowerChatTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string First = "aaaa0001-0000-4000-8000-000000000001";
    private const string Second = "bbbb0002-0000-4000-8000-000000000002";
    private const string FlightCardId = "PIL1410c3";

    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);

    private readonly TempProfile _profile = new();
    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly FakeWorkers _workers = new();
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-chat-" + Guid.NewGuid().ToString("N"));
    private readonly NodeOptions _options;
    private readonly Watchtower _tower;
    private readonly TranscriptBook _book;
    private readonly WatchtowerChat _chat;

    public WatchtowerChatTests()
    {
        _options = new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1");
        // One open card with a flight-relative id (minting them is a later step), for the refused-answer reading of PIL1486; it has
        // its own kind, so no other test's lookups by kind see it.
        _state = CardSeeds.State(_time, CardSeeds.Card(FlightCardId, Start, kind: "seeded-flight-card", subject: "flight/PIL1410", title: "PIL1410 needs an answer",
            choices: [new CardChoice { Label = "Fix it", Verb = Verbs.Dismiss, Target = "" }]));
        _tower = new Watchtower(_state, _workers, (command, _) => Task.FromResult(_state.Complete(command, null)), _options, _time) { Pilot = "pilot" };
        _book = new TranscriptBook(_profile.Profile);
        _chat = new WatchtowerChat(_tower, _book);
    }

    public void Dispose()
    {
        _profile.Dispose();
        if (Directory.Exists(_data))
        {
            TestDirs.DeleteTree(_data);
        }
    }

    private void Row(string job, string session, SessionState state) =>
        _state.PutSession(new SessionRow
        {
            Id = job,
            SessionId = session,
            Name = "du1-watchtower",
            Kind = SessionKind.Background,
            Cwd = _options.WatchtowerFolder,
            Role = SessionRole.Watchtower,
            ContextTokens = 10_000,
            ContextWindow = 200_000,
            State = state,
            SpendWeighted = 0,
            LastResponseAt = _time.GetUtcNow(),
            StartedAt = _time.GetUtcNow(),
        });

    private static string Said(string who, string text)
    {
        var content = who == "user" ? $"\"{text}\"" : "[{\"type\":\"text\",\"text\":\"" + text + "\"}]";
        return $$"""{"type":"{{who}}","timestamp":"2026-10-20T09:00:00Z","message":{"role":"{{who}}","content":""" + content + "}}";
    }

    /// <summary>Two watchtowers with a conversation each: the first ended, the second running.</summary>
    private async Task TwoWatchtowersAsync()
    {
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Idle);
        _profile.Append(_profile.TranscriptPath(First),
            Said("user", "Let's launch a flight for the sky map"),
            Said("assistant", "On it."));
        _chat.Page(-1);

        _time.Advance(TimeSpan.FromHours(3));
        (await _tower.RestartAsync("its brief changed", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Ended);
        Row("job00002", Second, SessionState.Idle);
        _profile.Append(_profile.TranscriptPath(Second),
            Said("user", "[node] A card opened: c1 rings"),
            Said("assistant", "Handled it."));
    }

    [Fact]
    public async Task FiftyPastGenerationsKeepOnlyTheirTotalsAndAPollParsesAtMostOneReaderPerGeneration()
    {
        const int generations = 50;
        for (var g = 0; g < generations; g++)
        {
            var session = $"{g + 0x20000000:x8}-0000-4000-8000-000000000000";
            (await _tower.RestartAsync($"brief {g}", Ct)).ShouldBeNull();
            Row($"job{g:D5}", session, SessionState.Idle);
            _profile.Append(_profile.TranscriptPath(session), Said("user", $"hello {g}"), Said("assistant", $"hi {g}"));
            _time.Advance(TimeSpan.FromHours(3));
            // Ended once the next watchtower begins.
        }

        var total = 0;
        for (var poll = 0; poll < 10; poll++)
        {
            total = _chat.Page(-1).Total;
        }

        // Fifty transcripts of two entries and the dividers between them.
        total.ShouldBe(generations * 2 + generations - 1);
        // Memory over parses (#2038): a past generation keeps its total and person lines, not its entries, so a page that reaches into one reads its
        // window through the book (capped at 32 readers). A first page spanning all 50 makes at most one reader per generation per poll, never more,
        // and the totals are not parsed again (the first poll makes the rest, two readers for each: freeze, then window).
        _book.ReadersMade.ShouldBeLessThanOrEqualTo(10 * (generations + 1) + generations);
        // What is kept per past generation is its total and person lines (TranscriptBook.Frozen has no entries), one row each.
        _chat.PastKept.ShouldBe(generations - 1);
        typeof(TranscriptBook.Frozen).GetProperty("Entries").ShouldBeNull();
    }

    [Fact]
    public async Task TheFeedRunsAcrossTwoWatchtowersOldestFirstWithADividerWhereTheFreshOneBegan()
    {
        await TwoWatchtowersAsync();

        var page = _chat.Page(-1);

        page.Entries.Select(e => (e.Index, e.Kind, e.Text)).ShouldBe([
            (0, TranscriptKind.User, "Let's launch a flight for the sky map"),
            (1, TranscriptKind.Assistant, "On it."),
            (2, TranscriptKind.Divider, "A fresh watchtower started: its brief changed"),
            (3, TranscriptKind.User, "A card opened: c1 rings"),
            (4, TranscriptKind.Assistant, "Handled it."),
        ]);
        page.Total.ShouldBe(5);
        page.Entries[2].At.ShouldBe(Start.AddHours(3));
    }

    [Fact]
    public async Task AReadAfterAnIndexGivesWhatCameAfterAcrossTheDividerToo()
    {
        await TwoWatchtowersAsync();

        _chat.Page(0).Entries.Select(e => e.Index).ShouldBe([1, 2, 3, 4]);
        _chat.Page(2).Entries.Select(e => (e.Index, e.Text)).ShouldBe([(3, "A card opened: c1 rings"), (4, "Handled it.")]);
        var end = _chat.Page(4);
        end.Entries.ShouldBeEmpty();
        end.Total.ShouldBe(5);

        // The running one says more: the same index carries on.
        _profile.Append(_profile.TranscriptPath(Second), Said("assistant", "Anything else?"));
        _chat.Page(4).Entries.Select(e => (e.Index, e.Text)).ShouldBe([(5, "Anything else?")]);
    }

    private static string SaidWithUuid(string who, string text, string uuid)
    {
        var content = who == "user" ? $"\"{text}\"" : "[{\"type\":\"text\",\"text\":\"" + text + "\"}]";
        return $$"""{"type":"{{who}}","uuid":"{{uuid}}","timestamp":"2026-10-20T09:00:00Z","message":{"role":"{{who}}","content":""" + content + "}}";
    }

    [Fact]
    public async Task EveryEntryKeepsItsIdWhileItsIndexShiftsAsAWindowGrowsAndAFreshWatchtowerStarts()
    {
        const string third = "cccc0003-0000-4000-8000-000000000003";
        await TwoWatchtowersAsync();
        _profile.Append(_profile.TranscriptPath(Second), SaidWithUuid("assistant", "Done with the card.", "u-second-3"));

        var before = _chat.Page(-1).Entries;
        before.Select(e => e.Id).ShouldAllBe(id => !string.IsNullOrEmpty(id));
        before.Select(e => e.Id).Distinct().Count().ShouldBe(before.Length);
        before[2].Id.ShouldBe($"divider:{Second}");
        before[5].Id.ShouldBe($"{Second}:u-second-3:0");
        var idOf = before.ToDictionary(e => e.Text, e => (e.Id, e.Index));

        // An earlier generation's transcript grows (its window changes length), and a third watchtower starts.
        _profile.Append(_profile.TranscriptPath(First), Said("assistant", "Late word from the first."));
        _time.Advance(TimeSpan.FromHours(1));
        (await _tower.RestartAsync("again", Ct)).ShouldBeNull();
        Row("job00002", Second, SessionState.Ended);
        Row("job00003", third, SessionState.Idle);
        _profile.Append(_profile.TranscriptPath(third), Said("user", "[node] Another card"), Said("assistant", "Seen."));

        var after = _chat.Page(-1).Entries;
        after.Select(e => e.Id).ShouldAllBe(id => !string.IsNullOrEmpty(id));
        after.Select(e => e.Id).Distinct().Count().ShouldBe(after.Length);
        after.Single(e => e.Kind == TranscriptKind.Divider && e.Text.Contains("again")).Id.ShouldBe($"divider:{third}");

        var moved = 0;
        foreach (var entry in after.Where(e => idOf.ContainsKey(e.Text)))
        {
            var (id, index) = idOf[entry.Text];
            entry.Id.ShouldBe(id);
            if (entry.Index != index)
            {
                moved++;
            }
        }
        moved.ShouldBeGreaterThan(0);
        after.Select(e => e.Text).ShouldContain("Late word from the first.");
    }

    [Fact]
    public async Task LinesWithoutAUuidThatShareAMessageIdStillGetOneIdEach()
    {
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Idle);
        // One assistant message written as several lines, none with a uuid: the message id alone would name them all alike.
        _profile.Append(_profile.TranscriptPath(First),
            """{"type":"assistant","message":{"id":"m7","role":"assistant","content":[{"type":"text","text":"First part."}]}}""",
            """{"type":"assistant","message":{"id":"m7","role":"assistant","content":[{"type":"text","text":"Second part."}]}}""",
            """{"type":"assistant","message":{"id":"m7","role":"assistant","content":[{"type":"text","text":"Third part."}]}}""");

        var entries = _chat.Page(-1).Entries.Where(e => e.Kind == TranscriptKind.Assistant).ToArray();
        entries.Length.ShouldBe(3);
        entries.Select(e => e.Id).Distinct().Count().ShouldBe(3);

        // Read again, the same entries carry the same ids: a follow keys on them.
        _chat.Page(-1).Entries.Where(e => e.Kind == TranscriptKind.Assistant).Select(e => e.Id).ShouldBe(entries.Select(e => e.Id));
    }

    [Fact]
    public void TheBriefMakesTheChatTheFleetChatPassingWorkOnInTheBackgroundWithLimits()
    {
        var brief = Briefs.WatchtowerRules("du1-watchtower", "pilot", "DU1");

        brief.ShouldContain("the Chat is the fleet chat, held here");
        brief.ShouldContain("mcp__pilot__tell --node <name>");
        brief.ShouldContain("Say at once in the chat that you passed it on, and end your turn");
        brief.ShouldContain("never wait on the answer");
        brief.ShouldContain("post the outcome in the chat");
        brief.ShouldContain("[From the watchtower of node <name>]");
        brief.ShouldContain("A report back to a tell you sent is not a request: post it in the chat");
        brief.ShouldContain("do not answer it, no thanks or acknowledgement tells");
        brief.ShouldContain("Never edit or push another node's plane from here");
    }

    [Fact]
    public async Task TheNodesOwnMessagesAreNotesAndAPersonsAreNot()
    {
        await TwoWatchtowersAsync();

        var entries = _chat.Page(-1).Entries;
        entries.Where(e => e.Kind == TranscriptKind.User).Select(e => (e.Text, e.Note)).ShouldBe([
            ("Let's launch a flight for the sky map", false),
            ("A card opened: c1 rings", true),
        ]);
    }

    [Fact]
    public async Task ACompactionIsANoteAndTheRelaysClosingLineIsLeftOffWhatWasSaid()
    {
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Idle);
        _profile.Append(_profile.TranscriptPath(First),
            """{"type":"user","message":{"role":"user","content":"[node] wake up\n\n""" + ClaudeCliDelivery.RelayNote + "\"}}",
            """{"type":"user","message":{"role":"user","content":"<command-name>/compact</command-name><command-args>keep the leg</command-args>"}}""",
            Said("user", "and what about the docs?"));

        _chat.Page(-1).Entries.Select(e => (e.Text, e.Note)).ShouldBe([("wake up", true), ("/compact keep the leg", true), ("and what about the docs?", false)]);
    }

    private async Task OneWatchtowerAsync()
    {
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Idle);
    }

    private static string Enqueued(string text) => $$$"""{"type":"queue-operation","operation":"enqueue","content":{{{System.Text.Json.JsonSerializer.Serialize(text)}}}}""";

    [Fact]
    public async Task TwoSendsOfTheSameWordsEachGiveTheirEntryItsOwnSendId()
    {
        await OneWatchtowerAsync();
        var sends = new SendLog(_time);
        sends.Record("s1", "ok", Start);
        sends.Record("s2", "ok", Start);
        _profile.Append(_profile.TranscriptPath(First), Said("user", "ok"), Said("assistant", "Done."), Said("user", "ok"));

        var page = new WatchtowerChat(_tower, _book, sends).Page(-1);

        page.Entries.Where(e => e.Kind == TranscriptKind.User).Select(e => e.SendId).ShouldBe(["s1", "s2"]);
        page.Entries.Single(e => e.Kind == TranscriptKind.Assistant).SendId.ShouldBeNull();
    }

    [Fact]
    public async Task ARelayedAndACardContextSendAreStampedToo()
    {
        await OneWatchtowerAsync();
        var sends = new SendLog(_time);
        var card = new CardRow
        {
            Id = "c7", Bin = CardBin.Ring, Kind = "leg-failed", Subject = "flight/TIA1/parser", Title = "parser failed", Detail = "x", At = Start, State = CardState.Open,
            Choices = [new CardChoice { Label = "Retry", Verb = Verbs.Answer, Target = "card/c7", Args = ["Retry"] }],
        };
        var about = CardContext.Compose(card, "DU1", null, "why?");
        sends.Record("relay1", "is it done?", Start);
        sends.Record("card1", about, Start);
        _profile.Append(_profile.TranscriptPath(First),
            Said("user", "is it done?\\n\\n" + ClaudeCliDelivery.RelayNote),
            $$$"""{"type":"user","message":{"role":"user","content":{{{System.Text.Json.JsonSerializer.Serialize(about)}}}}}""");

        new WatchtowerChat(_tower, _book, sends).Page(-1).Entries.Select(e => e.SendId).ShouldBe(["relay1", "card1"]);
    }

    /// <summary>
    /// A send over the entry's text limit is cut by the transcript, and is still the send it was: its entry carries its id, and a card's
    /// keeps the person's words under the cut block. DE1's c20738 had a detail of several thousand characters: "wdwd", typed about it,
    /// was cut off its entry, which then matched no send, so the chat showed the card's block without the words and kept their echo.
    /// </summary>
    [Fact]
    public async Task ASendTheTranscriptCutStillCarriesItsIdAndACardsKeepsThePersonsWords()
    {
        await OneWatchtowerAsync();
        var sends = new SendLog(_time);
        var card = new CardRow
        {
            Id = "c7", Bin = CardBin.Ring, Kind = "pr-fix-capped", Subject = "pr/acme/widgets#7", Title = "three rounds used", At = Start, State = CardState.Open,
            Detail = string.Join('\n', Enumerable.Range(0, 400).Select(i => $"line {i} of the review's findings")),
            Choices = [new CardChoice { Label = "Retry", Verb = Verbs.Answer, Target = "card/c7", Args = ["Retry"] }],
        };
        var about = CardContext.Compose(card, "DU1", null, "wdwd");
        var plain = string.Join(' ', Enumerable.Range(0, 1200).Select(i => $"word{i}"));
        about.Length.ShouldBeGreaterThan(TranscriptPage.TextLimit);
        plain.Length.ShouldBeGreaterThan(TranscriptPage.TextLimit);
        sends.Record("card1", about, Start);
        sends.Record("plain1", plain, Start);
        _profile.Append(_profile.TranscriptPath(First),
            $$$"""{"type":"user","message":{"role":"user","content":{{{System.Text.Json.JsonSerializer.Serialize(about)}}}}}""",
            $$$"""{"type":"user","message":{"role":"user","content":{{{System.Text.Json.JsonSerializer.Serialize(plain)}}}}}""");

        var entries = new WatchtowerChat(_tower, _book, sends).Page(-1).Entries;

        entries.Select(e => e.SendId).ShouldBe(["card1", "plain1"]);
        entries.ShouldAllBe(e => e.Text.Length <= TranscriptPage.TextLimit + 1);
        CardContext.TryParse(entries[0].Text, out var chat).ShouldBeTrue();
        (chat.CardId, chat.Title, chat.Words).ShouldBe(("c7", "three rounds used", "wdwd"));
        entries[0].Text.ShouldContain(CardContext.Cut);
        entries[1].Text.ShouldEndWith("…");
    }

    [Fact]
    public void ACutEntryIsItsSendOnlyByTheSameHeadAndTail()
    {
        WatchtowerChat.IsSend("a b c", "a b c").ShouldBeTrue();
        WatchtowerChat.IsSend("a b c d e", "a b c…").ShouldBeTrue();
        WatchtowerChat.IsSend("a b x d e", "a b c…").ShouldBeFalse();
        WatchtowerChat.IsSend("[pilot card c7] one two three [end of card] why?", "[pilot card c7] one [...] [end of card] why?").ShouldBeTrue();
        // The same card, other words: another send.
        WatchtowerChat.IsSend("[pilot card c7] one two three [end of card] no", "[pilot card c7] one [...] [end of card] why?").ShouldBeFalse();
        WatchtowerChat.IsSend("a b", "a b c").ShouldBeFalse();
    }

    [Fact]
    public async Task ASayRelayedToALiveWatchtowerIsStampedOnceBetweenTurnsAndMidTurn()
    {
        await OneWatchtowerAsync();
        var sends = new SendLog(_time);
        sends.Record("s1", "is it done?", Start);
        sends.Record("s2", "and the docs?", Start);
        _profile.Append(_profile.TranscriptPath(First),
            TranscriptBookTests.RelayedBetweenTurns(ClaudeCliDelivery.ControllerName, "is it done?"),
            TranscriptBookTests.RelayedMidTurn("node", NodeVoice.Prefix + " A card opened"),
            TranscriptBookTests.RelayedMidTurn(ClaudeCliDelivery.ControllerName, "and the docs?"));

        var page = new WatchtowerChat(_tower, _book, sends).Page(-1);

        page.Entries.Select(e => (e.Text, e.SendId)).ShouldBe([("is it done?", "s1"), ("A card opened", (string?)null), ("and the docs?", "s2")]);
    }

    [Fact]
    public async Task AQueuedLineTakesTheSendNoEntryTookAndAStaleOneSharesItsEntrysId()
    {
        await OneWatchtowerAsync();
        var sends = new SendLog(_time);
        sends.Record("s1", "again", Start);
        sends.Record("s2", "again", Start);
        // The first was taken; the second still waits.
        _profile.Append(_profile.TranscriptPath(First), Said("user", "again"), Enqueued("again"));
        var waiting = new WatchtowerChat(_tower, _book, sends).Page(-1);
        waiting.Entries.Single().SendId.ShouldBe("s1");
        waiting.Queued.ShouldBe(["again"]);
        waiting.QueuedIds.ShouldBe(["s2"]);

        // A line that every send of its words has an entry for: the stale line of the oldest, with its id.
        File.WriteAllText(_profile.TranscriptPath(First), "");
        _profile.Append(_profile.TranscriptPath(First), Said("user", "again"), Said("user", "again"), Enqueued("again"));
        var stale = new WatchtowerChat(_tower, new TranscriptBook(_profile.Profile), sends).Page(-1);
        stale.Entries.Select(e => e.SendId).ShouldBe(["s1", "s2"]);
        stale.QueuedIds.ShouldBe(["s1"]);
    }

    [Fact]
    public async Task AnOlderMessageOfTheSameWordsTakesNoLaterSendsId()
    {
        await OneWatchtowerAsync();
        var sends = new SendLog(_time);
        sends.Record("s1", "ok", Start.AddHours(1));
        _profile.Append(_profile.TranscriptPath(First), Said("user", "ok"));

        new WatchtowerChat(_tower, _book, sends).Page(-1).Entries.Single().SendId.ShouldBeNull();
    }

    [Fact]
    public async Task WithNoSendsKeptTheFeedCarriesNoIds()
    {
        await OneWatchtowerAsync();
        _profile.Append(_profile.TranscriptPath(First), Said("user", "ok"), Enqueued("more"));

        var page = _chat.Page(-1);

        page.Entries.Single().SendId.ShouldBeNull();
        page.QueuedIds.ShouldBeNull();
    }

    [Fact]
    public async Task TheFeedSurvivesARestartOfTheNodeWhoseRowsAreGone()
    {
        await TwoWatchtowersAsync();
        _chat.Page(-1).Total.ShouldBe(5);

        // A node started afresh: no session rows, only what the first one kept in its data folder.
        var state = new NodeState(new InMemoryJournal(), _time);
        var tower = new Watchtower(state, _workers, (command, _) => Task.FromResult(state.Complete(command, null)), _options, _time) { Pilot = "pilot" };
        var page = new WatchtowerChat(tower, new TranscriptBook(_profile.Profile)).Page(-1);

        page.Total.ShouldBe(5);
        page.Entries.Select(e => e.Kind).ShouldBe([TranscriptKind.User, TranscriptKind.Assistant, TranscriptKind.Divider, TranscriptKind.User, TranscriptKind.Assistant]);
    }

    [Fact]
    public async Task APastWatchtowersMissingTranscriptIsLookedForAgainOnlyAfterAWhile()
    {
        var chat = new WatchtowerChat(_tower, _book, time: _time);
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Idle);
        _time.Advance(TimeSpan.FromHours(3));
        (await _tower.RestartAsync("its brief changed", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Ended);
        Row("job00002", Second, SessionState.Idle);
        _profile.Append(_profile.TranscriptPath(Second), Said("assistant", "Handled it."));

        // Claude Code deleted the first one's transcript after its cleanup period; each look for it goes through every projects folder.
        chat.Page(-1).Entries.Select(e => e.Text).ShouldBe(["Handled it."]);

        // The next pages do not look for it again (DE1, 2026-11-26: 119 such sessions at every page, a third of a core).
        _profile.Append(_profile.TranscriptPath(First), Said("user", "Let's launch a flight"));
        chat.Page(-1).Entries.Select(e => e.Text).ShouldBe(["Handled it."]);

        _time.Advance(WatchtowerChat.MissingLookAgain);
        chat.Page(-1).Entries.Select(e => e.Text).ShouldBe(["Let's launch a flight", "A fresh watchtower started: its brief changed", "Handled it."]);
    }

    [Fact]
    public async Task TheCurrentWatchtowersTranscriptIsLookedForAtEveryPage()
    {
        var chat = new WatchtowerChat(_tower, _book, time: _time);
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Idle);
        chat.Page(-1).Entries.ShouldBeEmpty();

        // A fresh watchtower's first words show at the next page, not a while later.
        _profile.Append(_profile.TranscriptPath(First), Said("assistant", "On it."));
        chat.Page(-1).Entries.Select(e => e.Text).ShouldBe(["On it."]);
    }

    [Fact]
    public void ARowOfItsNameAnOlderNodeStartedIsAWatchtowerToo()
    {
        // No record kept: only rows, as a node from before the chat left them.
        Row("job00001", First, SessionState.Ended);
        Row("job00002", Second, SessionState.Idle);
        _profile.Append(_profile.TranscriptPath(First), Said("user", "old"));
        _profile.Append(_profile.TranscriptPath(Second), Said("user", "new"));

        _chat.Page(-1).Entries.Select(e => (e.Kind, e.Text)).ShouldBe([
            (TranscriptKind.User, "old"),
            (TranscriptKind.Divider, "A fresh watchtower started"),
            (TranscriptKind.User, "new"),
        ]);
    }

    private const string AskReply = @"Which repo should the flight fly in?\n- tianwen\n- pilot";

    private static string Asked(string id, string reply) =>
        $$$"""{"type":"assistant","message":{"id":"{{{id}}}","role":"assistant","content":[{"type":"text","text":"On it.\n<ask>\n{{{reply}}}\n</ask>"}]}}""";

    [Fact]
    public async Task ItSaysWhetherItIsWorkingAndWhatItHasAskedInAnAskBlockAndNobodyHasAnswered()
    {
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Idle);
        _profile.Append(_profile.TranscriptPath(First),
            Said("user", "launch a flight for the sky map"),
            Asked("m1", AskReply),
            """{"type":"queue-operation","operation":"enqueue","content":"and tell me when it is up"}""");

        var asking = _chat.Page(-1);

        asking.PendingQuestion.ShouldBe("Which repo should the flight fly in?");
        asking.Choices.ShouldBe(["tianwen", "pilot"]);
        asking.Queued.ShouldBe(["and tell me when it is up"]);
        // The reply shows in the feed as what it said and the question, without the block's markup or the choices (they are the buttons).
        asking.Entries.Last().ShouldSatisfyAllConditions(e => e.Kind.ShouldBe(TranscriptKind.Assistant), e => e.Text.ShouldBe("On it.\nWhich repo should the flight fly in?"));

        // A choice's click is a tell: the turn ended on the question, so the row is idle and the tell resumes it, never queues behind a blocked call.
        SessionMessenger.Choose(_state.Sessions().Single(r => r.Id == "job00001"))
            .ShouldBe(SayWays.Resumed);
        _profile.Append(_profile.TranscriptPath(First), Said("user", "pilot"));

        var answered = _chat.Page(-1);
        answered.PendingQuestion.ShouldBeNull();
        answered.Choices.ShouldBeNull();
    }

    private async Task<ChatPage> PageAfter(string reply)
    {
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Idle);
        _profile.Append(_profile.TranscriptPath(First), Asked("m1", reply));
        return _chat.Page(-1);
    }

    [Fact]
    public async Task ChoicesNumberedInlineInOneParagraphAreSeparateChoices()
    {
        var page = await PageAfter(@"SE1 overlaps an open PR. 1. Plan both in parallel. It flies beside it. 2. Connect one of them. The other waits.");

        page.PendingQuestion.ShouldBe("SE1 overlaps an open PR.");
        page.Choices.ShouldBe(["Plan both in parallel. It flies beside it.", "Connect one of them. The other waits."]);
    }

    [Fact]
    public async Task ChoicesNumberedOnTheirOwnLinesAreSeparateChoices()
    {
        var page = await PageAfter(@"Which way?\n1. Go ahead\n2) Hold off");

        page.PendingQuestion.ShouldBe("Which way?");
        page.Choices.ShouldBe(["Go ahead", "Hold off"]);
    }

    [Fact]
    public async Task ANumberInsideASentenceWithNoRunFromOneIsNoChoice()
    {
        var page = await PageAfter(@"Was PR 2. was merged before version 1.2 shipped? Say which.");

        page.PendingQuestion.ShouldBe("Was PR 2. was merged before version 1.2 shipped? Say which.");
        page.Choices.ShouldBeNull();
    }

    [Fact]
    public void TheParserKeepsDashLinesAndLeavesVersionNumbersAlone()
    {
        var (question, choices) = AskChoices.Split("Q?\n- a\n- b");
        question.ShouldBe("Q?");
        choices.ShouldBe(["a", "b"]);
        AskChoices.Split("Version 1.2 is out").Choices.ShouldBeEmpty();
        AskChoices.Split("1. Is this ok?").ShouldBe(("1. Is this ok?", []));
        AskChoices.Split("PR 2. was merged").Choices.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACardTheNodeSaysWhileAQuestionWaitsLeavesItPending()
    {
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Idle);
        _profile.Append(_profile.TranscriptPath(First), Asked("m1", AskReply), Said("user", "[node] A card opened: c1 rings"));

        _chat.Page(-1).PendingQuestion.ShouldBe("Which repo should the flight fly in?");

        // The card resumed the watchtower and it acts on it (a new message id: a tool call, then its words): the question still waits for the person.
        _profile.Append(_profile.TranscriptPath(First),
            """{"type":"assistant","message":{"id":"m2","role":"assistant","content":[{"type":"tool_use","id":"t1","name":"Bash","input":{"command":"pilot cards"}}]}}""",
            """{"type":"assistant","message":{"id":"m2","role":"assistant","content":[{"type":"text","text":"Noted the card."}]}}""");

        var afterTheCard = _chat.Page(-1);
        afterTheCard.PendingQuestion.ShouldBe("Which repo should the flight fly in?");
        afterTheCard.Choices.ShouldBe(["tianwen", "pilot"]);

        // The person saying something is what ends it.
        _profile.Append(_profile.TranscriptPath(First), Said("user", "pilot"));

        var answered = _chat.Page(-1);
        answered.PendingQuestion.ShouldBeNull();
        answered.Choices.ShouldBeNull();
    }

    /// <summary>Another session's words wake the watchtower as a card does: they are no answer to what it asked the person, and what it does about them does not drop the question.</summary>
    [Theory]
    [InlineData("[session de1-helper] pilot")]
    [InlineData("[program cli] pilot")]
    public async Task AnotherSessionsWordsWhileAQuestionWaitsLeaveItPending(string said)
    {
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Idle);
        _profile.Append(_profile.TranscriptPath(First), Asked("m1", AskReply), Said("user", said));
        _chat.Page(-1).PendingQuestion.ShouldBe("Which repo should the flight fly in?");

        _profile.Append(_profile.TranscriptPath(First), """{"type":"assistant","message":{"id":"m2","role":"assistant","content":[{"type":"text","text":"Noted."}]}}""");
        _chat.Page(-1).PendingQuestion.ShouldBe("Which repo should the flight fly in?");

        _profile.Append(_profile.TranscriptPath(First), Said("user", "pilot"));
        _chat.Page(-1).PendingQuestion.ShouldBeNull();
    }

    private static string Taken(string prompt) =>
        $$$"""{"type":"attachment","attachment":{"type":"queued_command","prompt":"{{{prompt}}}"}}""";

    [Fact]
    public async Task APersonsAnswerTakenMidTurnEndsTheQuestionAfterACardResumedTheSession()
    {
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Working);
        _profile.Append(_profile.TranscriptPath(First), Asked("m1", AskReply), Said("user", "[node] A card opened: c1 rings"));
        _chat.Page(-1).PendingQuestion.ShouldBe("Which repo should the flight fly in?");

        // The person clicks a choice while the card's turn is still running: the tell is relayed mid-turn, as an attachment.
        _profile.Append(_profile.TranscriptPath(First), Taken("pilot"));

        var answered = _chat.Page(-1);
        answered.PendingQuestion.ShouldBeNull();
        answered.Choices.ShouldBeNull();
    }

    [Fact]
    public async Task ATaskFinishingOrAHandBackAfterAQuestionLeavesItPending()
    {
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Working);
        _profile.Append(_profile.TranscriptPath(First), Asked("m1", AskReply),
            Taken("<task-notification>build finished</task-notification>"),
            Taken("<agent-message>planner is done</agent-message>"),
            Said("user", "<task-notification>another finished</task-notification>"));

        _chat.Page(-1).PendingQuestion.ShouldBe("Which repo should the flight fly in?");
    }

    [Fact]
    public async Task AQuestionTheSessionMovedOnFromIsNoLongerPending()
    {
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Idle);
        _profile.Append(_profile.TranscriptPath(First), Asked("m1", AskReply));
        _chat.Page(-1).PendingQuestion.ShouldBe("Which repo should the flight fly in?");

        // The person said something else in the chat: that answers or drops the question.
        _profile.Append(_profile.TranscriptPath(First), Said("user", "never mind"));

        _chat.Page(-1).PendingQuestion.ShouldBeNull();
    }

    [Fact]
    public async Task ANewReplyAfterTheQuestionMeansTheSessionMovedOn()
    {
        (await _tower.RestartAsync("first", Ct)).ShouldBeNull();
        Row("job00001", First, SessionState.Working);
        _profile.Append(_profile.TranscriptPath(First), Asked("m1", AskReply),
            """{"type":"assistant","message":{"id":"m2","role":"assistant","content":[{"type":"text","text":"Never mind, I picked tianwen."}]}}""");

        _chat.Page(-1).PendingQuestion.ShouldBeNull();
    }

    [Fact]
    public void TheWatchtowerIsStartedWithoutAskUserQuestionWhichWouldBlockABackgroundSession()
    {
        var args = ClaudeWorkerLauncher.Arguments(new WorkerStart("w", "/r", null, "brief", null, null, RemoteControl: true, DisallowedTools: ["AskUserQuestion"]));

        args.SkipWhile(a => a != "--disallowedTools").Skip(1).First().ShouldBe("AskUserQuestion");
    }

    [Fact]
    public async Task TheRouteServesTheFeedOverTheWire()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var profile = Path.Combine(node.Folder, "claude", "projects", "proj-a");
        Directory.CreateDirectory(profile);
        Directory.CreateDirectory(node.Options.DataFolder);
        File.WriteAllLines(Path.Combine(node.Options.DataFolder, "watchtower-sessions"),
        [
            $"job00001\t{First}\t{Start:O}\tfirst",
            $"job00002\t{Second}\t{Start.AddHours(1):O}\tits brief changed",
        ]);
        File.WriteAllText(Path.Combine(profile, First + ".jsonl"), Said("user", "hello") + "\n" + Said("assistant", "hi") + "\n");
        File.WriteAllText(Path.Combine(profile, Second + ".jsonl"), Said("user", "[node] a card") + "\n");

        var envelope = await node.Client.GetChatAsync(-1, Ct);

        envelope.Success.ShouldBeTrue(envelope.Error);
        var page = envelope.Response.ShouldNotBeNull();
        page.Entries.Select(e => (e.Index, e.Kind, e.Text, e.Note)).ShouldBe([
            (0, TranscriptKind.User, "hello", false),
            (1, TranscriptKind.Assistant, "hi", false),
            (2, TranscriptKind.Divider, "A fresh watchtower started: its brief changed", false),
            (3, TranscriptKind.User, "a card", true),
        ]);
        page.Total.ShouldBe(4);
        page.Working.ShouldBeFalse();
        (await node.Client.GetChatAsync(2, Ct)).Response.ShouldNotBeNull().Entries.Select(e => e.Index).ShouldBe([3]);
    }

    [Fact]
    public void TheBriefSaysOtherNodesAreReadWithNodeAndActedOnThroughTheirWatchtower()
    {
        // DE1's watchtower said it could not read SE1's cards (2026-10-29).
        var brief = Briefs.WatchtowerRules("de1-watchtower", "pilot", "DE1");

        brief.ShouldContain("never say you cannot see another node's flights or cards");
        brief.ShouldContain("`pilot cards --node SE1`");
        brief.ShouldContain("`mcp__pilot__tell --node <name>");
        brief.ShouldContain("Never edit or push another node's plane");
    }

    [Fact]
    public void TheBriefMakesItTheAssistantInTheWindowAnswersInPlainWordsAndLaunchesAFlightInThreeSteps()
    {
        var brief = Briefs.WatchtowerRules("du1-watchtower", "pilot");

        // The person's assistant in the window as well as the fleet's lookout, and the node's own messages told from theirs.
        brief.ShouldContain("you are the controller's assistant in the window too");
        brief.ShouldContain("A message that begins `[node]` is the node's");
        brief.ShouldContain("a reply is a few short lines in plain words");
        // Launching a flight: create-issue, create-flight, plan-flight, said back with links; the planner covers "already flying".
        var issue = brief.IndexOf("`mcp__pilot__issue_create", StringComparison.Ordinal);
        var flight = brief.IndexOf("`mcp__pilot__flight_create <issue number>", StringComparison.Ordinal);
        issue.ShouldBeGreaterThan(0);
        flight.ShouldBeGreaterThan(issue);
        // The create starts the planner itself, so the recipe no longer tells the chat to plan after it.
        brief.ShouldNotContain("`pilot flight plan <code>` starts its planner");
        brief.ShouldContain("starts its planner itself");
        brief.ShouldContain("planner's own overlap check");
        brief.ShouldContain("Say back in a line or two what you made, with links");
        // A leg asked for in the chat comes back as the plan card.
        brief.ShouldContain("\"Plan a leg on <code>: …\"");
        brief.ShouldContain("`mcp__pilot__leg_plan <code> <name> --goal … --done-when …");
        brief.ShouldContain("`mcp__pilot__flight_planned <code> \"<the plan in a line>\"`");
        brief.ShouldContain("plan card comes back");
        // A choice that is theirs is asked as one; what is theirs alone comes back as the Allow card, never silently.
        // The tool blocks a background session, so it is asked in an ask block instead.
        brief.ShouldContain("Never use the AskUserQuestion tool");
        // A choice names what it acts on: "Leave it" after a list of six items left nobody sure which (2026-10-27).
        brief.ShouldContain("Leave PIL338's leg waits-are-said alone for now");
        brief.ShouldContain("<ask>");
        // One choice per `- ` line: numbered or inline choices once left the answer box empty (PIL662).
        brief.ShouldContain("Every choice goes on its own `- ` line: never number them");
        brief.ShouldContain("never run several choices together in one line");
        brief.ShouldContain("Allow card");
        brief.ShouldContain("Never go round it with gh or git directly");
    }

    [Fact]
    public void TheBriefFitsOnACommandLineWhateverCardsAreOpenRingsFirstEachInOneShortLine()
    {
        // 300 open cards each with a 2,000-character detail: whole, they made a 46,000-character brief, and every watchtower
        // started with it died on ENAMETOOLONG (DE1, 2026-10-29).
        var at = new DateTimeOffset(2026, 10, 29, 4, 0, 0, TimeSpan.Zero);
        var detail = new string('x', 2000);
        CardRow Card(int i, CardBin bin) => new() { Id = $"c{i}", Bin = bin, Kind = "stop", Subject = $"flight/PIL{i}", Title = $"PIL{i} needs something " + new string('y', 300), Detail = detail, At = at, State = CardState.Open };
        var cards = Enumerable.Range(1, 290).Select(i => Card(i, CardBin.ForYou)).Concat(Enumerable.Range(291, 10).Select(i => Card(i, CardBin.Ring))).ToList();

        var brief = Briefs.Watchtower("de1-watchtower", [], [], cards, "pilot", machine: "DE1");

        brief.Length.ShouldBeLessThan(Briefs.MaxWatchtowerBrief + 200);
        brief.ShouldNotContain(detail);
        // The rings first, though they were opened last, and the rest named by count with where to read them.
        // Only a few cards are listed (Briefs.MaxCardsListed), so with ten rings open the rings take every line and no "for you" card is listed.
        brief.ShouldContain("- c291 [ring]");
        brief.ShouldNotContain("[for you]");
        brief.ShouldMatch(@"- and \d+ more: `pilot cards` lists them\.");
        // One line a card, its title cut short.
        brief.ReplaceLineEndings("\n").Split('\n').Where(l => l.StartsWith("- c", StringComparison.Ordinal)).ShouldAllBe(l => l.Length < 260);
    }

    [Fact]
    public void TheBriefGivesTheWatchtowerAFixerThroughItsOwnCliAndLeavesWhatTheNodeRefusesToThePerson()
    {
        var brief = Briefs.WatchtowerRules("de1-watchtower", "C:/p/pilot.exe --node-socket s", "DE1");

        // Its own CLI, as every other command of the brief, never a bare pilot.
        brief.ShouldContain("`mcp__pilot__review_fix <owner/repo#n>`");
        // And the fixer is among what it may do.
        brief.ShouldContain("start a fixer on a PR outside a flight whose review asked for changes (`mcp__pilot__review_fix <owner/repo#n>`)");
        brief.ShouldContain("The node refuses it past its third round, on a design question with no answer yet and on another author's PR not yet given Fix it");
        // Nothing promised that the node refuses it: a design question and a capped flight stay the person's unless they ask
        // for it in the chat (#473).
        brief.ShouldContain("is the person's unless they ask for it in the chat: say so on the card and leave it to them.");
    }

    [Fact]
    public void The_watchtower_brief_says_to_verify_a_failed_leg_first()
    {
        var brief = Briefs.WatchtowerRules("de1-watchtower", "pilot", "DE1");

        brief.ShouldContain("On a leg-failed card, run `mcp__pilot__leg_finish verified --leg <code>/<leg>` for that leg first");
    }

    [Fact]
    public async Task APromptAndAQuestionEachRaiseACardWhoseButtonsAnswerThemAndTheCardClosesOnTheChatsAnswer()
    {
        var process = await StreamIdleAsync();
        var chat = StreamChat();
        chat.Page(-1).Asks.ShouldBeNull();

        process.Emit(CanUse("p1", "Bash", """{"command":"git push origin main"}"""));
        process.Emit(CanUse("q1", "AskUserQuestion", RepoQuestion));
        await UntilAsync(() => chat.Page(-1).Asks is { Length: 2 } && _state.Cards(openOnly: true).Count(c => c.Kind == "watchtower-ask") == 2, "both asks on the page, and their cards");

        var page = chat.Page(-1);
        var prompt = page.Asks.ShouldNotBeNull()[0];
        (prompt.Id, prompt.Tool, prompt.Summary).ShouldBe(("p1", "Bash", "run: git push origin main (Bash)"));
        prompt.Input.ShouldNotBeNull().ShouldContain("git push origin main");
        prompt.Questions.ShouldBeNull();
        var question = page.Asks[1];
        question.Questions.ShouldNotBeNull().ShouldHaveSingleItem().Options.Select(o => o.Label).ShouldBe(["tianwen", "pilot"]);
        question.Summary.ShouldBe("Which repo?");

        // Each is a card in For you, one each, whose buttons answer it.
        var cards = _state.Cards(openOnly: true).Where(c => c.Kind == "watchtower-ask").OrderBy(c => c.Id, StringComparer.Ordinal).ToArray();
        cards.Length.ShouldBe(2);
        cards.ShouldAllBe(c => c.Bin == CardBin.ForYou);
        var promptCard = cards.Single(c => c.Subject == Watchtower.AskSubject("p1"));
        promptCard.Title.ShouldBe("The watchtower asks leave to run: git push origin main (Bash)");
        promptCard.Choices.Select(c => (c.Label, c.Verb, c.Target)).ShouldBe([("Allow once", Verbs.AnswerAsk, "watchtower"), ("Always allow", Verbs.AnswerAsk, "watchtower"), ("Deny it", Verbs.AnswerAsk, "watchtower")]);
        promptCard.Choices.Select(c => c.Args).ShouldBe([["p1", "allow"], ["p1", "always"], ["p1", "deny"]]);
        var questionCard = cards.Single(c => c.Subject == Watchtower.AskSubject("q1"));
        questionCard.Title.ShouldBe("The watchtower asks you: Which repo?");
        questionCard.Choices.Select(c => c.Label).ShouldBe(["tianwen", "pilot", Watchtower.DeclineLabel]);
        JsonDocument.Parse(questionCard.Choices[1].Args[2]).RootElement.GetProperty("Which repo?").GetString().ShouldBe("pilot");

        // The chat answers the prompt: written once, the card closes, the page no longer lists it.
        (await _tower.AnswerAskAsync(["p1", "allow"], Ct)).ShouldBeNull();
        var written = ResponsesTo(process, "p1").ShouldHaveSingleItem();
        JsonDocument.Parse(written).RootElement.GetProperty("response").GetProperty("response").GetProperty("behavior").GetString().ShouldBe("allow");
        _state.Cards().Single(c => c.Id == promptCard.Id).State.ShouldBe(CardState.Closed);
        _state.Cards().Single(c => c.Id == promptCard.Id).Outcome.ShouldBe("allowed");
        chat.Page(-1).Asks.ShouldNotBeNull().ShouldHaveSingleItem().Id.ShouldBe("q1");

        // A second answer, by the card's own choice or the chat's, is refused and writes nothing more.
        (await _tower.AnswerAskAsync(promptCard.Choices[0].Args, Ct)).ShouldNotBeNull().ShouldContain("not waiting");
        (await _tower.AnswerAskAsync(["p1", "deny", "too late"], Ct)).ShouldNotBeNull();
        ResponsesTo(process, "p1").Length.ShouldBe(1);

        // The card's button answers the question the same way, and its card closes with what was chosen.
        (await _tower.AnswerAskAsync(questionCard.Choices[1].Args, Ct)).ShouldBeNull();
        var answered = JsonDocument.Parse(ResponsesTo(process, "q1").ShouldHaveSingleItem()).RootElement.GetProperty("response").GetProperty("response");
        answered.GetProperty("updatedInput").GetProperty("answers").GetProperty("Which repo?").GetString().ShouldBe("pilot");
        _state.Cards().Single(c => c.Id == questionCard.Id).Outcome.ShouldNotBeNull().ShouldStartWith("answered:");
        chat.Page(-1).Asks.ShouldBeNull();
    }
}
