using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The header's <b>Autopilot</b> switch (#208, back with its v2 meaning in PIL1285): whether the watchtower runs with a standing goal
/// (on; Sonnet keeps watch, Opus thinks, the person only as a last resort) or as before (off), for the node this window shows. One switch, shared by every page, so it stands in the same place in each
/// header; lit while the node says autopilot is on, plain while it is off. A click asks the host to flip it as the person
/// (<see cref="OnToggle"/>); the host sets <see cref="On"/> from the node's own answer, never from the click.
/// </summary>
internal sealed class AutopilotSwitch
{
    /// <summary>The button's action id, as a click on it reaches the host and as a test finds it.</summary>
    public const string Action = "autopilot:toggle";

    /// <summary>The word on the switch, lit or not.</summary>
    public const string Label = "Autopilot";

    /// <summary>The word on the switch while the node has a press (the owner, 2026-11-07: "it should show 'Setting...'").</summary>
    public const string WorkingLabel = "Setting…";

    /// <summary>Whether the node in view says its autopilot is on. Set by the host from the node's <see cref="Pilot.Contracts.NodeInfo.Autopilot"/>.</summary>
    public bool On { get; set; }

    /// <summary>
    /// Flips the autopilot to the given state, as the person, and answers with the node's refusal in its words, or null when it took
    /// it. Null (no host to send it) leaves the switch a mark that says, and does not click.
    /// </summary>
    public Func<bool, Task<string?>>? OnToggle { get; set; }

    /// <summary>What a press is doing: working with the node (the switch shows the asked state, dimmed, with no hit), taken, or refused.</summary>
    internal Presses Presses { get; } = new();

    /// <summary>Called when a press changed what the switch shows, from whichever thread: the host redraws.</summary>
    public Action? Changed { get => Presses.Changed; set => Presses.Changed = value; }

    private bool _asked;

    /// <summary>
    /// The state the switch shows: the asked one while the node has the press and after it took it, until the node's own look says
    /// so (<see cref="On"/> then agrees) or the taken mark lapses; else the node's. A refusal flips it back.
    /// </summary>
    public bool Shown
    {
        get
        {
            if (Presses.PendingOf(Action) is not null)
            {
                return _asked;
            }
            if (Presses.IsTaken(Action))
            {
                if (On == _asked)
                {
                    Presses.ClearTaken(Action);
                    return On;
                }
                return _asked;
            }
            return On;
        }
    }

    /// <summary>Why the node refused the last press, in its words; null when it did not.</summary>
    public string? Refused => Presses.RefusedOf(Action);

    private void Press(Func<bool, Task<string?>> toggle)
    {
        var want = !Shown;
        if (Presses.PendingOf(Action) is not null)
        {
            return;
        }
        _asked = want;
        _ = Presses.PressAsync(Action, Action, _ => toggle(want), say: why => $"autopilot {(want ? "on" : "off")} refused: {why}");
    }

    /// <summary>What the switch's tooltip says: the state, and what a click does.</summary>
    public string Tooltip => Presses.PendingOf(Action) is not null
        ? $"Asking the node to turn autopilot {(_asked ? "on" : "off")}…"
        : Refused is { } why
            ? $"{why}. Autopilot stays {(On ? "on" : "off")}"
            : Shown
        ? "Autopilot is on: the watchtower runs with a standing goal, and asks you only as a last resort." + Action2(true)
        : "Autopilot is off: the watchtower runs with no standing goal." + Action2(false);

    // What a click does; a node that is not this machine's keeps its setting to itself, so its switch only shows the state.
    private string Action2(bool on) => OnToggle is null
        ? " This node's setting is changed on that machine"
        : on ? " Click to turn it off" : " Click to turn it on";

    /// <summary>
    /// The header's switch: DIR.Lib's <c>Builder.Switch</c> (on in the accent, off neutral) labelled Autopilot, its track the hit
    /// <see cref="Action"/>. While the node has the press the knob parks in the middle and the label says <see cref="WorkingLabel"/>; a
    /// refusal rings the track and shows its reason. <paramref name="night"/> is the Flights page's own palette.
    /// </summary>
    public Layout.Node Button(Palette? night = null)
    {
        var theme = UiThemes.For(night ?? Palette.Current);
        var hit = new HitResult.ButtonHit(Action);
        // While the node has the press the knob parks in the middle, the label says "Setting…" and the track has no hit: a press that
        // missed would read the same, and no second one is taken.
        return Presses.Button(Action, Action,
            () => Layout.Builder.Switch(Shown, OnToggle is { } toggle ? _ => Press(toggle) : null, theme, Layout.SwitchSize.Small,
                stateLabel: Label, refusedReason: Refused, tooltip: Tooltip, hit: hit),
            _ => Layout.Builder.Switch(Shown, null, theme, Layout.SwitchSize.Small, stateLabel: WorkingLabel, changing: true, tooltip: Tooltip),
            doneMark: false);
    }
}

/// <summary>The switch's verb on the node, for either host.</summary>
internal static class AutopilotCommands
{
    /// <summary>
    /// <c>set node autopilot on|off</c> on <paramref name="client"/>'s node as <paramref name="who"/>; what became of it in a line, a
    /// refusal included (the node takes the setting from the person only), for the status line.
    /// </summary>
    public static async Task<string> SetAsync(NodeClient client, bool on, string who, CancellationToken cancellationToken) =>
        (await TrySetAsync(client, on, who, cancellationToken)).Said;

    /// <summary>As <see cref="SetAsync"/>, and the node's refusal in its words (null when it took it), for the switch to say where it was pressed.</summary>
    public static async Task<(string? Refused, string Said)> TrySetAsync(NodeClient client, bool on, string who, CancellationToken cancellationToken)
    {
        var reply = await SettingsCommands.SendAsync(client, Verbs.Set, ["autopilot", on ? "on" : "off"], who, cancellationToken);
        return (reply.Kind == ReplyKind.Done ? null : reply.Line, $"autopilot {(on ? "on" : "off")}: {reply.Line.ReplaceLineEndings(" ").Trim()}");
    }
}
