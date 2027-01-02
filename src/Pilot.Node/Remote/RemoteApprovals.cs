using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LAN.Lib;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Remote;

/// <summary>A request of a remote device that waits until the person approves it.</summary>
/// <param name="No">Its line in the audit log.</param>
internal sealed record RemoteApproval(long No, LanPeerKey Device, string Name, CommandRequest Command, RemoteQuestion Question, DateTimeOffset Until)
{
    /// <summary>That it was approved, where and by whom, once somebody did: what is still to come then is what came of it.</summary>
    public string? By { get; init; }
}

/// <summary>
/// The requests that a remote device may not have done at its own word, such as a merge (#774). Each has a card at this machine, on which its person allows it, denies it or blocks the device, and it waits
/// for that for some minutes. The device may be in other hands, and whoever has it can ask, but not answer: the card is shown on this machine alone.
/// <para><b>Everything is in the audit log.</b> The request has its line before anybody is asked, the approval before it is carried out, and then what came of it.</para>
/// <para><b>Asking again and again does not help.</b> A device gets a few cards and then has to wait, and longer once it was denied: a person who is asked often enough presses yes to be left alone.</para>
/// <para><b>Some of it they may allow for the device's session</b> (<see cref="RemoteLeave"/>), so that they are asked once: until it disconnects, for an hour at most, or until they take it back. What ends up
/// in a repo's main branch, or changes pilot itself, they are asked about every time.</para>
/// </summary>
/// <param name="log">Writes a line of the audit log: null when it is written, else why it is not.</param>
internal sealed class RemoteApprovals(NodeState state, NodeOptions options, TimeProvider time, Func<RemoteAuditEntry, string?> log)
{
    /// <summary>How long one waits.</summary>
    public static readonly TimeSpan WaitsFor = TimeSpan.FromMinutes(5);

    /// <summary>How long a device that was denied is not asked for again.</summary>
    public static readonly TimeSpan QuietAfterDeny = TimeSpan.FromMinutes(10);

    /// <summary>How long what is allowed for a session lasts at most.</summary>
    public static readonly TimeSpan SessionLasts = TimeSpan.FromHours(1);

    /// <summary>How long a device may be away before its session is over: a train goes through a tunnel.</summary>
    public static readonly TimeSpan AwayFor = TimeSpan.FromMinutes(5);

    /// <summary>What ends the ones of a pilot before this one.</summary>
    public const string StartedAnew = "pilot was started anew";

    public const string AllowLabel = "Allow it";
    public const string SessionLabel = "Allow for this session";
    public const string DenyLabel = "Deny it";
    public const string BlockLabel = "Block this device";

    /// <summary>Who answered, as it is written down, when it was in the Claude app: whoever is signed in there to the account of this machine's person.</summary>
    public const string ClaudeApp = "the Claude app";

    // What a question in the Claude app ends with: it says which card it is about.
    private const string Mark = "Approval ";

    private const string WaitsNoMore = "it does not wait any more: ask for it again on the device";

    // How many a device may ask for: three, and from then on one more each ten minutes.
    private const int AtOnce = 3;

    private static readonly TimeSpan OneMore = TimeSpan.FromMinutes(10);

    // By the id of the card.
    private readonly ConcurrentDictionary<string, RemoteApproval> _waiting = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<LanPeerKey, RemotePace> _paces = new();
    private readonly ConcurrentDictionary<LanPeerKey, DateTimeOffset> _denied = new();
    private readonly Lock _asking = new();
    private volatile bool _inClaude;

    // What is allowed for a session, by the device and what it may do (RemoteLeave.What).
    private sealed record Allowed(string Name, DateTimeOffset Until, string Says);

    private readonly ConcurrentDictionary<(LanPeerKey Device, string What), Allowed> _allowed = new();

    // Since when a device has no connection; one that is not in here has one, or never had.
    private readonly ConcurrentDictionary<LanPeerKey, DateTimeOffset> _away = new();

    /// <summary>Called when one does not wait any more, with its card and why: a question about it in the Claude app is taken back.</summary>
    public event Action<string, string>? Over;

    /// <summary>Whether the person has them asked in the Claude app too. Switched off, no question is left there, and no answer from there counts.</summary>
    public bool InClaude
    {
        get => _inClaude;
        set
        {
            _inClaude = value;
            if (!value)
            {
                foreach (var card in _waiting.Keys)
                {
                    Over?.Invoke(card, "approval in the Claude app was switched off");
                }
            }
        }
    }

    /// <summary>The question about the request of <paramref name="card"/>, as the input of the tool <c>AskUserQuestion</c>; null when it does not wait, or is not asked in the Claude app.</summary>
    public string? QuestionOf(string card) => !_inClaude || WaitingUnder(card) is not { By: null } asked ? null
        : new JsonObject
        {
            ["questions"] = new JsonArray(new JsonObject
            {
                ["question"] = PlainText.Line($"{asked.Name} asks remotely to {asked.Question.Does}{(asked.Question.Card is { } about ? $", on the card \"{about.Title}\"" : asked.Question.Line is { } line ? $": `{line}`" : "")}. Allow it only if you asked for it on {asked.Name} just now. It waits until {Clock(asked.Until)}. ({Mark}{card})", most: 1000),
                ["header"] = "Approval",
                ["multiSelect"] = false,
                ["options"] = new JsonArray(
                [
                    Option(AllowLabel, $"{options.Machine} does it now."),
                    .. asked.Question.ForSession is { } leave ? [Option(SessionLabel, ForSession(asked.Name, leave))] : Array.Empty<JsonNode>(),
                    Option(DenyLabel, $"It is not done, and {asked.Name} cannot ask again for {QuietAfterDeny.TotalMinutes:0} minutes."),
                    Option(BlockLabel, $"It is not done, and {asked.Name} cannot connect remotely any more."),
                ]),
            }),
        }.ToJsonString(Readable);

    // Its card is there a moment before it is known here what that asks for (Ask), and the watchtower may look at the card just then: it is told of it once.
    private RemoteApproval? WaitingUnder(string card)
    {
        if (_waiting.TryGetValue(card, out var asked))
        {
            return asked;
        }
        lock (_asking)
        {
            return _waiting.GetValueOrDefault(card);
        }
    }

    private static string ForSession(string name, RemoteLeave leave) => $"{name} may then {leave.What} without asking, until it disconnects and for an hour at most.{leave.Means}";

    private static JsonObject Option(string label, string says) => new() { ["label"] = label, ["description"] = says };

    // As it is read, with no letter written as its number: the watchtower repeats it.
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Which card a question of the watchtower's is about, by what it ends with; null when it names none. <c>Refused</c> says why it is not to be put to the person: it is over, or not in the very words of
    /// <see cref="QuestionOf"/>. Then no answer to it counts.
    /// </summary>
    public (string Card, string? Refused)? About(PendingAsk ask)
    {
        var named = (ask.Questions ?? []).Select(q => q.Question).FirstOrDefault(q => q.Contains($"({Mark}", StringComparison.Ordinal));
        if (named is null)
        {
            return null;
        }
        var card = named[(named.LastIndexOf($"({Mark}", StringComparison.Ordinal) + Mark.Length + 1)..].TrimEnd(')', ' ');
        return (card, QuestionOf(card) is not { } question ? "it is over, or was never asked for. Nothing more is to do about it"
            : ask.Input.TryGetProperty("questions", out var asked) && JsonNode.DeepEquals(JsonNode.Parse(question)?["questions"], JsonNode.Parse(asked.GetRawText())) ? null
            : "it is not in the words that the node gave. Put it to the person with exactly those");
    }

    /// <summary>Asks the person whether <paramref name="command"/> of <paramref name="peer"/> may be done. The answer to the device: that it waits, or why nobody is asked.</summary>
    /// <param name="no">Its line in the audit log.</param>
    public CommandResult Ask(RemotePeer peer, CommandRequest command, long no, RemoteQuestion question)
    {
        // By its label, since a number may be another button's by the time somebody answers.
        command = question.Button is { } button ? command with { Args = [button.Label] } : question.As ?? command;
        var asked = new RemoteApproval(no, peer.Key, peer.Name, command, question, time.GetUtcNow() + WaitsFor);
        lock (_asking)
        {
            var before = _waiting.Values.Where(a => a.By is null && a.Command.Target == command.Target).ToArray();
            if (before.FirstOrDefault(a => a.Device == peer.Key && a.Command.Verb == command.Verb && a.Command.Args.SequenceEqual(command.Args, StringComparer.Ordinal)) is { } same)
            {
                log(Outcome(asked, RemoteAuditResults.Refused, $"it waits already, as no. {same.No}"));
                return state.Complete(command, null, RemoteOpen.WaitsForApproval, waiting: Waits(same));
            }
            // Two about one card or flight get in each other's way. A job is about nothing that another one is.
            var why = command.Verb != Verbs.Run && before.Any(a => a.Command.Verb != Verbs.Run) ? "another request about it waits for an answer" : NotNow(asked);
            if (why is null)
            {
                var card = Raise(asked);
                // Only on a card of its own: what the person allows is what that card says.
                if (card.State == CardState.Open && _waiting.TryAdd(card.Id, asked))
                {
                    _ = EndInTimeAsync(WaitsFor);
                    return state.Complete(command, null, RemoteOpen.WaitsForApproval, waiting: Waits(asked));
                }
                why = "it cannot be done now";
            }
            log(Outcome(asked, RemoteAuditResults.Refused, why));
            return state.Complete(command, why);
        }
    }

    // Why the person is not asked about it now. What the node would refuse to them too is no question.
    private string? NotNow(RemoteApproval asked)
    {
        var button = asked.Question.Button ?? Allows(asked);
        if (ChoiceAvailability.WhyNot(button, new ChoiceAvailability.Facts(state.Flights(), state.Legs(), state.Cards(openOnly: true), state.Sessions()), asked.Question.Card?.Kind ?? CardKinds.RemoteAsk) is { } unavailable)
        {
            return unavailable;
        }
        if (_denied.TryGetValue(asked.Device, out var at) && time.GetUtcNow() < at + QuietAfterDeny)
        {
            return $"the last one was denied at {Clock(at)}: ask again after {Clock(at + QuietAfterDeny)}";
        }
        return _paces.GetOrAdd(asked.Device, _ => new RemotePace(AtOnce, OneMore, time)).Take() ? null : "it asked for approval too often: wait some minutes";
    }

    private CardRow Raise(RemoteApproval asked)
    {
        var about = asked.Question.Card is { } card ? $"The card: {card.Title}\n\n" : asked.Question.Line is { } line ? $"The job, as {asked.Name} sent it: `{line}`\n\n" : "";
        var leave = asked.Question.ForSession;
        var session = leave is null ? "" : $"\n\n\"{SessionLabel}\": {ForSession(asked.Name, leave)}";
        // An open card of the same kind and subject is that card and no second one, and each job needs its own.
        var subject = asked.Question.Line is null ? asked.Command.Target : $"remote/{asked.No.ToString(CultureInfo.InvariantCulture)}";
        CardChoice[] allows = leave is null ? [Allows(asked)] : [Allows(asked), Allows(asked) with { Label = SessionLabel, Consequence = $"Does it. {ForSession(asked.Name, leave)}" }];
        var raised = state.RaiseCard(CardBin.Ring, CardKinds.RemoteAsk, subject, $"{asked.Name} asks remotely to {asked.Question.Does}",
            $"{about}Allow it only if you asked for it on {asked.Name} just now. If you did not, somebody else may have that device: block it. It waits until {Clock(asked.Until)}.{session}",
            allows, cause: $"{CardKinds.RemoteAsk} {asked.No.ToString(CultureInfo.InvariantCulture)}", thisMachineOnly: true);
        // To deny it, the card's own id is needed, which is only known now.
        state.UpdateChoices(raised.Id,
        [
            .. raised.Choices,
            new CardChoice { Label = DenyLabel, Verb = Verbs.Dismiss, Target = Verbs.CardTarget(raised.Id), Args = ["denied"] },
            new CardChoice { Label = BlockLabel, Verb = Verbs.Setup, Target = Verbs.NodeTarget, Args = [RemoteKeys.Block, asked.Name] },
        ]);
        return raised;
    }

    // The command of a job stands at the very button that runs it: a narrow panel cuts a card's detail short, and what a button does it shows whole.
    private static CardChoice Allows(RemoteApproval asked) => new()
    {
        Label = AllowLabel, Verb = asked.Command.Verb, Target = asked.Command.Target, Args = asked.Command.Args, Why = $"asked for on {asked.Name} over a remote connection, and approved by the person",
        Consequence = asked.Question.Line is { } line ? $"Runs this as a job: {line}" : null,
    };

    private string Waits(RemoteApproval asked) => $"it waits for your approval at {options.Machine}{(_inClaude ? " or in the Claude app" : "")} until {Clock(asked.Until)}";

    private static string Clock(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>The person allows the request of <paramref name="card"/>: null when it is to be done now, which the audit log says then; else why it is not.</summary>
    /// <param name="forSession">Whether they allow the device to do such things for its session.</param>
    public string? Approve(string card, string by, bool forSession = false)
    {
        if (!_waiting.TryGetValue(card, out var asked) || asked.By is not null)
        {
            return WaitsNoMore;
        }
        if (time.GetUtcNow() >= asked.Until)
        {
            EndLate();
            return WaitsNoMore;
        }
        // What the person allows is what they were shown.
        if (asked.Question.Card is { } about && (state.FindCard(about.Id) is not { State: CardState.Open } now || asked.Question.Button is { } shown && !IsStill(shown, NodeCommands.ChoiceOf(now, asked.Command.Args))))
        {
            Withdraw(card, asked, "the card it is about has changed meanwhile");
            return "the card it is about has changed meanwhile: ask for it again on the device";
        }
        var leave = forSession ? asked.Question.ForSession : null;
        var approved = asked with { By = $"approved {(leave is null ? "" : "for this session ")}{Where(by)}" };
        if (!_waiting.TryUpdate(card, approved, asked))
        {
            return WaitsNoMore;
        }
        var notWritten = log(Outcome(approved, RemoteAuditResults.Waiting, approved.By)) ?? (leave is null ? null : AllowForSession(asked, leave, by));
        if (notWritten is not null)
        {
            _waiting.TryRemove(card, out _);
            state.CloseCard(card, notWritten, "node");
            state.Complete(asked.Command, notWritten);
        }
        Over?.Invoke(card, notWritten ?? approved.By);
        return notWritten;
    }

    // In force once the log has its line. Null then; else why it is not.
    private string? AllowForSession(RemoteApproval asked, RemoteLeave leave, string by)
    {
        var now = time.GetUtcNow();
        var until = now + SessionLasts;
        if (log(Change(asked.Device, $"{asked.Name} may {leave.What} for this session, until {Clock(until)}", by == ClaudeApp ? by : null)) is { } notWritten)
        {
            return notWritten;
        }
        _allowed[(asked.Device, leave.What)] = new Allowed(asked.Name, until, $"allowed for this session at {Clock(now)}{(by == ClaudeApp ? $" in {ClaudeApp}" : "")}");
        _ = EndInTimeAsync(SessionLasts);
        // It may have gone while it waited.
        _ = EndInTimeAsync(AwayFor);
        return null;
    }

    /// <summary>What lets <paramref name="device"/> have that done without asking, as the audit log says it; null when nothing does, and the person is asked.</summary>
    public string? AllowedFor(LanPeerKey device, RemoteQuestion question)
    {
        EndLate();
        return question.ForSession is { } leave && _allowed.TryGetValue((device, leave.What), out var allowed) ? allowed.Says : null;
    }

    /// <summary>What <paramref name="device"/> may do for its session without asking.</summary>
    public RemotePermission[] MayOf(LanPeerKey device) =>
        [.. _allowed.Where(a => a.Key.Device == device).OrderBy(a => a.Key.What, StringComparer.Ordinal).Select(a => new RemotePermission { What = a.Key.What, Until = a.Value.Until })];

    /// <summary>The device is connected: its session goes on, or begins when it was away for too long.</summary>
    public void Came(LanPeerKey device)
    {
        EndLate();
        _away.TryRemove(device, out _);
    }

    /// <summary>The device has no connection any more: its session is over unless it comes back soon.</summary>
    public void Left(LanPeerKey device)
    {
        _away[device] = time.GetUtcNow();
        _ = EndInTimeAsync(AwayFor);
    }

    /// <summary>Takes back what <paramref name="device"/> may do for its session without asking, or what every one may when that is null; whether there was anything.</summary>
    /// <param name="by">The session that does it for the person; null for the person.</param>
    /// <param name="doer">One of <see cref="RemoteAuditDoers"/> where nobody does it at this machine.</param>
    public bool EndSession(LanPeerKey? device, string why, string? by = null, string? doer = null)
    {
        var any = false;
        foreach (var (key, allowed) in _allowed)
        {
            any |= (device is null || key.Device == device) && EndSession(key, allowed, why, by, doer);
        }
        return any;
    }

    private bool EndSession((LanPeerKey Device, string What) key, Allowed allowed, string why, string? by, string? doer)
    {
        if (!_allowed.TryRemove(new KeyValuePair<(LanPeerKey, string), Allowed>(key, allowed)))
        {
            return false;
        }
        log(Change(key.Device, $"{allowed.Name} has to ask again to {key.What}: {why}", by) with { Doer = doer });
        return true;
    }

    private static RemoteAuditEntry Change(LanPeerKey device, string what, string? by) =>
        new() { No = 0, At = default, Kind = RemoteAuditKinds.Change, Key = RemoteAccess.ShortOf(device), What = what, By = by, Result = RemoteAuditResults.Changed };

    /// <summary>The job that <paramref name="card"/> asked for, once it is approved, as the device's own command: it is the one who may see and end it. Null for whatever else was asked for.</summary>
    public CommandRequest? JobOf(string card) =>
        _waiting.TryGetValue(card, out var asked) && asked is { By: not null, Command.Verb: Verbs.Run } ? asked.Command with { IsApproved = true, RequestId = null } : null;

    private static bool IsStill(CardChoice shown, CardChoice? now) =>
        now is not null && now.Verb == shown.Verb && now.Target == shown.Target && now.Args.SequenceEqual(shown.Args, StringComparer.Ordinal);

    private string Where(string by) => by == ClaudeApp ? $"in {ClaudeApp}" : $"at {options.Machine} by {by}";

    /// <summary>What came of the request of <paramref name="card"/> once it was allowed: <paramref name="why"/> it was not done, or null when it was.</summary>
    /// <param name="failed">Whether it broke off, and was not refused.</param>
    /// <param name="made">What it made, such as the job.</param>
    public void Done(string card, string? why, bool failed = false, string? made = null)
    {
        if (_waiting.TryRemove(card, out var asked))
        {
            log(Outcome(asked, why is null ? RemoteAuditResults.Allowed : failed ? RemoteAuditResults.Failed : RemoteAuditResults.Refused, why is null ? $"{asked.By}{Job(asked.Command, made)}" : $"{asked.By}, and then: {why}"));
            state.Complete(asked.Command, why, made: made);
        }
    }

    /// <summary>The job that came of a command, as it goes behind what the audit log says of it; nothing for any other command.</summary>
    public static string Job(CommandRequest command, string? made) => command.Verb == Verbs.Run && made is not null ? $", job {made}" : "";

    /// <summary>The person denied the request of <paramref name="card"/>, which <paramref name="by"/> is.</summary>
    public void Deny(string card, string by)
    {
        if (_waiting.TryRemove(card, out var asked))
        {
            _denied[asked.Device] = time.GetUtcNow();
            log(Outcome(asked, RemoteAuditResults.Refused, $"denied {Where(by)}"));
            state.Complete(asked.Command, by == ClaudeApp ? $"denied in {ClaudeApp}" : $"denied at {options.Machine}");
            Over?.Invoke(card, $"denied {Where(by)}");
        }
    }

    /// <summary>Ends what still waits of <paramref name="device"/>, or of every one when that is null.</summary>
    public void Withdraw(LanPeerKey? device, string why)
    {
        foreach (var (card, asked) in _waiting)
        {
            if (asked.By is null && (device is null || asked.Device == device))
            {
                Withdraw(card, asked, why);
            }
        }
    }

    private void Withdraw(string card, RemoteApproval asked, string why)
    {
        // Not one that was allowed just now.
        if (_waiting.TryRemove(new KeyValuePair<string, RemoteApproval>(card, asked)))
        {
            state.CloseCard(card, why, "node");
            log(Outcome(asked, RemoteAuditResults.Refused, why));
            state.Complete(asked.Command, why);
            Over?.Invoke(card, why);
        }
    }

    private async Task EndInTimeAsync(TimeSpan wait)
    {
        await Task.Delay(wait, time);
        EndLate();
    }

    /// <summary>Ends what has waited its time.</summary>
    internal void EndLate()
    {
        foreach (var (card, asked) in _waiting)
        {
            if (asked.By is null && time.GetUtcNow() >= asked.Until)
            {
                Withdraw(card, asked, state.FindCard(card) is { State: CardState.Closed, Outcome: { Length: > 0 } outcome } ? $"its card was closed at {options.Machine}: {outcome}" : $"nobody approved it within {WaitsFor.TotalMinutes:0} minutes");
            }
        }
        foreach (var (key, allowed) in _allowed)
        {
            if (time.GetUtcNow() is var now && now >= allowed.Until)
            {
                EndSession(key, allowed, "its hour is over", by: null, RemoteAuditDoers.Pilot);
            }
            else if (_away.TryGetValue(key.Device, out var since) && now >= since + AwayFor)
            {
                EndSession(key, allowed, "it disconnected", by: null, RemoteAuditDoers.Pilot);
            }
        }
    }

    /// <summary>Closes the cards that a pilot before this one left: what they ask for is not known any more.</summary>
    public void CloseOld()
    {
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind == CardKinds.RemoteAsk && !_waiting.ContainsKey(c.Id)))
        {
            state.CloseCard(card.Id, StartedAnew, "node");
        }
    }

    private static RemoteAuditEntry Outcome(RemoteApproval asked, string result, string why) => new()
    {
        No = 0, At = default, Kind = RemoteAuditKinds.Result, Of = asked.No, Device = asked.Name, Key = RemoteAccess.ShortOf(asked.Device), What = PlainText.Line($"{asked.Command.Verb} {asked.Command.Target}"),
        Result = result, Why = PlainText.Line(why),
    };
}
