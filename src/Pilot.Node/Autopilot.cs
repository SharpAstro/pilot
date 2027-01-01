using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;

namespace Pilot.Node;

/// <summary>
/// What becomes of an assistant's your-only command (#208, see <see cref="Standing"/>): it runs at once, recorded with the session
/// and the message it acted on, and a Handled card says what was done (<see cref="Handled"/>). The exceptions are a merge in a no-auto-merge repo and a setting that takes a repo off that list, a flight on an
/// issue that somebody with no say in the repo opened, and a gate's override from a caller that no session was seen above: the node does not run those but raises a For-you card, <c>&lt;session&gt; asks to merge #63 (TIA1): Allow · Deny</c>,
/// whose Allow runs the same command as whoever presses it (the person: answering it is theirs alone) and whose Deny closes it, and
/// either way the asking session is told what the person answered.
/// </summary>
public sealed class Autopilot(NodeState state, IServiceProvider services)
{
    public const string AllowLabel = "Allow it";
    public const string DenyLabel = "Deny it";

    /// <summary>
    /// The card for <paramref name="command"/>, an assistant's your-only command not to be run yet; its result is a refusal
    /// saying it waits on that card. The same command asked again while its card is open is that card; another command about
    /// the same thing (a landing after a merge) replaces it.
    /// </summary>
    public CommandResult Ask(CommandRequest command)
    {
        var subject = Subject(command);
        var open = state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == CardKinds.AssistantAsk && c.Subject == subject);
        if (open is not null && !(open.Choices.FirstOrDefault() is { } allowed && Same(allowed, command)))
        {
            state.CloseCard(open.Id, "replaced by a newer ask", "node");
            open = null;
        }
        if (open is null)
        {
            var why = command.Why?.Trim();
            // The name is what the caller says where no session was seen above it, and the person reads that here.
            var card = state.RaiseCard(CardBin.ForYou, CardKinds.AssistantAsk, subject, $"{(command.Unseen ? $"A program that calls itself {command.Who}" : command.Who)} asks to {Describe(command).Ask}",
                (why is { Length: > 0 } ? $"Acting on: {why}" : null, command.Unseen) switch
                {
                    (var acting, false) => acting,
                    (null, true) => NoSessionSeen,
                    ({ } acting, true) => $"{acting}\n{NoSessionSeen}",
                },
                [new CardChoice { Label = AllowLabel, Verb = command.Verb, Target = command.Target, Args = command.Args }],
                askedBy: command.Who, why: why is { Length: > 0 } ? why : null);
            // Deny needs the card's own id, which is only known now.
            state.UpdateChoices(card.Id, [.. card.Choices, new CardChoice { Label = DenyLabel, Verb = Verbs.Dismiss, Target = Verbs.CardTarget(card.Id), Args = ["denied"] }]);
            open = card;
        }
        else
        {
            // Another session asking the same thing is told what the person answers too, not only the first to ask.
            state.AddAsker(open.Id, command.Who);
        }
        // A session on another machine is none this node can tell (TellOneAsync).
        return state.Complete(command, $"{command.Verb} is the person's: it waits on their card {open.Id} ('{open.Title}'), {(command.Grant is null ? "and you are told what they answer" : "which says what they answered once it is closed")}");
    }

    /// <summary>Says on a Handled card that <paramref name="command"/> was run by the node for its session, with the message it acted on.</summary>
    /// <param name="card">The card whose answer it was, if it was one's: what was answered on a card that is shown on this machine only is too.</param>
    public void Handled(CommandRequest command, bool record = true, CardRow? card = null)
    {
        var why = command.Why?.Trim();
        state.RaiseCard(CardBin.Handled, CardKinds.NodeRan, Subject(command), $"The node did for {command.Who}: {Describe(command).Done}",
            (why is { Length: > 0 } ? $"Acting on: {why}" : "No message given") + (command.Seen is { } seen ? $"\nIt counts as an assistant's, as {seen}." : ""),
            askedBy: command.Who, why: why is { Length: > 0 } ? why : null, thisMachineOnly: card is { ThisMachineOnly: true });
        if (record)
        {
            state.RecordDecision(Subject(command), DecisionSources.KindOf(command.Verb, command.Args) ?? DecisionKinds.Card,
                $"Run {command.Verb} {command.Target} for {command.Who}?", [RunItOption, AskOption], RunItOption, command.Who, DecisionByKinds.NodeRules,
                why is { Length: > 0 } ? why : "the node ran it and no message was given");
        }
    }

    private const string NoSessionSeen = "No session was seen to send it: it may come from any program on this machine.";

    private const string RunItOption = "Run it";
    private const string AskOption = "Ask the person";

    /// <summary>
    /// Tells the session that asked what the person answered on <paramref name="card"/>. A session the node no longer
    /// knows (an MCP client with no row, one that ended) cannot be told, and the card says so; a say that fails is said there too.
    /// </summary>
    public async Task TellAsync(CardRow card, bool allowed, string answeredBy, CancellationToken cancellationToken)
    {
        var what = card.Choices.FirstOrDefault(c => c.Label == AllowLabel) is { } allow ? Describe(allow.Verb, allow.Target, allow.Args).Ask : card.Title;
        var text = allowed
            ? $"{answeredBy} allowed your request to {what}, and it is done. Carry on from here."
            : $"{answeredBy} denied your request to {what}. It was not done: do not ask again unless they say so.";
        foreach (var asker in new[] { card.AskedBy }.Concat(card.AlsoAskedBy).OfType<string>().Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await TellOneAsync(card, asker, text, allowed, cancellationToken);
        }
    }

    private async Task TellOneAsync(CardRow card, string asker, string text, bool allowed, CancellationToken cancellationToken)
    {
        var session = state.Sessions()
            .Where(s => s.State != SessionState.Ended && string.Equals(s.Name, asker, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.StartedAt).FirstOrDefault();
        if (session is null)
        {
            state.NoteOutcome(card.Id, $"{(allowed ? AllowLabel : DenyLabel)}; {asker} is no session the node knows, so it was not told");
            return;
        }
        var said = await services.GetRequiredService<SessionMessenger>().SayAsync(
            new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(session.Id), Args = [text], Who = LegWatch.Who }, cancellationToken);
        if (said.Ok)
        {
            // The person's answer, relayed in the node's voice, ends the wait the session reported: the book would otherwise keep it.
            services.GetService<ReportBook>()?.Answered(session.SessionId, services.GetRequiredService<TimeProvider>().GetUtcNow());
        }
        if (!said.Ok)
        {
            state.NoteOutcome(card.Id, $"{(allowed ? AllowLabel : DenyLabel)}; {asker} could not be told: {said.Error}");
        }
    }

    /// <summary>What a card is about: the flight, PR or card the command is on, so a landing closes the flight's asks; a node-wide command by verb (and a setting by key, a new flight by its issue).</summary>
    private static string Subject(CommandRequest command)
    {
        var target = command.Target;
        if (target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal) || target.StartsWith(Verbs.PrTargetPrefix, StringComparison.Ordinal)
            || target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal))
        {
            return target;
        }
        // A setting is by its key and a new flight by its issue, so an ask about one does not take the place of an ask about another.
        return command.Verb switch
        {
            Verbs.Set when command.Args is [{ } key, ..] => $"{target}/{command.Verb}/{key.Trim().ToLowerInvariant()}",
            Verbs.CreateFlight when command.Args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)) is { } issue => $"{target}/{command.Verb}/{issue.Trim().ToLowerInvariant()}",
            _ => $"{target}/{command.Verb}",
        };
    }

    private static bool Same(CardChoice choice, CommandRequest command) =>
        choice.Verb == command.Verb && choice.Target == command.Target && choice.Args.SequenceEqual(command.Args, StringComparer.Ordinal);

    private static string RepoOf(string target) => target.StartsWith(Verbs.RepoTargetPrefix, StringComparison.Ordinal) ? target[Verbs.RepoTargetPrefix.Length..] : target;

    /// <summary>The script card a Run anyway is on, in words: its title (the session and folder), or the card's target when it is gone.</summary>
    private string ScriptCardOf(string target) =>
        target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal) && state.FindCard(target[Verbs.CardTargetPrefix.Length..]) is { } card ? $"the script of '{card.Title}'" : target;

    private (string Ask, string Done) Describe(CommandRequest command) => Describe(command.Verb, command.Target, command.Args);

    /// <summary>The command in words, as asked (<c>merge #63 (TIA1)</c>) and as done (<c>merged #63 (TIA1)</c>).</summary>
    private (string Ask, string Done) Describe(string verb, string target, string[] args)
    {
        string Flight()
        {
            var code = Verbs.FlightCodeOf(target) ?? target;
            return state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)) is { } flight
                ? flight.PullRequest is { } number ? $"#{number} ({flight.Code})" : flight.Code
                : target;
        }

        var words = string.Join(' ', args).Trim();
        return verb switch
        {
            Verbs.Merge when PrRef.Parse(target) is { } pr && target.StartsWith(Verbs.PrTargetPrefix, StringComparison.Ordinal) => ($"merge {pr}", $"merged {pr}"),
            Verbs.Merge => ($"merge {Flight()}", $"merged {Flight()}"),
            Verbs.Land => ($"land {Flight()}", $"landed {Flight()}"),
            Verbs.CreateFlight when args.Contains(Verbs.AnywayFlag, StringComparer.Ordinal) => ($"make a flight on {words} in {RepoOf(target)}", $"made a flight on {words} in {RepoOf(target)}"),
            Verbs.CreateFlight => ($"make a flight on {words} in {RepoOf(target)}, an issue opened by somebody with no say in the repo", $"made a flight on {words} in {RepoOf(target)}"),
            Verbs.Review => ($"pass {Flight()}'s review in its reviewer's place", $"passed {Flight()}'s review in its reviewer's place"),
            Verbs.FinishLeg => ($"mark {target} done although its check failed", $"marked {target} done although its check failed"),
            Verbs.Set => ($"set {words}", $"set {words}"),
            Verbs.Setup => ($"run setup {words}", $"ran setup {words}"),
            Verbs.SetupRepo => ($"set up the repo {RepoOf(target)} for pilot", $"set up the repo {RepoOf(target)} for pilot"),
            Verbs.Update => ($"update pilot{(words.Length > 0 ? " " + words : "")}", $"updated pilot{(words.Length > 0 ? " " + words : "")}"),
            Verbs.RestartNode => ($"restart the node{(words.Length > 0 ? " " + words : "")}", $"restarted the node{(words.Length > 0 ? " " + words : "")}"),
            Verbs.RestartWatchtower => ("restart the watchtower", "restarted the watchtower"),
            Verbs.StartWatchtower => ("start the watchtower", "started the watchtower"),
            Verbs.AnswerGrant => ($"answer a LAN ask ({words})", $"answered a LAN ask ({words})"),
            Verbs.Pair => ($"pair this machine with the node at {words}", $"asked the node at {words} to be paired with this machine"),
            Verbs.RevokeGrant => ($"revoke the LAN grant {words}", $"revoked the LAN grant {words}"),
            Verbs.RunAnyway => ($"run {ScriptCardOf(target)} anyway, overruling its script review", $"ran {ScriptCardOf(target)} anyway, overruling its script review"),
            Verbs.Dismiss => ($"dismiss {target}", $"dismissed {target}"),
            Verbs.Answer => ($"answer {target}{(words.Length > 0 ? $" with '{words}'" : "")}", $"answered {target}{(words.Length > 0 ? $" with '{words}'" : "")}"),
            _ => ($"{verb} {target}", $"did {verb} {target}"),
        };
    }
}
