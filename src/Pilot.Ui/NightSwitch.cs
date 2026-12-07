using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// The header's <b>Night</b> switch (#406): red on black for the whole window, not a view of the Flights page. One state, owned by
/// the chrome and read by every page; lit while on. It is the person's own setting, so unlike Autopilot a click flips it at once,
/// and <see cref="Changed"/> lets <see cref="GuiSettingsFile"/> keep it across a restart.
/// </summary>
internal sealed class NightSwitch
{
    /// <summary>The button's action id, as a click on it reaches the host and as a test finds it.</summary>
    public const string Action = "night:toggle";

    /// <summary>The word on the switch, lit or not.</summary>
    public const string Label = "Night";

    private bool _on;

    /// <summary>Whether the window is painted in the night palette.</summary>
    public bool On
    {
        get => _on;
        set
        {
            if (_on != value)
            {
                _on = value;
                Changed?.Invoke(value);
            }
        }
    }

    /// <summary>Raised when <see cref="On"/> changes, with its new value.</summary>
    public event Action<bool>? Changed;

    /// <summary>The palette the pages paint with: night while on, else null (the standard one).</summary>
    public Palette? Palette => _on ? Palette.Night : null;

    /// <summary>What the switch's tooltip says: the state, and what a click does.</summary>
    public string Tooltip => On ? "Night is on: red on black. Click to turn it off" : "Night is off. Click to paint the window red on black";

    /// <summary>The header's switch: DIR.Lib's <c>Builder.Switch</c> labelled Night, flipping at once; painted in the night palette itself while on.</summary>
    public Layout.Node Button() =>
        Layout.Builder.Switch(On, v => On = v, UiThemes.For(Palette ?? Pilot.Ui.Palette.Current), Layout.SwitchSize.Small,
            stateLabel: Label, tooltip: Tooltip, hit: new HitResult.ButtonHit(Action));
}
