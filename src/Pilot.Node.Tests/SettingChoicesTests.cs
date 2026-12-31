using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1893: a setting's running value is matched to its choices on what it means, not on how it is spelt, once for every key
/// (<see cref="NodeSettingsCommands.ChosenOf"/>). One test walks every key that offers choices on a real node: its default, then each
/// choice pressed in turn (set as the page's button sets it), and checks that exactly that choice is the chosen one in the described row.
/// </summary>
public sealed class SettingChoicesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static bool Walks(string key)
    {
        var (_, _, choices) = NodeSettingsCommands.Describe(key);
        // Remote connections are not allowed before this machine is signed in and known to the relay: RemoteSettingsTests walks them.
        return choices.Length > 0 && !NodeSettingsCommands.Many(key) && !NodeSettings.IsSecret(key) && key != NodeSettings.RemoteConnectionsKey;
    }

    // What a press on a choice sends: a role's range is the pair as both ends.
    private static string Pressed(string key, string choice) => key.EndsWith("-range", StringComparison.Ordinal) ? $"{choice}..{choice}" : choice;

    [Fact]
    public async Task EveryChoiceOfEverySettingIsTheChosenOneAtItsDefaultAndWhenPressed()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        async Task<CommandResult> Set(params string[] args) => (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = args, Who = "tests" }, Ct)).Response.ShouldNotBeNull();

        var defaults = (await node.Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.ToDictionary(s => s.Key);
        var wrong = new List<string>();
        var walked = 0;
        foreach (var key in NodeSettings.Keys.Where(Walks))
        {
            walked++;
            var choices = defaults[key].Choices;
            // The default: some choice is the one in force (the default is one of the choices, spelt however it is spelt).
            // A role's range at its default is a span of pairs, none of them a choice (the page draws it as handles); its pairs are walked below.
            if (defaults[key].Chosen is null && !key.EndsWith("-range", StringComparison.Ordinal))
            {
                wrong.Add($"{key}: at its default {defaults[key].Value} no choice of {string.Join("/", choices)} is chosen");
            }
            foreach (var choice in choices)
            {
                var pressed = await Set(key, Pressed(key, choice));
                if (!pressed.Ok || pressed.Setting is not { } row)
                {
                    wrong.Add($"{key}: pressing {choice} was refused: {pressed.Error}");
                    continue;
                }
                // The choice in force is what runs: a live setting at once, any other at its next start, so there the saved value is compared.
                var chosen = row.Pending ? NodeSettingsCommands.ChosenOf(key, row.Saved ?? row.Value, row.Choices) : row.Chosen;
                if (chosen != choice)
                {
                    wrong.Add($"{key}: pressed {choice}, value {row.Value}, saved {row.Saved}, chosen {chosen ?? "none"}");
                }
            }
            await Set(key, "default");
        }
        walked.ShouldBeGreaterThan(40);
        wrong.ShouldBeEmpty(string.Join("\n", wrong));
    }

    [Theory]
    [InlineData("maintenance-prune-hours", "22:00-06:00", "22-06")]
    [InlineData("maintenance-prune-hours", "", "off")]
    [InlineData("bench-spot-price", "0.3", "0.30")]
    [InlineData("week-pace", "10", "10")]
    [InlineData("autopilot-investigations", "32", null)]
    [InlineData("maintenance-prune-hours", "22:30-06:00", null)]
    public void AValueIsMatchedToItsChoiceOnWhatItMeans(string key, string running, string? expected) =>
        NodeSettingsCommands.ChosenOf(key, running, NodeSettingsCommands.Describe(key).Choices).ShouldBe(expected);

    [Fact]
    public void WeekPaceOffersNoOnBecauseItMeansTenAndTheCliStillTakesIt()
    {
        NodeSettingsCommands.Describe(NodeSettings.WeekPaceKey).Choices.ShouldNotContain("on");
        NodeSettings.With(new NodeSettings(), NodeSettings.WeekPaceKey, ["on"]).Settings.ShouldNotBeNull().WeekPace.ShouldBe(10);
    }
}
