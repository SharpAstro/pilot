namespace Pilot.Contracts;

/// <summary>
/// The Settings page (<c>GET /api/v1/settings</c>, read by a paired machine too): the node's settings, each with where its value
/// comes from. It is read from <c>settings.json</c> alone, so it answers at once; the setup checklist is apart, in
/// <see cref="SetupChecks"/> (<c>GET /api/v1/settings/checks</c>), as it runs programs.
/// </summary>
public sealed record SettingsPage
{
    public required SettingRow[] Settings { get; init; }

    /// <summary>
    /// The groups the settings fall in (<see cref="SettingRow.Group"/> names one by its key), in the order to show them. Optional (PIL1896): an older node
    /// sends none and a page then shows its settings in one list; a newer one sends them whatever the page does with them.
    /// </summary>
    public SettingGroup[] Groups { get; init => field = value ?? []; } = [];

    /// <summary>
    /// The setup checklist. The node does not send it with the page: a host that shows both fills it from
    /// <see cref="SetupChecks"/>.
    /// </summary>
    public SetupCheck[] Checks { get; init => field = value ?? []; } = [];

    /// <summary>Why the node has not yet restarted for a saved change, or null when none waits. A restart no longer waits for jobs (they run detached and the new node picks them up), so a current node sends null; an older one may still say.</summary>
    public string? Restart { get; init; }

    /// <summary>The settings file the page edits.</summary>
    public required string File { get; init; }
}

/// <summary>One setting: what it is now, what the settings file says, and where the running value comes from.</summary>
public sealed record SettingRow
{
    /// <summary>Its name in the settings file and to <c>set node</c>: <c>lan</c>, <c>update-channel</c>.</summary>
    public required string Key { get; init; }

    public required string Label { get; init; }

    /// <summary>What it does, in a line.</summary>
    public required string Detail { get; init; }

    /// <summary>The value the node runs with, as <c>set node</c> spells it; a list's items a line each.</summary>
    public required string Value { get; init; }

    /// <summary>What the settings file says; null when it says nothing and the default stands.</summary>
    public string? Saved { get; init; }

    /// <summary>Where <see cref="Value"/> comes from (<see cref="SettingSources"/>).</summary>
    public required string Source { get; init; }

    /// <summary>The values it takes, for a setting that takes one of a few; empty for a free one (a prefix, folders).</summary>
    public string[] Choices { get; init => field = value ?? []; } = [];

    /// <summary>
    /// The one of <see cref="Choices"/> the running value is, matched on what the value means and not on how it is spelt (22:00-06:00 is 22-06,
    /// 0.3 is 0.30); null when it is none of them, and the page then shows the value itself. Optional: an older node sends none, and the page
    /// then compares the spelling as it did.
    /// </summary>
    public string? Chosen { get; init; }

    /// <summary>Whether it is a list (repo roots): <c>set node &lt;key&gt;</c> takes every value at once.</summary>
    public bool Many { get; init; }

    /// <summary>Whether the file holds a value the node does not run with yet: it applies at the node's next start.</summary>
    public bool Pending { get; init; }

    /// <summary>For a role range: the reachable nodes whose range differs from the fleet's, each with its value; empty when none does, or for any other setting.</summary>
    public SettingDeviation[] Deviations { get; init => field = value ?? []; } = [];

    /// <summary>For a role range: the fleet's value, when one is set; null otherwise.</summary>
    public string? FleetValue { get; init; }

    // The members below were added with PIL1896, all optional so NodeWire.Version stays: a node from before sends none (null), and a page
    // reads null as "no group, always applies, not needed, differs unknown", so an old node's page looks as it always did.

    /// <summary>The key of the <see cref="SettingGroup"/> this setting is in; null from an older node.</summary>
    public string? Group { get; init; }

    /// <summary>The setting and value this one depends on, or null when it applies whatever the others say. Read it through <see cref="SettingApplies"/>.</summary>
    public SettingCondition? Condition { get; init; }

    /// <summary>Whether the setting must be given for what it belongs to to work, once it applies (the Azure subscription of a cloud bench); null reads as no.</summary>
    public bool? Needed { get; init; }

    /// <summary>Whether the running value differs from the default, told by what the values mean (22:00-06:00 is 22-06, 0.3 is 0.30) and not by their spelling; null from an older node, unknown.</summary>
    public bool? Differs { get; init; }

    /// <summary>Whether the value is a secret: the row then says only <c>set</c>, which is never put in a field to edit; null from an older node, unknown, or for a setting that is none.</summary>
    public bool? Secret { get; init; }
}

/// <summary>A group of settings: its key (what <see cref="SettingRow.Group"/> names), its title and a short hint of what it holds.</summary>
public sealed record SettingGroup(string Key, string Title, string Hint);

/// <summary>
/// What a setting depends on, as data: another setting, and the values it must have (<see cref="Is"/>), the values it must not have
/// (<see cref="IsNot"/>), or that it has any value at all (<see cref="HasValue"/>). Exactly one of the three is given.
/// </summary>
public sealed record SettingCondition
{
    /// <summary>The key of the setting this one depends on.</summary>
    public required string Key { get; init; }

    /// <summary>The values the other setting must have for this one to apply; compared on what the other row is set to (<see cref="SettingApplies.Meant"/>).</summary>
    public string[]? Is { get; init; }

    /// <summary>The values the other setting must not have.</summary>
    public string[]? IsNot { get; init; }

    /// <summary>True when the other setting must hold any value at all (a list with an entry, a text that is not empty).</summary>
    public bool? HasValue { get; init; }

    public static SettingCondition On(string key, params string[] values) => new() { Key = key, Is = values };

    public static SettingCondition Not(string key, params string[] values) => new() { Key = key, IsNot = values };

    public static SettingCondition Any(string key) => new() { Key = key, HasValue = true };
}

/// <summary>
/// Whether a setting applies, from the rows alone (PIL1896): the one function the GUI, the terminal UI and the CLI share. It works on the rows
/// because the answer to a set carries only the changed row, and the settings that depend on it must follow at once. A setting with no
/// condition applies; so does one whose condition names a row that is not there (an older node), as nothing says it does not. A condition
/// holds only if the setting it points at applies too, so a chain hides together, and one that loops applies to nobody.
/// </summary>
public static class SettingApplies
{
    /// <summary>Why <paramref name="key"/> does not apply, in words (<c>Bench Azure sign-in is az-login</c>); null when it applies.</summary>
    public static string? Why(IReadOnlyList<SettingRow> rows, string key) => Why(rows, key, []);

    /// <summary>
    /// What a row is set to: the choice in force (<see cref="SettingRow.Chosen"/>), else its value; for one that waits for a restart
    /// (<see cref="SettingRow.Pending"/>), what was saved. A saved reset names no value, and of an on/off pair it is then the side that does not run.
    /// A switch shows this and a condition is read against it, so the two never disagree.
    /// </summary>
    public static string Meant(SettingRow row)
    {
        var running = (row.Chosen ?? row.Value).Trim();
        if (!row.Pending)
        {
            return running;
        }
        if (row.Saved is { } saved)
        {
            return saved.Trim();
        }
        return row.Choices.Length == 2 && row.Choices.Contains("on", StringComparer.OrdinalIgnoreCase) && row.Choices.Contains("off", StringComparer.OrdinalIgnoreCase)
            ? row.Choices.First(c => !c.Equals(running, StringComparison.OrdinalIgnoreCase))
            : running;
    }

    /// <summary>Whether <paramref name="key"/> applies.</summary>
    public static bool Applies(IReadOnlyList<SettingRow> rows, string key) => Why(rows, key) is null;

    private static string? Why(IReadOnlyList<SettingRow> rows, string key, HashSet<string> seen)
    {
        var row = rows.FirstOrDefault(r => r.Key == key);
        if (row?.Condition is not { } condition)
        {
            return null;
        }
        if (!seen.Add(key))
        {
            return $"{row.Label} depends on itself";
        }
        var other = rows.FirstOrDefault(r => r.Key == condition.Key);
        if (other is null)
        {
            return null;
        }
        // The setting it points at must apply first: a chain of them is hidden together, and says why at the head.
        if (Why(rows, other.Key, seen) is { } above)
        {
            return above;
        }
        var meant = Meant(other);
        var holds = condition switch
        {
            { Is: { } values } => values.Any(v => v.Equals(meant, StringComparison.OrdinalIgnoreCase)),
            { IsNot: { } values } => !values.Any(v => v.Equals(meant, StringComparison.OrdinalIgnoreCase)),
            { HasValue: true } => meant.Length > 0,
            _ => true,
        };
        if (holds)
        {
            return null;
        }
        return condition.HasValue == true
            ? $"{other.Label} has no entry"
            : $"{other.Label} is {(meant.Length == 0 ? "not set" : meant.Replace('\n', ';'))}";
    }
}

/// <summary>A node whose value for a setting differs from the fleet's: its name and what it runs with.</summary>
public sealed record SettingDeviation(string Node, string Value);

/// <summary>Where a setting's running value comes from.</summary>
public static class SettingSources
{
    public const string Default = "default";

    public const string File = "settings";

    /// <summary>A role's range when no setting names it: the built-in one.</summary>
    public const string BuiltIn = "built in";

    /// <summary>A role's range the settings of this node name.</summary>
    public const string ThisNode = "this node";

    /// <summary>A role's range set once for the fleet and sent to this node.</summary>
    public const string Fleet = "fleet";

    /// <summary>The node's command line (or its environment) gave it, and wins over the file.</summary>
    public const string CommandLine = "command line";
}

/// <summary>
/// The setup checklist (<c>GET /api/v1/settings/checks</c>, read by a paired machine too): the node's cache of the checks, with
/// when they were measured; <c>?refresh=true</c> runs them again.
/// </summary>
public sealed record SetupChecks
{
    public required SetupCheck[] Checks { get; init; }

    /// <summary>When the checks were measured.</summary>
    public required DateTimeOffset CheckedAt { get; init; }
}

/// <summary>One item of the setup checklist: whether it is done, in a line, and the fix the node can make, if any.</summary>
public sealed record SetupCheck
{
    /// <summary>Its name to <c>setup node</c>: <c>autostart</c>, <c>firewall</c>.</summary>
    public required string Key { get; init; }

    public required string Title { get; init; }

    public required bool Ok { get; init; }

    /// <summary>How it stands, or what a person does about it.</summary>
    public required string Line { get; init; }

    /// <summary>The button that fixes it (<c>setup node &lt;key&gt;</c>), or null when it is done or only a person can do it.</summary>
    public string? Fix { get; init; }

    /// <summary>Whether it is nice to have rather than needed.</summary>
    public bool Optional { get; init; }

    /// <summary>What reading it runs or asks (<c>runs netsh</c>, <c>asks GitHub</c>), for a page's "checking…" line; null when it only reads files.</summary>
    public string? Runs { get; init; }

    // The members below were added with #1895. A node from before sends none of them (null), and a page reads null as "nothing more
    // to show", so an old node's row looks as it always did.

    /// <summary>The commands that do the fix by hand, one per entry, for a row's "show the commands"; null when there are none to show.</summary>
    public string[]? ByHand { get; init; }

    /// <summary>A second button beside <see cref="Fix"/>, such as Remove for something installed; null when there is none.</summary>
    public SetupAction? Also { get; init; }

    /// <summary>Whether pressing the fix puts a Windows prompt on this machine's screen (an administrator prompt, a console window); null reads as no.</summary>
    public bool? Prompts { get; init; }

    /// <summary>Whether a fix of this check is running and waiting for Windows (its prompt is up): the check says so itself until the fix has ended, so every window and the terminal say the same.</summary>
    public bool? Waiting { get; init; }

    /// <summary>What the last press of the fix came to when it did not work: Windows was refused, or the script failed and why. Null once the check is measured as done or there was no press.</summary>
    public string? Said { get; init; }

    /// <summary>What the fix waits for the person to enter on a web page (GitHub's code of a sign-in); null when it waits for none.</summary>
    public SetupCode? Code { get; init; }
}

/// <summary>The setup keys of this machine's sign-in with GitHub, and the setting it needs: the node, the windows and the command line all know them.</summary>
public static class SignInKeys
{
    /// <summary>Its row in the setup checklist, and the fix that starts it.</summary>
    public const string Check = "sign-in";

    /// <summary>The fix that stops one that waits for its person, or forgets the login.</summary>
    public const string End = "no-sign-in";

    /// <summary>The setting with the key it needs.</summary>
    public const string Setting = "sign-in-key";
}

/// <summary>A code for the person to enter on a web page, on any device they like.</summary>
public sealed record SetupCode
{
    public required string Code { get; init; }

    /// <summary>The web page, a whole address.</summary>
    public required string Address { get; init; }
}

/// <summary>A button of a setup row: what it says and the setup key it runs (<c>setup node &lt;key&gt;</c>).</summary>
public sealed record SetupAction
{
    public required string Label { get; init; }

    public required string Key { get; init; }
}
