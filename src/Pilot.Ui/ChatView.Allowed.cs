using DIR.Lib;
using Pilot.Contracts;
using static Pilot.Ui.TranscriptEntryView;

namespace Pilot.Ui;

/// <summary>
/// The 'Always allowed' panel (PIL1857): the always-allow rules the node keeps for its watchtower, from the chat page, each with a Revoke button, and
/// where they are kept. Revoke is the node's <c>revoke-allow</c>; the row goes only when the node's next page drops the rule, and a refusal is said on
/// its row. It needs no confirm: revoking only makes the watchtower ask again.
/// </summary>
internal sealed partial class ChatView<TSurface>
{
    /// <summary>The panel's title, and the top bar button's words (with the rule count).</summary>
    internal const string AllowedTitle = "Always allowed";

    /// <summary>Drops the always-allow rule with the given id (the node's <c>revoke-allow</c>): null when the node did it, else what it said in refusing it.</summary>
    public Func<string, Task<string?>>? OnRevokeAllow { get; set; }

    /// <summary>Drops a rule of another node's watchtower, given that node; as <see cref="OnRevokeAllow"/>.</summary>
    public Func<NodeMark, string, Task<string?>>? OnRevokeAllowOn { get; set; }

    private Func<string, Task<string?>>? CurrentRevokeAllow() => Node is { } node
        ? (OnRevokeAllowOn is { } on ? id => on(node, id) : null)
        : OnRevokeAllow;

    private bool _allowedOpen;

    // Where the list is scrolled to; from its top each time the panel opens.
    private ListScrollController _allowedScroll = NewAskScroll();

    private static string AllowedKey(string id) => $"chat:revoke:{id}";

    /// <summary>The top bar's 'Always allowed (n)' button: only when the node's page has rules.</summary>
    private Layout.Node? AllowedButton(Held held)
    {
        if (held.Allowed.Length == 0)
        {
            return null;
        }
        var label = $"{AllowedTitle} ({held.Allowed.Length})";
        return Layout.Builder.Button(_allowedOpen ? $"Hide {label}" : label, Layout.ButtonKind.Standard, () =>
        {
            _allowedOpen = !_allowedOpen;
            _allowedScroll = NewAskScroll();
            Changed?.Invoke();
        }, UiThemes.Current, hit: new HitResult.ButtonHit("chat:allowed"));
    }

    /// <summary>The panel, or null while it is closed or the page has no rules.</summary>
    private Layout.Node? AllowedPanel(Held held)
    {
        if (!_allowedOpen || held.Allowed.Length == 0)
        {
            return null;
        }
        var parts = new List<Layout.Node>
        {
            Layout.Builder.Text($"{AllowedTitle} ({held.Allowed.Length})", 11f, WordsInk).Selectable(),
            WrappedProse.Of(held.AllowedKeptIn is { Length: > 0 } kept ? char.ToUpperInvariant(kept[0]) + kept[1..] : "Kept by this node for its watchtower.", 12f, WordsInk),
            WrappedProse.Of("Revoke only makes the watchtower ask again; it needs no confirm.", 12f, WordsInk),
        };
        var rows = new List<Layout.Node>();
        var revoke = CurrentRevokeAllow();
        foreach (var rule in held.Allowed)
        {
            var key = AllowedKey(rule.Id);
            var button = Presses.Button(key, key,
                () => revoke is null ? CardsView<TSurface>.Dead("Revoke") : Layout.Builder.Button("Revoke", Layout.ButtonKind.Standard, () => RevokeAllow(rule.Id, key, revoke), UiThemes.Current, hit: new HitResult.ButtonHit(key)),
                pressed => CardsView<TSurface>.Dead(pressed ? "Revoke …" : "Revoke"));
            var when = rule.At is { } at ? $" · added {at:yyyy-MM-dd HH:mm} UTC" : "";
            var words = Layout.Builder.VStack(
                    WrappedProse.Of(rule.Says, 13f, StrongInk),
                    WrappedProse.Of($"{rule.Tool}{when}", 11f, WordsInk))
                .WithGap(2f).WStar();
            rows.Add(Layout.Builder.HStack(words, button.WAuto()).WithGap(8f).WStar());
            if (Presses.RefusalLine(key, 12f, StrongInk, 3) is { } refusal)
            {
                rows.Add(refusal);
            }
        }
        // Capped and scrolling, so many rules never push the feed away; the title and where they are kept stay over them.
        parts.Add(Scrolled(Layout.Builder.VStack([.. rows]).WithGap(ChoiceGap), _allowedScroll, 1f, AskTextMinHeight));
        return Layout.Builder.HStack(
                Layout.Builder.Spacer().Bg(Prompt).WFixed(3f).HStar(),
                Layout.Builder.VStack([.. parts]).WithGap(ChoiceGap).WStar().HStar())
            .WithGap(8f)
            .Pad(8f, AskPadY)
            .Bg(Marked)
            .WStar()
            .HStarUpToContent(WaitWeight, AskMinHeight);
    }

    private void RevokeAllow(string id, string key, Func<string, Task<string?>> revoke)
    {
        if (Presses.PendingOf(key) is not null)
        {
            return;
        }
        var run = RevokeAllowAsync(key, id, revoke);
        Track?.Invoke(() => run, "chat revoke allow");
    }

    private async Task RevokeAllowAsync(string key, string id, Func<string, Task<string?>> revoke)
    {
        await Presses.PressAsync(key, key, _ => revoke(id));
        Refresh();
        Changed?.Invoke();
    }

    /// <summary>
    /// Puts how the last asks ended into the feed's rows, each after the row of the entry the node names (<see cref="ChatAnswer.AfterEntry"/>), in
    /// order: what is said later comes below it, and it scrolls away with the rest. One the node could not place goes at the feed's end. A line is the
    /// node's words, never the click's state, and a row of its own from the start, so nothing moves under the pointer when one appears.
    /// </summary>
    private void PlaceAnswered(List<Layout.Node> rows, Held held)
    {
        var indices = _entries.RowIndices;
        // From the last back, so the rows an earlier line goes between have not moved yet, and two lines after one entry keep their order.
        var before = rows.Count;
        for (var i = held.Answered.Length - 1; i >= 0; i--)
        {
            if (held.Answered[i].AfterEntry is not { } after)
            {
                continue;
            }
            var at = indices.BinarySearch(after);
            // Never below a later answer's line, whatever the indices say (the feed was counted anew between them).
            before = Math.Min(before, at >= 0 ? at + 1 : ~at);
            rows.Insert(before, AnsweredLine(held.Answered[i]));
        }
    }

    private static Layout.Node AnsweredLine(ChatAnswer answer) => WrappedProse.Of(AnsweredWords(answer), 12f, WordsInk).Pad(0f, 2f).WStar();

    /// <summary>The node's outcome in the person's words: 'You allowed once: ...', 'You always allowed: rule', 'Called off: ...'.</summary>
    internal static string AnsweredWords(ChatAnswer answer)
    {
        var outcome = answer.Outcome;
        static bool Starts(string text, string prefix) => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        return outcome switch
        {
            _ when Starts(outcome, "allowed by a kept rule") => $"Allowed by your rule: {answer.Summary}",
            _ when Starts(outcome, "always allowed") => $"You always allowed: {(outcome.Contains(':') ? outcome[(outcome.IndexOf(':') + 1)..].Trim() : answer.Summary)}",
            _ when Starts(outcome, ChatAnswer.RuleNotKept) => $"You allowed once: {answer.Summary}. Always allow was not kept: {outcome[ChatAnswer.RuleNotKept.Length..]}",
            _ when Starts(outcome, "allowed") => $"You allowed once: {answer.Summary}",
            _ when Starts(outcome, "denied") => $"You denied: {answer.Summary}",
            // Why is not known here: the turn ended, claude took the ask back or its process went.
            _ when Starts(outcome, "cancelled") => $"Called off: {answer.Summary}",
            _ => $"You answered: {answer.Summary}",
        };
    }
}
