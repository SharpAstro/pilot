using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The node presses four kinds of card itself (pilot #1269, #1311), as the node and through the same answer a person's
/// press takes, so every guard of the card's own command still applies: a fold the planner asked for on two flights of this node, Fix it
/// on a fixer that ended without pushing (where the watchtower's own <c>review fix</c> would be let through), End process on a stray
/// the node launched whose owner has ended and that is not tied to it by folder only, and Review the fixer's push
/// (<c>pr-fix-pushed-unreviewed</c>) on an open PR whose head GitHub reads now has no review. These are the node's own rules deciding, so no
/// watchtower press goes through a command a classifier can refuse. A card pressed here is closed by its answer, which records a
/// decision by the node's rules, and a Handled card names the card and the rule that let the node press it. A card the node tried and was refused is not tried again (the person's card stays open).
/// The node presses no card that is the second occurrence of a fault (<see cref="Repeated"/>, pilot #2100): the first press did not
/// cure it, so the second card stays open for the person and the investigator to find the cause.
/// </summary>
public sealed class NodePress(NodeState state, Func<CommandRequest, CancellationToken, Task<CommandResult>> run, TimeProvider time) : BackgroundService
{
    /// <summary>The name the press is made under.</summary>
    public const string Who = "node";

    /// <summary>How often the node looks for a card it may press; a card found open is pressed on the next look.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Whether the node may end the stray of this card (<see cref="StraySweep.NodeMayEnd"/>).</summary>
    public Func<string, bool> MayEndStray { get; init; } = _ => false;

    /// <summary>Why no fixer may start on a PR now (<see cref="PrReviews.WhyNoFixerAsync"/>); null when one may, a text when not.</summary>
    public Func<PrRef, CancellationToken, Task<string?>> WhyNoFixer { get; init; } = (_, _) => Task.FromResult<string?>("no review is known here");

    /// <summary>Why no review may start on a PR's head now (<see cref="PrReviews.WhyNoReviewAsync"/>); null when one may, a text when not.</summary>
    public Func<PrRef, CancellationToken, Task<string?>> WhyNoReview { get; init; } = (_, _) => Task.FromResult<string?>("no review is known here");

    /// <summary>
    /// Whether a card (null: one of this kind and subject raised now) is a second occurrence of a fault
    /// (<see cref="RepeatDetector.IsSecondOccurrence"/>): the node presses no such card. Null presses as before.
    /// </summary>
    public Func<string, string, CardRow?, bool>? Repeated { get; init; }

    /// <summary>Closes the refused-press cards whose target is gone, at each look (<see cref="StaleRefused"/>); null closes none.</summary>
    public StaleRefused? Stale { get; init; }

    /// <summary>What follows a Trust press (PIL191): at each look it starts the blocked starts of a folder whose trust window was opened once the folder reads trusted. Null does none.</summary>
    public TrustFollowUp? Trust { get; init; }

    /// <summary>Whether a reboot request stands (#916): the node presses nothing and starts nothing of its own while it does. Null holds nothing.</summary>
    public Func<bool>? Held { get; init; }

    /// <summary>Where the press says what it did: node.log.</summary>
    public TextWriter Error { get; init; } = TextWriter.Null;

    private readonly HashSet<string> _tried = new(StringComparer.Ordinal);

    // The cards a rule has looked at, pressed or not: read off the press's own thread by the card retries (#2220).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _looked = new(StringComparer.Ordinal);

    /// <summary>Whether this press has looked at the card: pressed it, was refused, or its rule turned it down.</summary>
    public bool Looked(string id) => _looked.ContainsKey(id);

    // The cards left as a second occurrence that node.log already says so about.
    private readonly HashSet<string> _saidRepeat = new(StringComparer.Ordinal);

    /// <summary>A kind the node presses, the <c>Verbs</c> constant of the choice it presses, and the words the watchtower's brief uses for it.</summary>
    public sealed record Pressed(string Kind, string Verb, string What);

    /// <summary>
    /// The one list of what the node presses (#1311): each kind of card with the verb of the choice it presses. <see cref="Owns"/>, <see cref="WouldPress"/>,
    /// the rules and the watchtower's brief all read it, and <c>CardKindTests</c> holds it against the catalog, so a fifth kind is added here and nowhere else.
    /// </summary>
    public static readonly IReadOnlyList<Pressed> Kinds =
    [
        new(CardKinds.Overlap, Verbs.Fold, "a fold the planner asked for (both flights on this node)"),
        new(PrReviews.FixEndedKind, Verbs.FixPr, "Fix it on a fixer that ended without pushing (`pr-fix-ended`, while the fix loop is not held)"),
        new(StraySweep.Kind, Verbs.EndStray, "End process on a stray the node launched whose owner has ended"),
        new(PrReviews.PushedUnreviewedKind, Verbs.ReviewPr, "Review the fixer's push (`pr-fix-pushed-unreviewed`) on an open PR whose head has no review yet"),
    ];

    /// <summary>The verb the node presses on a card of this kind; null when the node presses none.</summary>
    public static string? VerbOf(string kind) => Kinds.FirstOrDefault(k => k.Kind == kind)?.Verb;

    private static CardChoice? ChoiceOf(string kind, IReadOnlyList<CardChoice> choices) => choices.FirstOrDefault(c => c.Verb == VerbOf(kind));

    /// <summary>Whether a card of this kind may be pressed by the node, so the ring judge and the watchtower leave it to the node.</summary>
    public static bool Owns(string kind) => VerbOf(kind) is not null;

    /// <summary>
    /// Whether the node would press a card raised now with this kind, subject, detail and choices, so the ring judge leaves it to the node
    /// (<see cref="NodeState.NodePresses"/>): only a card one of its rules takes, not every card of its four kinds. An overlap card the
    /// planner did not ask to fold, or a stray the node may not end, still goes to the judge (R1.7). On an ended card with Fix it and Push its commits the
    /// node presses only Fix it and leaves Push its commits to the person; a card with no Fix it choice goes to the judge. The
    /// Fix it rule's last part (whether the fix loop is held by the rule of #1371, and the PR's author, asked of GitHub) is not read here, so a card that part refuses skips the
    /// judge and is left to the person as a plain For you card. The Review rule's read of GitHub's head is not made here either, so it answers from the choices alone.
    /// A second occurrence of a fault (<see cref="Repeated"/>) is not pressed, so it goes to the judge too: nothing waits on a press that never comes.
    /// </summary>
    public bool WouldPress(string kind, string subject, string? detail, IReadOnlyList<CardChoice>? choices)
    {
        var taken = kind switch
        {
            StraySweep.Kind => StrayRule(subject, choices ?? []) is not null,
            CardKinds.Overlap => FoldRule(subject, choices ?? []) is not null,
            PrReviews.FixEndedKind => FixChoice(choices ?? []) is not null,
            PrReviews.PushedUnreviewedKind => ReviewChoice(choices ?? []) is not null,
            _ => false,
        };
        return taken && Repeated?.Invoke(kind, subject, null) != true;
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval, time);
            do
            {
                try
                {
                    await PressAsync(stopping);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
                {
                    await Error.WriteLineAsync($"node press: failed, trying again next time: {ex.Message}");
                }
            }
            while (await timer.WaitForNextTickAsync(stopping));
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // The node is stopping.
        }
    }

    /// <summary>One look: presses each open card of the four kinds the node's rules decide; returns how many it pressed.</summary>
    public async Task<int> PressAsync(CancellationToken cancellationToken)
    {
        // A refused press whose target is gone closes before any press: the look is the node's, not a press.
        // A throw from it is logged and the presses of this look still run (R1.6).
        if (Stale is { } stale)
        {
            try
            {
                await stale.CloseAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await Error.WriteLineAsync($"node press: closing stale refused cards failed, trying again next time: {ex.Message}");
            }
        }
        if (Held?.Invoke() == true)
        {
            return 0;
        }
        if (Trust is { } trust)
        {
            try
            {
                await trust.LookAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await Error.WriteLineAsync($"node press: starting the starts that waited on a trust failed, trying again next time: {ex.Message}");
            }
        }
        var pressed = 0;
        var open = state.Cards(openOnly: true).Where(c => Owns(c.Kind)).ToList();
        _tried.RemoveWhere(id => !open.Any(c => c.Id == id));
        _saidRepeat.RemoveWhere(id => !open.Any(c => c.Id == id));
        foreach (var gone in _looked.Keys.Where(id => !open.Any(c => c.Id == id)).ToList())
        {
            _looked.TryRemove(gone, out _);
        }
        foreach (var card in open)
        {
            if (_tried.Contains(card.Id))
            {
                continue;
            }
            if (Repeated?.Invoke(card.Kind, card.Subject, card) == true)
            {
                if (_saidRepeat.Add(card.Id))
                {
                    await Error.WriteLineAsync($"node press: card {card.Id} ({card.Kind}) on {card.Subject} is a second occurrence, not pressed: find the cause");
                }
                continue;
            }
            Rule? found;
            try
            {
                found = await RuleAsync(card, cancellationToken);
            }
            catch (Exception ex) when (ex is FlightException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // One card whose PR gh cannot read must not starve the cards after it.
                await Error.WriteLineAsync($"node press: card {card.Id} ({card.Kind}) could not be checked, left for the next look: {ex.Message}");
                continue;
            }
            if (found is not { } rule)
            {
                _looked[card.Id] = 0;
                continue;
            }
            _tried.Add(card.Id);
            var choice = rule.Choice;
            var result = await run(new CommandRequest
            {
                Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [choice.Label], Who = Who, Autopilot = true,
                Why = rule.Why,
            }, cancellationToken);
            _looked[card.Id] = 0;
            if (!result.Ok)
            {
                await Error.WriteLineAsync($"node press: {choice.Label} on card {card.Id} was refused: {result.Error}");
                continue;
            }
            pressed++;
            state.RaiseCard(CardBin.Handled, CardKinds.NodeRan, Verbs.CardTarget(card.Id), $"The node pressed '{choice.Label}': {card.Title}",
                $"Card {card.Id} ({card.Kind}). The rule that let the node press it: {rule.Why}.");
        }
        return pressed;
    }

    private sealed record Rule(CardChoice Choice, string Why);

    // The choice and the rule for a card the node may press, or null: each rule is narrow, and a card outside it is left to the person.
    private async Task<Rule?> RuleAsync(CardRow card, CancellationToken cancellationToken)
    {
        switch (card.Kind)
        {
            case StraySweep.Kind:
                return StrayRule(card.Subject, card.Choices);
            case CardKinds.Overlap:
                return FoldRule(card.Subject, card.Choices);
            case PrReviews.FixEndedKind:
                if (FixChoice(card.Choices) is { } fix && PrRef.Parse(card.Subject) is { } pr
                    && await WhyNoFixer(pr, cancellationToken) is null)
                {
                    return new Rule(fix, "the fixer ended without pushing, and the rule of #1371, the PR's author and its design questions let the watchtower's own review fix through");
                }
                return null;
            case PrReviews.PushedUnreviewedKind:
                if (ReviewChoice(card.Choices) is { } review && PrRef.Parse(card.Subject) is { } reviewPr
                    && await WhyNoReview(reviewPr, cancellationToken) is null)
                {
                    return new Rule(review, "the fixer's push has no review yet: the PR is open and its head as GitHub reads it now has none");
                }
                return null;
            default:
                return null;
        }
    }

    private static CardChoice? ReviewChoice(IReadOnlyList<CardChoice> choices) => ChoiceOf(PrReviews.PushedUnreviewedKind, choices);

    private Rule? StrayRule(string subject, IReadOnlyList<CardChoice> choices) =>
        ChoiceOf(StraySweep.Kind, choices) is { } end && MayEndStray(subject)
            ? new Rule(end, "the node launched the process's owner, the owner has ended, and the process descends from it (it is not tied to it by folder only)")
            : null;

    // Fix it on an ended fixer, left work or not: Fix it resumes in the kept worktree, with the work in it kept (PIL1347). The card's other choice,
    // Push its commits (push-fix), is never pressed: pushing unbuilt work is the person's.
    private static CardChoice? FixChoice(IReadOnlyList<CardChoice> choices) => ChoiceOf(PrReviews.FixEndedKind, choices);

    // A fold the planner asked for (its overlap row's pick is fold) of a flight into another flight of this node.
    private Rule? FoldRule(string subject, IReadOnlyList<CardChoice> choices)
    {
        var code = Verbs.FlightCodeOf(subject);
        var flights = state.Flights();
        var flight = flights.FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase));
        if (flight is null || ChoiceOf(CardKinds.Overlap, choices) is not { Args: [{ } other, ..] } fold)
        {
            return null;
        }
        var row = flight.Overlaps.FirstOrDefault(o => string.Equals(o.Other, other, StringComparison.OrdinalIgnoreCase));
        return row is { Answer: OverlapAnswer.Pending, Pick: Verbs.OverlapPickFold, Node: null }
            && flights.Any(f => string.Equals(f.Code, other, StringComparison.OrdinalIgnoreCase) && f.State != FlightState.Landed)
            ? new Rule(fold, $"the planner asked for a fold, and {flight.Code} and {other} are both flights of this node")
            : null;
    }
}
