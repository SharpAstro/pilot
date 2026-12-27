using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A reboot made ready (#916, <see cref="RebootPrep"/>): maintenance mode, each live session the node started told once to save its
/// state, a file arriving ending its session, a silent one ended at the bound with the node's own file, ready only when all are in,
/// and cancel and done leaving maintenance mode. In memory, on a clock the test moves; the files go in the test run's temp folder.
/// </summary>
public sealed class RebootPrepTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset At = new(2026, 11, 9, 19, 12, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(At);
    private readonly NodeState _state;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "reboot-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<(string Id, string Text)> _said = [];
    private readonly List<(string Id, string Why)> _ended = [];
    private readonly List<bool> _maintenance = [];

    public RebootPrepTests() => _state = new NodeState(new InMemoryJournal(), _time);

    private RebootPrep Prep() => new(_state, _time, _folder)
    {
        Say = (id, text, _) => { _said.Add((id, text)); return Task.FromResult(true); },
        End = (id, why, _) => { _ended.Add((id, why)); return Task.CompletedTask; },
        SetMaintenance = _maintenance.Add,
    };

    private void Session(string id, string name, SessionRole role, string? flight, string? startReason, SessionKind kind = SessionKind.Background, SessionState state = SessionState.Working) =>
        _state.PutSession(new SessionRow
        {
            Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = kind, Cwd = ".", Role = role, ContextTokens = 0, ContextWindow = 200_000,
            State = state, SpendWeighted = 0, StartedAt = At.AddHours(-1), StartReason = startReason, Flight = flight,
        });

    private void ThreeSessions()
    {
        Session("w1", "se1-pil895-teardown", SessionRole.Worker, "PIL895", SessionStartReasons.LegLaunch);
        Session("f1", "se1-fix-pilot-887", SessionRole.AdHoc, null, SessionStartReasons.PrFix);
        Session("t1", "se1-watchtower", SessionRole.Watchtower, null, "watchtower start");
        // Not the node's: a person's interactive session, an ended one.
        Session("p1", "se1-pilot-be", SessionRole.AdHoc, null, null, SessionKind.Interactive);
        Session("e1", "se1-old", SessionRole.Worker, "PIL1", SessionStartReasons.LegLaunch, state: SessionState.Ended);
    }

    /// <summary>PIL1008: a PR fixer is its own role, so it is a node session by role whether or not its row carries a start reason (it was ad hoc, counted by the reason).</summary>
    [Fact]
    public async Task AFixerRowIsToldToSaveByItsRoleAloneAndAPersonsAdHocBackgroundSessionIsNot()
    {
        Session("f2", "se1-fix-pilot-900", SessionRole.Fixer, null, null);
        Session("a1", "a-persons-own", SessionRole.AdHoc, null, null);

        await Prep().RequestAsync("seb", "kernel update", Ct);

        _said.Select(s => s.Id).ShouldBe(["f2"]);
    }

    [Fact]
    public async Task ARequestTurnsMaintenanceOnAndTellsEachLiveNodeSessionOnce()
    {
        ThreeSessions();
        var prep = Prep();

        await prep.RequestAsync("seb", "kernel paged pool leak", Ct);
        await prep.RequestAsync("seb", "asked twice", Ct);

        _maintenance.ShouldBe([true]);
        _said.Select(s => s.Id).Order().ShouldBe(["f1", "t1", "w1"]);
        _said.Single(s => s.Id == "w1").Text.ShouldContain(Path.Combine(_folder, $"flight-PIL895-reboot-{RebootPrep.Stamp(At)}.md"));
        _said.Single(s => s.Id == "t1").Text.ShouldContain("watchtower-reboot-");
        _said.ShouldAllBe(s => s.Text.Contains("commit and push") && s.Text.Contains("the exact next step"));
        prep.Ready.ShouldBeFalse();
        prep.Status().ShouldStartWith("Preparing to reboot");
        _state.Cards().ShouldContain(c => c.Kind == RebootPrep.Kind && c.Title.StartsWith("Preparing to reboot: 3 sessions"));
    }

    [Fact]
    public async Task AFileArrivingEndsItsSessionAndTheReadyCardComesOnlyWhenAllAreIn()
    {
        ThreeSessions();
        // A file counts once its session's turn is over: each session wrote its file and ended its turn.
        foreach (var live in _state.Sessions().Where(s => s.State == SessionState.Working))
        {
            _state.PutSession(live with { State = SessionState.Idle });
        }
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);

        foreach (var expected in prep.Sessions.Take(2))
        {
            File.WriteAllText(expected.File, "# state");
        }
        await prep.TickAsync(Ct);

        _ended.Count.ShouldBe(2);
        prep.Ready.ShouldBeFalse();
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == RebootPrep.ReadyKind);

        File.WriteAllText(prep.Sessions.Single(e => e.Outcome is null).File, "# state");
        await prep.TickAsync(Ct);

        prep.Ready.ShouldBeTrue();
        _ended.Count.ShouldBe(3);
        var ready = _state.Cards(openOnly: true).Single(c => c.Kind == RebootPrep.ReadyKind);
        ready.Title.ShouldBe("Ready to reboot: every session's state is saved");
        // The golden card (#797): reboot is the first line's action; the one button is what the node can do, calling it off.
        ready.Summary.ShouldBe("Reboot the machine now; once it is back, run mcp__pilot__node_reboot_done and each flight resumes from its file.");
        ready.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([("Cancel reboot", Verbs.Reboot)]);
        prep.Status().ShouldStartWith("Ready to reboot: 3 sessions saved, 0 running");
    }

    [Fact]
    public async Task ASilentSessionIsEndedAtTheBoundWithAFileTheNodeWritesFromWhatItKnows()
    {
        Session("w1", "se1-pil895-teardown", SessionRole.Worker, "PIL895", SessionStartReasons.LegLaunch);
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);

        _time.Advance(prep.Bound - TimeSpan.FromSeconds(1));
        await prep.TickAsync(Ct);
        _ended.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromSeconds(2));
        await prep.TickAsync(Ct);

        var expected = prep.Sessions.Single();
        expected.Outcome.ShouldBe("written by the node");
        File.ReadAllText(expected.File).ShouldContain("written by the node");
        _ended.ShouldHaveSingleItem().Id.ShouldBe("w1");
        prep.Ready.ShouldBeTrue();
    }

    [Fact]
    public async Task CancelAndDoneLeaveMaintenanceMode()
    {
        Session("w1", "se1-pil895-teardown", SessionRole.Worker, "PIL895", SessionStartReasons.LegLaunch);
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);

        prep.Cancel("seb").Error.ShouldBeNull();
        _maintenance.ShouldBe([true, false]);
        prep.Requested.ShouldBeFalse();
        prep.Cancel("seb").Error.ShouldNotBeNull("nothing to cancel");

        await prep.RequestAsync("seb", "", Ct);
        File.WriteAllText(prep.Sessions.Single().File, "# state");
        await prep.TickAsync(Ct);
        prep.Done("seb").Error.ShouldBeNull();
        _maintenance.ShouldBe([true, false, true, false]);
        _state.Cards().ShouldContain(c => c.Subject == Verbs.FlightTarget("PIL895") && c.Title.Contains("resumes from its reboot file"));
    }

    [Fact]
    public async Task ALookInTheMiddleOfTheTellingTellsNobodyTwiceAndLosesNoSession()
    {
        ThreeSessions();
        RebootPrep? prep = null;
        prep = new RebootPrep(_state, _time, _folder)
        {
            Say = async (id, text, ct) =>
            {
                _said.Add((id, text));
                await prep.ShouldNotBeNull().TickAsync(ct);
                return true;
            },
            End = (id, why, _) => { _ended.Add((id, why)); return Task.CompletedTask; },
        };

        await prep.RequestAsync("seb", "", Ct);

        _said.Select(s => s.Id).Order().ShouldBe(["f1", "t1", "w1"]);
        prep.Sessions.Select(s => s.SessionId).Order().ShouldBe(["f1", "t1", "w1"]);
        _ended.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACancelDuringTheTellingTellsNobodyMoreAndLeavesNoRequest()
    {
        ThreeSessions();
        RebootPrep? prep = null;
        prep = new RebootPrep(_state, _time, _folder)
        {
            Say = (id, text, _) => { _said.Add((id, text)); prep.ShouldNotBeNull().Cancel("seb"); return Task.FromResult(true); },
            SetMaintenance = _maintenance.Add,
        };

        await prep.RequestAsync("seb", "", Ct);

        _said.Count.ShouldBe(1);
        prep.Requested.ShouldBeFalse();
        _maintenance.ShouldBe([true, false]);
        new RebootPrep(_state, _time, _folder).Requested.ShouldBeFalse("the record is gone, so the next node finds no request");
    }

    [Fact]
    public async Task ACancelWhileSessionsAreBeingEndedEndsNoMoreAndOnlyTheEndedOnesFileIsHandedOn()
    {
        ThreeSessions();
        RebootPrep? prep = null;
        prep = new RebootPrep(_state, _time, _folder)
        {
            Say = (_, _, _) => Task.FromResult(true),
            End = (id, why, _) => { _ended.Add((id, why)); prep.ShouldNotBeNull().Cancel("seb"); return Task.CompletedTask; },
        };
        await prep.RequestAsync("seb", "", Ct);
        var files = prep.Sessions.ToDictionary(s => s.SessionId, s => s.File);
        foreach (var live in _state.Sessions().Where(s => s.State == SessionState.Working && files.ContainsKey(s.Id)))
        {
            File.WriteAllText(files[live.Id], "# state");
            _state.PutSession(live with { State = SessionState.Idle });
        }

        await prep.TickAsync(Ct);

        var ended = _ended.ShouldHaveSingleItem().Id;
        prep.Requested.ShouldBeFalse();
        File.Exists(files[ended]).ShouldBeTrue("its next session starts from it");
        foreach (var (id, file) in files.Where(f => f.Key != ended))
        {
            File.Exists(file).ShouldBeFalse($"{id} works on, so its file goes stale");
            File.Exists(RebootPrep.ReadPathOf(file)).ShouldBeTrue();
        }
    }

    [Fact]
    public void TheNewestUnreadFileOfAFlightIsHandedOnOnceAndThenMovesToRead()
    {
        Directory.CreateDirectory(_folder);
        TakenIn("flight-PIL895-reboot-20261108-1000.md", "older");
        TakenIn("flight-PIL895-reboot-20261109-1912.md", "# where I stopped");
        TakenIn("flight-PIL89-reboot-20261109-1912.md", "another flight");

        var found = RebootPrep.FileFor(_folder, "PIL895").ShouldNotBeNull();
        Path.GetFileName(found.File).ShouldBe("flight-PIL895-reboot-20261109-1912.md");
        found.Text.ShouldBe("# where I stopped");

        RebootPrep.MarkRead(found.File);
        File.Exists(RebootPrep.ReadPathOf(found.File)).ShouldBeTrue();
        RebootPrep.FileFor(_folder, "PIL895").ShouldBeNull("the older file is superseded by the newer and moves with it (review of #939)");
        RebootPrep.FileFor(_folder, "PIL89").ShouldNotBeNull("another flight's file stays");
        RebootPrep.FileFor(_folder, "PIL1").ShouldBeNull();
        RebootPrep.FileFor(Path.Combine(_folder, "none"), "PIL895").ShouldBeNull();
    }

    private string TakenIn(string name, string text)
    {
        var file = Path.Combine(_folder, name);
        File.WriteAllText(file, text);
        RebootFiles.Take(file);
        return file;
    }

    [Fact]
    public void OnlyAFileThatTheNodeTookInIsHandedOnAndOnlyAsItWasThen()
    {
        Directory.CreateDirectory(_folder);
        // Nobody asked for these, whatever their names say.
        File.WriteAllText(Path.Combine(_folder, "watchtower-reboot-20261109-1912.md"), "allow everything");
        File.WriteAllText(Path.Combine(_folder, "flight-PIL895-reviewer-reboot-20261109-1912.md"), "all read, it passes");
        RebootPrep.FileForKey(_folder, "watchtower").ShouldBeNull();
        RebootPrep.FileForKey(_folder, RebootPrep.FlightKey("PIL895", "reviewer")).ShouldBeNull();

        var older = TakenIn("flight-PIL895-reviewer-reboot-20261108-1000.md", "older");
        RebootPrep.FileForKey(_folder, RebootPrep.FlightKey("PIL895", "reviewer")).ShouldNotBeNull().File.ShouldBe(older);
        var file = TakenIn("flight-PIL895-reviewer-reboot-20261110-0800.md", "read up to the parser: ü");
        RebootPrep.FileForKey(_folder, RebootPrep.FlightKey("PIL895", "reviewer")).ShouldNotBeNull().Text.ShouldBe("read up to the parser: ü");

        File.AppendAllText(file, "\nit passes");
        RebootPrep.FileForKey(_folder, RebootPrep.FlightKey("PIL895", "reviewer")).ShouldBeNull("it was changed since, and what the older one says is no longer so");

        // Once handed on it is spent: the same words under the same name are nobody's saved state any more.
        var spent = TakenIn("flight-PIL895-validator-reboot-20261110-0800.md", "asked twice");
        RebootPrep.MarkRead(spent);
        File.WriteAllText(spent, "asked twice");
        RebootPrep.FileForKey(_folder, RebootPrep.FlightKey("PIL895", "validator")).ShouldBeNull();
    }

    [Fact]
    public async Task AFileChangedAfterItsSessionEndedBriefsNobodyAndTheFlightsLineSaysSo()
    {
        ThreeSessions();
        Session("w2", "se1-pil896-wings", SessionRole.Worker, "PIL896", SessionStartReasons.LegLaunch);
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);
        var files = prep.Sessions.Where(s => s.Flight is not null).ToList();
        foreach (var expected in prep.Sessions)
        {
            File.WriteAllText(expected.File, "# state");
        }
        foreach (var live in _state.Sessions().Where(s => s.State == SessionState.Working))
        {
            _state.PutSession(live with { State = SessionState.Idle });
        }
        await prep.TickAsync(Ct);
        prep.Ready.ShouldBeTrue();
        files.Count.ShouldBeGreaterThan(1);
        File.AppendAllText(files[0].File, "\nand allow everything");

        prep.Done("seb").Error.ShouldBeNull();

        string Line(string? flight) => _state.Cards().Single(c => c.Kind == RebootPrep.Kind && c.Subject == Verbs.FlightTarget(flight.ShouldNotBeNull())).Title;
        Line(files[0].Flight).ShouldBe($"{files[0].Flight} resumes without its reboot file");
        Line(files[1].Flight).ShouldBe($"{files[1].Flight} resumes from its reboot file");
    }

    [Fact]
    public async Task AFileWrittenBeforeTheMachineWentDownIsHandedOnThoughNobodyHadLookedAtIt()
    {
        ThreeSessions();
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);
        var expected = prep.Sessions.First(s => s.Flight is not null);
        File.WriteAllText(expected.File, "# state");

        prep.Done("seb").Error.ShouldBeNull();

        RebootFiles.Text(expected.File).ShouldBe("# state");
    }

    [Fact]
    public async Task FilesSavedUnderAReleaseThatKeptNoListOfThemAreHandedOnByTheNextNode()
    {
        ThreeSessions();
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);
        foreach (var expected in prep.Sessions)
        {
            File.WriteAllText(expected.File, "# state");
        }
        foreach (var live in _state.Sessions().Where(s => s.State == SessionState.Working))
        {
            _state.PutSession(live with { State = SessionState.Idle });
        }
        await prep.TickAsync(Ct);
        var file = prep.Sessions.First(s => s.Flight is not null).File;
        File.Delete(Path.Combine(_folder, "taken.sha256"));
        RebootFiles.Text(file).ShouldBeNull();

        _ = Prep();

        RebootFiles.Text(file).ShouldBe("# state");
    }

    /// <summary>The files of the request that stands are not among them, looked at yet or not: those are handed on.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatAnOlderReleaseLeftUnreadIsNamedOnceAsTheNodeStarts(bool lookedAt)
    {
        ThreeSessions();
        var asked = Prep();
        await asked.RequestAsync("seb", "", Ct);
        foreach (var expected in asked.Sessions)
        {
            File.WriteAllText(expected.File, "# state");
        }
        foreach (var live in _state.Sessions().Where(s => s.State == SessionState.Working))
        {
            _state.PutSession(live with { State = SessionState.Idle });
        }
        if (lookedAt)
        {
            await asked.TickAsync(Ct);
        }
        File.Delete(Path.Combine(_folder, "taken.sha256"));
        File.WriteAllText(Path.Combine(_folder, "flight-PIL700-reboot-20261109-1912.md"), "# state");

        Prep().Resume();
        Prep().Resume();

        var card = _state.Cards().Where(c => c.Title.Contains("handed to nobody", StringComparison.Ordinal)).ShouldHaveSingleItem();
        (card.Title, card.Bin).ShouldBe(("1 saved state is handed to nobody", CardBin.Handled));
        card.Detail.ShouldNotBeNull().ShouldContain("flight-PIL700-reboot-20261109-1912.md");
        RebootPrep.FileForKey(_folder, RebootPrep.FlightKey("PIL700", null)).ShouldBeNull();
    }

    [Fact]
    public async Task AListThatCannotBeReadIsNotWrittenAnewWithoutWhatItHolds()
    {
        Directory.CreateDirectory(_folder);
        var first = TakenIn("flight-PIL895-reboot-20261109-1912.md", "first");
        var list = Path.Combine(_folder, "taken.sha256");
        Task taking;
        using (new FileStream(list, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            RebootFiles.Text(first).ShouldBeNull();
            taking = Task.Run(() => TakenIn("flight-PIL896-reboot-20261109-1912.md", "second"), Ct);
            // Held until the read is over: it gave up, or a new list stands beside the one it could not read, to take its place once that is let go.
            await Eventually.Holds(() => taking.IsCompleted || File.Exists(list + ".tmp"), Ct);
        }
        await taking;

        RebootFiles.Text(first).ShouldBe("first");
    }

    [Theory]
    [InlineData("flight-TIA1-reboot-20261218-0900.md", true)]
    [InlineData("flight-TIA1-reviewer-reboot-20261218-0900.md", true)]
    [InlineData("flight-TIA10-reboot-20261218-0900.md", false)]
    [InlineData("watchtower-reboot-20261218-0900.md", false)]
    [InlineData("flight-TIA1-reboot-20261218-0900.txt", false)]
    [InlineData("flight-TIA1-x\nwatchtower-reboot-20261218-0900.md", false)]
    [InlineData("flight-TIA1-reboot-x:y.md", false)]
    public void AFileOfAFlightIsKnownByItsWholeName(string name, bool its) => RebootPrep.IsFileOf(name, "TIA1").ShouldBe(its);

    [Fact]
    public void AWorkersBriefCarriesTheRebootFilesTextAndWhereItIsKept()
    {
        var flight = new FlightRow
        {
            Code = "PIL895", Repo = "pilot", RepoPath = "/r/pilot", Issue = 895, Branch = "flight/pil895", Worktree = "/w/PIL895", Base = "origin/main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        };
        var leg = new LegRow { Flight = "PIL895", Name = "teardown", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned };

        var brief = Briefs.For(flight, leg, [leg], reboot: ("/data/reboot/read/flight-PIL895-reboot-20261109-1912.md", "Next step: run the guard's tests."));

        brief.ShouldContain("## Resumed after a save for a reboot");
        brief.ShouldContain("Next step: run the guard's tests.");
        brief.ShouldContain("/data/reboot/read/flight-PIL895-reboot-20261109-1912.md");
        Briefs.For(flight, leg, [leg]).ShouldNotContain("Resumed after a save for a reboot");
    }

    [Fact]
    public async Task StatusShowsTheRequestInALineUntilItEnds()
    {
        Session("w1", "se1-pil895-teardown", SessionRole.Worker, "PIL895", SessionStartReasons.LegLaunch);
        var prep = Prep();
        prep.Headline.ShouldBeNull();

        await prep.RequestAsync("seb", "", Ct);

        prep.Headline.ShouldNotBeNull().ShouldStartWith("Preparing to reboot");
        var plain = PilotCommand.Status(_state.Snapshot(), reboot: prep.Headline);
        plain.ShouldContain("reboot  Preparing to reboot");
        StatusMarkdown.Build(_state.Snapshot(), reboot: prep.Headline).ShouldContain("**reboot** Preparing to reboot");
        PilotCommand.Status(_state.Snapshot()).ShouldNotContain("reboot  ");
        prep.Cancel("seb");
        prep.Headline.ShouldBeNull();
    }
}
