using System.Collections.Immutable;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

// A flight's own page: the Flights table gives a leg one line, this gives each leg its goal, Done-when, checklist,
// report and artifacts, where the table's selected-flight panel has room for five legs and no words.
internal sealed partial class FlightsView<TSurface>
{
    private readonly ListScrollController _detailScroll = new() { Mode = ScrollBarMode.Interactive };
    private readonly ListScrollController _flightHeadScroll = new() { Mode = ScrollBarMode.Interactive };

    /// <summary>The least room the open flight's scrolled part (facts, legs) keeps when what stands above it is long.</summary>
    private const float ScrolledMinHeight = 120f;
    private string? _openCode;

    /// <summary>The attachments the open page shows and the viewer that opens one; the chrome shares one with the Sessions page.</summary>
    public AttachmentGallery Gallery { get; set; } = new();

    /// <summary>Whether a flight's page is open in place of the table.</summary>
    public bool IsDetailOpen => _openCode is not null;

    /// <summary>The open page's flight code, or null.</summary>
    public string? OpenCode => _openCode;

    /// <summary>Whether the open page is a landed flight's: its sessions and artifacts are history an in-play feed starts without (PIL1723).</summary>
    public bool OpenIsLanded => _openCode is { } open && _screen.Lines.FirstOrDefault(l => l.Code == open) is { Row.State: FlightState.Landed };

    /// <summary>The flight the page is about: the one open, else the one selected; the cards panel lights its cards.</summary>
    public string? FocusCode => _openCode ?? (Selected >= 0 && Selected < _screen.Lines.Count ? _screen.Lines[Selected].Code : null);

    /// <summary>The cards panel as this frame shows it: the open page finds its flight's card that offers the merge.</summary>
    public CardsScreen? Cards { get; set; }

    /// <summary>The window's summaries: the flight's page shows its own and asks for a new one. Null shows none.</summary>
    public SummaryBoard? Summary { get; set; }

    private readonly SummaryCard _summaryCard = new();

    /// <summary>The leg whose tip the terminal's detail line shows for <paramref name="line"/>'s flight: its flying leg, else its failed one, else the next planned; null with none.</summary>
    internal static LegRow? DetailLeg(FlightLine line) =>
        line.LegRows.FirstOrDefault(l => l.State == LegState.Flying)
        ?? line.LegRows.FirstOrDefault(l => l.State == LegState.Failed)
        ?? line.LegRows.FirstOrDefault(l => l.State == LegState.Planned);

    /// <summary>The legs the window knows (<see cref="PilotChrome{TSurface}.Legs"/>): a leg named in the flight's summary says what the leg is for, its state and its flight.</summary>
    public LegBook Legs { get; set; } = LegBook.Empty;

    /// <summary>Runs a card's choice, as the panel's button does, so the card closes once it is done.</summary>
    public Action<CardRow, int>? OnAnswerCard { get; set; }

    /// <summary>Opens the Chat page about the flight's card: its <b>Chat about this</b>. Null leaves the button off.</summary>
    public Action<CardRow>? OnChatAboutCard { get; set; }

    /// <summary>The button of a card whose press is with the node, as the cards panel marks it: the page's Merge is the same card's.</summary>
    public Func<CardRow, string?>? CardWorking { get; set; }

    /// <summary>Called as a flight's page is about to open, before what the window shows changes: the chrome records the place being left.</summary>
    public Action? Opening { get; set; }

    /// <summary>Opens <paramref name="code"/>'s page, from the top.</summary>
    public void OpenDetail(string code)
    {
        Opening?.Invoke();
        _waitPicker?.Close();
        ClearSelection();
        _openCode = code;
        // Its row is shown whatever In play says while its page is open, and selected once the page is shut.
        _pinned = code;
        _detailScroll.AtomOffset = 0;
        // A leg link that never resolved must not scroll the next page opened.
        _revealLeg = null;
        OnSpend?.Invoke(code);
    }

    public void CloseDetail()
    {
        _waitPicker?.Close();
        _revealLeg = null;
        _selectPinned = _pinned is not null && _pinned == _openCode;
        _openCode = null;
        ClearSelection();
    }

    // The flight a jump opened: its row stays on the page whatever In play says, until the selection moves off it.
    private string? _pinned;
    private bool _selectPinned;

    /// <summary>What the "← Flights" pill and Escape do: go up one level to the Flights page, recorded as a move (not through history). Null closes the page.</summary>
    public Action? OnUp { get; set; }

    /// <summary>Goes up to the Flights page: through <see cref="OnUp"/>, or by closing it where there is none.</summary>
    public void GoUp()
    {
        if (OnUp is { } up)
        {
            up();
        }
        else
        {
            CloseDetail();
        }
    }

    /// <summary>The open page's scroll position, in the layout's own units (a pixel in the window, a cell in the terminal).</summary>
    internal int DetailOffset => _detailScroll.AtomOffset;

    // The page's keys, so its lower legs are reachable without a mouse (pilot-tui has none): a line for the arrows, the
    // viewport less a line for the page keys, the ends for Home and End. The controller clamps at both ends.
    private bool ScrollDetail(InputKey key)
    {
        var line = MathF.Max(1f, _detailScroll.LineExtentPx);
        var page = MathF.Max(line, _detailScroll.Viewport.Height - line);
        var target = key switch
        {
            InputKey.Up => _detailScroll.Offset - line,
            InputKey.Down => _detailScroll.Offset + line,
            InputKey.PageUp => _detailScroll.Offset - page,
            InputKey.PageDown => _detailScroll.Offset + page,
            InputKey.Home => 0f,
            InputKey.End => _detailScroll.MaxOffset,
            _ => float.NaN,
        };
        if (float.IsNaN(target))
        {
            return false;
        }
        _detailScroll.AtomOffset = (int)MathF.Round(target);
        return true;
    }

    // The open flight's line, or null: a flight the node has forgotten closes its page.
    private FlightLine? OpenLine(FlightsScreen screen)
    {
        if (_openCode is null)
        {
            return null;
        }
        var line = screen.Lines.FirstOrDefault(l => l.Code == _openCode);
        if (line is null)
        {
            _openCode = null;
        }
        return line;
    }

    private Layout.Node DetailPage(FlightDetail detail)
    {
        var line = detail.Line;
        var flight = line.Row;
        var color = StateColor(line);
        var head = new List<Layout.Node>
        {
            BackRow.Pill("Flights", "flight:back", GoUp),
            Layout.Builder.Text(line.Code, 16f, Bright).WAuto().Selectable(),
            WrappedProse.Of(line.Title, 14f, Body, selectable: true).WAuto(),
        };
        // The PR is in the header, beside the title, with where it stands: it sat in the facts line below, past a long review chip.
        if (flight.PullRequestUrl is { } url)
        {
            head.Add(PullRequestLink(line, url, $"pr:{line.Code}"));
        }
        // Where the Pull requests page has it standing (Ready, Waiting, ...): beside the PR link, not in a second PR line in the facts.
        // It says what the flight's own word (open, queued) would, and more, so the word is for a PR the page does not list (merged).
        if (flight.PullRequestUrl is not null && PullRequestChip(line, PullRequestChipWidth, PullRequestChipHeight) is { } chip)
        {
            head.Add(chip);
        }
        else if (FlightMarks.PrState(flight) is { } prState)
        {
            // Its cell is as tall as the link's, so the two share one middle.
            head.Add(Layout.Builder.Text(prState, 12f, PrStateColor(prState)).WAuto().Selectable());
        }
        // The stale mark is a line of its own below: here it overlapped the title and cut the buttons at a narrow width.
        // The place whole, wrapped and never cut: Layover · repos-page is next, waiting for PIL1856 on SE1 (since 19:55). Its hover says what the word means.
        head.Add(DetailTip(WrappedProse.Of(line.StateLine, 13f, color, selectable: true).WAuto(), line));
        // The buttons wrap onto lines of their own under the title, as Home's chips do: in the head row they took the title's room and
        // the last (a stale flight's dead "Remove render") ran past the page's edge at a narrow width.
        // Retry move is in the red band under the head, not said twice.
        var buttons = CanCommand
            ? FlightAction.For(line).Where(a => a.Verb != Verbs.MoveFlight).Select(action => ActionButton(line, action, $"flight:{line.Code}:{action.Key}")).ToList()
            : [];

        var facts = new List<Layout.Node>
        {
            WrappedProse.Of($"{line.Where} · {line.Branch} · {line.Legs}", 12f, Dim, selectable: true).WAuto(),
        };
        // The terminal's detail line (#954): what the flight's flying leg (else its failed one, else its next) is for; nothing in the window, which has the hover.
        facts.Add(LegName.DetailLine(DetailLeg(line) is { } shown ? Legs.Find(line.Node, line.Code, shown.Name) : null, Dim));
        if (flight.FromIdea is { Length: > 0 } fromIdea)
        {
            // The idea it was promoted from: the same issue, so its id is the flight's issue number.
            facts.Add(Layout.Builder.Text($"from {fromIdea}", 12f, Dim).WAuto());
        }
        if (flight.Review is { } review)
        {
            facts.Add(Layout.Builder.Text($"review {PullRequestReview.Word(review.State)}", 12f,
                review.State == ReviewState.Passed ? Flying : review.State == ReviewState.Changes ? Held : Dim).WAuto().Selectable());
        }
        if (line.PriorityMark is not null)
        {
            facts.Add(WrappedProse.Of($"{line.ShownPriority}: skips the Opus cap and the repo hold", 12f, Held, selectable: true).WAuto());
        }
        else if (line.LevelMark is { } quiet)
        {
            facts.Add(WrappedProse.Of($"priority {quiet}: queues after the urgent and high flights", 12f, Dim, selectable: true).WAuto());
        }
        if (CanCommand)
        {
            // Beside the Remove wait buttons: a flight at the gate or on layover can be made to wait for another that has not landed.
            if (WaitForOffered(line))
            {
                buttons.Add(WaitPicker.Button(line, (hit, idle) => Presses.Button(line.Code, hit, idle, pressed => CardsView<TSurface>.Dead(pressed ? WaitForPicker<TSurface>.Label + " …" : WaitForPicker<TSurface>.Label))).WAuto());
            }
            buttons.AddRange(PriorityNodes(line));
        }
        if (AskButton(line) is { } ask)
        {
            buttons.Add(ask);
        }
        var marks = FlightMarks.From(flight);
        if (marks.Line is { } markLine)
        {
            facts.Add(WrappedProse.Of(markLine, 12f, MarksColor(flight), selectable: true).WAuto());
        }
        if (marks.ReviewUrl is { } reviewUrl)
        {
            facts.Add(Link("review comment", reviewUrl, $"review:{line.Code}").WAuto());
        }
        if (marks.Warning is { } warning)
        {
            facts.Add(WrappedProse.Of($"⚠ GitHub: {warning}", 12f, Held, selectable: true).WAuto());
        }
        if (marks.Pending is { } pending)
        {
            facts.Add(WrappedProse.Of(pending, 12f, Held, selectable: true).WAuto());
        }

        _legBlocks.Clear();
        var legs = detail.Legs.Count == 0
            ? [Layout.Builder.Text(line.Row.OnHold is null && line.Node is null or { Here: true } ? "no legs yet: Plan a leg" : "no legs yet", 13f, Dim).RowH(24f)]
            : detail.Legs.Select(l => LegBlock(line, l)).ToList();
        // The flight's own summary leads what scrolls: the legs are the detail under it.
        if (Summary is { } board && _summaryCard.Build(board, board.Shelf.Flight(line.Code, line.Node), P, _screen.AsOf, Legs) is { } summary)
        {
            legs.Insert(0, summary);
        }

        List<Layout.Node> page =
        [
            FlowRow.Of(8f, 10f, head),
        ];
        // What it is doing now (#1854), wrapped in full under the head and selectable, with when it was written (a clock time, so the page is not rebuilt each minute).
        if (line.Doing is { } doing && line.DoingTip?.Split('\n') is [_, var written])
        {
            page.Add(Prose($"{doing} ({written})", 13f, Body));
        }
        if (MoveFailureBand.Build<TSurface>(line, P, RetryOf(line), presses: Presses) is { } band)
        {
            page.Add(band);
        }
        if (line.Provenance is { } provenance)
        {
            page.Add(Prose(provenance, 12f, Dim));
        }
        if (buttons.Count > 0)
        {
            page.Add(Layout.Builder.WrapH([.. buttons]).WithGap(10f).WithLineGap(6f).WStar());
        }
        // The Wait for... box sits under the buttons that opened it; what the node said to the last of them, when it refused, and a why asked for, under it.
        if (CanCommand && _waitPicker is not null)
        {
            page.AddRange(WaitPicker.Panel(line, _allLines, P));
        }
        page.AddRange(RefusalOf(line));
        page.AddRange(AskRefusalOf(line));
        page.AddRange(PriorityRefusalOf(line));
        page.AddRange(WhyRow(line));
        if (line.ActivityText is { } activity)
        {
            // How long ago the flight really moved: here only, so a table row stays clean.
            page.Add(Prose(activity, 12f, Dim));
        }
        if (line.StaleSummary is { } staleSummary)
        {
            // What went stale (the timeline and the one-line cause) and the priority raise the node made for it (#736): wrapped, never cut.
            page.Add(Prose($"stale: {staleSummary}", 12f, Held));
            if (line.StaleRaise is { } raise)
            {
                page.Add(Prose($"priority {raise}", 12f, Held));
            }
        }
        if (line.StaleMark is { } stale)
        {
            // Wrapped, never cut: it says why the buttons above are dead.
            page.Add(Prose($"⚠ {stale}: this is the last row the node told, and its commands wait until it answers", 12f, Held));
        }
        if (ReadyToMerge(line) is { } ready)
        {
            page.Add(ready);
        }
        if (AddressReview(line) is { } address)
        {
            page.Add(address);
        }
        page.AddRange(DesignNotices(line));
        page.AddRange(ReviewAsks(detail));
        // The node's copies of the images the legs recorded, above the legs: the links in each leg stay as they were.
        // The facts and who is working lead what scrolls, as the summary does: they wrap onto as many lines as the page needs, and
        // above the scroll they pushed the page's foot past the window's.
        List<Layout.Node> scrolled = [FlowRow.Of(3f, 14f, facts), FlowRow.Of(5f, 10f, WhoWorks(line))];
        scrolled.AddRange(SessionRows(line, detail.Sessions, null));
        // The checklist leads the legs' detail: one line a leg, each opening its block below, then what a person added in the tracker.
        if (Checklist(line, detail) is { } checklist)
        {
            scrolled.Add(checklist);
        }
        if (detail.Spend is { } spend)
        {
            scrolled.Add(SpendBlock(line, spend));
        }
        if (detail.Decisions.Count > 0)
        {
            scrolled.Add(DecisionsBlock(detail.Decisions));
        }
        if (Gallery.Section($"flight:{line.Code}", detail.Attachments, title => LegOfTitle(line, title)) is { } attachments)
        {
            scrolled.Add(attachments);
        }
        scrolled.AddRange(legs);
        // What stays above the scroll (the head, the buttons, the notes) takes what it needs and no more, and scrolls itself where the room
        // is short (a header that wrapped onto many lines, a leg's long name on a button): it had no scroll, so its end lay past the window's
        // foot and the legs' scroll was left none. The legs' scroll keeps a floor of its own.
        // The gutters are each scrolled stack's own padding, not the outer stack's. A scrolled stack keeps its scrollbar column free of its rows
        // but may measure them at the full width and lay them out at the narrower one, so wrapped text comes out taller than its row and runs into
        // the next. A trailing padding as wide as the bar needs no reserve, so the rows are measured and laid out at one width. The outer stack
        // has no side padding, so the scrollbar column sits at the page's edge and the text keeps its gutter.
        var sticky = Layout.Builder.VStack([.. page]).WithScroll(_flightHeadScroll).Pad(Gutter, 0f).WStar().HStarUpToContent();
        return Layout.Builder.VStack(
                sticky,
                Layout.Builder.VStack([.. scrolled]).WithGap(10f).WithScroll(_detailScroll).Pad(Gutter, 0f).WStar().HStar(1f, ScrolledMinHeight))
            .Pad(0f, 8f)
            .Stretch();
    }

    // The tip of the leg an attachment's label starts with (#954), the longest leg name that is followed by the label's end or a non-name character.
    private static LegTip? LegOfTitle(FlightLine line, string title)
    {
        LegRow? best = null;
        foreach (var leg in line.LegRows)
        {
            if (title.StartsWith(leg.Name, StringComparison.Ordinal)
                && (title.Length == leg.Name.Length || !(char.IsLetterOrDigit(title[leg.Name.Length]) || title[leg.Name.Length] == '-'))
                && (best is null || leg.Name.Length > best.Name.Length))
            {
                best = leg;
            }
        }
        return best is null ? null : LegTip.Of(best, line);
    }

    // The decisions made on the flight, oldest first: one wrapped line each, the question on hover.
    private Layout.Node DecisionsBlock(IReadOnlyList<DecisionRow> decisions) =>
        Layout.Builder.VStack(
                [Label("decisions").RowH(20f),
                .. decisions.Select(d => Prose(FlightDetail.DecisionText(d), 12f, Dim).WithTooltip(d.Question))])
            .WithGap(4f);

    // What the flight has spent so far, said with its timeframe: the total, then each leg and each of its rounds, indented.
    private Layout.Node SpendBlock(FlightLine line, SpendFlightReport spend)
    {
        var lines = SpendText.FlightLines(spend);
        return Layout.Builder.VStack(
                [Label("spend").RowH(20f),
                .. lines.Select(l => Layout.Builder.Text(l.Text, l.Indent == 0 ? 13f : 12f, l.Indent == 0 ? Bright : Dim).Selectable().Whole(l.Text).WithLegTip(l.Text, l.Leg is { } named ? line.TipOf(named) : null).RowH(20f).Pad(l.Indent switch { 0 => 0f, 1 => 16f, _ => 32f }, 0f))])
            .WithGap(0f);
    }

    // The PR's state in the palette's own colours, the word always beside it: green while it is open for review, amber in the queue, blue once merged, dim as a draft.
    private RGBAColor32 PrStateColor(string state) => state switch { "open" => Flying, "queued" => Held, "merged" => Landed, _ => Dim };

    /// <summary>
    /// <paramref name="action"/>'s button, or for a stale flight (its node unreachable) the same words as a dead one: a verb goes
    /// to the node, which cannot be asked, and a live button there read as a command that would be lost (pilot #325).
    /// </summary>
    private Layout.Node ActionButton(FlightLine line, FlightAction action, string id)
    {
        // A label long past a narrow page (a leg's name in "Redo leg ...") ends in an ellipsis, with the whole of it on hover.
        var label = CardsView<TSurface>.Ellipsize(action.Label, ActionFits);
        var whole = label == action.Label ? null : action.Label;
        // Pressed, the node not yet answered: the button reads "…" and takes no second press, as the cards' do.
        // The flight's one main action is Accent: the next leg's Start, Open PR, or Release for a flight on hold (the three are never offered together).
        var kind = action.Verb is Verbs.StartLeg or Verbs.OpenPr or Verbs.Unground ? Layout.ButtonKind.Accent : Layout.ButtonKind.Standard;
        // The leg the action names (Start, Redo leg, Remove), from its target and not its label (#954): its tip follows the button's own words.
        var tip = CardLeg.Parse(action.Target) is { } named && named.Code == line.Code ? line.TipOf(named.Leg) : null;
        Layout.Node Idle()
        {
            var button = Layout.Builder.Button(label, kind, () => Choose(action, line.Code), UiThemes.Current, hit: new HitResult.ButtonHit(id));
            return OwnThenLeg(button, whole, tip);
        }
        return line.Stale is null
            ? Presses.Button(line.Code, id, Idle, pressed => CardsView<TSurface>.Dead(pressed ? $"{label} …" : label))
            : OwnThenLeg(CardsView<TSurface>.Dead(label), whole is null ? StaleWhy(line) : $"{whole}: {StaleWhy(line)}", tip);
    }

    // A node's own tooltip words, then the leg's tip under them; either alone when the other is missing.
    private static Layout.Node OwnThenLeg(Layout.Node node, string? own, LegTip? tip) =>
        tip is not null ? node.WithLegTip(own, tip) : own is null ? node : node.WithTooltip(own);

    private const int ActionFits = 24;

    /// <summary>Why a stale flight's commands are off, for a dead button's or a disabled entry's hover text.</summary>
    internal static string StaleWhy(FlightLine line) => $"{line.Stale} is unreachable: its commands wait until it answers";

    /// <summary>
    /// A flight whose PR waits on the person, said at the top of its page and not only in the panel: the card that offers
    /// the merge, its title, and its Merge, which runs the card's own choice, so the card closes as it would from the panel
    /// (SE1, 2026-10-25). Null when no such card is open.
    /// </summary>
    private Layout.Node? ReadyToMerge(FlightLine line)
    {
        if (Cards is not { } cards
            || cards.Open.FirstOrDefault(c => c.Subject == Verbs.FlightTarget(line.Code) && c.Choices.Any(ch => ch.Verb == Verbs.Merge)
                && (line.Node is null || cards.NodeOf(c) is not { } node || node.Key == line.Node.Key)) is not { } card)
        {
            return null;
        }
        var number = Array.FindIndex(card.Choices, ch => ch.Verb == Verbs.Merge) + 1;
        var choice = card.Choices[number - 1];
        var cells = new List<Layout.Node>
        {
            Layout.Builder.Spacer().Bg(Flying).WFixed(4f).HStar(),
            Layout.Builder.Text(card.Title, 14f, Bright).WStar(),
        };
        if (CanCommand && OnAnswerCard is { } answer)
        {
            // While the card's Merge is with the node (pressed here or on the panel) it reads "…" and takes no second press:
            // a second Merge went out, and its end cleared the first's working state while that was still pending.
            // A stale flight's (its node unreachable) is dead: the choice goes to the node, which cannot be asked.
            cells.Add(line.Stale is not null
                ? CardsView<TSurface>.Dead(choice.Label).WithTooltip(StaleWhy(line))
                : CardWorking?.Invoke(card) is not null
                ? CardsView<TSurface>.Dead($"{choice.Label} …")
                : CardsView<TSurface>.ChoiceControl(choice, card.Detail, $"flight:{line.Code}:merge-card", () => answer(card, number)));
        }
        if (OnChatAboutCard is { } about && WatchOnly(line) is null)
        {
            cells.Add(line.Stale is not null
                ? CardsView<TSurface>.Dead(CardsView<TSurface>.ChatAboutLabel).WithTooltip(StaleWhy(line))
                : CardWorking?.Invoke(card) is not null
                ? CardsView<TSurface>.Dead(CardsView<TSurface>.ChatAboutLabel)
                : Layout.Builder.Button(CardsView<TSurface>.ChatAboutLabel, Layout.ButtonKind.Standard, () => about(card), UiThemes.Current, hit: new HitResult.ButtonHit($"flight:{line.Code}:chat-card")));
        }
        return Layout.Builder.HStack([.. cells]).WithGap(12f).Pad(0f, 6f).Bg(RowFocusBg).RowH(40f);
    }

    /// <summary>
    /// Address review for a flight whose PR's review asks for changes and whose review-changes card is open: the card's own go-around
    /// (Fix the review's findings), as the Pull requests page's button presses it, with the same tooltip. While the card's press is with
    /// the node it says Starting… and takes no second press. Past the leg's go-around cap the card still decides, so it is offered too:
    /// the capped note below says the round is the person's. Null when there is nothing to press.
    /// </summary>
    internal Layout.Node? AddressReview(FlightLine line)
    {
        if (Cards is not { } cards || OnAnswerCard is not { } answer || !CanCommand || line.Row.PullRequestUrl is null
            || line.Row.Review is not { State: ReviewState.Changes }
            || PullRequestActions.AddressReviewOf(cards.Open, line.Code) is not { Card: { } card } action)
        {
            return null;
        }
        var button = line.Stale is not null
            ? CardsView<TSurface>.Dead(action.Label).WithTooltip(StaleWhy(line))
            : CardWorking?.Invoke(card) is not null
            ? CardsView<TSurface>.Dead("Starting…", $"Asking the node to fix {line.Code}'s review findings")
            : Layout.Builder.Button(action.Label, Layout.ButtonKind.Standard, () => answer(card, action.Choice), UiThemes.Current, hit: new HitResult.ButtonHit($"flight:{line.Code}:address-review")).WithTooltip(action.Tooltip);
        return Layout.Builder.HStack(button, Layout.Builder.Spacer().WStar()).RowH(32f);
    }

    /// <summary>
    /// Who is working on the flight now, each with its transcript a click away, or why nothing is: "flying" said only that
    /// the flight was open, so a flight with no planner and no legs looked busy while nothing ran (PIL208, 2026-10-24).
    /// </summary>
    private IEnumerable<Layout.Node> WhoWorks(FlightLine line)
    {
        if (line.Working.Count > 0)
        {
            foreach (var session in line.Working.Take(3))
            {
                // A leg's validator is a worker session whose leg is the leg's name and "-validator".
                var validated = session.Leg is { } named && named.EndsWith(ValidatorSuffix, StringComparison.Ordinal) ? named[..^ValidatorSuffix.Length] : null;
                var (doing, who) = session.Role switch
                {
                    SessionRole.Planner => ("planning", "Planner"),
                    SessionRole.Reviewer => ("reviewing", "Reviewer"),
                    _ when validated is not null => ($"validating {validated}", "Validator"),
                    _ => (session.Leg is { } leg ? $"flying {leg}" : "working", "Worker"),
                };
                var color = session.State == SessionState.Waiting ? Held : Flying;
                var worked = validated ?? session.Leg;
                yield return WrappedProse.Of($"{doing} · {session.Name} · {session.State.ToString().ToLowerInvariant()}", 12f, color, selectable: true).WAuto()
                    .WithLegTip(null, session.Role is SessionRole.Planner or SessionRole.Reviewer || worked is null ? null : line.TipOf(worked));
                if (OnSession is { } open)
                {
                    // Named for whose it is: beside two sessions, two "Its transcript" said nothing of which was which.
                    var row = session;
                    // The transcript is read from the node: dead while it cannot be reached.
                    yield return line.Stale is null
                        ? Layout.Builder.Button($"{who}'s transcript", Layout.ButtonKind.Standard, () => open(row, line.Node), UiThemes.Current, hit: new HitResult.ButtonHit($"flight:{line.Code}:session:{row.Id}"))
                        : CardsView<TSurface>.Dead($"{who}'s transcript").WithTooltip(StaleWhy(line));
                }
            }
        }
        else if (line.Row.State != FlightState.Landed && FlightWaiting.OnHoldText(line.Row) is not null)
        {
            // The owner's hold comes first: the node refuses every step but Release while it stands, so a held flight with no legs does
            // not offer Plan it (FlightAction.For offers it only Release). Nothing here: the header says it is on hold, by whom and why.
        }
        else if (line.Row.State == FlightState.Flying && line.LegRows.Count == 0)
        {
            yield return WrappedProse.Of("no planner is running", 12f, Held).WAuto();
            if (CanCommand && OnAction is not null)
            {
                var planHit = $"flight:{line.Code}:plan";
                yield return line.Stale is null
                    ? Presses.Button(line.Code, planHit,
                        () => Layout.Builder.Button("Plan it", Layout.ButtonKind.Standard, () =>
                            _ = Run(new FlightAction($"plan {line.Code}", Verbs.PlanFlight, Verbs.FlightTarget(line.Code), []) { Node = line.Node }, line.Code, planHit), UiThemes.Current, hit: new HitResult.ButtonHit(planHit)),
                        pressed => CardsView<TSurface>.Dead(pressed ? "Plan it …" : "Plan it"))
                    : CardsView<TSurface>.Dead("Plan it").WithTooltip(StaleWhy(line));
            }
        }
        // A flight with legs and nothing running says so in its header's place word (At the gate, Layover, Circling): no second line.
    }

    private const string ValidatorSuffix = "-validator";

    // One height for every line of the checklist, and the widths of the cells that keep their own: the tick, the steps count and the
    // sub-task link line up down the page, so the lines read as a column. The name and the state share what is left.
    private const float ChecklistRowH = 24f;
    private const float ChecklistGap = 10f;
    private const float ChecklistMarkWidth = 26f;
    private const float ChecklistStepsWidth = 76f;
    private const float ChecklistLinkWidth = 96f;
    private const float ChecklistNameMax = 360f;
    private const float ChecklistStateMax = 300f;
    private const float ChecklistTitleMax = 640f;

    // A leg's colour on its lines: amber while it holds or waits, green once done, the flying green while it flies, red failed, dim planned.
    private RGBAColor32 LegColor(LegRow leg) =>
        leg.Hold is not null || (leg.Wait is not null && leg.State == LegState.Flying)
            ? Held
            : leg.State switch { LegState.Done => Landed, LegState.Flying => Flying, LegState.Failed => Failed, _ => Dim };

    /// <summary>
    /// The page's lead: the flight's legs as a checklist, one line each in the flight's order (a tick, the leg, its state in words,
    /// its steps count, and a link to its sub-task in the tracker when it has one), each line opening its block below through
    /// <see cref="RevealLeg"/>; under it, the tracker's sub-tasks that are no leg's, read-only. Null while there is nothing to list.
    /// </summary>
    private Layout.Node? Checklist(FlightLine line, FlightDetail detail)
    {
        var code = line.Code;
        var lines = detail.Checklist;
        if (lines.Count == 0 && detail.OtherSubTasks.Count == 0)
        {
            return null;
        }
        // The link's column is held only where a leg has one, so a flight with no sub-tasks shows no empty column.
        var links = lines.Any(l => l.SubTaskUrl is not null);
        var rows = new List<Layout.Node>();
        if (lines.Count > 0)
        {
            rows.Add(Layout.Builder.Text($"Checklist · {lines.Count(l => l.Done)}/{lines.Count} legs done", 12f, Dim).RowH(ChecklistRowH).Selectable());
            rows.AddRange(lines.Select(l => ChecklistRow(line, l, detail.Legs.First(d => d.Name == l.Leg).Row, links)));
        }
        if (detail.OtherSubTasks.Count > 0)
        {
            rows.Add(Layout.Builder.Text("Sub-tasks added in the tracker, not legs", 12f, Dim).RowH(ChecklistRowH).Selectable());
            rows.AddRange(detail.OtherSubTasks.Select(s => OtherSubTaskRow(code, s)));
        }
        return Layout.Builder.VStack([.. rows])
            .WithGap(2f)
            .Pad(12f, 8f)
            .Bg(PanelBg)
            .WStar()
            .HAuto();
    }

    private Layout.Node ChecklistRow(FlightLine flight, ChecklistLine line, LegRow leg, bool links)
    {
        var code = flight.Code;
        var tip = LegTip.Of(leg, flight);
        var color = LegColor(leg);
        var cells = new List<Layout.Node>
        {
            Layout.Builder.Text(line.Mark, 12f, color).WFixed(ChecklistMarkWidth),
            Layout.Builder.Text(line.Title, 13f, Bright).WStar(2f, 0f, ChecklistNameMax).WithLegTip(line.Title, tip),
            Layout.Builder.Text(line.State, 12f, color).WStar(3f, 0f, ChecklistStateMax).WithLegTip(line.State, tip),
            Layout.Builder.Text(line.StepsText ?? "", 12f, Dim).WFixed(ChecklistStepsWidth),
        };
        if (links)
        {
            cells.Add(line.SubTaskUrl is { } url ? SubTaskLink(code, line.Leg, url) : Layout.Builder.Spacer().WFixed(ChecklistLinkWidth));
        }
        // The columns stop at their caps on a wide page and the spare room is left at the line's end, so the state and the count stay by the name.
        cells.Add(Layout.Builder.Spacer().WStar());
        // The whole line is the target (ui-changes.md section 9): it scrolls to the leg's block, where the leg's own detail is.
        var target = line.Leg;
        return Layout.Builder.HStack([.. cells])
            .WithGap(ChecklistGap)
            .BgHover(RowHoverBg)
            .Follows(new HitResult.ButtonHit($"flight:{code}:checklist:{target}"), _ => _revealLeg = target)
            .RowH(ChecklistRowH);
    }

    // The leg's sub-task in the tracker: a link that leaves the app, so it ends in the arrow, with a right-click's Copy URL.
    private Layout.Node SubTaskLink(string code, string leg, string url) =>
        _links.OnLink(Layout.Builder.Text("sub-task" + Followable.Away, 12f, P.Link)
            .BgHover(RowHoverBg)
            .Follows(new HitResult.ButtonHit($"subtask:{code}:{leg}"), _ => OnOpen?.Invoke(url))
            .WithTooltip(url)
            .WFixed(ChecklistLinkWidth), url);

    // A sub-task a person added in the tracker: read-only (the sync is one way), so its line is no control, only its link opens it.
    private Layout.Node OtherSubTaskRow(string code, SubTaskItem item)
    {
        var cells = new List<Layout.Node>
        {
            Layout.Builder.Text(item.Done ? "[x]" : "[ ]", 12f, item.Done ? Landed : Dim).WFixed(ChecklistMarkWidth),
            Layout.Builder.Text(item.Title, 13f, Body).WStar(1f, 0f, ChecklistTitleMax).Whole(item.Title),
            Layout.Builder.Text(item.Done ? "done" : "open", 12f, item.Done ? Landed : Dim).WFixed(ChecklistStepsWidth),
        };
        if (item.Url.Length > 0)
        {
            cells.Add(SubTaskLink(code, $"other:{item.Id}", item.Url));
        }
        cells.Add(Layout.Builder.Spacer().WStar());
        return Layout.Builder.HStack([.. cells]).WithGap(ChecklistGap).RowH(ChecklistRowH);
    }

    // A session as a link: name, model and effort, state (or how it ended and when) in words; dead with the stale tooltip while its node is unreachable.
    private Layout.Node SessionLink(FlightLine line, string? leg, LegSessionLine s, bool earlier)
    {
        var text = $"{s.Name} · {s.Model} · {s.Ended ?? s.State}";
        var tip = leg is null ? null : line.TipOf(leg);
        var hit = leg is null ? $"flight:{line.Code}:flight-session:{s.Row.Id}" : $"flight:{line.Code}:leg:{leg}:session:{s.Row.Id}";
        if (OnSession is not { } open)
        {
            return Layout.Builder.Text(text, 12f, earlier ? Dim : Body).WAuto().Selectable().WithLegTip(null, tip);
        }
        var row = s.Row;
        if (line.Stale is not null)
        {
            return OwnThenLeg(CardsView<TSurface>.Dead(text), StaleWhy(line), tip);
        }
        return Layout.Builder.Button(text, Layout.ButtonKind.Standard, () => open(row, line.Node), UiThemes.Current, hit: new HitResult.ButtonHit(hit)).WAuto().WithLegTip(null, tip);
    }

    // The sessions of a leg (leg set) or of the flight (planner and reviewer), one line each, labelled with the role; the current one first, earlier ones dim.
    private IEnumerable<Layout.Node> SessionRows(FlightLine line, IReadOnlyList<LegSessionLine> sessions, string? leg)
    {
        foreach (var s in sessions)
        {
            var label = char.ToUpperInvariant(s.Role[0]) + s.Role[1..];
            yield return FlowRow.Of(6f, 10f, [Layout.Builder.Text(label, 11f, Faint).WFixed(DetailLabelWidth), SessionLink(line, leg, s, false)]);
        }
    }

    // "Waits for": each follow-up's flight as a link in chain order with its state in words, then what happens next. The row wraps at a narrow width, each part whole.
    private Layout.Node WaitsRow(FlightLine line, LegWaitsFor waits)
    {
        var parts = new List<Layout.Node> { Layout.Builder.Text("Waits for", 11f, Faint).WFixed(DetailLabelWidth) };
        for (var i = 0; i < waits.Items.Count; i++)
        {
            var item = waits.Items[i];
            if (i > 0)
            {
                parts.Add(Layout.Builder.Text(LegWaitsFor.Separator, 12f, Dim).WAuto());
            }
            if (!item.Known)
            {
                // Its flight is not in the snapshot, so there is nothing to open: plain text, not a link that does nothing.
                parts.Add(Layout.Builder.Text(item.Text, 12f, Body).WAuto().Selectable().WithTooltip($"{item.Code}: {item.State}"));
                continue;
            }
            var open = item.Code;
            // The state in the tooltip already names a peer's node, so the node is said once.
            parts.Add(Layout.Builder.Text(item.Text, 12f, P.Link).WAuto().BgHover(RowHoverBg)
                .Follows(new HitResult.ButtonHit($"flight:{line.Code}:wait:{item.Code}"), _ => OpenDetail(open))
                .WithTooltip($"{item.Code}: {item.State}"));
        }
        parts.Add(Layout.Builder.Text(": " + waits.Tail, 12f, Body).WAuto().Selectable());
        return FlowRow.Of(4f, 6f, parts);
    }

    private Layout.Node LegBlock(FlightLine line, LegDetail leg)
    {
        var code = line.Code;
        var color = LegColor(leg.Row);
        var head = new List<Layout.Node>
        {
            WrappedProse.Of($"{leg.Order}. {leg.Name}", 15f, Bright, selectable: true).WAuto().WithLegTip(null, LegTip.Of(leg.Row, line)),
            Layout.Builder.Text(leg.State, 13f, color).WAuto().Selectable(),
        };
        if (leg.StepsText is { } steps)
        {
            head.Add(Layout.Builder.Text(steps, 12f, Dim).WAuto().Selectable());
        }
        if (leg.GoArounds is { } goArounds)
        {
            head.Add(Layout.Builder.Text(goArounds, 12f, Held).WAuto().Selectable());
        }
        if (leg.Attempt is { } attempt)
        {
            head.Add(Layout.Builder.Text(attempt, 12f, Dim).WAuto().Selectable());
        }

        var rows = new List<Layout.Node> { FlowRow.Of(4f, 12f, head) };
        if (leg.Session is { } current)
        {
            rows.Add(FlowRow.Of(6f, 10f, [Layout.Builder.Text("session", 11f, Faint).WFixed(DetailLabelWidth), SessionLink(line, leg.Name, current, false)]));
        }
        foreach (var old in leg.Earlier)
        {
            rows.Add(FlowRow.Of(6f, 10f, [Layout.Builder.Text("earlier", 11f, Faint).WFixed(DetailLabelWidth), SessionLink(line, leg.Name, old, true)]));
        }
        rows.Add(Field("Goal", leg.Goal));
        rows.Add(Field("Done when", leg.DoneWhen));
        if (leg.Check is { } check)
        {
            rows.Add(Field("Check", check, Dim));
        }
        foreach (var step in leg.Steps)
        {
            rows.Add(Labelled(Layout.Builder.Text(step.Done ? "[x]" : "[ ]", 12f, step.Done ? Flying : Dim).Selectable(), 28f, 8f, Prose(step.Text, 12f, step.Done ? Dim : Body)));
        }
        if (leg.Waits is { } waits)
        {
            rows.Add(WaitsRow(line, waits));
        }
        if (leg.Report is { } report)
        {
            rows.Add(Field(leg.Row.State == LegState.Failed ? "Why it failed" : leg.Row.Hold is not null ? "Holding" : "Report", report, leg.Row.State == LegState.Failed ? Failed : leg.Row.Hold is not null ? Held : Body));
        }
        foreach (var artifact in leg.Artifacts)
        {
            var links = new List<Layout.Node>
            {
                Layout.Builder.Text("artifact", 11f, Faint).WFixed(DetailLabelWidth),
                Link(artifact.Title, artifact.Location, $"artifact:{code}:{leg.Name}:{artifact.Title}").WAuto(),
            };
            if (artifact.Folder is { } folder)
            {
                links.Add(Link("folder", folder, $"artifact-folder:{code}:{leg.Name}:{artifact.Title}").WAuto());
            }
            rows.Add(FlowRow.Of(2f, 10f, links));
            var where = $"{artifact.When} · {artifact.Location}";
            rows.Add(Layout.Builder.Text(where, 11f, Faint, trim: TextTrim.Start).WithTooltip(where).RowH(20f).Selectable());
        }
        var block = Layout.Builder.VStack([.. rows])
            .WithGap(4f)
            .Pad(12f, 8f)
            .Bg(PanelBg)
            .WStar()
            .HAuto();
        _legBlocks[leg.Name] = block;
        return block;
    }

    private const float DetailLabelWidth = 76f;

    private Layout.Node Field(string label, string text, RGBAColor32? color = null) =>
        Labelled(Layout.Builder.Text(label, 11f, Faint), DetailLabelWidth, 10f, Prose(text, 13f, color ?? Body));

    /// <summary>
    /// A label beside wrapped text, as a two-column grid with rows as tall as their content: a grid measures each cell at
    /// its own column's width, where a stack measured the text as if it had the label's room too, so it came out a line
    /// short and ran into the row under it (Goal over Done when, and the last row cut off at the end of the scroll).
    /// </summary>
    private static Layout.Node Labelled(Layout.Node label, float labelWidth, float gap, Layout.Node text) =>
        Layout.Builder.Grid(2, label, text)
            .WithColumns(Layout.Sizing.Fixed(labelWidth), Layout.Sizing.Star())
            .WithGaps(0f, gap)
            .WithAutoRows()
            .WStar()
            .HAuto();

    // The node's own cap (LegRow.MaxReviewGoArounds, which LegCommander reads): past it, redoing the leg on the review's findings is the person's call.
    private const int ReviewRedoCap = LegRow.MaxReviewGoArounds;

    /// <summary>
    /// What the review asks, in full, where the flight is read: the page showed only a "review changes" chip while the findings,
    /// the red CI and the reached cap sat on a card cut to three lines (PIL294's #357, 2026-10-27). Nothing unless it asks.
    /// </summary>
    internal IEnumerable<Layout.Node> ReviewAsks(FlightDetail detail)
    {
        if (detail.Line.Row.Review is not { State: ReviewState.Changes, Report: { Length: > 0 } report } review)
        {
            yield break;
        }
        // Which head and round the report is from, and when the PR has moved on since: that report no longer speaks for the PR, so it is dimmed.
        var current = detail.Line.Row.GitHubHead;
        var older = review.ReviewedHead is { Length: > 0 } reviewed && current is { Length: > 0 } now
            && !string.Equals(reviewed, now, StringComparison.OrdinalIgnoreCase);
        var from = review.ReviewedHead is { Length: > 0 } read ? $"review of {FlightMarks.Short(read)}, round {review.GoAround + 1}" : $"review round {review.GoAround + 1}";
        yield return Layout.Builder.Text("The review asks for changes:", 13f, Held).RowH(22f).Selectable();
        yield return Prose(older && current is not null ? $"{from}; the head is now {FlightMarks.Short(current)}" : from, 12f, older ? Held : Dim);
        // The report is Markdown, as the transcript's words are (a finding a list item, a name in backticks as code), folded to
        // each finding's first lines until Show all opens it; a report that fits shows no pill.
        var code = detail.Line.Row.Code;
        var open = _reportOpen.Contains(code);
        var (cut, folded) = ReviewReport.Fold(report);
        yield return ReportMarkdown(open ? report : cut, open, older);
        if (folded)
        {
            // Clear of the last finding's line: the pill sat on its marker.
            yield return Layout.Builder.Spacer().HFixed(4f);
            yield return Layout.Builder.HStack(
                    Layout.Builder.Button(open ? "Show less" : "Show all", Layout.ButtonKind.Standard, () =>
                    {
                        if (!_reportOpen.Remove(code))
                        {
                            _reportOpen.Add(code);
                        }
                    }, UiThemes.Current, hit: new HitResult.ButtonHit($"flight:{code}:review-fold")),
                    Layout.Builder.Spacer().WStar())
                .RowH(28f);
        }
        // Only the flight's last leg, as the node (LegCommander) decides it: an earlier capped leg with a later one planned is not the person's yet.
        if (detail.Legs.LastOrDefault() is { } capped && capped.Row.ReviewGoArounds >= ReviewRedoCap)
        {
            // The page cannot tell why it was sent back (findings, checks, a conflict), so it names no button: the card has the right one.
            yield return Prose($"{capped.Name} has been sent back {capped.Row.ReviewGoArounds} times, so the next round is yours: "
                + "send it back once more from its card, or land it with the findings unfixed if what was found should not hold it up.", 12f, Held);
        }
    }

    // The flights whose review report is opened past each finding's first lines, by code: per flight, as the transcript holds its opened entries.
    private readonly HashSet<string> _reportOpen = [];

    // Each report's tree, parsed once per text, whether it is opened, older than the PR's head and in the night palette: the page builds its rows every frame, and a node is immutable.
    private readonly Dictionary<(string Text, bool Open, bool Older, bool Night), Layout.Node> _reports = [];
    private const int ReportsKept = 16;

    private Layout.Node ReportMarkdown(string text, bool open, bool older)
    {
        var key = (text, open, older, NightOrNull is not null);
        if (!_reports.TryGetValue(key, out var document))
        {
            if (_reports.Count >= ReportsKept)
            {
                _reports.Clear();
            }
            _reports[key] = document = SelectableTree.Of(Layout.Builder.Markdown(text, ReportStyle(older) with { OnLink = Follow }), breakLongWords: true);
        }
        return document;
    }

    // Links open through the page's own opener, and only web pages, as the transcript's do.
    private void Follow(string url)
    {
        if (TranscriptEntryView.WebLink(url) is { } web)
        {
            OnOpen?.Invoke(web);
        }
    }

    /// <summary>
    /// The transcript's style for the report (<see cref="TranscriptEntryView.Prose"/> itself on the standard palette, its colours
    /// from the palette in the night view, which has no blue or white to spend), and a dimmed one for a report of an older head:
    /// the same renderer with the text a step down, code and strong text kept readable.
    /// </summary>
    private Layout.MarkdownStyle ReportStyle(bool older)
    {
        var style = NightOrNull is { } n
            ? new Layout.MarkdownStyle { Text = n.Bright, Strong = n.Held, Emphasis = n.Body, Code = n.Held, CodeBackground = n.GhostBg, Link = n.Held, Muted = n.Dim }
            : TranscriptEntryView.Prose;
        return older ? style with { Text = Dim, Strong = Body, Emphasis = Dim, Code = Body, Link = Dim, Muted = Dim } : style;
    }

    private static Layout.Node Prose(string text, float size, RGBAColor32 color) => WrappedProse.Of(text, size, color, selectable: true);
}
