using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// A reboot being made ready (#916) as a band, in place of the maintenance line while a request stands: the phase and its counts, why it was asked,
/// the sessions (a few, then how many more), the flights that stay and why, and the button for the phase (Cancel while preparing and when ready,
/// Resume once rebooted). One component for Home and Flights in the window and the terminal, so they cannot disagree. Its state is the node's row
/// (<see cref="RebootRow"/>), never a click, and the phase is said in words: the stripe's colour is only a second signal.
/// </summary>
internal static class RebootBand
{
    /// <summary>The most sessions the band lists before it says how many more there are.</summary>
    public const int MaxSessions = 5;

    /// <summary>The most flights that stay the band lists.</summary>
    public const int MaxStays = 3;

    private const float StripeWidth = 4f;
    private const float Gap = 10f;
    private const float ButtonGap = 12f;
    private const float ButtonHeight = AboutCard.HeaderButton;

    /// <summary>The key a press of the band's button is held under in <see cref="Presses"/>.</summary>
    public const string PressKey = "reboot";

    /// <summary>The hit id of the band's button for <paramref name="verb"/> (<c>cancel</c> or <c>done</c>).</summary>
    public static string ActionId(string idPrefix, string verb) => $"{idPrefix}reboot:{verb}";

    /// <summary>The verb a phase's button sends: Cancel before the reboot, Resume (<c>done</c>) after it.</summary>
    public static string VerbOf(RebootRow row) => row.Phase == RebootRow.Rebooted ? "done" : "cancel";

    /// <summary>The label of that button, the same words as the For-you card's.</summary>
    public static string LabelOf(RebootRow row) => row.Phase == RebootRow.Rebooted ? "Resume sessions" : "Cancel reboot";

    /// <summary>The phase in words: what the band says first, apart from its colour.</summary>
    public static string PhaseWord(RebootRow row) => row.Phase switch
    {
        RebootRow.Ready => "Ready to reboot",
        RebootRow.Rebooted => "Rebooted, waiting for Resume",
        _ => "Preparing to reboot",
    };

    /// <summary>The sessions the band lists: those still open first, then the saved, as the node sent them.</summary>
    internal static IReadOnlyList<string> SessionLines(RebootRow row) =>
        [.. (row.Sessions ?? []).OrderBy(s => s.Outcome is null ? 0 : 1)
            .Select(s => $"{s.Name}: {s.Outcome ?? "told, waiting for its file"}{(s.Work is { Length: > 0 } work ? $" ({work})" : "")}")];

    /// <summary>
    /// The band for <paramref name="row"/>. <paramref name="send"/> asks the node the verb (<c>cancel</c> or <c>done</c>) and answers its refusal in words,
    /// or null when it took it; null draws no button (a snapshot has no node, or the node is one this window only watches).
    /// </summary>
    public static Layout.Node Build<TSurface>(RebootRow row, Palette p, Func<string, Task<string?>>? send, string idPrefix = "", Presses? presses = null)
    {
        // Night draws every word in red on black, and only its FailedText reads at 4.5:1 there (StandingInk's reason), so its ink is that red for all of the band's words.
        var night = ReferenceEquals(p, Palette.Night);
        var bright = night ? p.FailedText : p.Bright;
        var body = night ? p.FailedText : p.Body;
        var stripe = row.Phase == RebootRow.Ready ? p.Ok : p.Held;
        var content = new List<Layout.Node>
        {
            Layout.Builder.Text($"🔧 {PhaseWord(row)}", 13f, bright).Selectable().RowH(22f),
            WrappedProse.Of(row.Counts, 13f, body),
        };
        var asked = (row.By is { Length: > 0 } by ? $"Asked by {by}" : "Asked") + (row.At is null ? "" : $" at {row.AskedAt}") + (row.Why is { Length: > 0 } reason ? $": {reason}" : "");
        content.Add(WrappedProse.Of(asked, 12f, body));
        var sessions = SessionLines(row);
        foreach (var line in sessions.Take(MaxSessions))
        {
            content.Add(WrappedProse.Of(line, 12f, body));
        }
        if (sessions.Count > MaxSessions)
        {
            var more = sessions.Count - MaxSessions;
            content.Add(WrappedProse.Of($"and {more} more {(more == 1 ? "session" : "sessions")}: see the Sessions page", 12f, body));
        }
        var stays = row.Stays ?? [];
        foreach (var stay in stays.Take(MaxStays))
        {
            content.Add(WrappedProse.Of($"{stay.Flight} stays here{(stay.Unknown == true ? ", not known whether the other node took it" : "")}: {stay.Why}", 12f, body));
        }
        if (stays.Length > MaxStays)
        {
            var more = stays.Length - MaxStays;
            content.Add(WrappedProse.Of($"and {more} more {(more == 1 ? "flight stays" : "flights stay")} here", 12f, body));
        }
        var cells = new List<Layout.Node>
        {
            Layout.Builder.Spacer().Bg(stripe).HStar(),
            Layout.Builder.Spacer(),
            Layout.Builder.VStack([.. content]).Pad(0f, 8f).WStar().HAuto(),
        };
        var columns = new List<Layout.Sizing> { Layout.Sizing.Fixed(StripeWidth), Layout.Sizing.Fixed(Gap), Layout.Sizing.Star() };
        if (send is not null)
        {
            var verb = VerbOf(row);
            var label = LabelOf(row);
            var hit = ActionId(idPrefix, verb);
            var working = verb == "done" ? "Resuming sessions…" : "Cancelling reboot…";
            var state = "reboot:" + (row.Phase ?? "preparing");
            presses?.KeepWaitFor(PressKey, hit);
            Layout.Node Idle() => Layout.Builder.Button(label, Layout.ButtonKind.Standard, () => Press(presses, hit, verb, send, state), UiThemes.Current, hit: new HitResult.ButtonHit(hit));
            var button = (presses is null ? Idle() : presses.WaitingButton(PressKey, hit, Idle, pressed => CardsView<TSurface>.Dead(pressed ? working : label), state)).RowH(ButtonHeight);
            if (presses?.RefusalLine(PressKey, 11f, p.FailedText, 3) is { } refusal)
            {
                button = Layout.Builder.VStack(button, refusal).WAuto();
            }
            cells.Add(Layout.Builder.Spacer());
            cells.Add(Layout.Builder.VStack(button).Pad(0f, 8f).WAuto());
            columns.Add(Layout.Sizing.Fixed(ButtonGap));
            columns.Add(Layout.Sizing.Auto);
        }
        cells.Add(Layout.Builder.Spacer());
        columns.Add(Layout.Sizing.Fixed(Gap));
        return Layout.Builder.Grid(columns.Count, [.. cells]).WithColumns([.. columns]).WithAutoRows().Bg(p.PanelBg).WStar().HAuto();
    }

    /// <summary>Called by a page on a draw with no request: the band's button is gone, so a wait of its press goes with it.</summary>
    public static void Gone(Presses? presses, string idPrefix)
    {
        // Only the wait of this page's own button (its hit starts with the page's prefix): another page may share the Presses.
        if (presses?.WaitingOf(PressKey) is { } hit && hit.StartsWith(ActionId(idPrefix, ""), StringComparison.Ordinal))
        {
            presses.KeepWaitFor(PressKey);
        }
    }

    // The press says it is working at once (through Presses) and the node's refusal stays beside the button.
    private static void Press(Presses? presses, string hit, string verb, Func<string, Task<string?>> send, string state)
    {
        if (presses is null)
        {
            _ = send(verb);
            return;
        }
        _ = presses.PressAsync(PressKey, hit, _ => send(verb), stateAtPress: state);
    }
}
