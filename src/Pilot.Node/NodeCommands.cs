using System.Globalization;
using Microsoft.Extensions.Hosting;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Remote;
using Pilot.Node.Sessions;
using Pilot.Node.Updates;

namespace Pilot.Node;

/// <summary>
/// The one command route: every command, from a client or a card's button, goes through here to the part of the node
/// that does it. A card's choice is a command like any other, so answering a card cannot do anything a client could
/// not do by hand.
/// </summary>
public sealed partial class NodeCommands(IServiceProvider services, NodeState state)
{
    /// <summary>How long a command's request id is remembered after it ran: a client that timed out retries within minutes.</summary>
    internal static readonly TimeSpan RequestIdRetention = TimeSpan.FromMinutes(15);

    private const int MaxRemembered = 2000;

    /// <summary>How long the command route waits for a command before it answers queued (Waiting); under the CLI's own deadline, so its client hears the node, not its own timeout.</summary>
    public TimeSpan ReplyDeadline { get; set; } = TimeSpan.FromSeconds(90);

    private readonly Lock _seenGate = new Lock();
    private readonly Dictionary<string, Seen> _seen = [];

    private sealed record Seen(string Verb, string Target, TaskCompletionSource<CommandResult> Result, DateTimeOffset? DoneAt);

    /// <summary>
    /// Runs <paramref name="command"/>; its result is on the stream too. Long work (a say, git, a merge) runs off the state's lock.
    /// A command with a <see cref="CommandRequest.RequestId"/> the node has seen runs once: the repeat waits for the first's
    /// result, or is handed it, so a client that gave up and retried cannot do the work twice.
    /// </summary>
    public async Task<CommandResult> RunAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        if (command.RequestId is not { Length: > 0 } id)
        {
            return await RunOnceAsync(command, cancellationToken);
        }

        var now = Get<TimeProvider>().GetUtcNow();
        TaskCompletionSource<CommandResult>? mine = null;
        Seen? earlier;
        lock (_seenGate)
        {
            Forget(now);
            if (!_seen.TryGetValue(id, out earlier))
            {
                mine = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                _seen[id] = new Seen(command.Verb, command.Target, mine, null);
            }
        }
        if (mine is null)
        {
            // The id names another command: that is a client's mistake, not a retry, and must not return the other's result.
            var prior = earlier ?? throw new InvalidOperationException($"request id {id} was seen but holds no earlier command");
            return prior.Verb != command.Verb || prior.Target != command.Target
                ? state.Complete(command, $"request id {id} was used for {prior.Verb} {prior.Target}; a retry sends the same command")
                : await prior.Result.Task.WaitAsync(cancellationToken);
        }

        try
        {
            var result = await RunOnceAsync(command, cancellationToken);
            if (result.Later is { } later)
            {
                // Queued behind a lock: the command is still to run, once. A retry by this id waits for what it ends with, and is handed that.
                _ = SettleLaterAsync(id, command, mine, later);
                return result;
            }
            lock (_seenGate)
            {
                if (result.Ok)
                {
                    _seen[id] = new Seen(command.Verb, command.Target, mine, now);
                }
                else
                {
                    // Refused, so nothing was done: a retry runs again rather than being told the same no.
                    _seen.Remove(id);
                }
            }
            mine.SetResult(result);
            return result;
        }
        catch (Exception ex)
        {
            lock (_seenGate)
            {
                _seen.Remove(id);
            }
            mine.SetException(ex);
            throw;
        }
    }

    // A queued command's request id is settled as a command's is, by what the command ends with, once it has run.
    private async Task SettleLaterAsync(string id, CommandRequest command, TaskCompletionSource<CommandResult> mine, Task<CommandResult> later)
    {
        try
        {
            var result = await later;
            lock (_seenGate)
            {
                if (result.Ok)
                {
                    _seen[id] = new Seen(command.Verb, command.Target, mine, Get<TimeProvider>().GetUtcNow());
                }
                else
                {
                    _seen.Remove(id);
                }
            }
            mine.SetResult(result);
        }
        catch (Exception ex)
        {
            lock (_seenGate)
            {
                _seen.Remove(id);
            }
            mine.SetException(ex);
        }
    }

    // Under _seenGate: ids of commands that finished long ago go, and the oldest finished ones if the node has been sent very many.
    private void Forget(DateTimeOffset now)
    {
        foreach (var id in _seen.Where(p => p.Value.DoneAt is { } at && now - at > RequestIdRetention).Select(p => p.Key).ToList())
        {
            _seen.Remove(id);
        }
        if (_seen.Count >= MaxRemembered)
        {
            foreach (var id in _seen.Where(p => p.Value.DoneAt is not null).OrderBy(p => p.Value.DoneAt).Take(_seen.Count - MaxRemembered + 1).Select(p => p.Key).ToList())
            {
                _seen.Remove(id);
            }
        }
    }

    // When each sender (a session's name, or a client) last sent a command; in memory, so a node restart forgets it (#1137).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _lastCommand = new(StringComparer.Ordinal);

    /// <summary>When the named session last sent the node a command of any verb, or null if the node has not seen one.</summary>
    public DateTimeOffset? LastCommandAt(string who) => _lastCommand.TryGetValue(who, out var at) ? at : null;

    private sealed class Mark
    {
        public DateTimeOffset? HandlerStarted;
    }

    // Times the command (PIL794): wait is the time before its handler started, run the handler's own time. A command queued
    // behind a lock replies at once with a Later; its timing is written when that settles, its run then including the queue.
    private async Task<CommandResult> RunOnceAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var time = Clock;
        var began = time.GetUtcNow();
        if (command.Who != LegWatch.Who)
        {
            _lastCommand[command.Who] = began;
        }
        var mark = new Mark();
        // What an update or a restart waits for (#2126): entered here, left when the command is done, a queued one when it settles.
        var commands = services.GetService<RunningCommands>();
        var running = commands?.Enter(command.Verb, command.Target, command.Who, command);
        // The command's own flow is the foreground of the node's process starts (ProcessGate): a git, gh or claude start made
        // anywhere in what it awaits goes straight to Process.Start, never behind the background readers' starts. An explicit
        // scope, not a bare flag: it is switched off when the command ends (a Later: when it settles), so a Task.Run or a
        // fire-and-forget call that outlives the command finds it off and is background, instead of inheriting the command's
        // priority for as long as it runs. Work started while the command still runs is handed off with ProcessGate.Run or
        // ProcessGate.Background (the background readers and the advances a create or a receive starts off its reply).
        var foreground = ProcessGate.Foreground();
        CommandResult result;
        try
        {
            result = await RunCoreAsync(command, cancellationToken, mark);
        }
        catch (Exception ex)
        {
            // Recorded before it leaves the running ones, so the stop's sweep and this cannot both miss it.
            RecordIfCutOff(ex, command, commands, running);
            running?.Dispose();
            foreground.Dispose();
            Note(command, began, mark.HandlerStarted, time.GetUtcNow());
            throw;
        }
        if (result.Later is { } later)
        {
            _ = NoteWhenSettledAsync(command, began, time.GetUtcNow(), later, foreground, commands, running);
        }
        else
        {
            running?.EndsWith(result);
            running?.Dispose();
            foreground.Dispose();
            Note(command, began, mark.HandlerStarted, time.GetUtcNow());
        }
        return result;
    }

    // A command the node's stop cancelled ends here, whoever asked and whether or not it has been answered "still running" (#2126).
    private void RecordIfCutOff(Exception ex, CommandRequest command, RunningCommands? commands, RunningCommands.Hold? running)
    {
        if (ex is OperationCanceledException && running is { Outermost: true }
            && services.GetService<IHostApplicationLifetime>()?.ApplicationStopping.IsCancellationRequested == true)
        {
            commands?.CutOff(command, state);
        }
    }

    private void Note(CommandRequest command, DateTimeOffset began, DateTimeOffset? handlerStarted, DateTimeOffset ended)
    {
        var started = handlerStarted ?? ended;
        services.GetService<CommandTimings>()?.Record(command.Verb, command.Target, command.Who, started - began, ended - started);
    }

    // The queued command is still the person's: its flow keeps the foreground mark until it settles, then the scope ends.
    private async Task NoteWhenSettledAsync(CommandRequest command, DateTimeOffset began, DateTimeOffset replied, Task<CommandResult> later, IDisposable foreground, RunningCommands? commands, RunningCommands.Hold? running)
    {
        try
        {
            var settled = await later;
            running?.EndsWith(settled);
        }
        catch (Exception ex)
        {
            // Its failure is told elsewhere; it still took the time.
            RecordIfCutOff(ex, command, commands, running);
        }
        running?.Dispose();
        foreground.Dispose();
        Note(command, began, replied, Clock.GetUtcNow());
    }

    private async Task<CommandResult> RunCoreAsync(CommandRequest command, CancellationToken cancellationToken, Mark mark)
    {
        // The node's own name skips the script review, the override reason and the decision's by-kind, so no session may send under it.
        if (command.Who == LegWatch.Who && command.Agent)
        {
            return state.Complete(command, $"'{LegWatch.Who}' is the node's own name: a session sends under its own");
        }
        // Asked here and nowhere else, since what a card's button runs comes through here as a command by hand does: a machine that may not send one may not press it either. The card stays open, for the person here.
        if (command.Grant is not null && Standing.IsForThisMachineOnly(command))
        {
            return state.Complete(command, Standing.OnlyAt(Get<NodeOptions>().Machine, command.Verb));
        }
        // What came over a remote connection may do what is on its list and no more (#774). A card's button that was pressed there comes through here as what it runs, and is looked at again.
        if (command is { Remote: not null, IsApproved: false } && RemoteRules.Refusal(command, _fromCard.Value is not null, state) is { } notRemotely)
        {
            return state.Complete(command, notRemotely);
        }
        // The watchtower's question about such a request, answered in pilot's own chat, is that request's card.
        if (command is { Verb: Verbs.AnswerAsk, Target: Verbs.WatchtowerTarget } && Get<Watchtower>().RemoteAnswerOf(command.Args) is var (request, button))
        {
            command = command with { Verb = Verbs.Answer, Target = Verbs.CardTarget(request), Args = [button] };
        }
        // Whether a remote device's request is done is said by the person at this machine themselves (#774): not from another machine, by no assistant, and by the watchtower not even at their word in its chat.
        if (Standing.IsRemoteAsk(command, state) && !(Standing.IsThePersons(command) && command.PersonsWord is null && Standing.Of(command, state, Get<Watchtower>().Name).Kind == StandingKind.Person))
        {
            return state.Complete(command, $"what a remote device asks for is approved by the person at {Get<NodeOptions>().Machine} themselves: on the card, in pilot's window there");
        }
        // Who sends it decides what it may do (Standing): the lookout and a flight's session are fenced from what is the
        // person's alone (a merge or a landing by any route, a card's included; the node's settings and setup; a review posted to
        // GitHub in the person's name; the answer to an overlap), a flight's session from other flights too, and the node
        // setting is the person's to change.
        // The watchtower is the lookout on its own, and an assistant while it acts on a message the person sent it in its chat.
        var watchtower = Get<Watchtower>();
        // The person's own word in the watchtower's chat, on a card it answers or dismisses, is theirs to have done: the node
        // sorts it as the person's and carries that on the command (PersonsWord, never from the wire), so the choice the answer
        // runs passes the checks keyed on the watchtower's name too. Without that word the watchtower is fenced as ever.
        // PIL1913: the same word marks a failed leg done anyway (finish accepted on a leg that exists), which has no card choice.
        var wordRecord = default((string Subject, string Title, string Words)?);
        if (command.PersonsWord is null && command.Who == watchtower.Name && command.IsItsOwn)
        {
            if (command.Verb is Verbs.Answer or Verbs.Dismiss
                && command.Target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal)
                && state.FindCard(command.Target[Verbs.CardTargetPrefix.Length..]) is { } named
                // A session's ask that ended by itself takes a late answer on its closed card, with the same word (#2243).
                && (named.State == CardState.Open || command.Verb == Verbs.Answer && named.Kind == CardKinds.SessionAsk && Get<SessionAskCards>().TakesAnswer(named))
                && watchtower.PersonsWord(command) is { } words)
            {
                command = command with { PersonsWord = words };
                wordRecord = (Verbs.CardTarget(named.Id), $"{command.Who} answered {named.Id} ({ChosenOf(command, named)}) at the person's word in the chat", words);
            }
            else if (command.Verb == Verbs.FinishLeg && command.Args is [{ } outcome, ..]
                && string.Equals(outcome, "accepted", StringComparison.OrdinalIgnoreCase)
                && command.Target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal)
                && command.Target[Verbs.FlightTargetPrefix.Length..].Split('/', 2) is [var legFlight, var legName]
                && state.Legs(legFlight).Any(l => l.Name == legName)
                && watchtower.PersonsWord(command) is { } finishWords)
            {
                command = command with { PersonsWord = finishWords };
                wordRecord = (command.Target, $"{command.Who} marked {legFlight}/{legName} done anyway at the person's word in the chat", finishWords);
            }
        }
        var standing = command.PersonsWord is not null ? Standing.Person : Standing.Of(command, state, watchtower.Name, watchtower.ActingForPerson && command.IsItsOwn);
        // The watchtower sees a flight's work in as the person's assistant would, whoever woke it: the person on
        // Remote Control talks to it past the node, so its turn never read as theirs and it was refused the merge they asked for
        // (#344, DE1, 2026-10-28). Its own merge and landing are then run and recorded; an ask's Allow stays the person's.
        // PIL1285: with autopilot on, the watchtower runs the verbs of its standing goal too, on a --why that names evidence; each is a Handled line.
        // Neither lift is for one that only came in the name of the watchtower or of an investigator, or that something of theirs sent (IsItsOwn).
        var goalVerb = false;
        if (standing.Kind == StandingKind.Lookout && command.IsItsOwn && Standing.LookoutOnGoal.Contains(command.Verb) && watchtower.Models.Autopilot
            && !DecisionSources.IsOverride(command, ReviewerOfTarget(command)))
        {
            if (!Standing.NamesEvidence(command.Why))
            {
                return state.Complete(command, $"{command.Verb} on autopilot needs --why naming the evidence (a job id such as j962, a card id, a commit, a run): the Handled line keeps it");
            }
            standing = new Standing(StandingKind.Assistant);
            command = command with { Autopilot = true };
            goalVerb = true;
        }
        // PIL1285: an investigator runs the same goal verbs on evidence, and never an override, whatever --why it gives.
        if (standing.Kind == StandingKind.Investigator)
        {
            if (DecisionSources.IsOverride(command, ReviewerOfTarget(command)))
            {
                return state.Complete(command, DecisionSources.OverrideIsThePersons(command));
            }
            if (Standing.InvestigatorActs.Contains(command.Verb) && watchtower.Models.Autopilot && command.IsItsOwn)
            {
                if (!Standing.NamesEvidence(command.Why))
                {
                    return state.Complete(command, $"{command.Verb} from an investigator needs --why naming the evidence (a job id such as j962, a card id, a commit, a run): the Handled line keeps it");
                }
                standing = new Standing(StandingKind.Assistant);
                command = command with { Autopilot = true };
                goalVerb = true;
            }
        }
        if (standing.Kind == StandingKind.Lookout && command.IsItsOwn && Standing.LookoutOnAutopilot.Contains(command.Verb))
        {
            standing = new Standing(StandingKind.Assistant);
            // Its fixer is marked as the node's, so the node's own guards on fixers hold for it (PrReviews.FixAsync).
            if (command.Verb == Verbs.FixPr)
            {
                command = command with { Autopilot = true };
            }
        }
        // An override is the person's (PIL1229): the watchtower on its own, with no word of the person's on the command, is refused
        // it before it runs, whatever --why it gives, and with the line that says whose it is (ahead of the standing's own refusal,
        // which says only that the verb is the controller's). It is refused on a card's answer too (the choice runs again as this
        // verb). An assistant acting on the person's message keeps the --why rule below.
        if (command.PersonsWord is null && command.Who == watchtower.Name && !(command.IsItsOwn && watchtower.ActingForPerson)
            && DecisionSources.IsOverride(command, ReviewerOfTarget(command))
            && command.Verb != Verbs.CreateFlight)
        {
            return state.Complete(command, DecisionSources.OverrideIsThePersons(command));
        }
        if (standing.Refusal(standing.Design is null ? command : command with { Target = DesignByItsKey(command.Target) }, state) is { } refused)
        {
            // A goal verb that would be taken from its owner is not refused for whose verb it is: the cause is what sent it.
            return state.Complete(command, (IsAGoalVerbOfItsOwn(standing, command, state) ? NotItsOwnRefusal(command) : null) ?? WithWhatWasSeen(refused, command));
        }
        // The limits of the name it came in hold for it (above); what that session gives by its name is not taken from it, and of the watchtower's nothing is. An assistant's override is no matter of
        // its name: it waits on the person's card, below.
        if (command.NameNotSeen && (standing.Kind == StandingKind.Lookout
            || Standing.ByName.Contains(command.Verb) && !(standing.Kind == StandingKind.Assistant && DecisionSources.IsOverride(command, ReviewerOfTarget(command)))))
        {
            return state.Complete(command, NotSeenRefusal(command));
        }
        // What a session runs may be anybody's code: the tests of the PR that it reviews, a script of the branch. What the session decides it gives itself, by pilot's tools or by pilot in its own shell.
        var decides = standing.Kind is StandingKind.Assistant or StandingKind.Lookout && (Standing.Decides(command, state) || DecisionSources.IsOverride(command, ReviewerOfTarget(command)))
            && !Standing.TakesBack(command, state);
        if (command.Through is { } through && (decides || Standing.ByName.Contains(command.Verb)))
        {
            return state.Complete(command, SentByRefusal(command, through));
        }
        if (AnothersJob(command) is { } anothers)
        {
            return state.Complete(command, anothers);
        }
        // A card that waits on the person is before them already, so a program that nobody was seen to start asks for none in its place.
        if (command.Unseen && decides && command.Verb is Verbs.Answer or Verbs.Dismiss)
        {
            return state.Complete(command, WithWhatWasSeen($"{command.Target} is the person's to {command.Verb}: it stays open for them", command));
        }
        // A gate override (PIL702) needs a reason of the session's own, from anyone but the person and the node: the black box
        // keeps it. A card choice's canned words never count, so a card's answer is held to the same rule through its Why.
        if (standing.Kind != StandingKind.Person && !(command.Who == "node" && command.PersonsWord is null)
            && DecisionSources.IsOverride(command, ReviewerOfTarget(command))
            && DecisionSources.OwnReasonOf(command, _fromCard.Value is not null).Length == 0)
        {
            return state.Complete(command,
                $"{command.Verb} {command.Target} overrides a gate, and the black box keeps why: give --why in your own words, naming the evidence (a job id such as j962, a commit, a card id). A card's canned words do not count");
        }
        // What waits on the person's card (Allow runs it as them): what decides something, from a caller that the node saw no session above, which may be any program, a worker's own among them; and a session's flight on an issue
        // that somebody with no say in the repo opened.
        if (standing.Kind is StandingKind.Assistant or StandingKind.Lookout)
        {
            try
            {
                // What answers a machine that asks to come in is never asked for on a card: its codes are typed by the person (NodeLan refuses them to anybody else).
                if (command.Unseen && decides && command.Verb != Verbs.AnswerGrant
                    || command.Verb == Verbs.CreateFlight && await Get<FlightCommander>().IsOnAnOutsidersIssueAsync(command, cancellationToken))
                {
                    return Get<Autopilot>().Ask(command);
                }
            }
            catch (FlightException ex)
            {
                return state.Complete(command, ex.Message);
            }
        }
        // What the watchtower is told starts its next turn: the person's words make it theirs, the node's cards and nudges do not.
        // A say finds its session as the messenger does, by row id or by name, so a say to the watchtower by name is noted too.
        if (command.Verb == Verbs.Tell || command.Verb == Verbs.Say && watchtower.Current() is { } row
            && command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal)
            && SessionMessenger.Find(state.Sessions(), command.Target[Verbs.SessionTargetPrefix.Length..])?.Id == row.Id)
        {
            watchtower.NoteMessage(fromPerson: standing.Kind == StandingKind.Person && command.Who != LegWatch.Who, string.Join(' ', command.Args));
        }
        // An assistant's your-only command runs at once, recorded with its session and message, and a Handled card says so. A merge
        // in a no-auto-merge repo is the exception: it waits on the person's card (Allow runs it as them, Deny closes it).
        var assistantsYourOnly = goalVerb || standing.Kind == StandingKind.Assistant && Standing.YourOnly(command, state);
        if (assistantsYourOnly)
        {
            // A repo set to no-auto-merge never has its flight merged at an assistant's word: the merge waits on the person's card.
            if (command.Verb == Verbs.Merge && NoAutoMerge(command))
            {
                return Get<Autopilot>().Ask(command);
            }
            // Nor does an assistant take a repo off that list by itself; it puts one on it.
            if (command.Verb == Verbs.Set && TakesOffNoAutoMerge(command))
            {
                return Get<Autopilot>().Ask(command);
            }
            // An assistant's Run anyway overrules the script review (#224): with autopilot off it waits on the person's card (Allow runs it as them),
            // with it on it runs at once and a Handled line says so.
            if (command.Verb == Verbs.RunAnyway && !goalVerb && !watchtower.Models.Autopilot)
            {
                return Get<Autopilot>().Ask(command);
            }
            command = command with { Autopilot = true };
        }
        // A choice a card's answer runs is recorded by that answer, once; a decision verb given straight is recorded here. An assistant's
        // your-only command run is recorded by its Handled line (Autopilot.Handled).
        var fromCard = _fromCard.Value;
        _fromCard.Value = null;
        mark.HandlerStarted = Clock.GetUtcNow();
        var result = await RouteAsync(command, cancellationToken);
        if (result.Ok && fromCard is null && !assistantsYourOnly && DecisionSources.IsDirect(command.Verb, command.Args)
            && DecisionSources.KindOf(command.Verb, command.Args) is { } kind)
        {
            state.RecordDecision(command.Target, kind, DecisionSources.QuestionOf(command), [], DecisionSources.ChoiceOf(command),
                command.Who, ByKindOf(command, standing), DecisionSources.ReasonOf(command));
        }
        if (wordRecord is var (subject, title, said) && result.Ok)
        {
            state.RaiseCard(CardBin.Handled, CardKinds.PersonsWord, subject, title, said);
        }
        if (assistantsYourOnly && result.Ok)
        {
            // A command queued behind a lock is no done command yet: its Handled line follows once it has run.
            // A card's answer, an Answer or a Dismiss is recorded as the card's own row, which reads (the node).
            var record = fromCard is null && command.Verb is not (Verbs.Answer or Verbs.Dismiss);
            if (result.Later is { } later)
            {
                // Not started by the person's command: what it does once the queued one has run is the node's own.
                using (ProcessGate.Background())
                {
                    _ = HandledWhenDoneAsync(command, later, record, fromCard);
                }
            }
            else
            {
                Get<Autopilot>().Handled(command, record, fromCard);
            }
        }
        return result;
    }

    // Whether this session would run the verb by its standing goal, or the watchtower by autopilot's, had it given the command itself: nothing but what sent it then stands in the way.
    private bool IsAGoalVerbOfItsOwn(Standing standing, CommandRequest command, NodeState state) =>
        (standing.Kind switch
        {
            StandingKind.Investigator => Standing.InvestigatorActs.Contains(command.Verb) && Get<Watchtower>().Models.Autopilot,
            StandingKind.Lookout => Standing.LookoutOnAutopilot.Contains(command.Verb) || Standing.LookoutOnGoal.Contains(command.Verb) && Get<Watchtower>().Models.Autopilot,
            _ => false,
        })
        // What an assistant is refused too keeps its own words.
        && new Standing(StandingKind.Assistant).Refusal(command, state) is null;

    private static string? NotItsOwnRefusal(CommandRequest command) =>
        command.NameNotSeen ? NotSeenRefusal(command)
        : command.Through is { } through ? SentByRefusal(command, through) : null;

    private static string NotSeenRefusal(CommandRequest command) =>
        $"{command.Verb} is {command.Who}'s own to give, and that session was not seen above this command: {command.Seen}. Send it from the session itself, not from a program that it left behind";

    private static string SentByRefusal(CommandRequest command, string through) =>
        $"{command.Verb} is {command.Who}'s own to give, and this one was sent by {through}: give it yourself, by pilot's tool or by pilot in your own shell with its words written out, and not from a program, a script or a job";

    // What is refused because an assistant asks says what the node went by, when the command itself had not said that one does: it may be the person who reads it, in a window or a shell that an assistant opened.
    private static string WithWhatWasSeen(string refused, CommandRequest command) =>
        command.Seen is not { } seen ? refused
        : command.NameNotSeen ? $"{refused}. It came in {command.Who}'s name, and that session was not seen above it: {seen}"
        : $"{refused}. This counts as an assistant's, as {seen}; it is yours from pilot's window or a terminal, opened by yourself";

    /// <summary>The target of a design by its key on this node: it goes by the id of its repo too (<c>TIA-DSN3</c>), the one that its designer is briefed with.</summary>
    private string DesignByItsKey(string target) =>
        Verbs.DesignIdOf(target) is { } id && Get<Designs.DesignStore>().Find(id) is { } design ? Verbs.DesignTarget(design.Id) : target;

    /// <summary>
    /// Why <paramref name="command"/> may not start, or take over, a job for the session it names; null when it may. A job speaks for its session and wakes it with its end, so a session's is that session's own to start, the person's or
    /// the node's.
    /// </summary>
    private string? AnothersJob(CommandRequest command)
    {
        var id = command.Verb switch
        {
            Verbs.Run or Verbs.Bench or Verbs.PlaneTest or Verbs.PlaneBuild when command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) => command.Target[Verbs.SessionTargetPrefix.Length..],
            Verbs.FollowJob => command.Args?.FirstOrDefault(),
            _ => null,
        };
        return command.Agent && id is { Length: > 0 } && state.Sessions().FirstOrDefault(s => s.Id == id) is { } session && (command.NameNotSeen || !string.Equals(session.Name, command.Who, StringComparison.Ordinal))
            ? $"a job of {session.Name}'s is that session's own to start: this one comes from {(command.NameNotSeen ? $"a program in its name ({command.Seen})" : command.Who)}. Start it for yourself"
            : null;
    }

    // The card whose answer runs a command, set around that command, so its own run does not record a second decision (it flows with the call).
    private static readonly AsyncLocal<CardRow?> _fromCard = new();

    // As what a command's sender chose: the node (the command's flag, or the node's own name as sender), the watchtower on its own,
    // the person (their word in the chat, or a client of theirs), else the node.
    private string ByKindOf(CommandRequest command, Standing standing)
    {
        if (command.Autopilot || command.Who == "node")
        {
            return DecisionByKinds.NodeRules;
        }
        if (command.PersonsWord is not null || standing.Kind == StandingKind.Person)
        {
            return DecisionByKinds.Person;
        }
        return command.Who == Get<Watchtower>().Name ? DecisionByKinds.Watchtower : DecisionByKinds.Node;
    }

    // For DecisionSources.IsOverride: the sender's name when it is the reviewer of the flight the command targets, "" (nobody's) when
    // that review is another's, and null when the target is no flight or it has no review.
    private string? ReviewerOfTarget(CommandRequest command) =>
        command.Verb == Verbs.Review
            && state.Flights().FirstOrDefault(f => Verbs.FlightTarget(f.Code) == command.Target)?.Review is { } review
            ? review.IsReviewer(command.Who) ? command.Who : ""
            : null;

    private string ByKindOf(CommandRequest command) =>
        ByKindOf(command, command.PersonsWord is not null ? Standing.Person : Standing.Of(command, state, Get<Watchtower>().Name, Get<Watchtower>().ActingForPerson));

    // The label of the choice an answer names (by number or label), or "dismissed" for a dismissal; what it was, as the person's word is recorded.
    private static string ChosenOf(CommandRequest command, CardRow card)
    {
        var which = string.Join(' ', command.Args ?? []).Trim();
        // A choice that asks for words carries them after its label: the choice is the first word.
        var first = (command.Args ?? []).FirstOrDefault()?.Trim() ?? "";
        if (command.Verb != Verbs.Dismiss && first.Length > 0 && first != which
            && card.Choices.FirstOrDefault(c => c.AsksFor is not null && string.Equals(c.Label, first, StringComparison.OrdinalIgnoreCase)) is { } asking)
        {
            return asking.Label;
        }
        return command.Verb == Verbs.Dismiss ? "dismissed"
            : (int.TryParse(which, out var number) && number >= 1 && number <= card.Choices.Length
                ? card.Choices[number - 1]
                : card.Choices.FirstOrDefault(c => string.Equals(c.Label, which, StringComparison.OrdinalIgnoreCase)))?.Label ?? which;
    }

    private async Task HandledWhenDoneAsync(CommandRequest command, Task<CommandResult> later, bool record, CardRow? fromCard)
    {
        try
        {
            if ((await later).Ok)
            {
                Get<Autopilot>().Handled(command, record, fromCard);
            }
        }
        catch (Exception)
        {
            // Its failure is on a Handled card already (LockWait): no line for a command that did not run.
        }
    }

    // Whether a merge's flight or PR is in a repo whose PRs the node never merges by itself (no-auto-merge-repos).
    private bool NoAutoMerge(CommandRequest command)
    {
        if (command.Target.StartsWith(Verbs.PrTargetPrefix, StringComparison.Ordinal))
        {
            return PrRef.Parse(command.Target) is { } pr
                && (Get<RoleModels>().NoAutoMerge(pr.Name)
                    || Get<PrReviews>().Of(pr) is { } review && Get<RoleModels>().NoAutoMerge(Path.GetFileName(review.ClonePath.TrimEnd('\\', '/'))));
        }
        return command.Target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal)
            && state.Flights().FirstOrDefault(f => f.Code == command.Target[Verbs.FlightTargetPrefix.Length..]) is { } flight
            && Get<RoleModels>().NoAutoMerge(flight.Repo);
    }

    // Whether a set leaves out a repo that no-auto-merge-repos names now. A value that it does not take is refused by the set itself.
    private bool TakesOffNoAutoMerge(CommandRequest command)
    {
        if (command.Args is not [{ } key, .. var repos] || !string.Equals(key.Trim(), NodeSettings.NoAutoMergeReposKey, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var now = NodeSettings.Read(Get<NodeOptions>().SettingsFile);
        return NodeSettings.With(now, NodeSettings.NoAutoMergeReposKey, repos).Settings is { } then
            && (now.NoAutoMergeRepos ?? []).Except(then.NoAutoMergeRepos ?? [], StringComparer.OrdinalIgnoreCase).Any();
    }

    // A watchtower-refused card's checked Done (PIL1353): ok only when the node sees the refused command's effect, and then the current
    // watchtower is told what was seen. With the effect not there the press is refused, the card stays open and nothing is told.
    private async Task<CommandResult> DoneCheckedAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        if (RefusedEffects.Decode(command.Args) is not { } refused)
        {
            return state.Complete(command, "done-checked takes the refused command's verb and target");
        }
        var effects = new RefusedEffects(state, async (pr, ct) => (await Get<IGitHub>().PullRequestOfAsync(pr.Repo, pr.Number, ct)).State);
        var seen = await effects.SeeAsync(refused, cancellationToken);
        if (seen.There is not true)
        {
            return state.Complete(command, seen.There is false
                ? $"{seen.Seen}, so it is not done yet: the card stays open"
                : $"{seen.Seen}: the card stays open, dismiss it once you have checked it yourself");
        }
        var message = $"The person did `pilot {RefusedCommand.PathOf(refused.Verb)}` another way after Claude Code refused yours, and the node checked: {seen.Seen}. Carry on from there (pilot status, pilot cards).";
        var (target, why) = await WatchtowerForAsync(command, cancellationToken);
        if (target is null)
        {
            return state.Complete(command, null, made: $"{seen.Seen}; nobody was told: {why}");
        }
        var said = await Get<SessionMessenger>().SayAsync(command with { Verb = Verbs.Say, Target = target, Args = [message] }, cancellationToken);
        return state.Complete(command, said.Error, said.Way, said.SessionId, made: seen.Seen);
    }

    // The watchtower a message of this command goes to, started for it when it does not run (#2301): the person's starts it whatever holds
    // the node's own start but a reboot, anybody else's is held as that one is. The words why not when there is none to say it to.
    private async Task<(string? Target, string? Why)> WatchtowerForAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var tower = Get<Watchtower>();
        var up = await tower.BringUpAsync(Standing.IsThePersons(command), $"a message from {command.Who} reached it while it was not running", cancellationToken);
        return up.Target is { } target ? (target, null) : (null, up.Error ?? tower.NotRunningWords());
    }

    private async Task<CommandResult> RouteAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        // Whatever the verb: a tell would bring the card's words into a chat that the other machine reads, a ring puts words of that one's on it, and a refusal says how it was closed.
        if (state.CardOfThisMachineOnly(command.Target) is { } ours && NotFromElsewhere(command, ours) is { } forThePersonHere)
        {
            return state.Complete(command, forThePersonHere, way: RefusalWays.NotHere);
        }
        if (command.Verb == Verbs.Tell)
        {
            // PIL1366: a tell's picture is one the node holds; an unknown one is refused before anything is told.
            string? heldPicture = null;
            if (command.Attachment is { Length: > 0 } pictureName)
            {
                if (KeepCardImage(pictureName, out var pictureId, out var pictureExt, "pilot tell --attachment <file>") is { } notHeld)
                {
                    return state.Complete(command, notHeld);
                }
                heldPicture = Path.GetFullPath(Get<Attachments>().PathOf(Attachments.IdeaOwner, pictureId ?? throw new InvalidOperationException("a kept card image has no id"), pictureExt ?? throw new InvalidOperationException("a kept card image has no extension")));
            }
            if (command.Target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal))
            {
                var id = command.Target[Verbs.CardTargetPrefix.Length..];
                var card = state.FindCard(id);
                if (card is null)
                {
                    return state.Complete(command, state.NoCardText(id));
                }
                if (card.State != CardState.Open)
                {
                    return state.Complete(command, $"Card {id} is closed");
                }
                // The message is the card's whole text, and the chat it goes into is shown on every machine.
                if (card.ThisMachineOnly)
                {
                    return state.Complete(command, $"Card {card.Id} is shown on this machine only, and the watchtower's chat is shown on every one: ask it in your own words (pilot tell)");
                }
                var words = string.Join(' ', command.Args ?? []).Trim();
                if (words.Length == 0)
                {
                    return state.Complete(command, "tell takes the words to say about the card");
                }
                var subject = card.Subject.Split('/');
                var flight = subject is ["flight", { } code, ..] ? state.Flights().FirstOrDefault(f => f.Code == code) : null;
                var message = CardContext.Compose(card, Get<NodeOptions>().Machine, flight is null ? null : Briefs.FlightStatus(flight, state.Legs(), state.Flights()), words);
                command = command with { Args = [message] };
            }
            if (heldPicture is not null)
            {
                command = command with { Args = [string.Join(' ', command.Args ?? []).TrimEnd() + TellPictures.Line(heldPicture)] };
            }
            var (target, why) = await WatchtowerForAsync(command, cancellationToken);
            if (target is null)
            {
                return state.Complete(command, why);
            }
            var said = await Get<SessionMessenger>().SayAsync(command with { Verb = Verbs.Say, Target = target }, cancellationToken);
            return state.Complete(command, said.Error, said.Way, said.SessionId);
        }
        if (command.Verb == Verbs.ChatNow)
        {
            var sendId = (command.Args ?? []).FirstOrDefault()?.Trim() ?? "";
            if (command.Target != Verbs.WatchtowerTarget || sendId.Length == 0)
            {
                return state.Complete(command, $"{Verbs.ChatNow} takes the watchtower and the send id of the queued message to answer now (the chat page's queued ids, or pilot chat now <send id>)");
            }
            return state.Complete(command, await Get<WatchtowerChat>().AnswerNowAsync(sendId, cancellationToken));
        }
        if (command.Verb == Verbs.WatchtowerModel)
        {
            return Get<NodeSettingsCommands>().WatchtowerModel(command, Get<Watchtower>());
        }
        if (command.Verb == Verbs.SessionInterrupt)
        {
            var tower = Get<Watchtower>();
            if (command.Target != Verbs.WatchtowerTarget)
            {
                // Only the watchtower's stream takes an interrupt from the node: any other session (a claude --bg one) is refused.
                var id = command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.SessionTargetPrefix.Length..] : "";
                var row = id.Length == 0 ? null : SessionMessenger.Find(state.Sessions(), id);
                if (row is null)
                {
                    return state.Complete(command, $"{command.Target} is not a session the node knows: {Verbs.SessionInterrupt} takes the watchtower or session/<id>");
                }
                if (row.State is SessionState.Ended or SessionState.Failed)
                {
                    return state.Complete(command, $"session {row.Id} has ended: there is no turn to stop");
                }
                if (!tower.Handles(row))
                {
                    return state.Complete(command, $"session {row.Id} is not a stream session: the node can interrupt only the watchtower's stream, not a claude --bg session");
                }
            }
            return state.Complete(command, await Get<WatchtowerChat>().StopTurnAsync(command.Who, cancellationToken));
        }
        if (command.Verb == Verbs.AnswerAsk)
        {
            if (command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal))
            {
                return state.Complete(command, await AnswerSessionAskAsync(command, cancellationToken));
            }
            if (command.Target != Verbs.WatchtowerTarget)
            {
                return state.Complete(command, $"{Verbs.AnswerAsk} takes the watchtower or session/<id> as its target, not {command.Target}");
            }
            return state.Complete(command, await Get<Watchtower>().AnswerAskAsync(command.Args ?? [], cancellationToken));
        }
        if (command.Verb == Verbs.RevokeAllow)
        {
            if (command.Target != Verbs.WatchtowerTarget)
            {
                return state.Complete(command, $"{Verbs.RevokeAllow} takes the watchtower as its target, not {command.Target}");
            }
            return state.Complete(command, await Get<Watchtower>().RevokeAllowAsync(command.Args ?? [], cancellationToken));
        }
        if (command.Verb == Verbs.StartWatchtower)
        {
            // The verb is the person's (Standing), so whoever got this far asks in their place.
            var up = await Get<Watchtower>().BringUpAsync(persons: true, $"asked for by {command.Who}", cancellationToken);
            return state.Complete(command, up.Error, up.Way);
        }
        if (command.Verb == Verbs.RestartWatchtower)
        {
            var why = string.Join(' ', command.Args ?? []).Trim();
            var restarted = await Get<Watchtower>().RestartWithWayAsync(why.Length > 0 ? $"restarted by {command.Who}: {why}" : $"restarted by {command.Who}", cancellationToken);
            return state.Complete(command, restarted.Error, restarted.Way);
        }
        if (command.Verb == Verbs.Raise)
        {
            return await RaiseAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.RunAnyway)
        {
            return await Get<ScriptOverrule>().RunAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.Investigated)
        {
            var args = command.Args ?? [];
            if (args.Length == 0)
            {
                return state.Complete(command, $"{Verbs.Investigated} takes the subject, then {string.Join(", ", Investigator.Outcomes)}, then why");
            }
            return state.Complete(command, await Get<Investigator>().OutcomeAsync(command.Who, command.Target, args[0].Trim(), string.Join(' ', args.Skip(1)), cancellationToken));
        }
        if (command.Verb == Verbs.AnswerGrant)
        {
            var args = command.Args ?? [];
            if (args.Length < 2 || args[1] is not ("deny" or "code") || args[1] == "code" && args.Length < 3)
            {
                return state.Complete(command, "answer-grant takes the pairing's id, then code and the six digits that the other machine shows, or deny");
            }
            var byPerson = FromPersonHere(command);
            if (args[1] == "code")
            {
                var (wrong, right, over) = await Get<NodeLan>().TypeAsync(args[0], string.Join(' ', args[2..]), byPerson, cancellationToken);
                return state.Complete(command, wrong == NodeLan.CodesAreThePersons ? WithWhatWasSeen(wrong, command) : wrong, way: over ? RefusalWays.Over : right);
            }
            return state.Complete(command, Get<NodeLan>().Refuse(args[0]));
        }
        if (command.Verb == Verbs.Pair)
        {
            if (command.Args is not [{ Length: > 0 } endpoint])
            {
                return state.Complete(command, "pair takes the node to pair with, as host:port");
            }
            var (refused, card) = await Get<NodeLan>().PairAsync(endpoint, cancellationToken);
            return state.Complete(command, refused, way: card);
        }
        if (command.Verb == Verbs.RevokeGrant)
        {
            if (command.Args is not [{ } id, ..])
            {
                return state.Complete(command, "revoke-grant takes the grant's id (pilot grants lists them)");
            }
            var (error, way) = await Get<NodeLan>().RevokeAsync(id, Standing.SessionOf(command), cancellationToken);
            return state.Complete(command, error, way: way);
        }
        NoteWork(command);
        if (command.Verb == Verbs.Run)
        {
            if (await GuardOfRunAsync(command) is { } guarded)
            {
                return state.Complete(command, guarded);
            }
            // A session's run for another node (pilot #229): handed to that node, with a mirror row kept here. Awaited, never the synchronous Run.
            if (command.Args is [Verbs.PeerArg, ..])
            {
                // A command that came over the LAN carries a grant: it must not borrow this node's grants for a third node.
                if (command.Grant is not null)
                {
                    return state.Complete(command, "run --on-node is for this machine's own sessions; a peer cannot hand a job on to a third node through this node");
                }

                return await Get<JobRunner>().HandOverAsync(command, Get<FlightCommander>().Fleet, cancellationToken);
            }
            // Reviewed before it is queued when a session, an assistant or the watchtower hands it over; the person's own CLI and GUI skip it,
            // as do the node's own steps (PlaneVerbs' plane-test and plane-build lines, BuildSeed), which never come through here (#224).
            ScriptReviewRow? review = null;
            if (ReviewedSender(command) && ScriptGate.TargetsOf(command.Args ?? []) is var (line, restartIf, cwd) && Directory.Exists(cwd))
            {
                var key = command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.SessionTargetPrefix.Length..]
                    : state.Sessions().FirstOrDefault(s => s.Name == command.Who)?.Id;
                var gate = Get<ScriptGate>();
                var files = new List<ScriptReviewFile>();
                // A session's scratch folder is for its own run only: not a peer's, and not a sender the node only knows by name (#2152).
                var ownScratch = command.Grant is null && command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal);
                foreach (var script in restartIf is null ? new[] { line } : [line, restartIf])
                {
                    var outcome = await gate.ForJobAsync(script, cwd, command.Who, key, cancellationToken, command.Args ?? [], ownScratch: ownScratch);
                    if (!outcome.Runs)
                    {
                        return state.Complete(command, outcome.Stopped);
                    }
                    review ??= outcome.Review;
                    files.AddRange(outcome.Review?.Files ?? []);
                }
                // The row names every script file the review read, the --restart-if line's too.
                if (review is not null && files.Count > 0)
                {
                    review = review with { Files = [.. files.Distinct()] };
                }
            }
            return Get<JobRunner>().Run(command, review);
        }
        if (command.Verb is Verbs.PlaneTest or Verbs.PlaneBuild)
        {
            return Get<PlaneVerbs>().Run(command);
        }
        if (command.Verb == Verbs.PlaneGit)
        {
            return await Get<PlaneGit>().RunAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.Bench)
        {
            return await Get<BenchRun>().RunAsync(command, cancellationToken, ReviewedSender(command) ? Get<ScriptGate>() : null, (line, folder) => GuardOfLineAsync(command, line, folder));
        }
        if (command.Verb == Verbs.CancelJob)
        {
            return await Get<JobRunner>().CancelAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.StopJob)
        {
            return Get<JobRunner>().Stop(command);
        }
        if (command.Verb == Verbs.FollowJob)
        {
            return Get<JobRunner>().FollowJob(command);
        }
        if (command.Verb == Verbs.PauseJob)
        {
            return Get<JobRunner>().Pause(command);
        }
        if (command.Verb == Verbs.ResumeJob)
        {
            return Get<JobRunner>().Resume(command);
        }
        if (command.Verb is Verbs.Schedule or Verbs.ScheduleStop or Verbs.Schedules)
        {
            if (command.Target != Verbs.NodeTarget)
            {
                return state.Complete(command, $"{command.Verb} takes the target {Verbs.NodeTarget}, not {command.Target}");
            }
            var jobs = Get<StandingJobs>();
            var args = command.Args ?? [];
            switch (command.Verb)
            {
                case Verbs.Schedules:
                    return state.Complete(command, null, made: jobs.Lines());
                case Verbs.ScheduleStop:
                {
                    var (stopped, stopError) = jobs.Stop(string.Join(' ', args));
                    return state.Complete(command, stopError, made: stopped);
                }
                default:
                {
                    var (id, error) = args.Length == 0 ? (null, "schedule takes how often, then the text to say") : jobs.Add(args[0].Trim(), string.Join(' ', args.Skip(1)), command.Who, command.Machine);
                    return state.Complete(command, error, made: id);
                }
            }
        }
        if (command.Verb == Verbs.Digest)
        {
            Get<Digest>().Raise(Get<TimeProvider>().GetUtcNow());
            return state.Complete(command, null);
        }
        if (command.Verb == Verbs.Summarise)
        {
            return await Get<Summaries>().RunAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.Records)
        {
            return Get<Summaries>().Records(command);
        }
        if (command.Verb == Verbs.ReviewCost)
        {
            if (command.Target != Verbs.NodeTarget)
            {
                return state.Complete(command, $"review-cost takes the target {Verbs.NodeTarget}, not {command.Target}");
            }
            var (report, error) = ReviewCost.Run(command.Args ?? [], state, Get<SessionTrackerOptions>().Profile);
            return state.Complete(command, error, made: report);
        }
        if (command.Verb == Verbs.Stop)
        {
            return await Get<SessionMessenger>().StopAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.EndSession)
        {
            return await Get<SessionMessenger>().EndAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.ReportState)
        {
            return ReportState(command);
        }
        if (command.Verb == Verbs.Archive)
        {
            return Get<SessionTracker>().Archive(command);
        }
        if (command is { Grant: not null, OfFleet: false } && (command.Verb == Verbs.CiReserve || Verbs.IsAdmission(command.Verb)))
        {
            // Without the CI keeper's marker, so that the one that asks goes on to the next keeper (CiKeeper).
            return state.Complete(command, "only the machines of a fleet share the count and what is set for it, and this one is in none with the machine that asks: pair the two both ways (pilot connect)");
        }
        if (command.Verb == Verbs.CiReserve)
        {
            // Another node asks this one, as keeper of the CI reservations, for room: only under a grant.
            return command.Grant is null
                ? state.Complete(command, $"{command.Verb} is taken from another node of the fleet, under its grant")
                : await Get<CiKeeper>().HandleAsync(command, (error, way) => state.Complete(command, error, way), cancellationToken);
        }
        if (Verbs.IsAdmission(command.Verb))
        {
            // Another node's claim for an Opus slot, its list of sessions, or a setting held here for the fleet: only under a grant.
            return command.Grant is null
                ? state.Complete(command, $"{command.Verb} is taken from another node of the fleet, under its grant")
                : Get<AdmissionGate>().Handle(command);
        }
        if (RemoteSettings.Takes(command))
        {
            return await Get<RemoteSettings>().RunAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.Set)
        {
            if (await NameIsAnothersAsync(command, cancellationToken) is { } another)
            {
                return state.Complete(command, another);
            }
            return Get<NodeSettingsCommands>().Set(command);
        }
        if (command.Verb == Verbs.LabelNode)
        {
            return Get<NodeSettingsCommands>().LabelNode(command);
        }
        if (command.Verb == Verbs.TaintNode)
        {
            return Get<NodeSettingsCommands>().TaintNode(command);
        }
        if (command.Verb == Verbs.Setup)
        {
            return await Get<NodeSettingsCommands>().SetupAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.Update)
        {
            return await Get<NodeUpdater>().RunAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.RestartNode)
        {
            return Get<NodeSettingsCommands>().RestartNode(command);
        }
        if (command.Verb == Verbs.Maintenance)
        {
            var dry = (command.Args ?? []).Any(a => a is "--dry-run" or "dry-run");
            var (run, refused) = await Get<IdleMaintenance>().RunNowAsync(dry, cancellationToken);
            return state.Complete(command, refused, way: run?.Line(), maintenance: run?.Report());
        }
        if (command.Verb == Verbs.LiftLimit)
        {
            var why = string.Join(' ', command.Args ?? []);
            return Get<TurnOutage>().Lift(Get<TimeProvider>().GetUtcNow(), command.Who, why)
                ? state.Complete(command, null, way: "the usage limit is lifted, and any model's cap with it: the node starts sessions again, and a limit of a session that began before now no longer counts")
                // Not a refusal: a refused choice reopens its card, and with no limit open nothing would ever close that card again.
                : state.Complete(command, null, way: "no usage limit or model cap holds the node's starts, so there was nothing to lift");
        }
        if (command.Verb == Verbs.AllowInvestigations)
        {
            var form = $"{Verbs.AllowInvestigations} node <more> [<yyyy-MM-dd>], with <more> a positive whole number";
            var given = command.Args ?? [];
            if (given.Length is < 1 or > 2 || !int.TryParse(given[0], NumberStyles.None, CultureInfo.InvariantCulture, out var more) || more < 1)
            {
                return state.Complete(command, $"the form is {form}");
            }
            DateOnly? day = null;
            if (given.Length == 2)
            {
                if (!DateOnly.TryParseExact(given[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                {
                    return state.Complete(command, $"the day does not parse; the form is {form}");
                }
                day = parsed;
            }
            // A day that is over is not a refusal: a refused choice reopens its card, and the card closes with the day anyway.
            return state.Complete(command, null, way: Get<Investigator>().Allow(more, day, command.Who));
        }
        if (command.Verb == Verbs.Reboot)
        {
            return await Get<RebootPrep>().RunAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.EndStray)
        {
            return services.GetService<StraySweep>() is { } sweep
                ? sweep.EndOnWord(command)
                : state.Complete(command, "this node does not look for strays (machine sampling is off), so it has none to end");
        }
        if (command.Verb == Verbs.EndPoller)
        {
            return services.GetService<PollerSweep>() is { } poller
                ? poller.EndOnWord(command)
                : state.Complete(command, "this node does not look for pollers, so it has none to end");
        }
        if (command.Verb == Verbs.DoneChecked)
        {
            return await DoneCheckedAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.Say)
        {
            return await Get<SessionMessenger>().SayAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.Compact)
        {
            return await Get<SessionMessenger>().CompactAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.Merge && command.Target.StartsWith(Verbs.PrTargetPrefix, StringComparison.Ordinal))
        {
            return await Get<PrReviews>().RunAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.DesignBuild)
        {
            return await Get<Pilot.Node.Designs.DesignBuilds>().RunAsync(command, cancellationToken);
        }
        if (command.Verb is Verbs.DesignLink or Verbs.DesignUnlink)
        {
            return await Get<Pilot.Node.Designs.DesignCommands>().LinkAsync(command, cancellationToken);
        }
        if (Pilot.Node.Designs.DesignCommands.NewNeedsGitHub(command))
        {
            return await Get<Pilot.Node.Designs.DesignCommands>().NewAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.DesignIssue)
        {
            return await Get<Pilot.Node.Designs.DesignCommands>().IssueAsync(command, cancellationToken);
        }
        if (Pilot.Node.Designs.DesignCommands.Handles(command.Verb))
        {
            return Get<Pilot.Node.Designs.DesignCommands>().Run(command);
        }
        if (FlightArchiver.Handles(command.Verb))
        {
            return await Get<FlightArchiver>().RunAsync(command, cancellationToken);
        }
        if (FlightCommander.Handles(command.Verb))
        {
            return await Get<FlightCommander>().RunAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.RefreshPullRequests)
        {
            var row = await Get<PullRequestWatch>().RefreshAsync(cancellationToken);
            return state.Complete(command, null, made: (row?.PullRequests.Length ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (command.Verb == Verbs.SetupRepo)
        {
            return await Get<RepoSetupCommand>().RunAsync(command, cancellationToken);
        }
        if (RepoCommander.Handles(command.Verb))
        {
            return await Get<RepoCommander>().RunAsync(command, cancellationToken);
        }
        if (IdeaCommander.Handles(command.Verb))
        {
            return await Get<IdeaCommander>().RunAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.AddArtifact && command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal))
        {
            return AddSessionArtifact(command);
        }
        if (LegCommander.Handles(command.Verb) && !PrReviews.Handles(command.Verb, command.Target))
        {
            return await Get<LegCommander>().RunAsync(command, cancellationToken);
        }
        if (PrReviews.Handles(command.Verb, command.Target))
        {
            return await Get<PrReviews>().RunAsync(command, cancellationToken);
        }
        if (command.Verb == Verbs.CardShow)
        {
            return await ShowCardAsync(command, cancellationToken);
        }
        if (command.Verb is Verbs.Answer or Verbs.Dismiss)
        {
            return await AnswerAsync(command, cancellationToken);
        }
        return state.Execute(command);
    }

    /// <summary>
    /// A session's own work through the node ends the wait it reported blocked (<see cref="ReportBook.Worked"/>): a plane-git commit (not
    /// status, diff, log or fetch), plane-test, plane-build, or a run (one for another node included). The session is the command's own,
    /// else the <c>session/&lt;id&gt;</c> target's.
    /// </summary>
    /// <summary>Whether what <paramref name="command"/> hands the node to run is reviewed first (#224): any sender but the person (their CLI or the GUI) and the node itself.</summary>
    private bool ReviewedSender(CommandRequest command) =>
        command.PersonsWord is null && command.Who != "node"
        && Standing.Of(command, state, Get<Watchtower>().Name, Get<Watchtower>().ActingForPerson).Kind != StandingKind.Person;

    /// <summary>
    /// Whether the person at this machine sent <paramref name="command"/> themselves: no session, no other machine under its grant, and not the watchtower
    /// at their word either, since what a pairing rests on is that the one who presses it has looked at both screens.
    /// </summary>
    private bool FromPersonHere(CommandRequest command) =>
        command is { PersonsWord: null, Autopilot: false } && Standing.Of(command, state, Get<Watchtower>().Name, Get<Watchtower>().ActingForPerson).Kind == StandingKind.Person;

    // Why the name that a setting would give this machine is not for it: a machine is known by its name, so it is one machine's. Null when nothing speaks against it.
    private async Task<string?> NameIsAnothersAsync(CommandRequest command, CancellationToken cancellationToken) =>
        command.Args is [{ } key, { } value] && key.Trim().Equals(NodeSettings.MachineKey, StringComparison.OrdinalIgnoreCase) && MachinePrefixes.Normalise(value.Trim()) is { } name
        && await Get<NodeLan>().IsAnothersAsync(name, cancellationToken) ? $"another machine is called {name} here already (pilot nodes, pilot grants), and a machine is known by its name: give this one another" : null;

    private void NoteWork(CommandRequest command)
    {
        var works = command.Verb switch
        {
            Verbs.PlaneTest or Verbs.PlaneBuild or Verbs.Run => true,
            Verbs.PlaneGit => command.Args is [_, "commit", ..],
            _ => false,
        };
        var wanted = command.SessionId is { Length: > 0 } own ? own
            : command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.SessionTargetPrefix.Length..] : null;
        if (!works || wanted is not { Length: > 0 })
        {
            return;
        }
        var row = state.Sessions().FirstOrDefault(s => string.Equals(s.Id, wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.SessionId, wanted, StringComparison.OrdinalIgnoreCase)
            || s.EarlierSessionIds?.Contains(wanted, StringComparer.OrdinalIgnoreCase) == true);
        Get<ReportBook>().Worked(row?.SessionId ?? wanted, Get<TimeProvider>().GetUtcNow());
    }

    /// <summary><c>card-show</c> (PIL1716): the card the target names, from the card state under its lock; no snapshot is built.</summary>
    private async Task<CommandResult> ShowCardAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var id = command.Target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.CardTargetPrefix.Length..] : command.Target;
        // A card the node closed and dropped from its state (#2038) is read from the disk, so a page or command that asks for it by id still finds it.
        if ((state.FindCard(id) ?? state.FindDroppedCard(id)?.Card) is not { } card)
        {
            return state.Complete(command, $"card {id} is not on this node (it may be on another; try --node <name>, or pilot cards --all).", way: RefusalWays.NotHere);
        }
        if (NotFromElsewhere(command, card) is { } no)
        {
            return state.Complete(command, no, way: RefusalWays.NotHere);
        }
        // A script card also says what its encoded text unpacks to (#2127): decoded here, off the state's lock, and only onto this answer.
        if (card.Kind is CardKinds.ScriptRefused or CardKinds.ScriptUnreviewed && ScriptGate.RequestOf(card.Detail) is { } script)
        {
            var decoder = Get<ScriptCardDecoder>();
            var decoded = await Task.Run(() => decoder.OfAsync(script, cancellationToken), cancellationToken);
            card = card with { Decoded = decoded };
        }
        return state.Complete(command, null) with { Card = card };
    }

    /// <summary>Why <paramref name="command"/>, which another machine sent, gets nothing of <paramref name="card"/>, which is shown on this one only; null when it may have it.</summary>
    private string? NotFromElsewhere(CommandRequest command, CardRow card) =>
        command.Grant is not null && card.ThisMachineOnly ? $"card {card.Id} is for the person at {Get<NodeOptions>().Machine}: it is shown there only, and answered there" : null;

    /// <summary>
    /// <c>report-state</c>: stores a session's own report (args: state, optional seq, optional message). The session is the target's
    /// when it names one (<c>session/&lt;id&gt;</c>), else the caller's own (<see cref="CommandRequest.SessionId"/>).
    /// </summary>
    private CommandResult ReportState(CommandRequest command)
    {
        var args = command.Args ?? [];
        if (args.Length == 0 || !ReportBook.IsState(args[0]))
        {
            return state.Complete(command, "report-state takes idle, working or blocked, then an optional seq and message");
        }
        long? seq = null;
        if (args.Length > 1 && args[1].Length > 0)
        {
            if (!long.TryParse(args[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            {
                return state.Complete(command, $"the seq must be a whole number, not '{args[1]}'");
            }
            seq = parsed;
        }
        var wanted = command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.SessionTargetPrefix.Length..] : command.SessionId;
        if (wanted is not { Length: > 0 })
        {
            return state.Complete(command, "report-state needs the session: run it inside the session (CLAUDE_CODE_SESSION_ID) or pass --session <id>");
        }
        var row = state.Sessions().FirstOrDefault(s => string.Equals(s.Id, wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.SessionId, wanted, StringComparison.OrdinalIgnoreCase)
            || s.EarlierSessionIds?.Contains(wanted, StringComparer.OrdinalIgnoreCase) == true);
        if (row is null)
        {
            return state.Complete(command, $"no session '{wanted}' on this node");
        }
        Get<ReportBook>().Accept(row.SessionId, args[0], args.Length > 2 ? args[2] : null, seq, Get<TimeProvider>().GetUtcNow());
        Get<SessionTracker>().Kick();
        return state.Complete(command, null);
    }

    internal static CardChoice? FindChoice(CardRow card, string which) =>
        int.TryParse(which, out var number) && number >= 1 && number <= card.Choices.Length
            ? card.Choices[number - 1]
            : card.Choices.FirstOrDefault(c => string.Equals(c.Label, which, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// <c>answer</c> runs the chosen button's command as the one answering, and closes the card when it was done; a
    /// refused command leaves the card open, its reason in the answer's error. <c>dismiss</c> closes it with nothing done.
    /// </summary>
    private async Task<CommandResult> AnswerAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var id = command.Target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.CardTargetPrefix.Length..] : null;
        var card = state.FindCard(id);
        var args = command.Args ?? [];
        if (card is null)
        {
            return state.Complete(command, id is null ? $"this verb takes a card target, {Verbs.CardTargetPrefix}<id>, not {command.Target}" : state.NoCardText(id));
        }
        // A session's ask that ended without an answer takes a late one, closed card or not (#2243).
        var late = card.Kind == CardKinds.SessionAsk ? Get<SessionAskCards>().LateOf(card) : null;
        if (card.State != CardState.Open && (command.Verb != Verbs.Answer || late is null))
        {
            return ClosedAlready(command, card, args);
        }

        if (card.Kind == CardKinds.RemoteAsk)
        {
            return await AnswerRemoteAskAsync(command, card, args, cancellationToken);
        }

        if (command.Verb == Verbs.Dismiss)
        {
            // An answer underway owns the card: closing it from under the answer would lose what the answer comes to (#792).
            if (card.Answering is { } underway && Get<TimeProvider>().GetUtcNow() - underway.At < Get<LegCommander>().StuckAfter)
            {
                return state.Complete(command, $"card {card.Id} is being answered ({underway.Choice}, pressed by {underway.By} at {LocalTime(underway.At)}): wait for its answer, then dismiss");
            }
            var why = string.Join(' ', args).Trim();
            // A session still at a prompt nobody holds is freed by the denial, so the card stays if that does not reach it.
            if (late is { MayStand: true } && await AnswerLateAsync(command, late.Ask, AskAnswer.Denied(CardKinds.SessionAskDismissedWords), cancellationToken) is { } undelivered)
            {
                return state.Complete(command, undelivered);
            }
            if (late is not null)
            {
                Get<SessionAsks>().Finish(late.Ask.Id);
            }
            // A raiser closing its own card takes it back (#2220): not the person's dismissal, which would keep the same title from being raised again for a day.
            var closedAs = Standing.TakesBack(command, state) ? "taken back" : "dismissed";
            state.CloseCard(card.Id, why.Length > 0 ? $"{closedAs}: {why}" : closedAs, command.Who);
            RecordCardDecision(command, card, DecisionKinds.Dismiss, closedAs, why);
            // A session's ask dismissed is denied, so no session is left standing at it (#2243).
            if (card.Kind == CardKinds.SessionAsk)
            {
                Get<SessionAskCards>().Dismissed(card);
            }
            // A PR review's card closed: its worktree goes now, not at the next sweep.
            if (card.Kind == PrReviews.ReadyKind)
            {
                await Get<PrReviews>().SweepAsync(cancellationToken);
            }
            // An assistant's ask dismissed is denied: the session that asked is told, as with Deny.
            if (card.Kind == CardKinds.AssistantAsk)
            {
                await Get<Autopilot>().TellAsync(card, allowed: false, AnsweredBy(command), cancellationToken);
            }
            // PIL1023: a dismissed CI stop card keeps the stop (the budget guards Actions spend); the answer says so plainly.
            if (card.Kind == CiBudgets.CapKind && Verbs.FlightCodeOf(card.Subject) is { } cappedCode
                && state.Flights().FirstOrDefault(f => f.Code == cappedCode)?.Ci is { CappedWhy: not null })
            {
                return state.Complete(command, null, made: CiBudgets.DismissedStays(cappedCode));
            }
            return state.Complete(command, null);
        }

        var which = string.Join(' ', args).Trim();
        var choice = FindChoice(card, which);
        string? given = null;
        // A choice that asks for words: the first arg is the choice, the rest are its words.
        if (choice is null && args.Length > 1 && FindChoice(card, args[0].Trim()) is { AsksFor: not null } asking)
        {
            choice = asking;
            var words = string.Join(' ', args.Skip(1)).Trim();
            if (words.Length == 0)
            {
                return state.Complete(command, $"{choice.Label} needs words ({choice.AsksFor}); the card stays open");
            }
            choice = choice with { Args = [.. choice.Args, words] };
            given = words;
        }
        else if (choice is { AsksFor: not null })
        {
            return state.Complete(command, $"{choice.Label} needs words ({choice.AsksFor}): mcp__pilot__answer {card.Id} {choice.Label} with its words; the card stays open");
        }
        if (choice is null)
        {
            return state.Complete(command, card.Choices.Length == 0
                ? $"card {card.Id} has no choices; dismiss it"
                : $"card {card.Id} offers {string.Join(", ", card.Choices.Select((c, i) => $"{i + 1} {c.Label}"))}, not '{which}'");
        }

        // A choice the node would refuse now (its flight is held, its session is gone) is refused here, before anything is taken, closed or run,
        // with the reason its card shows on it (ChoiceAvailability): a client that pressed before it saw the mark runs nothing (#792).
        if (ChoiceAvailability.WhyNot(choice, new ChoiceAvailability.Facts(state.Flights(), state.Legs(), state.Cards(openOnly: true), state.Sessions()), card.Kind) is { } unavailable)
        {
            return state.Complete(command, $"{choice.Label} was refused: {unavailable}");
        }

        // An assistant's ask denied: closed with who said so, and the session that asked is told it was not done. Deny is the
        // choice that dismisses the ask card itself; an Allow can be a dismissal too (of a ring card), so the verb alone cannot tell them apart.
        if (card.Kind == CardKinds.AssistantAsk && choice.Verb == Verbs.Dismiss && choice.Target == Verbs.CardTarget(card.Id))
        {
            state.CloseCard(card.Id, choice.Label, command.Who);
            RecordCardDecision(command, card, DecisionKinds.Dismiss, choice.Label, "");
            await Get<Autopilot>().TellAsync(card, allowed: false, AnsweredBy(command), cancellationToken);
            return state.Complete(command, null);
        }

        // A choice that dismisses this very card (an empty target, written before the card's id was known, or the card's own target) is
        // the card's close: run as a command after the close it would find the card closed already and be refused, and the card reopened.
        if (choice.Verb == Verbs.Dismiss && (choice.Target.Length == 0 || choice.Target == Verbs.CardTarget(card.Id)))
        {
            if (card.Answering is { } underway && Get<TimeProvider>().GetUtcNow() - underway.At < Get<LegCommander>().StuckAfter)
            {
                return state.Complete(command, $"card {card.Id} is being answered ({underway.Choice}, pressed by {underway.By} at {LocalTime(underway.At)}): wait for its answer, then ask again");
            }
            if (!state.CloseCard(card.Id, choice.Label, command.Who))
            {
                return ClosedAlready(command, state.Cards().First(c => c.Id == card.Id), args);
            }
            RecordCardDecision(command, card, DecisionKinds.Dismiss, choice.Label, string.Join(' ', choice.Args));
            if (card.Kind == PrReviews.ReadyKind)
            {
                await Get<PrReviews>().SweepAsync(cancellationToken);
            }
            return state.Complete(command, null);
        }

        // A merge (or a re-run of checks) pressed on a PR card is in progress while it runs, which is seconds of gh calls: the
        // card stays open throughout, on every client, and closes when the thing is done (landing closes it as landed) or turns
        // to say it is armed or queued. A refusal leaves it as it was.
        // A go-around from such a card stays open as it runs for another reason: a done leg goes around under a passed review only
        // while an open PR-ready or merge-failed card offers it, so closing this card first would refuse its own answer. The
        // go-around closes the flight's cards itself once it has started the worker.
        // A move again from the move-failed card stays open as it runs too, so a failure rewrites that card rather than doubling it.
        var inProgress = choice.Verb is Verbs.Merge or Verbs.RerunChecks or Verbs.GoAround && card.Kind is LegCommander.PrReady or LegCommander.MergeFailed
            || choice.Verb == Verbs.MoveFlight
            // A Run anyway (#224) stays open while it runs, so an assistant's, which waits on a confirm card, leaves the script card as it was.
            || choice.Verb == Verbs.RunAnyway
            // A start pressed on a start-cause card leaves the others listed: its line goes when it comes up (PIL191).
            || card.Kind == CardKinds.StartCause;
        // A late answer is a say, which takes seconds and may fail: its card is open while it goes.
        var sendsLate = late is not null && choice.Verb == Verbs.AnswerAsk;
        if (sendsLate && card.State != CardState.Open)
        {
            state.ReopenCard(card.Id, refusedAnswer: false);
        }
        inProgress |= sendsLate;
        // An in-progress choice is taken before it runs, so the card says on every client that it is underway, by whom and since when,
        // instead of offering its buttons again: a second press of the same choice joins it with an ok answer (the controller's CLI press
        // that sat queued, and the owner's press of the same button two minutes later, was told "refused", #792), and another choice
        // is refused saying which answer is underway. The mark ends with the answer, whatever it comes to (see RunChoiceAsync).
        CardAnswering? answering = null;
        if (inProgress)
        {
            var legs = Get<LegCommander>();
            var (taken, underway) = state.BeginAnswering(card.Id, choice.Label, PresserOf(command), legs.CallingOn(choice.Target), legs.StuckAfter);
            if (taken is null)
            {
                return underway is null
                    ? ClosedAlready(command, state.Cards().First(c => c.Id == card.Id), args)
                    : string.Equals(underway.Choice, choice.Label, StringComparison.Ordinal)
                        ? state.Complete(command, null, made: $"{CardAnswering.JoinedUnderway}, started by {underway.By} at {LocalTime(underway.At)}")
                        : state.Complete(command, $"{choice.Label} was refused: {underway.Choice} is underway on card {card.Id} (pressed by {underway.By} at {LocalTime(underway.At)}): wait for its answer, then ask again");
            }
            answering = taken;
        }
        // Any other choice closes the card by the answer before it runs: it lands its flight, and landing closes the flight's
        // cards, this one included, as landed rather than as the answer it was. Refused, it opens again. A press that lost the race to
        // another's close finds the card closed: it is that answer's repeat, and runs nothing twice.
        else if (!state.CloseCard(card.Id, choice.Label, command.Who))
        {
            return ClosedAlready(command, state.Cards().First(c => c.Id == card.Id), args);
        }
        // RunChoiceAsync clears the mark itself: whatever the answer came to (closed, refused, armed, cut off) none is underway after it, and a
        // choice queued behind a lock keeps the mark until the real result has settled the card (#1462).
        return await RunChoiceAsync(command, card, choice, given, inProgress, answering, cancellationToken);
    }

    // A remote device's request (#774), which the person here allows, denies, or denies for good. What came of it goes to the device and into the audit log, whichever it was.
    private async Task<CommandResult> AnswerRemoteAskAsync(CommandRequest command, CardRow card, string[] args, CancellationToken cancellationToken)
    {
        var approvals = Get<RemoteAccess>().Approvals;
        // Asked in the Claude app, and switched off since: an answer from there counts no more.
        if (command.InClaude && !approvals.InClaude)
        {
            return state.Complete(command, "it does not wait for an answer in the Claude app any more");
        }
        var choice = command.Verb == Verbs.Answer ? ChoiceOf(card, args) : null;
        if (command.Verb == Verbs.Answer && choice is null)
        {
            return state.Complete(command, $"card {card.Id} offers {string.Join(", ", card.Choices.Select((c, i) => $"{i + 1} {c.Label}"))}, not '{string.Join(' ', args).Trim()}'");
        }
        if (choice is not { Label: RemoteApprovals.AllowLabel or RemoteApprovals.SessionLabel })
        {
            approvals.Deny(card.Id, command.Who);
            state.CloseCard(card.Id, choice?.Label ?? "dismissed", command.Who);
            RecordCardDecision(command, card, DecisionKinds.Dismiss, choice?.Label ?? "dismissed", "");
            return choice is { Verb: Verbs.Setup } ? await RunChoiceCommandAsync(command, card, choice, cancellationToken) : state.Complete(command, null);
        }
        if (approvals.Approve(card.Id, command.Who, forSession: choice.Label == RemoteApprovals.SessionLabel) is { } notNow)
        {
            return state.Complete(command, notNow);
        }
        state.CloseCard(card.Id, choice.Label, command.Who);
        RecordCardDecision(command, card, DecisionKinds.Card, choice.Label, "");
        // A job is the device's own, and whatever else the person allowed is theirs.
        var run = approvals.JobOf(card.Id) is { } job ? RunAsync(job, cancellationToken) : RunChoiceCommandAsync(command, card, choice, cancellationToken);
        _ = SettleRemoteAskAsync(approvals, card.Id, run);
        var result = await run;
        return result.Ok ? state.Complete(command, null, waiting: result.Waiting) : state.Complete(command, $"{choice.Label} was refused: {result.Error}");
    }

    // Waits for what really comes of an allowed request, which may be queued behind another command.
    private async Task SettleRemoteAskAsync(RemoteApprovals approvals, string card, Task<CommandResult> run)
    {
        try
        {
            var result = await run;
            result = result.Later is { } later ? await later : result;
            approvals.Done(card, result.Ok ? null : result.Error ?? "refused", made: result.Made);
        }
        catch (Exception ex)
        {
            // The one who answered is told by whoever waits for the command. The card does not open again: what it asked for was cut off, and may be asked for anew.
            approvals.Done(card, ex is OperationCanceledException ? "pilot stopped before it was done" : ex.Message, failed: true);
            state.CloseCard(card, "it was cut off", "node");
        }
    }

    /// <summary>How long after a choice closed a card a repeat of that choice is told it is done already, rather than that the card is closed.</summary>
    internal static readonly TimeSpan RepeatAnswerWindow = TimeSpan.FromMinutes(5);

    // The choice an answer's args name, as the answer reads them, or null: a closed card keeps its choices to tell a repeat from another press.
    internal static CardChoice? ChoiceOf(CardRow card, string[] args) =>
        FindChoice(card, string.Join(' ', args).Trim()) ?? (args.Length > 1 && FindChoice(card, args[0].Trim()) is { AsksFor: not null } asking ? asking : null);

    // A card closed already: the same choice a moment ago is that answer's repeat (ok, saying who answered and when, like a join of an
    // answer underway), anything else is refused as before.
    internal CommandResult ClosedAlready(CommandRequest command, CardRow card, string[] args) =>
        command.Verb == Verbs.Answer && ChoiceOf(card, args) is { } same && string.Equals(card.Outcome, same.Label, StringComparison.Ordinal)
            && card.ClosedBy is { } by && card.ClosedAt is { } at && Get<TimeProvider>().GetUtcNow() - at <= RepeatAnswerWindow
            ? state.Complete(command, null, made: $"{CardAnswering.JoinedClosed} by {by} at {LocalTime(at)}")
            : state.Complete(command, $"card {card.Id} is closed already ({card.Outcome})");

    private static string LocalTime(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    // Who pressed, as a card says it: the person when the watchtower acts on their word in its chat.
    private static string PresserOf(CommandRequest command) => command.PersonsWord is not null ? "the person" : command.Who;

    // Runs the chosen button's command as the one answering and settles the card by what it came to; the answer underway (if any) is ended by the caller.
    private async Task<CommandResult> RunChoiceAsync(CommandRequest command, CardRow card, CardChoice choice, string? given, bool inProgress, CardAnswering? answering, CancellationToken cancellationToken)
    {
        var handedOff = false;
        try
        {
            var result = await RunChoiceCommandAsync(command, card, choice, cancellationToken);
            if (inProgress && result is { Ok: true, Later: { } later })
            {
                // Queued behind the commander's lock: the client is told so at once, but the command has not run. The card's close, its
                // decision row and the end of the answer follow the real result (a merge queued, then refused for GitHub's rate limit,
                // leaves the card open, #1462), so a queued answer is never the outcome.
                handedOff = true;
                using (ProcessGate.Background())
                {
                    _ = SettleQueuedChoiceAsync(command, card, choice, given, answering, later);
                }
                return state.Complete(command, null, waiting: result.Waiting);
            }
            return await SettleChoiceAsync(command, card, choice, given, inProgress, result, cancellationToken);
        }
        finally
        {
            if (!handedOff && answering is not null)
            {
                state.ClearAnswering(card.Id, answering);
            }
        }
    }

    // What a queued choice came to once it ran: settles the card as an answer that ran now would, then ends the answer.
    private async Task SettleQueuedChoiceAsync(CommandRequest command, CardRow card, CardChoice choice, string? given, CardAnswering? answering, Task<CommandResult> later)
    {
        try
        {
            CommandResult real;
            try
            {
                real = await later;
            }
            catch
            {
                state.ReopenCard(card.Id);
                return;
            }
            await SettleChoiceAsync(command, card, choice, given, inProgress: true, real, CancellationToken.None);
        }
        catch (Exception ex)
        {
            state.RaiseCard(CardBin.Handled, LockWait.QueuedKind, command.Target, $"Card {card.Id} could not be settled after the wait", ex.Message);
        }
        finally
        {
            if (answering is not null)
            {
                state.ClearAnswering(card.Id, answering);
            }
        }
    }

    private async Task<CommandResult> RunChoiceCommandAsync(CommandRequest command, CardRow card, CardChoice choice, CancellationToken cancellationToken)
    {
        CommandResult result;
        // A waiting session answered in words on its card (#2243): taken before the say, which resumes it under a new row state.
        var answered = LegWatch.IsAnswerInWords(card, choice)
            ? state.Sessions().FirstOrDefault(s => s.Id == choice.Target[Verbs.SessionTargetPrefix.Length..])
            : null;
        var answeredAt = answered is null ? default : Get<TimeProvider>().GetUtcNow();
        try
        {
            _fromCard.Value = card;
            result = await RunAsync(command with { Verb = choice.Verb, Target = choice.Target, Args = choice.Args, Why = command.Why is { Length: > 0 } ? command.Why : choice.Why ?? command.Why, RequestId = null }, cancellationToken);
            // The blocked report goes with the answer, also when the watchtower pressed it: its words are voiced as a session's, so no hook
            // drops it (ReportBook.Heard), and the card would come back.
            if (result.Ok && answered is not null)
            {
                Get<ReportBook>().Answered(answered.SessionId, answeredAt);
            }
        }
        catch
        {
            // Cut off rather than refused (the node stopping for an update mid-merge): the choice never ran, so the card
            // is open again, never closed on a merge that did not happen (PIL32's #142, 2026-10-23).
            state.ReopenCard(card.Id);
            throw;
        }
        finally
        {
            _fromCard.Value = null;
        }
        return result;
    }

    // Settles the card by what the choice's command really came to (never by a queued answer).
    private async Task<CommandResult> SettleChoiceAsync(CommandRequest command, CardRow card, CardChoice choice, string? given, bool inProgress, CommandResult result, CancellationToken cancellationToken)
    {
        if (!result.Ok)
        {
            // What the card asked about may have ended with this very answer: then there is nothing left to ask.
            if (result.Way != RefusalWays.Over)
            {
                state.ReopenCard(card.Id);
            }
            return state.Complete(command, $"{choice.Label} was refused: {result.Error}", way: result.Way == RefusalWays.Over ? RefusalWays.Over : null);
        }
        // One decision per answer: a design answer is recorded by the review fix it runs, which knows the question and the options. A
        // fix offer that carries the answer the node decided on (its Fix it has args) is that answer's too.
        if (choice.Verb != Verbs.FixPr || card.Kind != PrReviews.DesignKind && !(card.Kind == PrReviews.FixOfferKind && choice.Args is { Length: > 0 }))
        {
            // A Fix it off the design card (a fix offer, a fixer to start again) answers no question of design: it is the card's own choice.
            var kind = choice.Verb == Verbs.FixPr ? DecisionKinds.Card : DecisionSources.KindOf(choice.Verb, choice.Args) ?? DecisionKinds.Card;
            RecordCardDecision(command, card, kind, choice.Label, given ?? "");
        }
        // Trust pressed on an untrusted card (PIL191): the folder was trusted (or its window opened), so what it blocked follows.
        if (choice.Verb == Verbs.Setup && choice.Args is ["trust", { Length: > 0 } trustFolder, ..])
        {
            if (card.Kind == CardKinds.StartCause)
            {
                await Get<TrustFollowUp>().AfterTrustAsync(trustFolder, cancellationToken);
            }
            else if (card.Kind == Watchtower.Down)
            {
                await Get<TrustFollowUp>().AfterWatchtowerTrustAsync(trustFolder, cancellationToken);
            }
        }
        if (inProgress && card.Kind == CardKinds.StartCause)
        {
            return state.Complete(command, null);
        }
        if (inProgress)
        {
            // A merge armed (its checks still run) or queued is not done: the card says so and stays, and the node closes it as
            // merged once it is, or turns it to what failed. Done (merged and landed), the landing has closed it already.
            if (result.Way is MergeWays.Armed or MergeWays.Queued)
            {
                Get<LegCommander>().ShowMerge(choice.Target, result.Made, result.Way);
            }
            else if (result.Way == MergeWays.InProgress)
            {
                // A repeat of a merge already running: the card stays open, and the first merge's result updates or closes it.
            }
            else if (!state.CloseCard(card.Id, choice.Label, command.Who))
            {
                // Closed by the landing already, as landed: it says too which answer it was, and whose, so a repeat is told who answered.
                state.NoteOutcome(card.Id, choice.Label, closedBy: command.Who);
            }
            return state.Complete(command, null);
        }
        if (card.Kind == PrReviews.ReadyKind)
        {
            await Get<PrReviews>().SweepAsync(cancellationToken);
        }
        // A refused command the person ran from its card: the watchtower that is current now is told it is done, so it carries on.
        if (card.Kind == Watchtower.RefusedKind && choice.Label.StartsWith(Watchtower.RunLabelPrefix, StringComparison.Ordinal))
        {
            var ran = choice.Label[Watchtower.RunLabelPrefix.Length..];
            await RunAsync(new CommandRequest
            {
                Verb = Verbs.Tell, Target = Verbs.WatchtowerTarget, Who = LegWatch.Who,
                Args = [$"{AnsweredBy(command)} ran your refused `{ran}` from its card, and it is done: carry on from what it did (pilot status, pilot cards)."],
            }, cancellationToken);
        }
        // An assistant's ask allowed and done: the session that asked is told.
        if (card.Kind == CardKinds.AssistantAsk)
        {
            await Get<Autopilot>().TellAsync(card, allowed: true, AnsweredBy(command), cancellationToken);
        }
        return state.Complete(command, null);
    }

    // A card answered or dismissed: what it asked (its title), what it offered (its choices' labels), what was chosen and why.
    private void RecordCardDecision(CommandRequest command, CardRow card, string kind, string choice, string words)
    {
        var byKind = ByKindOf(command);
        var reason = words.Trim().Length > 0 ? words.Trim() : command.Why?.Trim() is { Length: > 0 } why ? why
            : byKind == DecisionByKinds.Person && kind is DecisionKinds.AcceptLeg or DecisionKinds.PassWithNotes or DecisionKinds.Merge or DecisionKinds.CreateAnyway
                ? $"pressed by {command.Who} on card {card.Id}"
                : $"answered card {card.Id}";
        state.RecordDecision(card.Subject, kind, card.Title, [.. card.Choices.Select(c => c.Label)],
            words.Trim().Length > 0 && kind != DecisionKinds.Dismiss ? $"{choice}: {words.Trim()}" : choice,
            command.Who, ByKindOf(command), reason, card.ThisMachineOnly);
    }

    // Who an asking session is told answered its ask: the person when the watchtower acted at their word in its chat.
    private static string AnsweredBy(CommandRequest command) =>
        command.PersonsWord is not null ? "the person (by their word in the watchtower's chat)" : command.Who;

    /// <summary><c>add-artifact session/&lt;id&gt; &lt;path or URL&gt; [title…]</c>: something to look at on a session in no flight.</summary>
    private CommandResult AddSessionArtifact(CommandRequest command)
    {
        var args = command.Args ?? [];
        if (args.Length == 0 || args[0].Trim().Length == 0)
        {
            return state.Complete(command, "add-artifact needs the path or URL of what to look at");
        }
        var location = args[0].Trim();
        var title = string.Join(' ', args.Skip(1)).Trim();
        if (title.Length == 0)
        {
            title = Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? location : Path.GetFileName(location);
        }
        try
        {
            Get<SessionTracker>().AddArtifact(command.Target[Verbs.SessionTargetPrefix.Length..],
                new Artifact { Title = title, Location = location, At = Get<TimeProvider>().GetUtcNow() });
        }
        catch (FlightException ex)
        {
            return state.Complete(command, ex.Message);
        }
        return state.Complete(command, null);
    }

    [System.Text.RegularExpressions.GeneratedRegex(CardIds.WordPattern)]
    private static partial System.Text.RegularExpressions.Regex CardIdWord();

    /// <summary><c>raise &lt;subject&gt; ring|for-you|handled &lt;title&gt; [detail…]</c>: a card from whoever raises it.</summary>
    private async Task<CommandResult> RaiseAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var args = command.Args ?? [];
        CardBin? bin = args.Length > 0 ? args[0] switch { "ring" => CardBin.Ring, "for-you" => CardBin.ForYou, "handled" => CardBin.Handled, _ => null } : null;
        if (bin is null || args.Length < 2 || args[1].Trim().Length == 0)
        {
            return state.Complete(command, "raise takes ring, for-you or handled, then a title, then a detail if there is one");
        }
        var detail = string.Join(' ', args.Skip(2)).Trim();
        var title = args[1].Trim();
        var from = string.Equals(command.Who, "cli", StringComparison.Ordinal) ? "" : $" (from {command.Who})";
        // What settles the card (#2220): a fact that holds already needs no card, and the answer says which it is.
        CardFact? settledBy = null;
        if (command.SettledBy is { Length: > 0 } given)
        {
            var facts = Get<CardFacts>();
            var (fact, refusal) = facts.Parse(given);
            if (fact is null)
            {
                return state.Complete(command, refusal);
            }
            if (command.Target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal))
            {
                return state.Complete(command, $"--settled-by cannot go with words for an existing card (card/<id>): give it with a card of its own. It takes {CardFacts.Forms}");
            }
            if (bin.Value == CardBin.Handled)
            {
                return state.Complete(command, $"--settled-by cannot go on a handled line, which is closed already. It takes {CardFacts.Forms}, with ring or flag");
            }
            var ask = NodeTraffic.Shared.GhBudget.HeldUntil() is null;
            if (await facts.HoldsAsync(fact, Get<TimeProvider>().GetUtcNow(), ask, cancellationToken) is { } said)
            {
                return state.Complete(command, null, way: $"No card raised: {said}.");
            }
            settledBy = fact;
        }
        string? attachment = null, attachmentExt = null;
        if (command.Attachment is { Length: > 0 } named && KeepCardImage(named, out attachment, out attachmentExt) is { } refused)
        {
            return state.Complete(command, refused);
        }
        // PIL1290: a ring or for-you raise on card/<id> is about the card itself: its words go on that card, which is rung again
        // (ring) or left in its bin (for-you); no second card. A handled raise stays a born-closed line about the card.
        // Chosen: this skips the ring judge (PIL855). The card is already one the person was shown, and the point is to press it.
        if (bin.Value != CardBin.Handled && command.Target.StartsWith(Verbs.CardTargetPrefix, StringComparison.Ordinal))
        {
            var id = command.Target[Verbs.CardTargetPrefix.Length..];
            if (attachment is not null)
            {
                return state.Complete(command, "an attachment cannot go on a ring about an existing card; ring it with the words only");
            }
            var target = state.FindCard(id);
            if (target is null)
            {
                return state.Complete(command, state.NoCardText(id));
            }
            if (target.State != CardState.Open)
            {
                return state.Complete(command, $"Card {target.Id} is closed ({target.Outcome ?? "no outcome recorded"}): it cannot be raised again");
            }
            // One paragraph per sender, replaced by their next ring and capped; the node's own rewrites of the detail keep it (UpdateCard).
            // Closed between the check above and the update is a refusal; the same words again (nothing changed) is not.
            if (state.PutWordsOnCard(target.Id, command.Who, title, detail, bin.Value == CardBin.Ring ? CardBin.Ring : null) == NodeState.RungWordsResult.Closed)
            {
                return state.Complete(command, $"Card {target.Id} closed meanwhile: it cannot be raised again");
            }
            string? push = null;
            if (bin.Value == CardBin.Ring)
            {
                state.RingAgain(target.Id);
                push = PushAfterRing(command, target.Id);
            }
            return state.Complete(command, null, way: push, made: target.Id);
        }
        // PIL1290: a ring or for-you card that names exactly one open card (c27881) is about it, and closes when it does.
        string? aboutCard = null;
        if (bin.Value != CardBin.Handled)
        {
            var namedCards = CardIdWord().Matches($"{title} {detail}").Select(m => m.Value).Distinct().Where(state.IsCardOpen).ToList();
            aboutCard = namedCards.Count == 1 ? namedCards[0] : null;
        }
        // What a live investigator run flags waits until the run ends (#2220): it may make the card out of date itself.
        var holder = bin == CardBin.ForYou && command.IsItsOwn
            ? Get<Investigator>().Runs.FirstOrDefault(r => string.Equals(r.Name, command.Who, StringComparison.Ordinal))
            : null;
        var body = (detail.Length > 0 ? detail : null) is { } d ? d + from : from.Length > 0 ? from.Trim() : null;
        if (settledBy is not null)
        {
            var closes = CardFacts.ClosedWhen(settledBy);
            body = body is null ? closes : $"{body}\n\n{closes}";
        }
        var raised = state.RaiseCard(bin.Value, Watchtower.RaisedKind, command.Target, title, body,
            attachment: attachment, attachmentExt: attachmentExt, aboutCard: aboutCard, raisedBy: AuthorOf(command), settledBy: settledBy,
            heldBack: holder is null ? null : new CardHeld { Bin = CardBin.ForYou, By = CardHeld.Investigator, Why = $"{holder.Name} has not ended yet" });
        if (holder is not null && raised is { State: CardState.Open, Held: not null })
        {
            Get<Investigator>().Flag(holder, raised.Id);
        }
        // Somebody else's new ring needs no note: its kind is pushed as it opens, so the watchtower's next look says it, marked.
        return state.Complete(command, null, way: bin.Value == CardBin.Ring && FromTheWatchtower(command) ? PushAfterRing(command, raised.Id) : null);
    }

    // The session a raise is from (CardRow.RaisedBy): the person's and the node's own are no session's. The id is the command's where it says one, else
    // that of the live row of the name, so a later session of the same name is told apart.
    private CardAuthor? AuthorOf(CommandRequest command) =>
        !command.Agent || command.PersonsWord is not null || command.Who is "cli" || command.Who == LegWatch.Who
            ? null
            : new CardAuthor { Name = command.Who, SessionId = command.SessionId ?? SessionPick.ByName(state.Sessions().Where(SessionPick.IsLive), command.Who)?.SessionId };

    private bool FromTheWatchtower(CommandRequest command) => string.Equals(command.Who, Get<Watchtower>().Name, StringComparison.Ordinal);

    /// <summary>
    /// What the answer to a ring on card <paramref name="id"/> says of the phone (#1861). The watchtower pushes only what it is told to, so its own ring
    /// is answered with the instruction, once per card and only when the card really rings: one the ring judge or an investigator holds is said to it
    /// with the mark if it comes to ring. Anybody else who rang is told nothing, and the watchtower's next look says it the card, marked.
    /// </summary>
    private string? PushAfterRing(CommandRequest command, string id)
    {
        var tower = Get<Watchtower>();
        if (!FromTheWatchtower(command))
        {
            tower.NoteRung(id);
            return null;
        }
        if (tower.TakePush(id))
        {
            return $"Push card {id} to the person's phone now: its title and what they decide.";
        }
        return state.FindCard(id) is { State: CardState.Open, Bin: not CardBin.Ring }
            ? $"Card {id} does not ring yet, so do not push it: the node says it to you with the push mark if it comes to ring."
            : null;
    }

    /// <summary>
    /// The copy a card is raised with: <paramref name="named"/> is <c>&lt;id&gt;.&lt;ext&gt;</c> of an image the node holds. One uploaded for a card
    /// (or an idea) lives in a folder no archive empties and is kept as it is; a leg artifact's copy goes when its flight lands, so a card
    /// gets a copy of its own. Null when it is kept, else why not.
    /// </summary>
    private string? KeepCardImage(string named, out string? id, out string? ext, string upload = "pilot ring --attachment <file>")
    {
        id = ext = null;
        var attachments = Get<Attachments>();
        var dot = named.LastIndexOf('.');
        if (dot <= 0 || KeptImages.Extension(named[(dot + 1)..]) is not { } kind)
        {
            return $"the attachment is <id>.<ext> of an image the node holds (png, jpg, jpeg, gif, webp or bmp), not {named}";
        }
        var wanted = named[..dot];
        if (attachments.FindIdeaImage(wanted) is { } held)
        {
            (id, ext) = (wanted, held.Ext);
            return null;
        }
        var owned = state.Flights().SelectMany(f => state.Legs(f.Code).SelectMany(l => l.Artifacts).Select(a => (Owner: f.Code, Artifact: a)))
            .Concat(state.Sessions().SelectMany(s => (s.Artifacts ?? []).Select(a => (Owner: s.Id, Artifact: a))))
            .FirstOrDefault(x => x.Artifact?.Attachment == wanted && x.Artifact.AttachmentExt is not null);
        if (owned.Artifact is { AttachmentExt: { } ownedExt } && attachments.PathOf(owned.Owner, wanted, ownedExt) is var path && File.Exists(path))
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length > IdeaImages.MaxBytes)
                {
                    return $"a card's image is at most {IdeaImages.MaxBytes / (1024 * 1024)} MB";
                }
                (id, ext) = (attachments.AddIdeaImage(bytes, ownedExt), ownedExt);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FlightException)
            {
                return $"could not keep a copy of {named}: {ex.Message}";
            }
        }
        return $"the node holds no image {wanted}.{kind}: upload it first ({upload})";
    }

    // answer-ask session/<row id>: what a session of the node's asks, whose PermissionRequest hook the node holds (pilot #2243).
    private async Task<string?> AnswerSessionAskAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var id = command.Target[Verbs.SessionTargetPrefix.Length..];
        if (SessionMessenger.Find(state.Sessions(), id) is not { } row)
        {
            return $"{command.Target} is not a session the node knows: {Verbs.AnswerAsk} takes the watchtower or session/<id>";
        }
        var (words, error) = AskWords.Read(command.Args ?? [], "allow, deny or answer");
        if (words is not { } read)
        {
            return error;
        }
        if (read.Always)
        {
            return $"{Verbs.AnswerAsk} {command.Target} takes no always: the rules it keeps are the watchtower's, and a session asks by its own permission settings. Allow it once, or deny it";
        }
        var answer = read.Answer;
        var asks = Get<SessionAsks>();
        var held = asks.Pending().FirstOrDefault(a => a.Id == read.Id);
        var late = held is null ? asks.Late(read.Id) : null;
        if (read.Words is { } said)
        {
            var asked = held ?? late?.Ask;
            if (asked is { Questions: null })
            {
                return $"ask {read.Id} is leave for {asked.Tool}, not a question: allow or deny it";
            }
            // An ask that is not waiting any more is said by Answer, as for every other word.
            if (asked?.Questions is { } questions)
            {
                answer = new AskAnswer(true, Answers: SessionAskCards.AnswersFrom(questions, said));
            }
        }
        string[] ids = [row.SessionId, .. row.EarlierSessionIds ?? []];
        return late is not null && ids.Contains(late.Ask.SessionId)
            ? await AnswerLateAsync(command, late.Ask, answer, cancellationToken)
            : asks.Answer(ids, read.Id, answer);
    }

    // An answer to an ask nobody holds goes as a say (#2243): null once it is with the session, else why not, on the card too.
    private async Task<string?> AnswerLateAsync(CommandRequest command, SessionAsk ask, AskAnswer answer, CancellationToken cancellationToken)
    {
        var asks = Get<SessionAsks>();
        var cards = Get<SessionAskCards>();
        if (SessionAsks.Refusal(ask, answer) is { } refused)
        {
            return refused;
        }
        if (state.Sessions().FirstOrDefault(s => s.SessionId == ask.SessionId || s.EarlierSessionIds?.Contains(ask.SessionId) == true) is not { } row)
        {
            return $"the session that asked is not known to the node any more, so ask {ask.Id} cannot be answered";
        }
        string[] ids = [row.SessionId, .. row.EarlierSessionIds ?? []];
        if (asks.Claim(ids, ask.Id) is not { } late)
        {
            return $"ask {ask.Id} is being answered already";
        }
        var sent = false;
        try
        {
            if (answer.Allow && !ask.IsQuestion)
            {
                // Before the say: the resumed session may ask before the say returns.
                asks.Grant(ask, ids);
            }
            var say = command with { Verb = Verbs.Say, Target = Verbs.SessionTarget(row.Id), Args = [cards.LateWords(late, answer)], RequestId = null };
            var messenger = Get<SessionMessenger>();
            // A session with a held ask stands at that one, not at this: its process is not stopped for this answer.
            var said = late.MayStand && !asks.Pending().Any(a => ids.Contains(a.SessionId))
                ? await messenger.AnswerPromptAsync(say, cancellationToken)
                : await messenger.SayAsync(say, cancellationToken);
            if (!said.Ok)
            {
                cards.Failed(ask.Id, said.Error ?? "no reason given");
                return said.Error;
            }
            sent = true;
            asks.Finish(ask.Id);
            cards.SentLate(ask.Id, "answered late, sent to the session as words");
            return null;
        }
        finally
        {
            if (!sent)
            {
                asks.Revoke(ask.Id);
                asks.Release(ask.Id);
            }
        }
    }

    private T Get<T>() where T : notnull => services.GetRequiredService<T>();

    // The timing every command gets is incidental to it: a host that registered no clock or timings (a test's) still runs it.
    private TimeProvider Clock => services.GetService<TimeProvider>() ?? TimeProvider.System;
}
