using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public sealed partial class NodeState
{
    /// <summary>The cards, newest first; open ones only when <paramref name="openOnly"/>.</summary>
    public CardRow[] Cards(bool openOnly = false)
    {
        lock (_gate)
        {
            return [.. (openOnly ? OpenCards() : _cards.Values).OrderByDescending(c => c.RungAt).ThenByDescending(c => c.Id, StringComparer.Ordinal)];
        }
    }

    /// <summary>
    /// <see cref="Cards"/> without those that are shown on this machine only (<see cref="CardRow.ThisMachineOnly"/>). What the node says of its cards (the digest, the summary and the records it is made from,
    /// what has gone stale, what the watchtower is told) is read on other machines too, so it is said of these.
    /// </summary>
    public CardRow[] CardsForAll(bool openOnly = false) => [.. Cards(openOnly).Where(c => !c.ThisMachineOnly)];

    /// <summary>The card a command's <paramref name="target"/> or a card's subject names, when that one is shown on this machine only (<see cref="CardRow.ThisMachineOnly"/>); null for any other.</summary>
    public CardRow? CardOfThisMachineOnly(string target) =>
        target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal) && FindCard(target[Verbs.CardTargetPrefix.Length..]) is { ThisMachineOnly: true } card ? card : null;

    /// <summary>
    /// The cards of one <paramref name="kind"/> about one <paramref name="subject"/>, open and closed, newest first: what a look that asks
    /// once per cause reads at every pass, without copying and sorting the whole store as <see cref="Cards"/> does.
    /// </summary>
    public CardRow[] CardsOf(string kind, string subject)
    {
        lock (_gate)
        {
            return [.. CardsKeyed(kind, subject).OrderByDescending(c => c.RungAt).ThenByDescending(c => c.Id, StringComparer.Ordinal)];
        }
    }

    /// <summary>
    /// Raises a card, numbered by the node; returns it. A card of the same kind about the same subject still open is
    /// that card, not a second one: one event, one card. A Handled card is born closed, a line and nothing to answer.
    /// </summary>
    /// <param name="link">The page the card is about (a flight's PR), opened from the card.</param>
    /// <param name="attachment">The id of the image the node keeps for the card, with <paramref name="attachmentExt"/> its extension.</param>
    /// <param name="cause">
    /// What the card is about for a person's dismissal to be remembered (#853): a card of this kind and subject that a person dismissed
    /// is not raised again for the same cause, which is this key, or the title when none is given. Pass a stable key where the title
    /// carries a part that changes for one cause (an age, a count), and put in it what makes a new cause (a PR's head, a go-around's count).
    /// </param>
    /// <param name="process">A busy-process card's process and the ancestors that name its work (PIL1884): the card stores it, and a settled or dismissed card of another process of the same chain holds this raise.</param>
    /// <param name="askedBy">The assistant's session an ask card is about (<see cref="CardKinds.AssistantAsk"/>), and <paramref name="why"/> the message it acted on.</param>
    /// <param name="thisMachineOnly">Whether no other machine is shown the card (<see cref="CardRow.ThisMachineOnly"/>). A card about such a card is shown on this machine only as well, whoever raises it: it says what was asked there, or what was done with it.</param>
    /// <param name="pairing">What the window of a pairing shows (<see cref="CardRow.Pairing"/>), for the card of one.</param>
    /// <param name="raisedBy">The session that raised it (<see cref="CardRow.RaisedBy"/>).</param>
    /// <param name="settledBy">What closes it (<see cref="CardRow.SettledBy"/>). An open card with another fact is not this one: what it says would close with that fact.</param>
    /// <param name="heldBack">Given, the card is raised held (<see cref="CardRow.Held"/>): open in Handled, silent, until <see cref="ShowHeldCard"/>; <paramref name="bin"/> is then not read.</param>
    public CardRow RaiseCard(CardBin bin, string kind, string subject, string title, string? detail = null, IReadOnlyList<CardChoice>? choices = null, string? link = null, string? askedBy = null, string? why = null, string? summary = null, string? attachment = null, string? attachmentExt = null, string? cause = null, string? aboutCard = null, CardProcess? process = null, CardQuestion[]? questions = null, string? questionsAction = null, bool thisMachineOnly = false, PairingRow? pairing = null, CardAuthor? raisedBy = null, CardHeld? heldBack = null, CardFact? settledBy = null)
    {
        if (heldBack is not null)
        {
            return RaiseCardCore(CardBin.Handled, kind, subject, title, detail, choices, link, askedBy, why, summary, attachment, attachmentExt, cause, aboutCard, out _, held: true, process: process, questions: questions, questionsAction: questionsAction, thisMachineOnly: thisMachineOnly, pairing: pairing, raisedBy: raisedBy, settledBy: settledBy, heldBack: heldBack);
        }
        // PIL1325: a card for a person whose every choice waits on something that clears by itself (a review that starts once the legs
        // land) is a Handled line saying so, not a card to press a refused button on.
        // A PR-ready card is the exception: while legs are open its wait is LegCommander.ShowLegWait's, which closes the card with the
        // LegWaitOutcome the restore sweep reads. A Handled line here would read as a closed merge card and the card never came back.
        if (bin is CardBin.ForYou or CardBin.Ring && kind != LegCommander.PrReady && choices is { Count: > 0 })
        {
            lock (_gate)
            {
                if (SelfClearingReason(choices, kind) is { } selfClearing)
                {
                    // Raised again while the cause stands, it is the same line, not one more (#1325's review, R1.3): an open card of this kind
                    // and subject is that card, as for any raise, and so is the newest card of it when the node closed it for this very reason
                    // (a Handled line this raise wrote before, or a card the sync closed with the reason as its outcome).
                    if (CardsKeyed(kind, subject).FirstOrDefault(c => c.State == CardState.Open) is { } open)
                    {
                        return open;
                    }
                    // The line is matched by the reason it ends with, never by the caller's detail, which may change per call (an age, a count).
                    var reasonLine = $"Nothing to press: {selfClearing}.";
                    var said = $"{detail}{(detail is { Length: > 0 } ? " " : "")}{reasonLine}";
                    if (CardsKeyed(kind, subject).OrderByDescending(c => c.At).ThenBy(c => c.Id, Comparer<string>.Create((a, b) => -CardIds.CompareWithinShape(a, b))).FirstOrDefault() is
                        { State: CardState.Closed, ClosedBy: "node" } newest
                        && (newest.Bin == CardBin.Handled && newest.Detail is { } line && line.EndsWith(reasonLine, StringComparison.Ordinal) || newest.Outcome == selfClearing))
                    {
                        return newest;
                    }
                    return RaiseCardCore(CardBin.Handled, kind, subject, title, said, choices, link, askedBy, why, summary, attachment, attachmentExt, cause, aboutCard, out _, process: process, questions: questions, questionsAction: questionsAction, thisMachineOnly: thisMachineOnly, pairing: pairing, raisedBy: raisedBy, settledBy: settledBy);
                }
            }
        }
        // A card about a fixer or review that failed is held while the same thing is tried again (#2220), before the investigator and the judge.
        if (bin is CardBin.ForYou or CardBin.Ring && Retries is { } retries && CardRetries.Watches(kind, subject))
        {
            var open = CardsOf(kind, subject).FirstOrDefault(c => c.State == CardState.Open && c.SettledBy == settledBy && c.Held?.By != CardHeld.Investigator);
            var trying = retries.Trying(kind, subject, detail, choices, open);
            if (open is not null)
            {
                if (open.Held is not null && trying is null)
                {
                    ReleaseRetry(open.Id, "nothing tries it any more");
                }
                return FindCard(open.Id) ?? open;
            }
            if (trying is not null)
            {
                return RaiseCardCore(CardBin.Handled, kind, subject, title, detail, choices, link, askedBy, why, summary, attachment, attachmentExt, cause, aboutCard, out _, held: true, process: process, questions: questions, questionsAction: questionsAction, thisMachineOnly: thisMachineOnly, pairing: pairing, raisedBy: raisedBy, settledBy: settledBy,
                    heldBack: new CardHeld { Bin = bin, By = CardHeld.Retry, Why = trying });
            }
        }
        // With the brain to ask (PIL855), a card that would ring is first filed in For you, silent, and rings only on the brain's verdict
        // (RingJudge): the old path, a ring at once, is what runs with no judge, and what the judge itself falls back to.
        // With the switch on (PIL1285), a card bound for the ring waits in Handled, silent, until an investigator decides it; nothing else
        // rings the person. Off, the investigator holds nothing and the path below is as before.
        if (bin == CardBin.Ring && Investigations is { } investigations && investigations.Holds(kind, choices) && NodePresses?.Invoke(kind, subject, detail, choices) != true)
        {
            // Filed in Handled, open: no client counts, shows or notifies a Handled card, so a held card is silent until the investigator
            // rings it (PIL1699 cause 3). It is the one open Handled card; UpdateCard moves it to Ring (or leaves it where it is when quieted).
            var waiting = RaiseCardCore(CardBin.Handled, kind, subject, title, Investigator.HeldLead + detail, choices, link, askedBy, why, summary, attachment, attachmentExt, cause, aboutCard, out var made, held: true, process: process, questions: questions, questionsAction: questionsAction, thisMachineOnly: thisMachineOnly, pairing: pairing, raisedBy: raisedBy, settledBy: settledBy);
            if (made)
            {
                investigations.Hold(waiting);
            }
            return waiting;
        }
        if (bin != CardBin.Ring || RingJudge is not { CanJudge: true } judge || !RingJudge.Wants(kind, choices) || NodePresses?.Invoke(kind, subject, detail, choices) == true)
        {
            return RaiseCardCore(bin, kind, subject, title, detail, choices, link, askedBy, why, summary, attachment, attachmentExt, cause, aboutCard, out _, process: process, questions: questions, questionsAction: questionsAction, thisMachineOnly: thisMachineOnly, pairing: pairing, raisedBy: raisedBy, settledBy: settledBy);
        }
        var card = RaiseCardCore(CardBin.ForYou, kind, subject, title, detail, choices, link, askedBy, why, summary, attachment, attachmentExt, cause, aboutCard, out var created, process: process, questions: questions, questionsAction: questionsAction, thisMachineOnly: thisMachineOnly, pairing: pairing, raisedBy: raisedBy, settledBy: settledBy);
        // Only a card this call made: an open one of the same kind and subject is returned as it is, and is not judged again.
        if (created)
        {
            judge.Begin(card);
        }
        return card;
    }

    /// <summary>What still tries a failed thing (<see cref="Flights.CardRetries"/>); null holds no card for a retry.</summary>
    public CardRetries? Retries { get; set; }

    /// <summary>Whether the node's press has looked at a card (<see cref="Flights.NodePress.Looked"/>): until then a card it would press is being tried.</summary>
    public Func<string, bool>? NodeLooked { get; set; }

    /// <summary>
    /// Shows a card held for a retry. One bound for the ring goes the way of any ring: the investigator holds it, else the ring judge is asked,
    /// else it rings. False when it is not held for a retry.
    /// </summary>
    public bool ReleaseRetry(string id, string why)
    {
        if (FindCard(id) is not { State: CardState.Open, Held: { By: CardHeld.Retry } held } card)
        {
            return false;
        }
        var investigated = held.Bin == CardBin.Ring && Investigations is { } holds && holds.Holds(card.Kind, card.Choices);
        var judged = !investigated && held.Bin == CardBin.Ring && RingJudge is { CanJudge: true } && RingJudge.Wants(card.Kind, card.Choices);
        if (!investigated && !judged)
        {
            return ShowHeldCard(id, why);
        }
        CardRow next;
        lock (_gate)
        {
            if (!_cards.TryGetValue(card.Id, out var now) || now.State != CardState.Open || now.Held is null)
            {
                return false;
            }
            var detail = string.IsNullOrWhiteSpace(now.Detail) ? $"Shown now: {why}." : $"Shown now: {why}.{ParagraphBreak}{now.Detail}";
            next = now with { Held = null, Bin = investigated ? CardBin.Handled : CardBin.ForYou, Detail = investigated ? Investigator.HeldLead + detail : detail };
            Publish(new CardChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Card = next });
        }
        if (investigated)
        {
            Investigations?.Hold(next);
        }
        else
        {
            RingJudge?.Begin(next);
        }
        return true;
    }

    /// <summary>
    /// How long a person's dismissal keeps the same cause from being raised again (#853): a day. Past it the cause rings again if it is
    /// still, or once more, there. Not the stale-card hours (2): a dismissed card back every two hours is the nagging #853 set out to end.
    /// </summary>
    public TimeSpan DismissalHolds { get; set; } = TimeSpan.FromDays(1);

    /// <summary>The investigator (<see cref="Flights.Investigator"/>, PIL1285): with the switch on it holds a ring until a run decides it; null holds none.</summary>
    public Investigator? Investigations { get; set; }

    /// <summary>The brain's word before a ring (<see cref="Flights.RingJudge"/>); null rings at once, as before.</summary>
    public RingJudge? RingJudge { get; set; }

    /// <summary>
    /// Whether the node presses a card raised with this kind, subject, detail and choices itself now
    /// (<see cref="Flights.NodePress.WouldPress"/>): such a card is never sent to the ring judge.
    /// </summary>
    public Func<string, string, string?, IReadOnlyList<CardChoice>?, bool>? NodePresses { get; set; }

    private CardRow RaiseCardCore(CardBin bin, string kind, string subject, string title, string? detail, IReadOnlyList<CardChoice>? choices, string? link, string? askedBy, string? why, string? summary, string? attachment, string? attachmentExt, string? cause, string? aboutCard, out bool created, bool held = false, CardProcess? process = null, CardQuestion[]? questions = null, string? questionsAction = null, bool thisMachineOnly = false, PairingRow? pairing = null, CardAuthor? raisedBy = null, CardHeld? heldBack = null, CardFact? settledBy = null)
    {
        created = false;
        // A line is a Handled card born closed; a held card is Handled too but open, and takes the rules of an open card.
        var line = bin == CardBin.Handled && !held;
        lock (_gate)
        {
            // A held card (#2220) stands for its own raiser only: nobody else's words may go into a card that is not shown, so a raise that is not
            // held passes over it. A held one is the same card only by its title, as a different thing flagged would otherwise be dropped.
            if (!line && CardsKeyed(kind, subject).Where(c => c.State == CardState.Open && c.SettledBy == settledBy && (heldBack is null
                    ? c.Held is null
                    : (c.Cause ?? c.Title) == (cause ?? title) && (c.Held is null || c.RaisedBy?.Name == raisedBy?.Name)))
                .OrderBy(c => c.Held is null ? 0 : 1).FirstOrDefault() is { } open)
            {
                return open;
            }
            // The key a dismissal is remembered by, taken before the hold's words decorate the title: a card dismissed before the hold, one
            // raised during it and one raised after the release all share it, so the hold neither breaks a dismissal nor ends one (#853).
            var key = cause ?? title;
            if (!line && OnHoldOf(subject) is { } onHold && FlightWaiting.OnHoldText(onHold) is { } said)
            {
                // The owner's hold (#771): the card says so. Its choices are all kept, never stripped: a card raised once (an overlap's Connect
                // and Plan) is not raised again on the release, so what it offers must still be there; the dispatch gate refuses a button the
                // hold forbids, with the hold's words, and the release takes this note off (LiftHoldFromCards).
                title = $"{title} ({said})";
                detail = $"{HeldLead}{said}.{HeldLeadMiddle}{onHold.Code}{HeldLeadEnd}{(detail is { Length: > 0 } ? " " + detail : "")}";
            }
            var now = _time.GetUtcNow();
            // A card a person dismissed for this cause is not raised again by the next look (#853): the caller gets the dismissed card, and
            // nothing is stored, published, rung or said. Read from the cards themselves, so a journal replay or a snapshot restores it.
            // It holds for DismissalHolds after the dismissal: a cause that comes back later (a watchtower that keeps ending again a week on)
            // rings again, and one still there is not nagged about inside the window (PIL855's review).
            // An investigator's quiet outcome on a card about a process holds the same way (PIL1709): the still-busy process it settled is
            // neither raised nor investigated again, nor is a worker's settled wait (PIL1768).
            if (!line && CardsKeyed(kind, subject).Where(c => (IsPersonsDismissal(c) || IsInvestigatorsSettling(c)) && (c.Cause ?? c.Title) == key
                    && c.ClosedAt is { } closed && now - closed < DismissalHolds)
                .OrderByDescending(c => c.ClosedAt).FirstOrDefault() is { } dismissed)
            {
                return dismissed;
            }
            // The next arm of a chain a card settled or a person dismissed is held the same way (PIL1884): another process of the same image
            // name under a shared living script runner has the card's fate, and rings nothing.
            if (!line && ChainHoldOf(kind, subject, process, now) is { } chained)
            {
                return chained;
            }
            // A landed flight (a folded or moved one lands too) has nothing left to ring about: a leg or worker card for it is a card
            // about a cause already settled (#799 rule 2, row c3651). It is not stored or published; the caller gets the card it would
            // have raised, closed. Said nowhere else: a Handled line per look of the watch would only be noise.
            if (!line && LegFlightOf(subject) is { } landedCode && _flights.TryGetValue(landedCode, out var landed) && landed.State == FlightState.Landed)
            {
                return new CardRow
                {
                    Id = "c0", Bin = CardBin.Handled, Kind = kind, Subject = subject, Title = title, Detail = detail, Choices = [], At = now,
                    State = CardState.Closed, Outcome = $"{landedCode} landed already", ClosedBy = "node", ClosedAt = now,
                };
            }
            // The id, minted once: <CODE>c<n> for a card about a flight this node holds, the node-wide c<n> for every other (PIL1486).
            var id = NextCardId(HeldFlightCodeOf(subject));
            // One PR, one merge card: a pr-ready card replaces an older open merge card of the same subject, however it got there.
            // The cards about a replaced card close once the new card exists (_deferredCloses): a Handled line raised in between would take
            // the id this card is about to take.
            var replaced = new List<CardRow>();
            if (!line && kind == LegCommander.PrReady)
            {
                _deferredCloses = replaced;
                try
                {
                    foreach (var older in OpenCards().Where(c => IsMergeKind(c.Kind) && c.Subject == subject).ToList())
                    {
                        Publish(new CardChangedEvent { Seq = _seq + 1, At = now, Card = older with { State = CardState.Closed, Outcome = $"replaced by {id}", ClosedBy = "node", ClosedAt = now, Answering = null } });
                    }
                }
                finally
                {
                    _deferredCloses = null;
                }
            }
            var card = new CardRow
            {
                Id = id,
                Bin = bin,
                Kind = kind,
                Subject = subject,
                Title = title,
                Detail = detail,
                Summary = CardSummaries.Resolve(summary, detail, kind, subject, title, choices ?? []),
                // A choice the node would refuse already (its flight is held) is born marked, not offered until the next sweep (#792).
                Choices = Available(choices ?? [], kind),
                Link = link,
                AskedBy = askedBy,
                Why = why,
                // The key a dismissal is remembered by, fixed when the card is raised: a later rewording of its title (the brain's, PIL855)
                // cannot move it, so a dismissed card raised again for the same cause stays dismissed (#853).
                Cause = key,
                AboutCard = aboutCard,
                Process = process,
                Questions = questions,
                QuestionsAction = questions is null ? null : questionsAction,
                ThisMachineOnly = thisMachineOnly || CardOfThisMachineOnly(subject) is not null || aboutCard is not null && CardOfThisMachineOnly(Verbs.CardTarget(aboutCard)) is not null,
                Pairing = pairing,
                RaisedBy = raisedBy,
                SettledBy = settledBy,
                Held = heldBack,
                Attachment = attachment,
                AttachmentExt = attachment is null ? null : attachmentExt,
                At = now,
                State = line ? CardState.Closed : CardState.Open,
                Outcome = line ? "handled" : null,
                ClosedBy = line ? "node" : null,
                ClosedAt = line ? now : null,
            };
            card = card with { Commits = CommitsOf(card, link) };
            Publish(new CardAddedEvent { Seq = _seq + 1, At = now, Card = card });
            created = true;
            foreach (var done in replaced)
            {
                CloseCardsAboutClosed(done);
            }
            return card;
        }
    }

    /// <summary>
    /// The next card id: <paramref name="code"/> null is the node-wide <c>c&lt;n&gt;</c>, else the flight's <c>&lt;code&gt;c&lt;n&gt;</c>. One pass over the
    /// cards. The node-wide count is one past the highest c&lt;n&gt; among the live cards and the archive's: archiving a flight takes its Handled
    /// cards out of <c>_cards</c> and can lower the live maximum, so the archive's own highest keeps an id from coming back. A flight's count
    /// is one past the highest of its number among the live cards, the archive's, and the one a withdrawal of that code named (a withdrawal
    /// drops every card about the flight and frees the code, so its count would else restart at 1). Under the lock.
    /// </summary>
    private string NextCardId(string? code)
    {
        // Read off the index the table's writers keep (NodeState.CardIndex), not off every card at every raise (#886).
        var max = code is null ? _nodeWideMax : _flightMax.GetValueOrDefault(code);
        var archived = code is null ? Archive?.HighestNodeWideCard() : Archive?.HighestFlightCard(code);
        return code is null ? CardIds.NodeWide(Math.Max(max, archived ?? 0) + 1) : CardIds.ForFlight(code, Math.Max(max, archived ?? 0) + 1);
    }

    /// <summary>The highest card id of flight <paramref name="code"/> among the live cards (null when none): what a withdrawal names before it drops them.</summary>
    public string? HighestFlightCardId(string code)
    {
        lock (_gate)
        {
            string? best = null;
            var max = 0;
            foreach (var card in _cards.Values)
            {
                if (CardIds.TryParse(card.Id, out var of, out var number) && of is not null && number > max && string.Equals(of, code, StringComparison.OrdinalIgnoreCase))
                {
                    max = number;
                    best = card.Id;
                }
            }
            return best;
        }
    }

    /// <summary>
    /// The code, written as the node's own flight writes it, of the flight a card with <paramref name="subject"/> is about; null when it is about none
    /// this node holds (a peer's flight, a typo, node, a session, a hand PR), so the card stays node-wide. Live or archived. Under the lock.
    /// </summary>
    private string? HeldFlightCodeOf(string subject)
    {
        string? written = null;
        if (subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal))
        {
            written = subject[Verbs.FlightTargetPrefix.Length..].Split('/')[0];
        }
        else if (subject.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal))
        {
            written = CardIds.TryParse(subject[Verbs.CardTargetPrefix.Length..], out var of, out _) ? of : null;
        }
        else if (subject.StartsWith(Verbs.PrTargetPrefix, StringComparison.Ordinal))
        {
            var rest = subject[Verbs.PrTargetPrefix.Length..];
            var hash = rest.LastIndexOf('#');
            if (hash > 0 && int.TryParse(rest.AsSpan(hash + 1), out var pr))
            {
                var repo = rest[..hash];
                return _flights.Values.FirstOrDefault(f => f.PullRequest == pr && string.Equals(PrMarks.RepoOf(f.PullRequestUrl), repo, StringComparison.OrdinalIgnoreCase))?.Code;
            }
        }
        if (string.IsNullOrEmpty(written))
        {
            return null;
        }
        return _flights.Values.FirstOrDefault(f => string.Equals(f.Code, written, StringComparison.OrdinalIgnoreCase))?.Code
            ?? (Archive?.Find(written) is { } row ? row.Code : null);
    }

    /// <summary>Cards closed while a raise is still to add its own card: the cards about them close after it (PIL1290). Under the lock.</summary>
    private List<CardRow>? _deferredCloses;

    /// <summary>
    /// The card a typed id names: the exact id first, else the one card whose id differs only in case (<c>pil1410c3</c> is <c>PIL1410c3</c>,
    /// as flight codes are read elsewhere). Two cards that differ only in case name none. Null when there is no such card.
    /// </summary>
    public CardRow? FindCard(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }
        lock (_gate)
        {
            if (_cards.TryGetValue(id, out var exact))
            {
                return exact;
            }
            CardRow? found = null;
            foreach (var card in _cards.Values)
            {
                if (string.Equals(card.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    if (found is not null)
                    {
                        return null;
                    }
                    found = card;
                }
            }
            return found;
        }
    }

    /// <summary>True when the card with <paramref name="id"/> is open (PIL1290: what a raise that names a card links to).</summary>
    public bool IsCardOpen(string id)
    {
        lock (_gate)
        {
            return _cards.TryGetValue(id, out var card) && card.State == CardState.Open;
        }
    }

    /// <summary>
    /// PIL1290: a card closed just now closes the open cards about it (their <see cref="CardRow.AboutCard"/>), each with an outcome naming it
    /// and what became of it, and a Handled line says so. Called from <see cref="Publish"/>, never from a journal replay. Each close is
    /// itself a published close, so a chain of cards unwinds and a cycle ends: a card closes once.
    /// </summary>
    private void CloseCardsAboutClosed(CardRow closed)
    {
        foreach (var about in OpenCards().Where(c => c.AboutCard == closed.Id && c.Id != closed.Id).ToList())
        {
            if (_cards[about.Id].State != CardState.Open)
            {
                continue;
            }
            var now = _time.GetUtcNow();
            var outcome = $"{closed.Id} closed: {closed.Outcome ?? "closed"}";
            Publish(new CardChangedEvent { Seq = _seq + 1, At = now, Card = about with { State = CardState.Closed, Outcome = outcome, ClosedBy = "node", ClosedAt = now, Answering = null } });
            RaiseCardCore(CardBin.Handled, CardKinds.NodeRan, Verbs.CardTarget(about.Id), $"{about.Id} closed with {closed.Id}: {closed.Outcome ?? "closed"}",
                $"{about.Id} ({about.Title}) asked about {closed.Id} ({closed.Title}), which was closed: {closed.Outcome ?? "closed"}.", null, null, null, null, null, null, null, null, null, out _);
        }
    }

    private const string HeldLead = "The flight is ";
    private const string HeldLeadMiddle = " The node takes no step for it until it is released (mcp__pilot__flight_unground ";
    /// <summary>The wording the previous release stored on a hold card; read back so a card raised before an update still loses its note.</summary>
    private const string LegacyHeldLeadMiddle = " The node takes no step for it until it is released (pilot flight unground ";
    private const string HeldLeadEnd = "); a choice below that would is refused with the hold's words.";

    /// <summary>
    /// The release of the hold on flight <paramref name="code"/> (#771): the open cards about it that were raised while it was held lose the
    /// note that said so (the on-hold words on their title, the lead of their detail), and keep everything else, choices included. Read
    /// back from the card's own text, so it holds for a card raised before a node restart too.
    /// </summary>
    public void LiftHoldFromCards(string code)
    {
        lock (_gate)
        {
            var subject = Verbs.FlightTarget(code);
            var under = subject + "/";
            foreach (var card in OpenCards().Where(c => IsAbout(c, subject, under)).ToList())
            {
                if (card.Detail is not { } detail || !detail.StartsWith(HeldLead + "on hold by ", StringComparison.Ordinal))
                {
                    continue;
                }
                var middle = detail.IndexOf(HeldLeadMiddle, StringComparison.Ordinal);
                if (middle < 0)
                {
                    middle = detail.IndexOf(LegacyHeldLeadMiddle, StringComparison.Ordinal);
                }
                var end = middle < 0 ? -1 : detail.IndexOf(HeldLeadEnd, middle, StringComparison.Ordinal);
                if (end < 0)
                {
                    continue;
                }
                var said = detail[HeldLead.Length..(middle - 1)];
                var rest = detail[(end + HeldLeadEnd.Length)..].TrimStart();
                var title = card.Title.EndsWith($" ({said})", StringComparison.Ordinal) ? card.Title[..^(said.Length + 3)] : card.Title;
                UpdateCard(card.Id, title, rest.Length > 0 ? rest : null, card.Choices, card.Link);
            }
        }
    }

    /// <summary>The flight on the owner's hold that a card's subject (<c>flight/&lt;code&gt;</c> or <c>flight/&lt;code&gt;/&lt;leg&gt;</c>) is about; null when it is about none, or the flight is not held.</summary>
    private FlightRow? OnHoldOf(string subject)
    {
        if (!subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal))
        {
            return null;
        }
        var code = subject[Verbs.FlightTargetPrefix.Length..].Split('/')[0];
        return _flights.Values.FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase) && f.OnHold is not null);
    }

    /// <summary>
    /// A card a person dismissed (<c>dismissed</c> or <c>dismissed: why</c>, closed by a client or a session): not one the node closed
    /// itself, whether its stale sweep (<see cref="StaleCards.ClosedBy"/>) or a landing, which say <c>node</c>.
    /// </summary>
    internal static bool IsPersonsDismissal(CardRow card) =>
        card.State == CardState.Closed && card.Outcome is { } outcome && outcome.StartsWith("dismissed", StringComparison.Ordinal)
        && !string.IsNullOrEmpty(card.ClosedBy) && card.ClosedBy != StaleCards.ClosedBy;

    /// <summary>
    /// A card about a process an investigator settled as needing nothing of the person (its quiet outcome, closed by the node). Process
    /// subjects only: a process key names one process (pid and start), so a new process is a new subject; it rings unless it is the next
    /// arm of the same living chain (<see cref="ChainHoldOf"/>, PIL1884), while a
    /// flight's subject outlives its cause and a day's hold there would hide a real second failure from the person and the
    /// investigator alike (PIL1709). A worker's wait (<see cref="Pilot.Node.Flights.LegWatch.Waiting"/>) holds too (PIL1768); every one is raised with a
    /// Cause naming that one wait (<c>LegWatch.WaitCause</c>), so no check for it is needed here: a new wait or the worker working again changes the cause, so it still rings. A session's wait (<see cref="CardKinds.SessionWaiting"/>, PIL1927) holds the same way; its cause (<c>LegWatch.SessionWaitCause</c>) names the one wait, so a new wait still cards. The idle path (worker-idle, the nudge) holds for the same settled wait too, until it ends (a person's prompt, the worker taking up work through the node) or the hold passes (PIL1981). A worker's stall (worker-idle with a <c>LegWatch.StallCause</c>, PIL1988) holds until the worker takes a turn, which makes a new cause; a worker-idle card with no stall cause still comes back.
    /// </summary>
    internal static bool IsInvestigatorsSettling(CardRow card) =>
        card.State == CardState.Closed && card.Outcome == Pilot.Node.Flights.Investigator.QuietOutcome && card.ClosedBy == "node"
        && (card.Subject.StartsWith(Pilot.Node.Flights.StraySweep.SubjectPrefix, StringComparison.Ordinal)
            || card.Kind == Pilot.Node.Flights.LegWatch.Waiting || card.Kind == CardKinds.SessionWaiting
            || card.Kind == Pilot.Node.Flights.LegWatch.Idle && card.Cause is { } cause && Pilot.Node.Flights.LegWatch.IsStallCause(cause));

    /// <summary>The flight code of a subject naming a leg or anything under one (<c>flight/&lt;code&gt;/&lt;leg&gt;</c>); null for a flight's own subject or any other.</summary>
    private static string? LegFlightOf(string subject)
    {
        if (!subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal))
        {
            return null;
        }
        var parts = subject[Verbs.FlightTargetPrefix.Length..].Split('/');
        return parts.Length >= 2 && parts[0].Length > 0 ? parts[0] : null;
    }

    /// <summary>
    /// Rings an open card again where it is (#799 rule 5, #797 rule 7): one <see cref="CardChangedEvent"/> with <see cref="CardRow.RungAgainAt"/> set to
    /// now, so it sorts first again on every client and pushes as a change. Its id, kind, choices and <see cref="CardRow.At"/> stay, so
    /// no second card says what the first already did. With <paramref name="waited"/> (how long it has waited, as a person says it) the card's
    /// summary ends in "Waiting 1 h for you."; a second ring replaces that mark. False when it is not open.
    /// </summary>
    public bool RingAgain(string id, string? waited = null)
    {
        lock (_gate)
        {
            if (!_cards.TryGetValue(id, out var card) || card.State != CardState.Open)
            {
                return false;
            }
            var now = _time.GetUtcNow();
            var summary = card.Summary;
            if (waited is { Length: > 0 })
            {
                var plain = WaitingMark().Replace(summary ?? "", "").TrimEnd();
                summary = plain.Length == 0 ? $"Waiting {waited} for you." : $"{plain} Waiting {waited} for you.";
            }
            Publish(new CardChangedEvent { Seq = _seq + 1, At = now, Card = card with { RungAgainAt = now, Summary = summary } });
            return true;
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*Waiting [^.]* for you\.$")]
    private static partial System.Text.RegularExpressions.Regex WaitingMark();

    /// <summary>Closes an open card with what became of it; false when it is not open (closed already, or no such card).</summary>
    public bool CloseCard(string id, string outcome, string closedBy)
    {
        lock (_gate)
        {
            if (!_cards.TryGetValue(id, out var card) || card.State != CardState.Open)
            {
                return false;
            }
            var now = _time.GetUtcNow();
            // The answer underway ends with the card: what it came to is the outcome now.
            Publish(new CardChangedEvent { Seq = _seq + 1, At = now, Card = card with { State = CardState.Closed, Outcome = outcome, ClosedBy = closedBy, ClosedAt = now, Answering = null } });
            return true;
        }
    }

    /// <summary>
    /// Takes the answer to an open card, atomically, so two presses that race cannot both run (#792): the card then says, on every client,
    /// that this choice is underway, by whom and since when (one <see cref="CardChangedEvent"/>). Taken is null when it was not taken:
    /// another answer to the card is underway and younger than <paramref name="stuckAfter"/> (Underway names it, and the card is left as it
    /// is), or the card is not open (both null). An answer underway for longer is stuck, so it no longer shields the card: the new
    /// one takes its place, and the old one's clearing of the mark then finds it is not its own and leaves it.
    /// </summary>
    public (CardAnswering? Taken, CardAnswering? Underway) BeginAnswering(string id, string choice, string by, string? waiting, TimeSpan stuckAfter)
    {
        lock (_gate)
        {
            if (!_cards.TryGetValue(id, out var card) || card.State != CardState.Open)
            {
                return (null, null);
            }
            var now = _time.GetUtcNow();
            if (card.Answering is { } underway && now - underway.At < stuckAfter)
            {
                return (null, underway);
            }
            var taken = new CardAnswering { Choice = choice, By = by, At = now, Waiting = waiting };
            Publish(new CardChangedEvent { Seq = _seq + 1, At = now, Card = card with { Answering = taken } });
            return (taken, null);
        }
    }

    /// <summary>
    /// Ends an answer that did not close the card (it was refused, or cut off): the card says nothing is underway and offers its buttons
    /// again, one <see cref="CardChangedEvent"/>. Only the answer given is cleared, never a newer one that took the card after it went stale.
    /// </summary>
    public bool ClearAnswering(string id, CardAnswering answering)
    {
        lock (_gate)
        {
            if (!_cards.TryGetValue(id, out var card) || card.Answering is not { } current || current.Choice != answering.Choice || current.By != answering.By || current.At != answering.At)
            {
                return false;
            }
            Publish(new CardChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Card = card with { Answering = null } });
            return true;
        }
    }

    /// <summary>
    /// Gives an open card new choices (a merge's checks turned green, say); false when it is not open or nothing changed. A choice the node
    /// would refuse now (its flight held, its session gone) reads <see cref="ChoiceStatus.Unavailable"/> whatever the caller gave, so a
    /// refresh of a card's statuses never offers it again (#792); a choice that would not be refused no longer carries that mark.
    /// </summary>
    public bool UpdateChoices(string id, IReadOnlyList<CardChoice> choices, IReadOnlyList<CardChoice>? ifStill = null)
    {
        lock (_gate)
        {
            // With ifStill, a compare-and-set: written only while the card still holds the choices the caller read, so a press
            // that armed the merge between that read and this write is not undone.
            if (!_cards.TryGetValue(id, out var card) || card.State != CardState.Open)
            {
                return false;
            }
            var next = Available(choices, card.Kind);
            if (card.Choices.SequenceEqual(next) || ifStill is not null && !card.Choices.SequenceEqual(ifStill))
            {
                return false;
            }
            Publish(new CardChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Card = card with { Choices = next } });
            return true;
        }
    }

    /// <summary>
    /// A flight landed: the open 7-day card (<see cref="StartGate.WeekKind"/>) loses its <c>Hold &lt;code&gt;</c> button for that flight, as
    /// the buttons were fixed when the card was raised and a landed flight has nothing left to hold (the review of #797). The card keeps
    /// every other choice; when no flight button is left it still offers the node-wide one. One <see cref="CardChangedEvent"/> per card changed.
    /// </summary>
    public void DropHoldChoiceOfLanded(string code)
    {
        lock (_gate)
        {
            var target = Verbs.FlightTarget(code);
            foreach (var card in OpenCards().Where(c => c.Kind == StartGate.WeekKind
                && c.Choices.Any(ch => ch.Verb == Verbs.Ground && ch.Target == target)).ToList())
            {
                UpdateCard(card.Id, card.Title, card.Detail, [.. card.Choices.Where(ch => !(ch.Verb == Verbs.Ground && ch.Target == target))], card.Link);
            }
        }
    }

    /// <summary>
    /// Turns an open card into what its thing has become (a merge armed, then failed on one check), keeping its place and id:
    /// one <see cref="CardChangedEvent"/>, none when nothing changed. A <paramref name="kind"/> given is the card's new kind.
    /// False when the card is not open or nothing changed. A <paramref name="cause"/> given replaces the key a dismissal is remembered by, for a
    /// card that now says another cause.
    /// </summary>
    public bool UpdateCard(string id, string title, string? detail, IReadOnlyList<CardChoice> choices, string? link, string? kind = null, string? summary = null, CardBin? bin = null, string? cause = null)
    {
        lock (_gate)
        {
            if (!_cards.TryGetValue(id, out var card) || card.State != CardState.Open)
            {
                return false;
            }
            // An open card may move between Ring and For-you, and out of Handled (the held card, PIL1699, the only open one there); never into it.
            var nextBin = bin is { } b && b != CardBin.Handled ? b : card.Bin;
            // PIL1290: the words a ring on card/<id> put on the card stay through a rewrite of its detail that does not carry them itself.
            detail = KeepRungWords(card.Detail, detail);
            var next = card with { Title = title, Detail = detail, Choices = Available(choices, kind ?? card.Kind), Link = link, Kind = kind ?? card.Kind, Bin = nextBin, Cause = cause ?? card.Cause, Held = nextBin == CardBin.Handled ? card.Held : null };
            // A card that says something new says it in new words: the summary follows the title and kind, as the raiser wrote it or the table has it.
            next = next with { Summary = summary is null && next.Title == card.Title && next.Kind == card.Kind ? card.Summary : CardSummaries.Resolve(summary, detail, next.Kind, next.Subject, next.Title, next.Choices) };
            next = next with { Commits = CommitsOf(next, link) };
            if (next.Bin == card.Bin && next.Commits.Count == card.Commits.Count && next.Commits.All(c => card.Commits.TryGetValue(c.Key, out var u) && u == c.Value) && next.Title == card.Title && next.Detail == card.Detail && next.Link == card.Link && next.Kind == card.Kind && next.Summary == card.Summary && next.Cause == card.Cause
                && next.Choices.SequenceEqual(card.Choices, EqualityComparer<CardChoice>.Create((a, b) => a is null || b is null ? a is null && b is null : a with { Args = [] } == b with { Args = [] } && a.Args.SequenceEqual(b.Args))))
            {
                return false;
            }
            Publish(new CardChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Card = next });
            return true;
        }
    }

    /// <summary>
    /// Shows a held card (<see cref="CardRow.Held"/>): it goes to the bin it was raised for, no longer held, with one line in front of its
    /// detail saying why it is shown now. False when it is not open or not held.
    /// </summary>
    public bool ShowHeldCard(string id, string why)
    {
        lock (_gate)
        {
            if (!_cards.TryGetValue(id, out var card) || card.State != CardState.Open || card.Held is not { } held)
            {
                return false;
            }
            var line = $"Shown now: {why}.";
            var detail = string.IsNullOrWhiteSpace(card.Detail) ? line : $"{line}{ParagraphBreak}{card.Detail}";
            Publish(new CardChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Card = card with { Bin = held.Bin, Held = null, Detail = detail } });
            return true;
        }
    }

    /// <summary>
    /// Marks the Merge choice of every card about <paramref name="subject"/> that offers one, open or closed already, as merged
    /// (<see cref="ChoiceStatus.Merged"/>): the card reads Merged on every client for the few seconds it lingers, as the answer that
    /// merged it closes it, or the landing does. One <see cref="CardChangedEvent"/> per card changed.
    /// </summary>
    public void MarkMerged(string subject)
    {
        lock (_gate)
        {
            foreach (var card in _cards.Values.Where(c => c.Subject == subject && c.Choices.Any(ch => ch.Verb == Verbs.Merge && ch.Status != ChoiceStatus.Merged)).ToList())
            {
                // Closed within the last minute only: an older card's Merge says what it said when it closed.
                if (card.State == CardState.Closed && (card.ClosedAt is not { } at || _time.GetUtcNow() - at > TimeSpan.FromMinutes(1)))
                {
                    continue;
                }
                Publish(new CardChangedEvent
                {
                    Seq = _seq + 1, At = _time.GetUtcNow(),
                    Card = card with { Choices = [.. card.Choices.Select(ch => ch.Verb == Verbs.Merge ? ch with { Status = ChoiceStatus.Merged, Note = null } : ch)] },
                });
            }
        }
    }

    /// <summary>
    /// Says what the choice a card closed with came to (a review posted, by its id), and where to see it; nothing when the
    /// card is not closed. A <paramref name="closedBy"/> given replaces who closed it: an answer's presser, when the landing closed the card first.
    /// </summary>
    public void NoteOutcome(string id, string outcome, string? link = null, string? closedBy = null)
    {
        lock (_gate)
        {
            if (_cards.TryGetValue(id, out var card) && card.State == CardState.Closed)
            {
                Publish(new CardChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Card = card with { Outcome = outcome, Link = link ?? card.Link, ClosedBy = closedBy ?? card.ClosedBy } });
            }
        }
    }

    /// <summary>Adds <paramref name="who"/> to the sessions an open ask card tells what became of it; false when it is not open or they are on it.</summary>
    public bool AddAsker(string id, string who)
    {
        lock (_gate)
        {
            if (!_cards.TryGetValue(id, out var card) || card.State != CardState.Open
                || string.Equals(card.AskedBy, who, StringComparison.OrdinalIgnoreCase) || card.AlsoAskedBy.Contains(who, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
            Publish(new CardChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Card = card with { AlsoAskedBy = [.. card.AlsoAskedBy, who] } });
            return true;
        }
    }

    private static bool IsMergeKind(string kind) => kind is LegCommander.PrReady or LegCommander.MergeFailed;

    /// <summary>
    /// Opens a closed card again, as it was before: an answer whose choice was refused. PIL1290: the cards about it that its close closed, and those
    /// that closed with them, as the close unwinds chains (outcome <c>&lt;id&gt; closed: ...</c>, by the node) open again too, since the answer they were closed by never stood, and a Handled
    /// line says so beside the one that said they closed.
    /// </summary>
    public void ReopenCard(string id) => ReopenCard(id, refusedAnswer: true);

    /// <summary>
    /// <paramref name="refusedAnswer"/> false opens only the card: no card it closed opens with it and no Handled line says an answer was refused,
    /// for a card the node reopens for a reason of its own (a hold found again, pilot #1513), where no answer was refused.
    /// </summary>
    public void ReopenCard(string id, bool refusedAnswer)
    {
        lock (_gate)
        {
            if (_cards.TryGetValue(id, out var card) && card.State == CardState.Closed)
            {
                // A newer open merge card of the same flight is the one card now: the older stays closed.
                if (IsMergeKind(card.Kind) && OpenCards().Any(c => c.Id != id && IsMergeKind(c.Kind) && c.Subject == card.Subject))
                {
                    return;
                }
                var now = _time.GetUtcNow();
                Publish(new CardChangedEvent { Seq = _seq + 1, At = now, Card = card with { State = CardState.Open, Outcome = null, ClosedBy = null, ClosedAt = null, Answering = null } });
                if (refusedAnswer)
                {
                    ReopenCardsAbout(card, now);
                }
            }
        }
    }

    /// <summary>
    /// Opens the closed card <paramref name="id"/> again as what its thing is now (new title, detail, choices and summary, with <paramref name="who"/>'s words
    /// on it) in ONE <see cref="CardChangedEvent"/>, so no client sees it open with the old text or updated without its words (pilot #1540, R1.1).
    /// No card it closed opens with it. False when the card is not closed.
    /// </summary>
    internal bool ReopenCardAs(string id, string title, string detail, IReadOnlyList<CardChoice> choices, string? summary, string who, string wordsTitle, string wordsSaid)
    {
        lock (_gate)
        {
            if (!_cards.TryGetValue(id, out var card) || card.State != CardState.Closed)
            {
                return false;
            }
            // The words other senders put on the card stay through the reopen, as UpdateCard kept them (R2.2); the sender's own paragraph is replaced.
            var merged = WithRungWords(KeepRungWords(card.Detail, detail), who, wordsTitle, wordsSaid);
            var next = card with
            {
                State = CardState.Open, Outcome = null, ClosedBy = null, ClosedAt = null, Answering = null,
                Title = title, Detail = merged, Choices = Available(choices, card.Kind),
            };
            next = next with { Summary = CardSummaries.Resolve(summary, merged, next.Kind, next.Subject, next.Title, next.Choices) };
            next = next with { Commits = CommitsOf(next, next.Link) };
            Publish(new CardChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Card = next });
            return true;
        }
    }

    // Unwinds the cascade the close of `closed` ran, a chain as the close does: each card it closed opens, then those that closed with that one.
    // A card opens once (only a closed one is read), so a cycle ends.
    private void ReopenCardsAbout(CardRow closed, DateTimeOffset now)
    {
        var cascade = $"{closed.Id} closed: ";
        foreach (var about in _cards.Values.Where(c => c.State == CardState.Closed && c.AboutCard == closed.Id && c.ClosedBy == "node"
            && c.Outcome is { } o && o.StartsWith(cascade, StringComparison.Ordinal)).ToList())
        {
            Publish(new CardChangedEvent { Seq = _seq + 1, At = now, Card = about with { State = CardState.Open, Outcome = null, ClosedBy = null, ClosedAt = null, Answering = null } });
            RaiseCardCore(CardBin.Handled, CardKinds.NodeRan, Verbs.CardTarget(about.Id), $"{about.Id} open again with {closed.Id}",
                $"{about.Id} ({about.Title}) is open again: the answer on {closed.Id} ({closed.Title}) that closed it was refused.", null, null, null, null, null, null, null, null, null, out _);
            ReopenCardsAbout(about, now);
        }
    }

    /// <summary>The commits a card's text names (title, detail, summary, choice notes), each with its commit page: in the repo of the card's link, of its PR, or of its flight's PR (<see cref="CommitRefs"/>).</summary>
    // An investigator's ring links to the PR its ask names, maybe in another repo, so the commits its text names are the flight's.
    private Dictionary<string, string> CommitsOf(CardRow card, string? link)
    {
        // A ring never takes the repo of the PR its ask names (its subject is flight/, card/ or node): only the flight's, else none.
        if (card.Kind == Investigator.RingKind)
        {
            return CommitRefs.Named(FlightRepoOf(card.Subject), [card.Title, card.Detail, card.Summary, .. card.Choices.Select(c => c.Label), .. card.Choices.Select(c => c.Note)]);
        }
        var repo = CommitRefs.RepoOf(link ?? card.Link);
        if (repo is null && card.Subject.StartsWith(Verbs.PrTargetPrefix, StringComparison.Ordinal) && card.Subject.LastIndexOf('#') is > 0 and var hash)
        {
            var named = card.Subject[Verbs.PrTargetPrefix.Length..hash];
            repo = named.Contains('/') ? named : null;
        }
        return CommitRefs.Named(repo ?? FlightRepoOf(card.Subject), [card.Title, card.Detail, card.Summary, .. card.Choices.Select(c => c.Label), .. card.Choices.Select(c => c.Note)]);
    }

    private string? FlightRepoOf(string subject) =>
        subject.StartsWith("flight/", StringComparison.Ordinal) && _flights.TryGetValue(subject["flight/".Length..].Split('/')[0], out var flight) ? CommitRefs.RepoOf(flight.PullRequestUrl) : null;
}
