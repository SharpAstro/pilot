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
            Layout.Builder.Text($"{AllowedTitle} ({held.Allowed.Length})", 11f, Body).Selectable(),
            WrappedProse.Of(held.AllowedKeptIn is { Length: > 0 } kept ? char.ToUpperInvariant(kept[0]) + kept[1..] : "Kept by this node for its watchtower.", 12f, Body),
            WrappedProse.Of("Revoke only makes the watchtower ask again; it needs no confirm.", 12f, Body),
        };
        var revoke = CurrentRevokeAllow();
        foreach (var rule in held.Allowed)
        {
            var key = AllowedKey(rule.Id);
            var button = Presses.Button(key, key,
                () => revoke is null ? CardsView<TSurface>.Dead("Revoke") : Layout.Builder.Button("Revoke", Layout.ButtonKind.Standard, () => RevokeAllow(rule.Id, key, revoke), UiThemes.Current, hit: new HitResult.ButtonHit(key)),
                pressed => CardsView<TSurface>.Dead(pressed ? "Revoke …" : "Revoke"));
            var when = rule.At is { } at ? $" · added {at:yyyy-MM-dd HH:mm} UTC" : "";
            var words = Layout.Builder.VStack(
                    WrappedProse.Of(rule.Says, 13f, Bright),
                    WrappedProse.Of($"{rule.Tool}{when}", 11f, Body))
                .WithGap(2f).WStar();
            parts.Add(Layout.Builder.HStack(words, button.WAuto()).WithGap(8f).WStar());
            if (Presses.RefusalLine(key, 12f, Bright, 3) is { } refusal)
            {
                parts.Add(refusal);
            }
        }
        // Capped and scrolling, so many rules never push the feed away.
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
    /// How the last asks ended, as quiet lines in the node's words (the page's <c>Answered</c>): never the click's state. Each holds its own space
    /// in the feed, so nothing moves under the pointer when one appears.
    /// </summary>
    private static IEnumerable<Layout.Node> AnsweredLines(Held held)
    {
        foreach (var answer in held.Answered)
        {
            yield return WrappedProse.Of(AnsweredWords(answer), 12f, Body).Pad(0f, 2f).WStar();
        }
    }

    /// <summary>The node's outcome in the person's words: 'You allowed once: ...', 'You always allowed: rule', 'Called off: the turn ended'.</summary>
    internal static string AnsweredWords(ChatAnswer answer)
    {
        var outcome = answer.Outcome;
        static bool Starts(string text, string prefix) => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        return outcome switch
        {
            _ when Starts(outcome, "allowed by a kept rule") => $"Allowed by your rule: {answer.Summary}",
            _ when Starts(outcome, "always allowed") => $"You always allowed: {(outcome.Contains(':') ? outcome[(outcome.IndexOf(':') + 1)..].Trim() : answer.Summary)}",
            _ when Starts(outcome, "allowed") => $"You allowed once: {answer.Summary}",
            _ when Starts(outcome, "denied") => $"You denied: {answer.Summary}",
            _ when Starts(outcome, "cancelled") => "Called off: the turn ended",
            _ => $"You answered: {answer.Summary}",
        };
    }
}
