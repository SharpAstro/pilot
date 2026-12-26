using Pilot.Commands;
using Pilot.Contracts;

namespace Pilot.Gui.Tests;

/// <summary>
/// The cards of a pairing as a node writes them, made up: DE1 asked SE1. DE1 has <see cref="Code"/>, SE1 has <see cref="Asked"/>, and once DE1's code was typed on SE1 that one has <see cref="Reply"/>.
/// </summary>
internal static class PairingCards
{
    public static readonly DateTimeOffset At = Live.At;

    /// <summary>What the node says of a machine that has the name of one that is paired here already: on the card, and in the pairing.</summary>
    public static string TakesPlace(string name) => HeldGrants.TakesPlace(name, HeldGrants.LeavesTheFleet);

    /// <summary>What <see cref="Code"/> is closed with once both codes were typed.</summary>
    public const string Paired = "paired both ways: commands go to SE1 (10.0.0.4:47731) with --node SE1, and everything between the two machines is encrypted. SE1 commands this machine with --node DE1, and every other machine "
        + "that either is in a fleet with follows by itself";

    public static CardRow Asked(string id = "c1", string? warning = null, DateTimeOffset? at = null) => new()
    {
        Id = id, Bin = CardBin.Ring, Kind = CardKinds.PairAsked, Subject = Verbs.NodeTarget, State = CardState.Open, At = at ?? At, ThisMachineOnly = true,
        Title = "DE1 wants to pair with this machine",
        Summary = warning ?? "Another machine asks to be paired with this one. When you started that there, open this and type the code that its screen shows. If you did not, refuse it.",
        Detail = "It makes DE1, this machine, LE1 and every machine that DE1 is in a fleet with one fleet: each may run any command on the others, until it is taken out (pilot grants), and everything between them is encrypted.",
        Choices = [Yes("DE1"), No("Refuse DE1")],
        Pairing = new PairingRow { Name = "DE1", Waits = true, Warning = warning },
    };

    public static CardRow Reply(string id = "c2", DateTimeOffset? at = null) => new()
    {
        Id = id, Bin = CardBin.Ring, Kind = CardKinds.PairReply, Subject = Verbs.NodeTarget, State = CardState.Open, At = at ?? At.AddSeconds(30), ThisMachineOnly = true,
        Title = "Type 195 215 on DE1",
        Summary = "The code of the other machine was right. Type the one in the title there, and the two are paired.",
        Detail = "DE1 asks for it now. Once it was typed there the two are paired; nothing is let in before that.",
        Choices = [No("Stop the pairing")],
        Pairing = new PairingRow { Name = "DE1", Show = "195 215" },
    };

    public static CardRow Code(string id = "c3", string? warning = null, DateTimeOffset? at = null) => new()
    {
        Id = id, Bin = CardBin.Ring, Kind = CardKinds.PairCode, Subject = Verbs.NodeTarget, State = CardState.Open, At = at ?? At, ThisMachineOnly = true,
        Title = "Pairing with SE1: type 945 451 there",
        Summary = warning ?? "This machine asked another to be paired. Type the code in the title over there, then open this and type the one that the other machine shows.",
        Detail = "SE1 says that DE1 wants to pair with it, and takes this code there. It then shows one of its own, which is typed here. That makes SE1, this machine, LE1 and every machine that SE1 is in a fleet with one fleet: "
            + "each may run any command on the others, until it is taken out (pilot grants), and everything between them is encrypted.",
        Choices = [Yes("SE1"), No("Stop the pairing")],
        Pairing = new PairingRow { Name = "SE1", Show = "945 451", Waits = true, Warning = warning },
    };

    /// <summary>What the node answers to a wrong code, with the choice before it as it puts it before each refusal.</summary>
    public static string Wrong(string name, int left) => $"Pair with {name} was refused: that is not the code on {name}'s screen; {left} {(left == 1 ? "try" : "tries")} left. "
        + "When it was typed as it stands there, somebody is between the two machines: stop, and pair them on another network";

    /// <summary><paramref name="card"/> as the node closes it, with what came of it.</summary>
    public static CardRow Closed(this CardRow card, string? outcome) => card with { State = CardState.Closed, Outcome = outcome, ClosedBy = "node", ClosedAt = At.AddMinutes(1) };

    /// <summary><paramref name="card"/> as it stands from its answer until the node has looked at the code: closed with the choice for its outcome.</summary>
    public static CardRow Looked(this CardRow card) => card.Closed(card.Choices[0].Label);

    private static CardChoice Yes(string name) => new()
    {
        Label = $"Pair with {name}", AsksFor = $"The code that {name} shows", Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = ["p1", "code"],
        Consequence = "Makes one fleet of the two and of all that either is paired with: each may command the others. You see it on the nodes list.",
    };

    private static CardChoice No(string label) => new()
    {
        Label = label, Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = ["p1", "deny"], Consequence = "Ends it here: the other machine can run nothing on this one. You see the card close.",
    };
}
