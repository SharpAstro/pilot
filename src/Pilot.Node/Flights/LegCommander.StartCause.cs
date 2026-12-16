using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Starts that fail for one cause are one card (PIL191): the launcher knows a failed start's cause (<see cref="StartCauseException"/>: a folder
/// Claude Code does not trust, or claude that cannot be run), and every start that cause blocks is a line and a Start again choice on one Ring
/// card about it (<see cref="CardKinds.StartCause"/>), not a ring each. A start that comes up, or a flight that lands or is withdrawn, drops its
/// line; the card closes, naming the sessions that started, when none is left. An unclassified failure rings its own start-failed card as before.
/// </summary>
public sealed partial class LegCommander
{
    // One start the cause blocks: its reservation key (a start that comes up under it drops it), what it was for, and its Start again choice.
    private sealed record Blocked(string Key, string What, string Subject, CardChoice? Again, DateTimeOffset At);

    private sealed class CauseLines(StartCauseKind kind, string? folder)
    {
        public StartCauseKind Kind { get; } = kind;

        public string? Folder { get; } = folder;

        public List<Blocked> Starts { get; } = [];

        public List<string> Started { get; } = [];

        /// <summary>The trust prompt was opened in a window (the record could not be written): the starts follow once the folder reads trusted.</summary>
        public bool WindowOpen { get; set; }
    }

    // By the card's subject. One lock of its own, taken before the node state's (never inside it): the node state tells a closed subject outside its lock.
    private readonly object _causeGate = new();
    private readonly Dictionary<string, CauseLines> _causes = new(StringComparer.Ordinal);
    private bool _causesHooked;

    /// <summary>The card subject a cause is about: the exact folder for an untrusted one, the node for claude that cannot be run.</summary>
    private static string CauseSubject(StartCauseException cause) =>
        cause.Cause == StartCauseKind.UntrustedFolder && cause.Folder is { Length: > 0 } folder ? Verbs.RepoTarget(folder) : Verbs.NodeTarget;

    /// <summary>Puts a start that failed for a known cause on that cause's one card, raising it or updating it (its count and its lines). Called under the commander's lock.</summary>
    private void RaiseStartCause(StartCauseException cause, string key, string what, string subject, CardChoice? again)
    {
        var card = CauseSubject(cause);
        lock (_causeGate)
        {
            Adopt();
            var open = state.CardsOf(CardKinds.StartCause, card).FirstOrDefault(c => c.State == CardState.Open);
            // No open card (none yet, or a person dismissed it): its lines begin again with this start.
            if (open is null || !_causes.TryGetValue(card, out var lines))
            {
                lines = new CauseLines(cause.Cause, cause.Folder);
                _causes[card] = lines;
            }
            lines.Starts.RemoveAll(b => b.Key == key);
            lines.Starts.Add(new Blocked(key, what, subject, again, time.GetUtcNow()));
            DropGone(lines);
            var title = CauseTitle(lines);
            if (open is not null)
            {
                state.UpdateCard(open.Id, title, CauseDetail(lines), CauseChoices(lines), null, summary: CauseSummary(lines));
                return;
            }
            state.RaiseCard(CardBin.Ring, CardKinds.StartCause, card, title, CauseDetail(lines), CauseChoices(lines), summary: CauseSummary(lines), cause: lines.Folder ?? Verbs.NodeTarget);
        }
    }

    /// <summary>A start came up under <paramref name="key"/>: its line and choice leave every open cause card, and a card with none left closes, naming the sessions that started.</summary>
    private void StartCameUp(string key, string what)
    {
        lock (_causeGate)
        {
            Adopt();
            foreach (var (card, lines) in _causes.ToList())
            {
                if (lines.Starts.RemoveAll(b => b.Key == key) > 0)
                {
                    lines.Started.Add(what.Split(',')[0]);
                    RefreshCause(card, lines);
                }
            }
        }
    }

    // A flight that landed, was withdrawn or was archived has no start to wait for: its lines go, wherever the node closed its cards.
    private void DropGoneStarts()
    {
        lock (_causeGate)
        {
            Adopt();
            foreach (var (card, lines) in _causes.ToList())
            {
                if (DropGone(lines) > 0)
                {
                    RefreshCause(card, lines);
                }
            }
        }
    }

    /// <summary>
    /// Hooks the drop of a closed subject's lines, and takes up every open cause card the lines are not held for: after a node restart the cards are
    /// stored but <see cref="_causes"/> is empty, so each card's lines are read back from its choices (verb, target and args give the start's
    /// reservation key). Called under <see cref="_causeGate"/>, before the lines are read.
    /// </summary>
    internal void Adopt()
    {
        if (!_causesHooked)
        {
            _causesHooked = true;
            state.CardsAboutClosed += _ => DropGoneStarts();
        }
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind == CardKinds.StartCause && !_causes.ContainsKey(c.Subject)))
        {
            var trust = card.Choices.FirstOrDefault(c => c.Verb == Verbs.Setup && c.Args is ["trust", { Length: > 0 }, ..]);
            var lines = new CauseLines(trust is null ? StartCauseKind.ClaudeNotRunnable : StartCauseKind.UntrustedFolder, trust is { Args: [_, var trustFolder, ..] } ? trustFolder : null)
            {
                WindowOpen = card.Detail?.Contains(WindowOpenText, StringComparison.Ordinal) == true,
            };
            foreach (var again in card.Choices.Where(c => c.Label.StartsWith(AgainPrefix, StringComparison.Ordinal)))
            {
                if (KeyOf(again) is { } key)
                {
                    lines.Starts.Add(new Blocked(key, again.Label[AgainPrefix.Length..], again.Target, again with { Label = AgainPrefix }, card.At));
                }
            }
            _causes[card.Subject] = lines;
        }
    }

    private const string AgainPrefix = "Start again: ";
    private const string WindowOpenText = "The trust window is open";

    // The reservation key a start's Start again choice stands for: the verb says which start, its target the flight. A go-around (the go-around
    // worker's and the ticker's choice) reserves the legs key as a worker's start does; its target is the leg, whose first part is the flight.
    private static string? KeyOf(CardChoice again)
    {
        var target = again.Target;
        if (target is null || !target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal))
        {
            return null;
        }
        var code = target[Verbs.FlightTargetPrefix.Length..].Split('/')[0];
        return again.Verb == Verbs.PlanFlight ? PlanKey(code)
            : again.Verb == Verbs.StartReview ? ReviewKey(code)
            : again.Verb == Verbs.StartLeg || again.Verb == Verbs.GoAround ? LegsKey(code)
            : null;
    }

    private int DropGone(CauseLines lines)
    {
        var live = state.Flights().Where(f => f.State != FlightState.Landed).Select(f => f.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return lines.Starts.RemoveAll(b => !live.Contains(b.Key[(b.Key.IndexOf(':') + 1)..]));
    }

    // Called under _causeGate: the open card says the lines that are left, or closes when there are none.
    private void RefreshCause(string card, CauseLines lines)
    {
        if (state.CardsOf(CardKinds.StartCause, card).FirstOrDefault(c => c.State == CardState.Open) is not { } open)
        {
            _causes.Remove(card);
            return;
        }
        if (lines.Starts.Count == 0)
        {
            _causes.Remove(card);
            state.CloseCardsAbout(card, lines.Started.Count > 0 ? $"started {string.Join(", ", lines.Started)}" : "no start waits on it any more", CardKinds.StartCause);
            return;
        }
        state.UpdateCard(open.Id, CauseTitle(lines), CauseDetail(lines), CauseChoices(lines), null, summary: CauseSummary(lines));
    }

    private static string CauseTitle(CauseLines lines)
    {
        var count = lines.Starts.Count;
        var waits = count == 1 ? "1 start waits" : $"{count} starts wait";
        return lines.Kind == StartCauseKind.UntrustedFolder
            ? $"Workspace not trusted: {waits} on {lines.Folder}"
            : $"claude cannot be run: {waits}";
    }

    private static string CauseDetail(CauseLines lines)
    {
        var what = lines.Kind == StartCauseKind.UntrustedFolder
            ? $"Claude Code does not trust {lines.Folder}, so claude --bg refuses every session started there. Press {TrustLabel(lines.Folder)} to trust it: the node records the trust and starts each start below again (or opens a claude window to accept the prompt in, when it cannot record it). By hand, run claude in that folder once and accept its trust prompt, then press Start again for each start below."
            : "claude could not be run on this machine (it was not found, or the system refused it). Put claude on the node's PATH, then press Start again for each start below.";
        var window = lines.WindowOpen ? $"\n\n{WindowOpenText}: accept its prompt, and the starts follow once {lines.Folder} reads trusted." : "";
        var waiting = lines.Starts.Select(b => $"{b.What} (failed {b.At.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)})");
        return $"{what}{window}\n\n{string.Join('\n', waiting)}";
    }

    /// <summary>The label of the choice that trusts an untrusted cause's folder, by the folder's name; the whole path is in the card's summary and detail.</summary>
    internal static string TrustLabel(string? folder) =>
        $"Trust {(folder is { Length: > 0 } ? Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder : "the folder")}";

    /// <summary>The summary an untrusted cause card carries; null for the other cause. A summary never holds a path (it would read as a log), so the whole path stays in the title and the detail, which is the hover.</summary>
    private static string? CauseSummary(CauseLines lines) =>
        lines.Kind == StartCauseKind.UntrustedFolder ? $"Claude Code does not trust the folder these starts need ({TrustLabel(lines.Folder)} names it; the whole path is in the title and the text). Trust runs setup's trust fix for exactly that folder, then starts each start again." : null;

    // Trust first, for an untrusted folder; then one Start again per start, labelled by what it starts: two starts of one cause never share a label, which an answer finds a choice by.
    private static CardChoice[] CauseChoices(CauseLines lines) =>
    [
        .. lines.Kind == StartCauseKind.UntrustedFolder && lines.Folder is { Length: > 0 } folder
            ? [new CardChoice { Label = TrustLabel(folder), Verb = Verbs.Setup, Target = Verbs.NodeTarget, Args = ["trust", folder] }]
            : (CardChoice[])[],
        .. lines.Starts.Select(b => b.Again is { } again ? again with { Label = $"Start again: {b.What}" } : null).OfType<CardChoice>(),
    ];
}
