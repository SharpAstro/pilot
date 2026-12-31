namespace Pilot.Contracts;

/// <summary>When a card reaches the person's phone (#1861): the node's one table, read by the node (what it tells the watchtower to push) and the tests.</summary>
public enum PhoneVerdict
{
    /// <summary>The card never goes to the phone: a Handled line, the digest, a For-you card, or something the node or the watchtower settles itself.</summary>
    Never,

    /// <summary>Pushed once, as soon as the card rings (a question's card: as soon as it opens): it needs the person and nothing else can settle it.</summary>
    AtOpen,

    /// <summary>Pushed once, only if the card still rings at its retell: the watchtower may settle it first, and then the person is never bothered.</summary>
    AtRetell,

    /// <summary>
    /// The card is never marked: the watchtower is the one asking, so a say about it would be read only once it is answered. A question reaches the
    /// phone by the line the watchtower pushes before it asks (AskUserQuestion); a permission prompt has no push from the watchtower.
    /// </summary>
    BeforeAsking,
}

/// <summary>
/// The phone table beside <see cref="ToastTier"/>: one entry per card kind with its <see cref="PhoneVerdict"/> and a short reason per group.
/// The node marks a card to push in what it says to the watchtower (<see cref="CardNotice"/>), and the watchtower pushes exactly the marked
/// cards, once each, so the watchtower never decides alone what reaches the phone. The kind is not enough: a ring can wait in For you or Handled
/// for a verdict, so <see cref="Pushes"/> reads the bin the card is in too. <see cref="Of"/> is null for a kind not listed: a Ring
/// kind or a question kind must be decided here (<c>PhonePushTests</c> fails naming one that is not), while any other kind not listed
/// is <see cref="PhoneVerdict.Never"/> (<see cref="For"/>).
/// </summary>
public static class PhonePush
{
    private sealed record Group(PhoneVerdict Verdict, string Reason, string[] Kinds);

    // The kinds pushed from For you too: each is a question that waits on the person.
    private static readonly string[] Questions = ["assistant-ask", "session-waiting", "worker-waiting"];

    private static readonly Group[] Groups =
    [
        new(PhoneVerdict.AtOpen, "a question for the person: it waits on their answer and nothing else can give it",
            Questions),
        new(PhoneVerdict.BeforeAsking, "the watchtower's own ask: it pushes a line before it asks a question, and can push nothing while it waits, so a permission prompt is not pushed",
            ["watchtower-ask"]),
        new(PhoneVerdict.AtOpen, "a session held at its prompt or question: only the person can answer it, and it is pushed at the ring, never from For you",
            ["session-ask"]),
        new(PhoneVerdict.AtOpen, "the watchtower's own ring: it raised it because only the person can settle it",
            ["watchtower"]),
        new(PhoneVerdict.AtOpen, "a failure or a stop that only the person can decide: a cap, a conflict, a loop, an override, a refusal, work that would be lost",
            ["leg-failed", "conflict-decision", "go-around-cap", "review-loop", "review-notes-cap", "notes-unmade", "holding-timeout", "pr-review-design",
             "pr-fix-capped", "pr-review-no-fixer", "not-landed", "closed-with-work", "push-blocked", "move-failed", "watchtower-refused", "update", "restart-failed"]),
        new(PhoneVerdict.AtOpen, "the person's own machine or money: a process, a budget, a stop that did not take, the node's store",
            ["busy-process", "poller-caller", "over-budget", "stop-unconfirmed", "store", "investigator-ring", "investigator-bound"]),
        new(PhoneVerdict.AtOpen, "a request from one of the person's own devices, which waits a few minutes for their approval; and when it was not them, they have to hear of it",
            ["remote-ask"]),
        new(PhoneVerdict.AtRetell, "a ring the watchtower may settle first (a nudge, a go-around, a resume, a fold, a re-run): the person hears of it only if it is still open at its retell",
            ["worker-stopped", "merged-hold", "worker-ended", "worker-idle", "worker-failed", "worker-missing", "worker-never-turned", "review-stalled", "validation-stalled",
             "plan-stalled", "planner-asks", "nothing-to-plan", "leg-no-go", "start-cause", "start-failed", "next-step", "overlap", "pilot-md-too-long", "stopped-uncommitted", "stopped-unpushed",
             "package-late", "pr-ready-restore-failed", "stray-session", "review-changes", "drop-unexplained", "pr-ready", "pr-checks-failed", "failure-alert",
             "autopilot-merge-refused", "job-told-unanswered", "job-bench-busy", "job-long", "job-untold", "script-unreviewed"]),
        new(PhoneVerdict.Never, "the watchtower is the one that pushes, and it is not running: the desktop toast and the card say so",
            ["watchtower-down", "watchtower-stopped"]),
        new(PhoneVerdict.Never, "needs nothing of the person: the digest is a summary, not a decision",
            ["digest"]),
        new(PhoneVerdict.Never, "a code to type from one screen into another machine within minutes: whoever pairs two machines sits at them, and a phone shows neither",
            ["pair-asked", "pair-reply", "pair-code"]),
    ];

    private static readonly Dictionary<string, (PhoneVerdict Verdict, string Reason)> Table = Build();

    private static Dictionary<string, (PhoneVerdict, string)> Build()
    {
        var table = new Dictionary<string, (PhoneVerdict, string)>(StringComparer.Ordinal);
        foreach (var group in Groups)
        {
            foreach (var kind in group.Kinds)
            {
                table.Add(kind, (group.Verdict, group.Reason));
            }
        }
        return table;
    }

    /// <summary>The verdict of the card kind <paramref name="kind"/>, or null for a kind the table does not list.</summary>
    public static PhoneVerdict? Of(string kind) => Table.TryGetValue(kind, out var entry) ? entry.Verdict : null;

    /// <summary>The verdict of <paramref name="kind"/>, <see cref="PhoneVerdict.Never"/> for one the table does not list (a Handled line, a plain For-you card).</summary>
    public static PhoneVerdict For(string kind) => Of(kind) ?? PhoneVerdict.Never;

    /// <summary>Why <paramref name="kind"/> has its verdict, or null for a kind the table does not list.</summary>
    public static string? ReasonOf(string kind) => Table.TryGetValue(kind, out var entry) ? entry.Reason : null;

    /// <summary>Every kind the table lists, with its verdict.</summary>
    public static IEnumerable<KeyValuePair<string, PhoneVerdict>> All => Table.Select(e => KeyValuePair.Create(e.Key, e.Value.Verdict));

    /// <summary>
    /// Whether a card of <paramref name="kind"/> in <paramref name="bin"/> is to be pushed now, if it was not yet: a push-at-open kind as soon as it
    /// rings, a settle-first ring once it is <paramref name="stillOpen"/> at its retell. A For-you card never, a question's card aside, and a
    /// Handled one never. The caller keeps which cards were pushed, so each is pushed once.
    /// </summary>
    public static bool Pushes(string kind, CardBin bin, bool stillOpen) =>
        (bin == CardBin.Ring || bin == CardBin.ForYou && Questions.Contains(kind)) && For(kind) switch
        {
            PhoneVerdict.AtOpen => true,
            PhoneVerdict.AtRetell => stillOpen,
            _ => false,
        };
}
