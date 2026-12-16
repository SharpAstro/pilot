using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Every setting key's meaning, pinned (#937): whether it applies live, its default, whether it is a list a line an item, and its label,
/// detail and choices. They were four switches over the same keys in <c>NodeSettingsCommands</c>; the table is checked against a fixture
/// written from them, so moving the keys anywhere keeps each key what it was. A new key adds its line here (write the fixture again with
/// PILOT_WRITE_SETTING_KEYS naming the file, and read the diff).
/// </summary>
public sealed class SettingKeysTests
{
    private static readonly string FixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "setting-keys.txt");

    // One line a key. The machine's name is this machine's, so it is masked.
    internal static string Table() => string.Join("\n", NodeSettings.Keys.Select(key =>
    {
        var (label, detail, choices) = NodeSettingsCommands.Describe(key);
        var made = key == NodeSettings.MachineKey ? "<this machine>" : NodeSettingsCommands.Default(key);
        return $"{key} | live={NodeSettingsCommands.Live(key)} | default={made.ReplaceLineEndings(" ")} | many={NodeSettingsCommands.Many(key)} | {label} | {detail} | {string.Join("/", choices)} | group={NodeSettingsCommands.GroupOf(key)} | when={When(NodeSettingsCommands.ConditionOf(key))} | needed={NodeSettingsCommands.NeededOf(key)}";
    })) + "\n";

    // A condition as a short text: the other key and the values it must have (=), must not have (!=), or any (=*).
    internal static string When(Pilot.Contracts.SettingCondition? condition) => condition switch
    {
        null => "-",
        { Is: { } values } => $"{condition.Key}={string.Join("|", values)}",
        { IsNot: { } values } => $"{condition.Key}!={string.Join("|", values)}",
        _ => $"{condition.Key}=*",
    };

    [Fact]
    public void EveryKeyKeepsWhetherItIsLiveItsDefaultAndItsWords()
    {
        if (Environment.GetEnvironmentVariable("PILOT_WRITE_SETTING_KEYS") is { Length: > 0 } path)
        {
            File.WriteAllText(path, Table());
            return;
        }
        Table().ShouldBe(File.ReadAllText(FixturePath).ReplaceLineEndings("\n"));
    }
}
