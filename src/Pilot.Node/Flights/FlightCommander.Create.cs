using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class FlightCommander
{
    // A flight made and a flight received both claim a code, so they take turns on the one lock.
    private async Task<CommandResult> CreateOneAtATimeAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        CommandResult result;
        CreateSteps? steps = null;
        await _creating.WaitAsync(cancellationToken);
        try
        {
            string? error = null;
            string? made = null;
            string? way = null;
            string? unread = null;
            if (command.Verb == Verbs.CreateFlight)
            {
                steps = new CreateSteps(time);
            }
            try
            {
                if (command.Verb == Verbs.ReceiveFlight)
                {
                    (made, way) = await ReceiveAsync(command, cancellationToken);
                }
                else
                {
                    (made, way, unread) = await CreateAsync(command, steps ?? new CreateSteps(time), cancellationToken);
                }
            }
            catch (FlightException ex)
            {
                error = ex.Message;
            }
            result = state.Complete(command, error, way: way, made: made);
            steps?.WriteLine(Error, made);
            // What the create could not read of the flight's needs (#255) is in the reply only, as plane-git's output is: the card keeps it on the node.
            if (error is null && unread is not null)
            {
                result = result with { Output = unread };
            }
        }
        finally
        {
            _creating.Release();
        }

        // A flight handed over goes on by the node's normal advance (its next leg, or its PR), off this lock and off the reply: the sender
        // is told it was taken as soon as it is, not after a validator or a worker has started (a slow reply is a sender that cannot tell).
        if (result.Ok && command.Verb == Verbs.ReceiveFlight && result.Made is { } received && Advance is { } advance)
        {
            AdvanceOffReply(received, advance, cancellationToken);
        }
        // The item's node label is written off the reply as well: the flight is made and answered first, and a refused label is its own card.
        if (result.Ok && steps?.AfterReply is { } afterReply)
        {
            OffReply(afterReply, cancellationToken);
        }
        // A flight made here is planned off the reply too; one routed to another node (Way set) is planned there.
        if (result.Ok && command.Verb == Verbs.CreateFlight && result.Way is null && result.Made is { } created && Plan is { } plan)
        {
            PlanOffReply(created, command.Who, plan, cancellationToken);
        }
        return result;
    }

    private void PlanOffReply(string code, string who, Func<string, string, CancellationToken, Task<CommandResult>> plan, CancellationToken cancellationToken)
    {
        // Background work, not the command's: what it started to answer the person does not inherit the command's priority for its process starts (ProcessGate).
        var task = ProcessGate.Run(async () =>
        {
            try
            {
                var planned = await plan(code, who, cancellationToken);
                if (!planned.Ok)
                {
                    RaisePlanRefused(code, planned.Error ?? "refused");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                RaisePlanRefused(code, ex.Message);
            }
        });
        _advancing[task] = true;
        _ = task.ContinueWith(t => _advancing.TryRemove(t, out _), TaskScheduler.Default);
    }

    private void OffReply(Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        var task = ProcessGate.Run(async () =>
        {
            try
            {
                await work(cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Error.WriteLine($"create-flight: work after the reply failed: {ex.Message}");
            }
        });
        _advancing[task] = true;
        _ = task.ContinueWith(t => _advancing.TryRemove(t, out _), TaskScheduler.Default);
    }

    private void RaisePlanRefused(string code, string why) =>
        state.RaiseCard(CardBin.Ring, LegCommander.NextStepKind, Verbs.FlightTarget(code), $"{code} was made, but its planner was refused: {LegCommander.OneLine(why)}", why,
            [new CardChoice { Label = $"Plan {code}", Verb = Verbs.PlanFlight, Target = Verbs.FlightTarget(code) }]);

    // The advances running after their receive-flight was answered; a test awaits them (WhenAdvancedAsync).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Task, bool> _advancing = [];

    private void AdvanceOffReply(string code, Func<string, CancellationToken, Task> advance, CancellationToken cancellationToken)
    {
        var task = ProcessGate.Run(async () =>
        {
            try
            {
                await advance(code, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                // The sweep takes the step again every minute; the flight is taken, so this is a card, not a failed receive.
                state.RaiseCard(CardBin.Ring, LegCommander.NextStepKind, Verbs.FlightTarget(code), $"{code} came here, but its next step was refused: {LegCommander.OneLine(ex.Message)}", ex.Message);
            }
        });
        _advancing[task] = true;
        _ = task.ContinueWith(t => _advancing.TryRemove(t, out _), TaskScheduler.Default);
    }

    /// <summary>Completes when the advances that follow the receive-flights answered so far have finished.</summary>
    public Task WhenAdvancedAsync() => Task.WhenAll(_advancing.Keys);

    /// <summary>
    /// Runs <paramref name="call"/> (git, GitHub, a launcher: each takes as long as it takes) with the lock let go, and takes it
    /// again before it returns, whatever came of it. Called under the lock.
    /// </summary>
    private async Task<T> OffLockAsync<T>(Func<Task<T>> call)
    {
        _one.Release();
        try
        {
            return await call();
        }
        finally
        {
            await _one.WaitAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Whether <paramref name="command"/>, a create-flight, is on a GitHub issue that somebody with no say in its repo opened (<see cref="RepoVoices"/>). A session is then not
    /// the one to say that it is flown. False for what names no such issue here: the create says itself what is wrong with it.
    /// </summary>
    /// <exception cref="FlightException">GitHub could not be asked.</exception>
    public async Task<bool> IsOnAnOutsidersIssueAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        if (github is null || !command.Target.StartsWith(Verbs.RepoTargetPrefix, StringComparison.Ordinal)
            || (command.Args ?? []).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)) is not { } given
            || await planes.MainCheckoutAsync(RepoByName.PathOf(command.Target[Verbs.RepoTargetPrefix.Length..], Repos), cancellationToken) is not { } checkout)
        {
            return false;
        }
        var (item, _) = WorkItem.Parse(given, Models.TrackerOf(Path.GetFileName(checkout.TrimEnd('/', '\\'))));
        return item is { Tracker: TrackerKind.GitHub } issue && !await RepoVoices.OpenedAsync(github, checkout, issue.Id, cancellationToken);
    }

    /// <summary>
    /// Makes the flight; returns its code, which the result carries as what it made, where it went when it was made
    /// on another node (<see cref="CommandResult.Way"/>), else null, and what it could not read of the flight's needs (<see cref="SayUnread"/>), else null.
    /// </summary>
    private async Task<(string Code, string? Way, string? Unread)> CreateAsync(CommandRequest command, CreateSteps steps, CancellationToken cancellationToken)
    {
        if (!command.Target.StartsWith(Verbs.RepoTargetPrefix, StringComparison.Ordinal) || command.Target.Length == Verbs.RepoTargetPrefix.Length)
        {
            throw new FlightException($"create-flight takes a repo target, {Verbs.RepoTargetPrefix}<path to its checkout>, not {command.Target}");
        }
        var args = command.Args ?? [];
        var anyway = args.Contains(Verbs.AnywayFlag, StringComparer.Ordinal);
        var unblocks = args.FirstOrDefault(a => a.StartsWith(Verbs.UnblocksFlag + "=", StringComparison.Ordinal))?[(Verbs.UnblocksFlag.Length + 1)..];
        var after = args.FirstOrDefault(a => a.StartsWith(Verbs.AfterFlag + "=", StringComparison.Ordinal))?[(Verbs.AfterFlag.Length + 1)..].Trim();
        args = [.. args.Where(a => a != Verbs.AnywayFlag && !a.StartsWith(Verbs.UnblocksFlag + "=", StringComparison.Ordinal) && !a.StartsWith(Verbs.AfterFlag + "=", StringComparison.Ordinal))];
        var (placed, rest) = TakePlacement(args);
        args = rest;
        if (after is { Length: 0 })
        {
            throw new FlightException($"{Verbs.AfterFlag} takes the code of the flight to wait for, as in {Verbs.AfterFlag} PIL6");
        }
        if (args.Length == 0)
        {
            throw new FlightException("create-flight needs the work item first (an issue number, sc-N or a Shortcut story URL), as in create-flight repo/<path> 1611 [title]");
        }
        // A bare number means the repo's tracker default (repo-trackers), keyed by the checkout's folder name.
        // A repo's name or owner/name (as pilot repos lists it) is resolved here; a rooted path stays a path.
        var givenPath = RepoByName.PathOf(command.Target[Verbs.RepoTargetPrefix.Length..], Repos);
        var mainCheckout = await planes.MainCheckoutAsync(givenPath, cancellationToken);
        steps.Mark("checkout");
        var named = Path.GetFileName((mainCheckout ?? givenPath).TrimEnd('/', '\\'));
        var (parsed, parseError) = WorkItem.Parse(args[0], Models.TrackerOf(named));
        if (parsed is not { } item)
        {
            throw new FlightException($"create-flight: {parseError}");
        }

        // A repo without a PILOT.md does not fly, asked before anything is written or sent on. A path that is no checkout is judged by what comes next.
        var baseRead = mainCheckout is null ? null : await PilotMd.RequireAsync(planes, mainCheckout, cancellationToken);
        steps.Mark("pilot-md");

        // The item is read once: its labels say which node flies it (OtherNodeOf, below) and what it needs of its node (#255), and its title
        // is the flight's when none was given. One read answers both (a second gh round trip cost as much as the first).
        var givenTitle = string.Join(' ', args.Skip(1)).Trim();
        var wantTitle = givenTitle.Length == 0;
        ItemRead? itemRead = mainCheckout is not null && Trackers?.Of(item.Tracker) is { } labelTracker
            ? await labelTracker.ReadAsync(mainCheckout, item.Id, wantTitle, cancellationToken)
            : null;
        var itemLabels = itemRead?.Labels ?? [];
        steps.Mark("item");
        var (needs, needsSource, unread) = await NeedsOfAsync(placed, mainCheckout, itemLabels, cancellationToken);
        var plan = new PlacementPlan(needs, needsSource, placed.On);
        steps.Mark("needs");

        // Only a new flight is refused here: flying and held flights, legs, reviews and landings never come through here. A node in
        // maintenance takes none of its own, and sends this one to a node of the fleet that takes it. So does a node that is not the one
        // --on names, or that lacks what the flight needs or whose taints it does not tolerate (#255). A create another node routed here
        // is never routed again: this node is its authority on its own labels and taints, and judges it as one made here (RoutedReason).
        var localReason = placed.Routed ? RoutedReason(plan) : plan.On is { } on && !string.Equals(on, Machine, StringComparison.OrdinalIgnoreCase) ? $"{Verbs.OnFlag} names {on}" : LocalReason(plan);
        if (localReason is not null)
        {
            if (unblocks is not null)
            {
                throw new FlightException(Models.Maintenance
                    ? $"{Verbs.UnblocksFlag} holds a leg of a flight on this node, which is in maintenance: make the flight when it is out of it"
                    : $"{Verbs.UnblocksFlag} holds a leg of a flight on this node, which is not where this flight is placed ({localReason}): make it here, or without {Verbs.UnblocksFlag}");
            }
            if (placed.Routed)
            {
                throw new FlightException($"{Machine} cannot take this flight: {localReason}");
            }
            var (routed, routedWay, routedOn) = await RouteAsync(TakePlacement(command.Args ?? []).Others, command, item, plan, localReason, cancellationToken);
            steps.Mark($"route {routedOn}");
            CloseCutOffCards(named, item, routed);
            return (routed, routedWay, SayUnread(routed, routedOn, unread));
        }

        var path = givenPath;
        var repoPath = await planes.MainCheckoutAsync(path, cancellationToken)
            ?? throw new FlightException($"{path} is no git checkout");
        var repo = Path.GetFileName(repoPath);
        // --after is resolved before anything is made: an unknown code, or one that would wait for the flight whose leg this one unblocks, makes nothing.
        // Asking a peer lets the lock go, so the code is taken after it, from the state as it is then.
        var (afterLocal, afterPeer) = after is null ? (null, null) : await ResolveAfterAsync(repoPath, NextCodeOf(repo, item), after, unblocks, cancellationToken);
        var flights = state.Flights();
        var archived = state.ArchivedFlightRows();
        var prefix = FlightCodes.PrefixFor(repo, flights, archived);
        var code = FlightCodes.Next(prefix, item.Id, flights, archived)
            ?? throw new FlightException($"{prefix}{item.Id} and its suffixes {FlightCodes.Suffixes} are all taken");

        // One flight per issue: a flight of this repo on this item that has not landed answers for it, so a second is refused naming
        // that one (the caller steers it). --anyway with a why of the caller's own makes one more, and the why is kept on a Handled card.
        // --unblocks is checked before anything is made, so a refusal leaves nothing behind.
        if (unblocks is not null && LegCommander.UnblockRefusal(state, unblocks) is { } notHeld)
        {
            throw new FlightException(notHeld);
        }
        var live = flights.FirstOrDefault(f => f.State != FlightState.Landed && f.Issue == item.Id && f.Tracker == item.Tracker
            && string.Equals(f.Repo, repo, StringComparison.OrdinalIgnoreCase));
        var duplicateWhy = command.Why?.Trim() ?? "";
        if (live is not null)
        {
            var liveState = FlightWaiting.OnHoldText(live) is not null && live.OnHold is { } liveHold ? $"on hold by {liveHold.By}"
                : FlightPlaces.Lower(FlightPlaces.Of(live, state.Legs()));
            var said = $"{item.Noun} already has {live.Code}, {liveState}: steer that one";
            if (!anyway)
            {
                throw new FlightException($"{said}, or give --anyway with --why to make a second");
            }
            if (duplicateWhy.Length == 0)
            {
                throw new FlightException($"{said}; a second flight on it needs --why, naming the reason it is not that one");
            }
        }

        // A flight is flown by one node: a peer that flies this item, or the branch this flight would get, answers for it, and
        // --anyway does not override a flight that is live there (it only overrides a label, which can be stale).
        if (await FlownByPeerAsync(repoPath, item, Planes.BranchOf(code, item), cancellationToken) is { } peerFlight)
        {
            throw new FlightException($"{peerFlight.Code} flies {item.Display} on {peerFlight.Node}: fly it there");
        }
        steps.Mark("peers");
        var otherNode = OtherNodeIn(itemLabels);
        if (otherNode is not null && !anyway)
        {
            throw new FlightException($"{item.Noun} carries the label {PilotMarks.NodeLabel(otherNode)}: it is flying on {otherNode}, not on {Machine}. Fly it there, or give --anyway to create the flight here over {otherNode}'s label");
        }

        var title = givenTitle;
        if (title.Length == 0 && Trackers?.Of(item.Tracker) is { } tracker)
        {
            // No title given: the item's own, so the flight reads as what it is about. Read with the labels above (the one read), before the
            // plane is made, so a refusal for want of one leaves nothing behind.
            string? read;
            if (itemRead is null)
            {
                try
                {
                    read = await tracker.TitleAsync(repoPath, item.Id, cancellationToken);
                }
                catch (FlightException ex)
                {
                    itemRead = new ItemRead([], null, ex.Message);
                    read = null;
                }
            }
            else
            {
                read = itemRead.Title;
            }
            if (itemRead?.TitleFailure is { } failed)
            {
                // A read that failed is no item without a title (pilot #1401): the flight is made untitled, and its PR opening asks again.
                Error.WriteLine($"create-flight {item.Noun}: its title could not be read, so the flight is made untitled and its title is asked again before its PR opens: {failed}");
                read = null;
            }
            title = read?.Trim() ?? "";
            if (title.Length == 0 && tracker.MissingTitle(item) is { } missing)
            {
                throw new FlightException(missing);
            }
        }
        if (title.Length == 0 && item.Tracker != TrackerKind.GitHub && Trackers?.Of(item.Tracker) is null)
        {
            throw new FlightException($"{item.Display} needs a title: this node cannot read a {item.Tracker} item's, so give one as in create-flight repo/<path> {item.Display} <title>");
        }

        steps.Mark("title");
        // What an earlier create of this code left is cleared first, so a held folder is tried again before the plane is made in it.
        foreach (var left in CutOffNotes?.All().Where(n => string.Equals(n.Code, code, StringComparison.OrdinalIgnoreCase)).ToList() ?? [])
        {
            await ClearCutOffAsync(left, card: true, cancellationToken);
        }
        // Noted before git is asked (#2126): cut off from here, the next start removes what was half made.
        CreateNote? note = null;
        Plane plane;
        try
        {
            plane = await planes.MakeAsync(repoPath, code, cancellationToken, item, CutOffNotes is not { } notes ? null : start =>
            {
                note = new CreateNote(code, repoPath, start.Worktree, start.Branch, start.Base, time.GetUtcNow(), repo, item.Tracker, item.Id,
                    command.Target, command.Args ?? [], command.Why, command.Who);
                notes.Add(note);
            }, baseRead);
        }
        // The node lives on and the caller is told, so what was half made goes now; a node that is stopping leaves it to the next start.
        catch (Exception ex) when (note is not null && !cancellationToken.IsCancellationRequested)
        {
            if (ex.Message.Contains("already exists", StringComparison.Ordinal))
            {
                // Git found another program's folder or branch there since the look: it is not this create's to remove.
                CutOffNotes?.Remove(note.Code, note.RepoPath);
            }
            else
            {
                await ClearCutOffAsync(note, card: false, cancellationToken);
            }
            throw;
        }
        steps.Mark("plane");
        // The flight to wait for may have been withdrawn while the plane was made (the lock is let go for git): a code that is gone is nothing to wait for,
        // else the new flight would stay held on it.
        if (afterLocal is not null && !state.Flights().Any(f => string.Equals(f.Code, afterLocal, StringComparison.OrdinalIgnoreCase)) && state.ArchivedRow(afterLocal) is null)
        {
            afterLocal = null;
        }
        // Born connected and settled in this one write, so no look sees it Flying: Settle holds it while the flight before it has not landed.
        state.PutFlight(Settle(new FlightRow
        {
            Code = code,
            Repo = repo,
            RepoPath = plane.RepoPath,
            Issue = item.Id,
            Tracker = item.Tracker,
            Title = title.Length > 0 ? title : null,
            Branch = plane.Branch,
            Worktree = plane.Worktree,
            Base = plane.Base,
            State = FlightState.Flying,
            CreatedAt = time.GetUtcNow(),
            Unblocks = unblocks,
            Connections = afterLocal is null ? [] : [afterLocal],
            PeerConnections = afterPeer is null ? [] : [afterPeer],
            Placement = PlacementOf(plan, placed),
        }));
        CutOffNotes?.Remove(code, repoPath);
        CloseCutOffCards(repo, item, code);
        if (unblocks is not null)
        {
            await HoldForUnblockerAsync(code, unblocks, cancellationToken);
        }
        if (live is not null)
        {
            state.RaiseCard(CardBin.Handled, "second-flight-made", $"flight/{code}", $"{code} was made on {item.Display} beside {live.Code}, with a reason: {LegCommander.OneLine(duplicateWhy)}",
                $"{command.Who} overrode the one-flight rule: {live.Code} was not landed ({live.State}) when {code} was created.\n\nWhy: {duplicateWhy}");
            // Two live flights on one issue: one card offers to withdraw the newer, beside steering the other (a duplicate is withdrawn
            // only by this button or a person's word, never by the node or the watchtower on its own).
            RaiseDuplicate(code, live, item, $"made anyway: {duplicateWhy}");
        }
        steps.Mark("flight");
        // The label is the item's word for which node flies it, not part of making the flight: written once the reply is out (OffReply).
        steps.AfterReply = ct => LabelAsync(repoPath, item, code, otherNode, ct);
        return (code, null, SayUnread(code, null, unread));
    }

    /// <summary>The code the next flight on <paramref name="item"/> of <paramref name="repo"/> would get, for a message; the flight is coded again when it is made.</summary>
    private string NextCodeOf(string repo, WorkItem item)
    {
        var flights = state.Flights();
        var archived = state.ArchivedFlightRows();
        var prefix = FlightCodes.PrefixFor(repo, flights, archived);
        return FlightCodes.Next(prefix, item.Id, flights, archived) ?? $"{prefix}{item.Id}";
    }

    /// <summary>
    /// The flight the new flight <paramref name="code"/> is made to wait for (<c>--after</c>): a flight of this node (its code, live or archived), else one a reachable
    /// peer flies, found as <c>connect</c> finds it. A flight that has landed is nothing to wait for (both null). Refuses an unknown code, and one that waits for the flight
    /// whose leg <paramref name="unblocks"/> holds for this one, which would leave neither. Called under the create lock only (the commander lock is let go while a peer is asked), before anything is made.
    /// </summary>
    private async Task<(string? Local, PeerConnection? Peer)> ResolveAfterAsync(string repoPath, string code, string after, string? unblocks, CancellationToken cancellationToken)
    {
        var held = unblocks is null ? null : unblocks.Split('/', 2)[0];
        string Cycle(string other) => $"{code} cannot wait for {other}: {Verbs.UnblocksFlag} holds a leg of {held} for {code}, and {other} waits for {held}, so neither would leave";
        if (state.Flights().FirstOrDefault(f => string.Equals(f.Code, after, StringComparison.OrdinalIgnoreCase)) is { } other)
        {
            if (held is not null && (string.Equals(other.Code, held, StringComparison.OrdinalIgnoreCase) || WaitsFor(state, other, held)))
            {
                throw new FlightException(Cycle(other.Code));
            }
            // A flight folded into another landed, but its work is in the flight it was folded into: wait for that one.
            if (other.FoldedInto is { Length: > 0 } folded && state.Flights().FirstOrDefault(f => string.Equals(f.Code, folded, StringComparison.OrdinalIgnoreCase)) is { } target)
            {
                return target.State == FlightState.Landed && target.MovedTo is null ? (null, null) : (target.Code, null);
            }
            return other.State == FlightState.Landed && other.MovedTo is null ? (null, null) : (other.Code, null);
        }
        if (state.ArchivedRow(after) is { } archived)
        {
            if (held is not null && string.Equals(archived.Code, held, StringComparison.OrdinalIgnoreCase))
            {
                throw new FlightException(Cycle(archived.Code));
            }
            return archived.MovedTo is null ? (null, null) : (archived.Code, null);
        }
        var (wait, _) = await ResolvePeerWaitAsync(repoPath, code, after, null, cancellationToken, underLock: false);
        return (null, wait);
    }

    /// <summary>
    /// Holds the leg <paramref name="target"/> for the flight <paramref name="code"/> just made to unblock it. The flight exists by now and the checks ran
    /// before it was made, so a refusal here (the leg moved meanwhile) is a card, not a lost flight.
    /// </summary>
    private async Task HoldForUnblockerAsync(string code, string target, CancellationToken cancellationToken)
    {
        try
        {
            if (HoldForUnblocker is null)
            {
                throw new FlightException("this node has no leg commander to hold the leg");
            }
            await HoldForUnblocker(target, code, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            state.RaiseCard(CardBin.Ring, LegCommander.NextStepKind, Verbs.FlightTarget(code), $"{code} was made to unblock {target}, but the leg was not held: {LegCommander.OneLine(ex.Message)}", ex.Message);
        }
    }

    /// <summary>
    /// Says on the item that this node flies it, and with <paramref name="overridden"/> (a create given --anyway over another
    /// node's label) takes that label off and comments why. The flight is made by now, so a refusal is a For-you card, not a lost flight.
    /// </summary>
    private async Task LabelAsync(string repoPath, WorkItem item, string code, string? overridden, CancellationToken cancellationToken, int? pullRequest = null)
    {
        if (Trackers?.Of(item.Tracker) is not { } tracker)
        {
            return;
        }
        await _setup.EnsureAsync(tracker, repoPath, code, cancellationToken);
        try
        {
            await tracker.AddLabelAsync(repoPath, item.Id, PilotMarks.NodeLabel(Machine), cancellationToken);
            if (overridden is not null)
            {
                await tracker.RemoveLabelAsync(repoPath, item.Id, PilotMarks.NodeLabel(overridden), cancellationToken);
                await tracker.CommentAsync(repoPath, item.Id,
                    $"The controller created flight {code} on {Machine} anyway, over the label {PilotMarks.NodeLabel(overridden)}: this item was flying on {overridden}.", cancellationToken);
            }
        }
        catch (FlightException ex)
        {
            state.RaiseCard(CardBin.Handled, "node-label-refused", $"flight/{code}", $"{code} is flying, but {item.Noun} has no {PilotMarks.NodeLabel(Machine)} label", ex.Message);
        }
        // The flight's PR (a hand-over has one already) says which node flies it as its item does; OpenPr gives it the label for a new PR.
        if (pullRequest is { } pr && github is not null)
        {
            try
            {
                await github.AddIssueLabelAsync(repoPath, pr, PilotMarks.NodeLabel(Machine), cancellationToken);
            }
            catch (FlightException ex)
            {
                state.RaiseCard(CardBin.Handled, "node-label-refused", $"flight/{code}", $"{code} is flying, but its PR #{pr} has no {PilotMarks.NodeLabel(Machine)} label: {LegCommander.OneLine(ex.Message)}", ex.Message);
            }
        }
    }

    private readonly RepoSetup _setup = new(state);

    /// <summary>
    /// The For you card of two live flights on one work item of one repo: withdraw <paramref name="code"/> (the one that came second) or keep
    /// both. <paramref name="how"/> says how it came (made anyway, adopted, received).
    /// </summary>
    private void RaiseDuplicate(string code, FlightRow live, WorkItem item, string how) =>
        state.RaiseCard(CardBin.ForYou, DuplicateFlightsKind, $"flight/{code}", $"{code} and {live.Code} both fly {item.Display}",
            $"{live.Code} ({live.State}) and {code} are live on {item.Noun}. {code} was {how}. If it was a mistake and has done no work, withdraw it; otherwise steer {live.Code} and keep both.",
            [
                new CardChoice { Label = $"Withdraw {code}", Verb = Verbs.WithdrawFlight, Target = $"flight/{code}", Args = [$"a duplicate of {live.Code}, made by mistake"] },
                new CardChoice { Label = "Keep both", Verb = Verbs.Dismiss, Target = "" },
            ]);

    /// <summary>
    /// A flight that came here by adopt-flight or receive-flight on an item a live flight of this repo already flies here gets the same
    /// duplicate card as create --anyway (#1130: only the create path raised it, and a second flight reached here no other way said nothing).
    /// </summary>
    private void RaiseDuplicateIfTwin(FlightRow arrived, string how)
    {
        if (state.Flights().FirstOrDefault(f => f.Code != arrived.Code && f.State != FlightState.Landed && f.Issue == arrived.Issue && f.Tracker == arrived.Tracker
                && string.Equals(f.Repo, arrived.Repo, StringComparison.OrdinalIgnoreCase)) is { } live)
        {
            RaiseDuplicate(arrived.Code, live, arrived.Item, how);
        }
    }
}

/// <summary>
/// The steps of one create-flight and how long each took by the node's clock, written as one <c>timing: create-flight</c> line in the node log
/// (the form of the say line's step breakdown), and the work left for after the reply.
/// </summary>
internal sealed class CreateSteps(TimeProvider time)
{
    private readonly long _start = time.GetTimestamp();
    private long _last = time.GetTimestamp();
    private readonly List<(string Name, long Ms)> _steps = [];

    /// <summary>What the create does once its answer is out (the node label); null when there is none.</summary>
    public Func<CancellationToken, Task>? AfterReply { get; set; }

    /// <summary>Ends the step called <paramref name="name"/>: the time since the one before.</summary>
    public void Mark(string name)
    {
        var now = time.GetTimestamp();
        _steps.Add((name, (long)time.GetElapsedTime(_last, now).TotalMilliseconds));
        _last = now;
    }

    public void WriteLine(TextWriter log, string? code)
    {
        var total = (long)time.GetElapsedTime(_start, time.GetTimestamp()).TotalMilliseconds;
        try
        {
            log.WriteLine($"timing: create-flight {code ?? "refused"} ({total} ms: {string.Join(", ", _steps.Select(s => $"{s.Name} {s.Ms} ms"))})");
            log.Flush();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
