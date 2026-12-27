using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

// The Flights page's verbs: running a flight's action on the node, the grant and connect presses, the row menu and the why box an action asks.
internal sealed partial class FlightsView<TSurface>
{
    /// <summary>
    /// Runs <paramref name="action"/> of flight <paramref name="code"/> from its button <paramref name="hit"/> through <see cref="Presses"/>: the
    /// button says it is working at once, takes no second press, and the outcome is said at the button and in the page's bar (<see cref="Say"/>).
    /// </summary>
    internal Task Run(FlightAction action, string code, string hit)
    {
        if (OnAction is not { } send || Presses.PendingOf(code) is not null)
        {
            return Task.CompletedTask;
        }
        Say($"{action.Label}…");
        return PressedAsync();

        async Task PressedAsync()
        {
            var refused = await Presses.PressAsync(code, hit, _ => send(action), say: why => $"refused: {action.Label}: {why}");
            Say(refused ?? $"ok: {action.Label}");
            ReloadArchived();
            Presses.Changed?.Invoke();
        }
    }

    /// <summary>Whether <paramref name="line"/> offers Wait for...: commanded here, on a node that answers, and at the gate or on layover.</summary>
    internal bool WaitForOffered(FlightLine line) => CanCommand && OnAction is not null && WatchOnly(line) is null && WaitChoices.Offered(line);

    /// <summary>
    /// Makes <paramref name="line"/> wait for <paramref name="pick"/>: connect to the flight's own node with the pick's code, through
    /// <see cref="Presses"/>, so its buttons read working until the node answers; the new wait then shows from the node's row, and a refusal
    /// under the buttons (<see cref="RefusalOf"/>).
    /// </summary>
    internal Task RunWait(FlightLine line, FlightLine pick) =>
        Run(new FlightAction($"Wait for {pick.Code}", Verbs.Connect, Verbs.FlightTarget(line.Code), [pick.Code]) { Node = line.Node }, line.Code, WaitForPicker<TSurface>.PickHit(line.Code, pick.Code));

    /// <summary>The press key of a flight's priority pick (apart from the flight's own, so the pill reads busy alone).</summary>
    internal static string PriorityKey(string code) => $"{code}:priority";

    /// <summary>The press key of a flight's Move up or Move down (apart from the flight's own, so it blocks none of its actions).</summary>
    internal static string OrderKey(string code) => $"{code}:order";

    /// <summary>Sends a Move up or Move down through <see cref="Presses"/> on its own key; the row moves only when the node's read does.</summary>
    internal Task RunOrder(FlightAction action, string code)
    {
        if (OnAction is not { } send || Presses.PendingOf(OrderKey(code)) is not null)
        {
            return Task.CompletedTask;
        }
        Say($"{action.Label}…");
        return PressedAsync();

        async Task PressedAsync()
        {
            var refused = await Presses.PressAsync(OrderKey(code), $"flight:{code}:order", _ => send(action), say: why => $"refused: {action.Label}: {why}");
            Say(refused ?? $"ok: {action.Label}");
            Presses.Changed?.Invoke();
        }
    }

    /// <summary>
    /// The Move up and Move down entries of <paramref name="line"/> at <paramref name="index"/> of the banded list: each names the nearest flight on the
    /// flight's own node in its band whose own level is the band's (the node refuses any other), and is dead with the reason for a flight pulled into
    /// another level's band, at the band's end, past a flight that waits for it or that it waits for, for a stale row or while one is pending. A flight that is done (one a jump keeps in the list) has neither entry and is no neighbour.
    /// </summary>
    private IEnumerable<DropdownItem<string>> MoveItems(FlightLine line, int index)
    {
        if (PlayRule.IsDone(line))
        {
            yield break;
        }
        var lines = _screen.Lines;
        string? Neighbour(int step)
        {
            for (var i = index + step; i >= 0 && i < lines.Count && lines[i].Band == line.Band; i += step)
            {
                if (!PlayRule.IsDone(lines[i]) && (lines[i].Node?.Key ?? "") == (line.Node?.Key ?? "") && lines[i].Level == line.Band)
                {
                    return lines[i].Code;
                }
            }
            return null;
        }
        var band = PlayRule.BandName(line.Band);
        var pulled = PulledRefusal(line);
        foreach (var up in new[] { true, false })
        {
            var neighbour = Neighbour(up ? -1 : 1);
            var action = FlightAction.Move(line, neighbour ?? "", up);
            var refused = neighbour is null || pulled is not null ? null : Refusal(line, line.Band, neighbour, after: !up);
            yield return line.Stale is not null ? DropdownItem<string>.Disabled(action.Label, action.Key, StaleWhy(line))
                : pulled is not null ? DropdownItem<string>.Disabled(action.Label, action.Key, pulled)
                : neighbour is null ? DropdownItem<string>.Disabled(action.Label, action.Key, up ? $"{line.Code} is first of its node's flights at {band}" : $"{line.Code} is last of its node's flights at {band}")
                : refused is not null ? DropdownItem<string>.Disabled(action.Label, action.Key, refused)
                : Presses.PendingOf(OrderKey(line.Code)) is not null ? DropdownItem<string>.Disabled(action.Label, action.Key, "a move of this flight is still pending")
                : new DropdownItem<string>(action.Label, action.Key) { OnChoose = () => _ = RunOrder(action, line.Code) };
        }
    }

    // Why the node would refuse to put the flight at the level before (or after) its neighbour, or first with none, asked of the function flight-order asks. The whole
    // page is handed over, as a wait can run through a peer's flight; the function looks only at what the flight's node holds of it.
    private string? Refusal(FlightLine line, IssuePriority? level, string? neighbour, bool after) =>
        QueueOrder.Place(_screen.Queue, (PlayRule.NodeOf(line), line.Code), level, neighbour, before: !after).Refused;

    // Why a pulled-forward flight takes no move inside the band it stands in: flight-order would write that band's level to its issue.
    private static string? PulledRefusal(FlightLine line) =>
        line.Band != line.Level ? $"{line.Code} goes at {PlayRule.BandName(line.Band)} because {line.PulledBy} waits for it; a move here would set its priority" : null;

    private readonly HashSet<string> _priorityOpen = [];

    private void TogglePriority(string code)
    {
        if (!_priorityOpen.Remove(code))
        {
            _priorityOpen.Add(code);
        }
        Presses.Changed?.Invoke();
    }

    /// <summary>Sends a priority pick through <see cref="Presses"/> on its own key: the pill reads busy and takes no second pick.</summary>
    internal Task RunPriority(FlightAction action, string code, IssuePriority? level)
    {
        _priorityOpen.Remove(code);
        if (OnAction is not { } send || Presses.PendingOf(PriorityKey(code)) is not null)
        {
            return Task.CompletedTask;
        }
        Say($"{action.Label}…");
        return PressedAsync();

        async Task PressedAsync()
        {
            var refused = await Presses.PressAsync(PriorityKey(code), PriorityPicker<TSurface>.PickHit("flight", code, level), _ => send(action), say: why => $"refused: {action.Label}: {why}");
            Say(refused ?? $"ok: {action.Label}");
            Presses.Changed?.Invoke();
        }
    }

    /// <summary>
    /// The page's priority pill and, open, its choices, each made through <see cref="Presses"/>; a dead pill with the reason while the flight's
    /// node is unreachable. The current level's choice only closes the list: it sends nothing.
    /// </summary>
    private IEnumerable<Layout.Node> PriorityNodes(FlightLine line)
    {
        var flight = line.Row;
        var choices = FlightAction.PriorityChoices(line);
        if (choices.Count == 0)
        {
            yield break;
        }
        if (line.Stale is not null)
        {
            yield return CardsView<TSurface>.Dead(PriorityPicker<TSurface>.PillLabel(flight.IssuePriority, false)).WithTooltip(StaleWhy(line));
            yield break;
        }
        var key = PriorityKey(line.Code);
        var open = _priorityOpen.Contains(line.Code);
        foreach (var node in PriorityPicker<TSurface>.Nodes(flight.IssuePriority, open, Presses.PendingOf(key) is not null, "flight", line.Code,
            () => TogglePriority(line.Code),
            chosen =>
            {
                if (chosen == flight.IssuePriority)
                {
                    TogglePriority(line.Code);
                    return;
                }
                _ = RunPriority(choices.First(c => c.Level == chosen).Action, line.Code, chosen);
            },
            
            (hit, idle) => Presses.Button(key, hit, idle, _ => CardsView<TSurface>.Dead(PriorityPicker<TSurface>.BusyLabel), doneMark: false)))
        {
            yield return node;
        }
    }

    /// <summary>What the node said to the last priority pick of <paramref name="line"/>, when it refused: under the pill (page) or the panel's buttons (list).</summary>
    private IEnumerable<Layout.Node> PriorityRefusalOf(FlightLine line)
    {
        if (Presses.RefusalLine(PriorityKey(line.Code), 12f, Held, 3) is { } refusal)
        {
            yield return refusal;
        }
    }

    /// <summary>The key of a flight's Ask the watchtower press (apart from the flight's own, so it blocks none of its actions).</summary>
    internal static string AskKey(string code) => $"{code}:ask";

    /// <summary>The hit id of a flight's Ask the watchtower button.</summary>
    internal static string AskHit(string code) => $"flight:{code}:ask";

    /// <summary>Whether the flight has an Ask the watchtower button: stale, on this node's own page, commandable, and the host can tell the watchtower.</summary>
    private bool CanAsk(FlightLine line) =>
        OnAskWatchtower is not null && CanCommand && line.StaleSummary is not null && line.Stale is null && line.Node is null or { Here: true };

    /// <summary>
    /// The tower-icon button: tells the watchtower the flight, its summary and why it is not moving. Pressed, it reads "…" and takes no
    /// second press; then "done" or "refused" for a moment, the refusal in words under the flight (detail) and in the page's bar.
    /// </summary>
    private Layout.Node? AskButton(FlightLine line)
    {
        if (!CanAsk(line))
        {
            return null;
        }
        var hit = AskHit(line.Code);
        var label = "🗼 Ask";
        return Presses.Button(AskKey(line.Code), hit,
                () => Layout.Builder.Button(label, Layout.ButtonKind.Standard, () => AskWatchtower(line, hit), UiThemes.Current, hit: new HitResult.ButtonHit(hit)).WithTooltip("Ask the watchtower: why is this not moving, and what moves it?"),
                _ => CardsView<TSurface>.Dead("…"))
            .WAuto();
    }

    internal Task AskWatchtower(FlightLine line, string hit)
    {
        if (OnAskWatchtower is not { } send || line.StaleSummary is not { } summary || Presses.PendingOf(AskKey(line.Code)) is not null)
        {
            return Task.CompletedTask;
        }
        Say("asking the watchtower…");
        return PressedAsync();

        async Task PressedAsync()
        {
            var refused = await Presses.PressAsync(AskKey(line.Code), hit, _ => send(line.Code, summary), say: why => $"refused: ask the watchtower: {why}");
            Say(refused ?? "ok: asked the watchtower");
            Presses.Changed?.Invoke();
        }
    }

    /// <summary>What the node said to the last Ask the watchtower of <paramref name="line"/>, when it refused.</summary>
    private IEnumerable<Layout.Node> AskRefusalOf(FlightLine line)
    {
        if (Presses.RefusalLine(AskKey(line.Code), 12f, Held, 3) is { } refusal)
        {
            yield return refusal;
        }
    }

    /// <summary>Asks <paramref name="node"/> for a grant through <see cref="OnConnect"/>: the button reads "asking…" until the grant answers.</summary>
    internal void AskGrant(NodeMark node, string hit)
    {
        if (OnConnect is { } connect)
        {
            _ = Presses.PressAsync($"connect:{node.Where}", hit, _ => connect(node));
        }
    }

    /// <summary>What the node said to the last button pressed on <paramref name="line"/>, when it refused: under its buttons, in its words.</summary>
    private IEnumerable<Layout.Node> RefusalOf(FlightLine line)
    {
        if (Presses.RefusalLine(line.Code, 12f, Held, 3) is { } refusal)
        {
            yield return refusal;
        }
    }

    /// <summary>The Pair pill of a watch-only row: "asking…", dimmed and with no hit, until the grant answers.</summary>
    private Layout.Node ConnectButton(NodeMark node, string hit) =>
        Presses.Button($"connect:{node.Where}", hit, () => Layout.Builder.Button("Pair", Layout.ButtonKind.Standard, () => AskGrant(node, hit), UiThemes.Current, hit: new HitResult.ButtonHit(hit)), _ => CardsView<TSurface>.Dead("asking…"));

    /// <summary>The node of <paramref name="line"/> when this user may not command it, else null: its rows are here for a moment more after its grant went.</summary>
    private NodeMark? WatchOnly(FlightLine line) => line.Node is { Here: false } node && CanSteer?.Invoke(node) == false ? node : null;

    /// <summary>
    /// Opens <paramref name="line"/>'s menu where it was right-clicked, the row selected: what can be done with the flight now
    /// (its actions), its PR in the browser, its plane's folder, and its code and branch to copy.
    /// </summary>
    public void OpenMenu(FlightLine line, int index, PointerPress at)
    {
        ListCursor.MoveTo(index);
        var flight = line.Row;
        var items = new List<DropdownItem<string>>();
        if (CanCommand && WatchOnly(line) is { } watched)
        {
            // Disabled, and why: the one entry that can be chosen asks for the grant.
            items.Add(new DropdownItem<string>(SessionsView<TSurface>.SteerHint(watched), "connect") { OnChoose = () => AskGrant(watched, $"flight:{flight.Code}:connect") });
        }
        else if (CanCommand)
        {
            foreach (var action in FlightAction.For(line))
            {
                var label = action.WhyPrompt is null && action.ChatMessage is null ? action.Label : action.Label + "…";
                // Shown and dead, with the reason, while its node is unreachable: the verb goes to the node.
                items.Add(line.Stale is not null
                    ? DropdownItem<string>.Disabled(label, action.Verb, StaleWhy(line))
                    : new DropdownItem<string>(label, action.Verb) { OnChoose = () => Choose(action, flight.Code) });
            }
            if (Banded && index >= 0 && index < _screen.Lines.Count && _screen.Lines[index].Code == flight.Code)
            {
                items.AddRange(MoveItems(line, index));
            }
            if (WaitForOffered(line))
            {
                items.Add(new DropdownItem<string>(WaitForPicker<TSurface>.Label, "wait-for") { OnChoose = () => { OpenDetail(flight.Code); WaitPicker.Open(line); }, Tooltip = WaitForPicker<TSurface>.Tooltip });
            }
            // One entry per level, the current one marked: the page's pill says the level, so the menu must too.
            foreach (var (level, action) in FlightAction.PriorityChoices(line))
            {
                var current = level == flight.IssuePriority;
                var label = current ? action.Label + " (current)" : action.Label;
                items.Add(line.Stale is not null ? DropdownItem<string>.Disabled(label, action.Key, StaleWhy(line))
                    : current ? DropdownItem<string>.Disabled(label, action.Key, "the flight's priority now")
                    : new DropdownItem<string>(label, action.Key) { OnChoose = () => _ = RunPriority(action, flight.Code, level) });
            }
        }
        items.Add(new DropdownItem<string>("Open flight", "flight") { OnChoose = () => OpenDetail(flight.Code) });
        if (OnOpen is { } open && flight.PullRequestUrl is { } url)
        {
            items.Add(new DropdownItem<string>($"Open PR #{flight.PullRequest}", "pr") { OnChoose = () => open(url) });
        }
        if (OnOpenPath is { } openPath)
        {
            if (PlaneLink.HasPlane(flight))
            {
                items.Add(PlaneLink.MenuItem("Open its plane's folder", "plane", flight.Worktree, line.Node, openPath));
            }
            items.Add(PlaneLink.MenuItem("Open its repo's folder", "repo", flight.RepoPath, line.Node, openPath));
        }
        if (CopyText is { } copy)
        {
            items.Add(new DropdownItem<string>($"Copy {flight.Code}", "copy-code") { OnChoose = () => copy(flight.Code) });
            items.Add(new DropdownItem<string>("Copy its branch", "copy-branch") { OnChoose = () => copy(PlainText.Row(flight.Branch)) });
        }
        if (items.Count == 0)
        {
            return;
        }
        _menu.Items = [.. items];
        // Hung where the press was, a point: the menu is as wide as its widest entry, measured, and kept on screen.
        _menuAt = new RectF32(at.X, at.Y, 0f, 0f);
        _menu.IsOpen = true;
    }

    /// <summary>
    /// What a click on <paramref name="action"/>'s button does: asks its why under the button, puts its message in the chat,
    /// or runs its verb at once, as the action says it needs.
    /// </summary>
    internal void Choose(FlightAction action, string code)
    {
        if (action.ChatMessage is { } message)
        {
            CloseWhy();
            OnChat?.Invoke(message);
        }
        else if (action.WhyPrompt is { } prompt)
        {
            AskWhy(action, code, prompt);
        }
        else
        {
            CloseWhy();
            _ = Run(action, code, $"flight:{code}:{action.Verb}");
        }
    }

    private void AskWhy(FlightAction action, string code, string prompt)
    {
        _asking = (code, action);
        WhyInput.Text = "";
        WhyInput.CursorPos = 0;
        WhyInput.Placeholder = prompt;
        Ui.Focus.Focus(WhyInput);
    }

    /// <summary>Shuts the why field without sending, as Escape does.</summary>
    public void CloseWhy()
    {
        _asking = null;
        Ui.Focus.BlurIfFocused(WhyInput);
    }

    // Enter in the why field: the action's verb goes with the why as its one argument; nothing typed keeps the field open.
    private Task SendWhy(string text)
    {
        var why = text.Trim();
        if (_asking is not { } asking || (why.Length == 0 && !asking.Action.Confirm))
        {
            return Task.CompletedTask;
        }
        CloseWhy();
        var sent = asking.Action.Confirm ? asking.Action : asking.Action with { Args = [why] };
        _ = Run(sent, asking.Code, $"flight:{asking.Code}:{asking.Action.Verb}");
        return Task.CompletedTask;
    }

    // The why field's row under the buttons of <line>, or none: it is under the button of the action it was opened for, and
    // only while the flight still offers that action.
    private IEnumerable<Layout.Node> WhyRow(FlightLine line)
    {
        if (_asking is not { } asking || asking.Code != line.Code || line.Stale is not null
            || !FlightAction.For(line).Any(a => a.Verb == asking.Action.Verb && a.Target == asking.Action.Target && a.Args.SequenceEqual(asking.Action.Args)))
        {
            yield break;
        }
        var action = asking.Action;
        yield return Layout.Builder.HStack(
                Layout.Builder.Text(action.WhyPrompt ?? "why?", 12f, Dim).WAuto(),
                Layout.Builder.TextInput(WhyInput, 14f, Palette.Input, focusOnOpen: true).WStar(),
                Layout.Builder.Text("Enter sends · Esc cancels", 11f, Faint).WAuto())
            .WithGap(10f)
            .RowH(WhyRowHeight);
    }

    /// <summary>Keeps what the last action said, for the page to show under the flights.</summary>
    public void Say(string text) =>
        Volatile.Write(ref _said, string.Join(" · ", text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));

    /// <summary>
    /// The way a flight's Retry move runs on this window: its action through <see cref="Choose"/>; null where this window cannot
    /// command the flight (a snapshot, or a node it only watches), so the band says what failed and draws no dead button.
    /// </summary>
    private Action<FlightAction>? RetryOf(FlightLine line) => CanCommand && WatchOnly(line) is null ? action => Choose(action, line.Code) : null;
}
