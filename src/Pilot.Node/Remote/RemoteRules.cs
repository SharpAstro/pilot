using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Updates;

namespace Pilot.Node.Remote;

/// <summary>What becomes of a command that came remotely.</summary>
internal enum RemoteVerdict
{
    /// <summary>It is done.</summary>
    Done,

    /// <summary>It is done once the person approved it (<see cref="RemoteApprovals"/>).</summary>
    Waits,

    /// <summary>It is not done.</summary>
    Refused,
}

/// <summary>What the person is asked about a command that waits, all of it in the node's own words.</summary>
/// <param name="Does">What it does, as it follows "LE1 asks remotely to".</param>
/// <param name="Card">The card it answers or dismisses.</param>
/// <param name="Button">The button of that card that it presses.</param>
internal sealed record RemoteQuestion(string Does, CardRow? Card = null, CardChoice? Button = null)
{
    /// <summary>The command line of a job, the one thing in a question that the device wrote: shown whole, and marked as what it is. It has no backtick, so nothing in it ends that.</summary>
    public string? Line { get; init; }

    /// <summary>The command as it is carried out, where that is not as the device sent it.</summary>
    public CommandRequest? As { get; init; }

    /// <summary>What the person may allow for the device's whole session instead; null for what they are asked about every time.</summary>
    public RemoteLeave? ForSession { get; init; }
}

/// <summary>Something that a device may be allowed for its session, so that it asks for it once.</summary>
/// <param name="What">As it follows "LE1 may".</param>
/// <param name="Means">What comes with it, where those words do not say that.</param>
internal sealed record RemoteLeave(string What, string Means = "")
{
    public static readonly RemoteLeave Jobs = new("run jobs", " A job is any command, and can do here what you can.");

    public static readonly RemoteLeave Checks = new("run failed checks again");
}

/// <summary>What becomes of a command that came remotely: why, for one that is refused, and what the person is asked, for one that waits.</summary>
internal readonly record struct RemoteRuling(RemoteVerdict Verdict, string? Why = null, RemoteQuestion? Question = null);

/// <summary>
/// What a device may have done remotely (#774). These are lists of what is allowed: whatever is on none of them is refused, a new command too. What a device may look at is said at the routes
/// (<see cref="RemoteGate.OpenRemotely"/>), in the same way.
/// <para>A device that was stolen, or a page that talked its person into something, is on the other end of this one day. So nothing here changes who may do what or opens a file, and what is the person's
/// alone waits for their approval, which the device cannot give. A job is one of those: it is a command, and can do whatever its person can.</para>
/// </summary>
internal static class RemoteRules
{
    /// <summary>What a button of a card may run that is pressed remotely, on a card that is not the person's alone: what goes on with the work that the card is about, in the node's own words.</summary>
    internal static readonly IReadOnlySet<string> Buttons = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.Dismiss, Verbs.Say, Verbs.GoAround, Verbs.FixPr, Verbs.PlanFlight, Verbs.StartLeg, Verbs.StartReview, Verbs.ReviewPr, Verbs.OpenPr, Verbs.KeepPr, Verbs.KeepFixPatch, Verbs.HoldForFollowUp,
        Verbs.Separate, Verbs.ConnectOverlap, Verbs.Fold, Verbs.NoteIdea,
    };

    /// <summary>
    /// What may be done remotely once the person approved it, by itself or by a card's button. Never on this list: what runs a command, the settings and the setup, a pairing, and who may connect. A job has its own
    /// way (<see cref="OfJob"/>), and none by a button.
    /// </summary>
    internal static readonly IReadOnlySet<string> Approvable = new HashSet<string>(StringComparer.Ordinal) { Verbs.Merge, Verbs.Land, Verbs.RerunChecks, Verbs.Update, Verbs.RestartNode };

    /// <summary>What is said of a command that is done here and nowhere else. It is read on the device and in the log here, so it is right in both places.</summary>
    internal const string OnlyHere = "it is only possible at the computer itself";

    /// <summary>What is said of words that would go along with what the person is asked to approve.</summary>
    internal const string NoWords = "it needs your approval, and nothing can be added to it remotely";

    /// <summary>What becomes of <paramref name="command"/> as a device sent it.</summary>
    public static RemoteRuling Of(CommandRequest command, NodeState state)
    {
        if (command.Agent)
        {
            return Refused("only a person may use a remote connection, and an assistant sent this");
        }
        if (command.Attachment is not null)
        {
            return Refused("no files are taken remotely");
        }
        if (!RemoteOpen.Commands.Contains(command.Verb))
        {
            return Refused(WhyNot(command.Verb));
        }
        var card = CardOf(command, state);
        // Whether a device's request is approved is never said by a device.
        if (card is { Kind: CardKinds.RemoteAsk })
        {
            return Refused(OnlyHere);
        }
        return command.Verb switch
        {
            Verbs.Tell or Verbs.CardShow => new RemoteRuling(RemoteVerdict.Done),
            Verbs.Answer => OfAnswer(command, card, state),
            Verbs.Dismiss when !Standing.YourOnly(command, state) => new RemoteRuling(RemoteVerdict.Done),
            Verbs.Dismiss => command.Args.Length > 0 ? Refused(NoWords) : Waits(new RemoteQuestion("dismiss a card", card)),
            Verbs.Run => OfJob(command, state),
            Verbs.CancelJob when JobOf(command, state) is { } job && IsOf(job, command.Machine) => new RemoteRuling(RemoteVerdict.Done),
            _ when !Approvable.Contains(command.Verb) => Refused(WhyNot(command.Verb)),
            _ => DoesPlainly(command, state) is { } does ? Waits(new RemoteQuestion(does) { ForSession = command.Verb == Verbs.RerunChecks ? RemoteLeave.Checks : null })
                : Refused($"{command.Verb} can only be approved without options, and for what this computer has"),
        };
    }

    /// <summary>How long the command line of a job may be: what is longer is not read before it is allowed.</summary>
    private const int MostInLine = 300;

    // A job is asked for with its command, which the person has to see whole and as it is. Where it runs goes by the name of a repo or a flight: a device is not told of the folders here.
    private static RemoteRuling OfJob(CommandRequest command, NodeState state)
    {
        if (command is not { Target: Verbs.NodeTarget, Args: [var where, "0", var line] })
        {
            return Refused("a job is asked for with a repo or a flight, and its command, and nothing else");
        }
        var flight = state.Flights().FirstOrDefault(f => f.State != FlightState.Landed && string.Equals(f.Code, where, StringComparison.OrdinalIgnoreCase));
        var repo = flight is null ? state.Repos()?.Repos.FirstOrDefault(r => string.Equals(r.Name, where, StringComparison.OrdinalIgnoreCase)) : null;
        if ((flight?.Worktree ?? repo?.Path) is not { Length: > 0 } folder || !Directory.Exists(folder))
        {
            return Refused($"there is no repo or flight called {PlainText.Line(where, 60)} here");
        }
        if (line.Length == 0 || line.Contains('`') || PlainText.Line(line, MostInLine) != line || !PlainText.IsAllSeen(line))
        {
            return Refused($"its command could not be shown to you as it is: it has to be one line of at most {MostInLine} characters, with no backtick, no two blanks in a row and nothing that is not seen");
        }
        return JobRunner.WhyNot(line, folder) is { } never ? Refused(never)
            : Waits(new RemoteQuestion($"run a job in {flight?.Code ?? repo?.Name}") { Line = line, As = command with { Args = [folder, "0", line] }, ForSession = RemoteLeave.Jobs });
    }

    private static JobRow? JobOf(CommandRequest command, NodeState state) =>
        command.Target.StartsWith(Verbs.JobTargetPrefix, StringComparison.Ordinal) ? state.FindJob(command.Target[Verbs.JobTargetPrefix.Length..]) : null;

    /// <summary>Whether the machine with the key <paramref name="machine"/> asked for <paramref name="job"/>: a device may see and end those, and is told of no other.</summary>
    public static bool IsOf(JobRow job, string? machine) => machine is { Length: > 0 } && job.Machine == machine;

    private static RemoteRuling OfAnswer(CommandRequest command, CardRow? card, NodeState state)
    {
        // What there is no such card or button for is said by the node, as to anybody.
        if (card is not { State: CardState.Open } || NodeCommands.ChoiceOf(card, command.Args) is not { } button)
        {
            return new RemoteRuling(RemoteVerdict.Done);
        }
        if (!Buttons.Contains(button.Verb) && !Approvable.Contains(button.Verb))
        {
            return Refused(WhyNot(button.Verb));
        }
        return !Approvable.Contains(button.Verb) && !Standing.YourOnly(command, state) && !Standing.OverrulesOrAnswersForYou(command, state) ? new RemoteRuling(RemoteVerdict.Done)
            : button.AsksFor is not null ? Refused(NoWords)
            : Waits(new RemoteQuestion($"press \"{button.Label}\"", card, button));
    }

    // The person is asked in the node's own words, so nothing of the device's goes along: no option but the commit it means, and nothing that is not here.
    private static string? DoesPlainly(CommandRequest command, NodeState state)
    {
        var flight = state.Flights().FirstOrDefault(f => Verbs.FlightTarget(f.Code) == command.Target);
        var called = flight?.PullRequest is { } number ? $"#{number} ({flight.Code})" : flight?.Code;
        return (command.Verb, command.Target, command.Args) switch
        {
            (Verbs.Merge, _, var args) when called is not null && IsCommit(args) => $"merge {called}",
            (Verbs.RerunChecks, _, var args) when called is not null && IsCommit(args) => $"run the failed checks of {called} again",
            (Verbs.Land, _, []) when called is not null => $"land {called}",
            (Verbs.Update, Verbs.NodeTarget, [] or [UpdateArgs.Install]) => "install the new version of pilot",
            (Verbs.RestartNode, Verbs.NodeTarget, []) => "restart pilot",
            _ => null,
        };
    }

    // The commit that a merge or a rerun is meant for, and how it is merged.
    private static bool IsCommit(string[] args) =>
        args is [var commit, .. var how] && commit.Length is >= 7 and <= 64 && commit.All(char.IsAsciiHexDigit) && how is [] or ["squash" or "rebase" or "merge"];

    private static RemoteRuling Refused(string why) => new(RemoteVerdict.Refused, why);

    private static RemoteRuling Waits(RemoteQuestion question) => new(RemoteVerdict.Waits, Question: question);

    /// <summary>
    /// Why <paramref name="command"/>, which came remotely, is not carried out where every command is; null when it is. <see cref="Of"/> has looked at what the device sent; this one looks at what runs in the
    /// end, a card's button too, so that nothing gets past the lists on another way.
    /// </summary>
    /// <param name="fromCard">Whether it is what a card's button runs, and not what the device sent.</param>
    public static string? Refusal(CommandRequest command, bool fromCard, NodeState state)
    {
        if (fromCard)
        {
            return Buttons.Contains(command.Verb) && !command.Agent && !Standing.YourOnly(command, state) ? null : WhyNot(command.Verb);
        }
        var ruling = Of(command, state);
        return ruling.Verdict == RemoteVerdict.Done ? null : ruling.Why ?? "it needs your approval";
    }

    private static string WhyNot(string verb) => Standing.YourOnlyVerbs.Contains(verb) ? OnlyHere : $"{verb} is not possible remotely";

    private static CardRow? CardOf(CommandRequest command, NodeState state) =>
        command.Target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal) ? state.FindCard(command.Target[Verbs.CardTargetPrefix.Length..]) : null;

    /// <summary>What <paramref name="command"/> does, in words for the audit log.</summary>
    public static string WordsOf(CommandRequest command, NodeState state)
    {
        var said = string.Join(' ', command.Args).Trim();
        var card = CardOf(command, state);
        var about = card?.Title ?? command.Target;
        return command.Verb switch
        {
            Verbs.Tell when card is null => $"Message to the watchtower: {said}",
            Verbs.Tell => $"Message about the card {about}: {said}",
            Verbs.Answer => $"Answered a card: {about} ({said})",
            Verbs.Dismiss => $"Dismissed a card: {about}",
            Verbs.CardShow => $"Read a card: {about}",
            Verbs.Run when command.Args is [var where, _, .. var line] => $"Job in {where}: {string.Join(' ', line)}",
            _ => $"{command.Verb} {command.Target} {said}".TrimEnd(),
        };
    }
}
