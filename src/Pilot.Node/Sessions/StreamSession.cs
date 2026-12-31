using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node.Sessions;

/// <summary>
/// One running <c>claude -p --input-format stream-json --output-format stream-json</c>, seen through the three things a
/// <see cref="StreamSession"/> needs of it, so a test drives the session with a fake and no real claude.
/// </summary>
public interface IStreamProcess : IAsyncDisposable
{
    /// <summary>The id of the process the node started.</summary>
    int Id { get; }

    /// <summary>Writes <paramref name="line"/> and a newline to its standard input, flushed.</summary>
    Task WriteLineAsync(string line, CancellationToken cancellationToken);

    /// <summary>The next line of its standard output; null once the output has ended.</summary>
    Task<string?> ReadLineAsync(CancellationToken cancellationToken);

    /// <summary>Completes with its exit code when it ends, whoever ended it.</summary>
    Task<int> Exited { get; }

    /// <summary>The last lines it wrote to standard error (what it said as it died); empty when none.</summary>
    string ErrorTail { get; }

    /// <summary>Ends it and its children now; nothing happens when it has gone already.</summary>
    void Kill();
}

/// <summary>Starts the process behind a <see cref="StreamSession"/>.</summary>
public interface IStreamProcessLauncher
{
    IStreamProcess Start(IReadOnlyList<string> arguments, string workingFolder);
}

/// <summary>What changed in a <see cref="StreamSession"/>.</summary>
public enum StreamChangeKind
{
    /// <summary>The session id is known (or changed): claude's system/init line.</summary>
    Init,
    /// <summary>A turn began (a message was taken); <see cref="StreamSession.PartialText"/> is empty again.</summary>
    TurnStarted,
    /// <summary>More of the current turn's words arrived in <see cref="StreamSession.PartialText"/>.</summary>
    Text,
    /// <summary>What it is doing changed (<see cref="StreamSession.Doing"/>).</summary>
    Doing,
    /// <summary>
    /// What is waiting to be read changed: a message was written mid-turn (<see cref="StreamSession.ReadAtNextStep"/>) or read at a step,
    /// or one was held while the process starts (<see cref="StreamSession.Queued"/>) or written once it is up.
    /// </summary>
    Queued,
    /// <summary>A turn ended; <see cref="StreamSessionChange.Turn"/> carries its timing.</summary>
    TurnEnded,
    /// <summary>The process has ended; <see cref="StreamSessionChange.ExitCode"/> says how.</summary>
    Exited,
    /// <summary>
    /// claude asks leave for a tool or puts a question to the person (a <c>can_use_tool</c> control request): <see cref="StreamSessionChange.Ask"/>
    /// is now in <see cref="StreamSession.Pending"/>, unless the session's <see cref="StreamSession.AutoAnswer"/> answered it at once.
    /// </summary>
    Asked,
    /// <summary>
    /// An ask left <see cref="StreamSession.Pending"/>: answered (by <see cref="StreamSession.AnswerAsync"/> or by <see cref="StreamSession.AutoAnswer"/>),
    /// or called off by claude (its turn ended or was interrupted, or the process ended). <see cref="StreamSessionChange.Outcome"/> says which.
    /// </summary>
    Answered,
    /// <summary>
    /// The person answered a question where Claude Code itself shows it (the Claude app, over Remote Control) and not through the node: <see cref="StreamSessionChange.Ask"/> is the question as it was asked, and
    /// <see cref="StreamSessionChange.Answers"/> what they chose, both as Claude Code's own line about that call says it.
    /// </summary>
    AnsweredInClaude,
    /// <summary>
    /// Claude Code refused one of its shell calls (the auto mode classifier, a deny rule, a safety check): <see cref="StreamSessionChange.Command"/>
    /// is the command and <see cref="StreamSessionChange.Outcome"/> what refused it, in <see cref="TranscriptBook.DenialOf"/>'s words. The call's
    /// result is its only record, so nobody else hears of it.
    /// </summary>
    Refused,
    /// <summary>A stop of the running turn was written (<see cref="StreamSession.StopTurnAsync"/>): <see cref="StreamSession.TurnStop"/> says by whom, and the turn runs until its result.</summary>
    Stopping,
    /// <summary>
    /// One of the session's own tool calls finished: <see cref="StreamSessionChange.Tool"/> is the tool's name, <see cref="StreamSessionChange.Outcome"/>
    /// the text of its result and <see cref="StreamSessionChange.Command"/> the call's <c>message</c> input when it had one (PushNotification's words).
    /// Paired by tool_use id in the reader, which never waits on the handler's work.
    /// </summary>
    ToolFinished,
    /// <summary>
    /// Claude Code answered the Remote Control request (<see cref="StreamSession.RemoteControlUrl"/> is the phone's link to this session), or
    /// refused it (<see cref="StreamSession.RemoteControlRefused"/> says why).
    /// </summary>
    RemoteControl,
}

/// <param name="Kind">What changed.</param>
/// <param name="Turn">The timing of the turn that ended (<see cref="StreamChangeKind.TurnEnded"/> only).</param>
/// <param name="ExitCode">The exit code (<see cref="StreamChangeKind.Exited"/> only).</param>
/// <param name="Requested">True when the node ended it (<see cref="StreamSession.DisposeAsync"/>), false for an unexpected exit.</param>
/// <param name="Error">The last of its standard error on an exit.</param>
/// <param name="Ask">The ask that arrived or left (<see cref="StreamChangeKind.Asked"/> and <see cref="StreamChangeKind.Answered"/>).</param>
/// <param name="Outcome">How an ask left (<see cref="StreamChangeKind.Answered"/>): <c>allowed</c>, <c>denied</c>, <c>answered</c> or <c>cancelled</c>, with the person's words where there are any; what refused a call (<see cref="StreamChangeKind.Refused"/>).</param>
/// <param name="Command">The shell command that was refused (<see cref="StreamChangeKind.Refused"/>), or the finished call's message input (<see cref="StreamChangeKind.ToolFinished"/>).</param>
/// <param name="Tool">The name of the tool that finished (<see cref="StreamChangeKind.ToolFinished"/> only).</param>
public sealed record StreamSessionChange(StreamChangeKind Kind, TurnTiming? Turn = null, int? ExitCode = null, bool Requested = false, string? Error = null, PendingAsk? Ask = null, string? Outcome = null, string? Command = null, string? Tool = null)
{
    /// <summary>Each question's text to the answer the person gave in the Claude app (<see cref="StreamChangeKind.AnsweredInClaude"/> only).</summary>
    public IReadOnlyDictionary<string, string>? Answers { get; init; }
}

/// <summary>One MCP server of a session's init line: its name and status (<c>connected</c>, <c>failed</c>, <c>pending</c>), null when the line gave none.</summary>
public sealed record McpServerStatus(string Name, string? Status);

/// <summary>One option of a question claude asks (<c>AskUserQuestion</c>).</summary>
public sealed record AskOption(string Label, string? Description);

/// <summary>One question of an <c>AskUserQuestion</c> call: its words, a short header, whether several options may be chosen, and the options.</summary>
public sealed record AskQuestion(string Question, string? Header, bool MultiSelect, IReadOnlyList<AskOption> Options);

/// <summary>
/// A <c>can_use_tool</c> control request claude is waiting on: it stops at the tool until the control response with this
/// <see cref="Id"/> arrives. <see cref="Questions"/> is set for <c>AskUserQuestion</c>, whose answer is the person's choice of options.
/// </summary>
/// <param name="Id">The control request's <c>request_id</c>: what the answer names.</param>
/// <param name="Tool">The tool's name (<c>Bash</c>, <c>Edit</c>, <c>AskUserQuestion</c>).</param>
/// <param name="Input">The tool's input, cloned off the line so it outlives it.</param>
/// <param name="ToolUseId">The tool call's id, when claude gave one.</param>
/// <param name="At">When the request arrived.</param>
/// <param name="Questions">The questions of an <c>AskUserQuestion</c>; null for any other tool.</param>
public sealed record PendingAsk(string Id, string Tool, JsonElement Input, string? ToolUseId, DateTimeOffset At, IReadOnlyList<AskQuestion>? Questions)
{
    /// <summary>The tool every question comes by.</summary>
    public const string QuestionTool = "AskUserQuestion";

    /// <summary>
    /// The command start Claude Code itself suggests allowing for good (a <c>permission_suggestions</c> <c>addRules</c> entry for this tool whose
    /// <c>ruleContent</c> ends in <c> *</c> or, its other spelling, <c>:*</c>, without that ending); null when the request carried none.
    /// </summary>
    public string? SuggestedPrefix { get; init; }

    /// <summary>Whether this is a question to the person rather than leave for a tool.</summary>
    public bool IsQuestion => Tool == QuestionTool;

    /// <summary>The one line of the input that says what the tool would act on (<see cref="SummaryOf"/>).</summary>
    public string? Summary => SummaryOf(Input);

    /// <summary>The one line of a tool's input that says what it would act on (its command, file, url, query or pattern); null when it has none.</summary>
    public static string? SummaryOf(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var name in new[] { "command", "file_path", "notebook_path", "path", "url", "query", "pattern" })
        {
            if (input.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
            {
                return text;
            }
        }
        return null;
    }
}

/// <summary>
/// The answer to a <see cref="PendingAsk"/>: leave given or refused, with the person's reason on a refusal, and for a question the
/// option each question's answer is (a multi-select question's several options joined by a comma, an Other box's words as they are).
/// </summary>
/// <param name="Allow">True to let the tool run (for a question: to take <paramref name="Answers"/>).</param>
/// <param name="Message">What claude is told on a refusal.</param>
/// <param name="Answers">A question's text to the answer given for it.</param>
public sealed record AskAnswer(bool Allow, string? Message = null, IReadOnlyDictionary<string, string>? Answers = null)
{
    /// <summary>
    /// Set on an allow the person made for good: the words of the rule being kept, which the ask's outcome reads. The response written
    /// is the same allow; the rule lives in the node (<see cref="AllowRules"/>), never in what Claude Code is told.
    /// </summary>
    public string? RuleWords { get; init; }

    /// <summary>
    /// Keeps that rule, run once the allow was written and before its outcome is said: null when the rule is kept, else why not, which the outcome then
    /// says instead of "always allowed". Nothing is kept for an allow that never went out.
    /// </summary>
    public Func<Task<string?>>? KeepRule { get; init; }

    public static readonly AskAnswer Allowed = new(true);

    public static AskAnswer Denied(string? why = null) => new(false, why);
}

/// <summary>How long one turn took.</summary>
/// <param name="StartedAt">When the turn began: the send, or, for a message held behind another turn, the end of that turn.</param>
/// <param name="FirstWord">From the start to the first text delta; null when the turn said no words (a tool-only turn).</param>
/// <param name="Length">From the start to the result.</param>
/// <param name="Waited">How long the message sat unread before the turn began: held while the process started, or written mid-turn and not read at a step (zero when it began at once).</param>
/// <param name="ClaudeDuration">The <c>duration_ms</c> claude reported for the turn, when it did.</param>
/// <param name="IsError">The result's <c>is_error</c>.</param>
/// <param name="ForNode">The turn only answered one of the node's requests of its brain (its words are a <see cref="BrainClient.AnswerMarker"/> line
/// and nothing for the person): not a reply to them, so the chat's figures of how fast it answers them leave it out.</param>
/// <param name="StoppedBy">Who stopped the turn (<see cref="StreamSession.StopTurnAsync"/>) before its result came; null for a turn nobody stopped. Set only by the result.</param>
/// <param name="Quiet">The turn's words are only <see cref="StandingJobs.QuietMarker"/>, with nothing beside it: a standing run that found nothing for the person (#1858).</param>
public sealed record TurnTiming(DateTimeOffset StartedAt, TimeSpan? FirstWord, TimeSpan Length, TimeSpan Waited, TimeSpan? ClaudeDuration, bool IsError, bool ForNode = false, string? StoppedBy = null, bool Quiet = false, bool NotTheNodes = false);

/// <summary>A stop of a turn: who asked for it and when it was written.</summary>
public sealed record TurnStopped(string By, DateTimeOffset At);

/// <summary>
/// A node-owned, long-lived Claude Code process that takes messages on stdin and streams its words on stdout
/// (<c>claude -p --input-format stream-json --output-format stream-json</c>), with a queue, an interrupt and per-turn timings.
/// It is the session itself, not a relay: the same process, and so the same prompt cache, answers every message.
/// </summary>
/// <remarks>
/// <para>The wire, from <c>claude --help</c> (<c>--input-format</c>, <c>--output-format</c>, <c>--include-partial-messages</c>,
/// <c>--session-id</c>, <c>--resume</c>) and the Agent SDK's documented stream-json protocol, one JSON object per line:</para>
/// <list type="bullet">
/// <item>In, a user message: <c>{"type":"user","message":{"role":"user","content":"&lt;text&gt;"}}</c>.</item>
/// <item>In, an interrupt: <c>{"type":"control_request","request_id":"&lt;id&gt;","request":{"subtype":"interrupt"}}</c>; claude ends the running turn with a result and answers with <c>{"type":"control_response","response":{"subtype":"success","request_id":"&lt;id&gt;"}}</c>.</item>
/// <item>Out, the start: <c>{"type":"system","subtype":"init","session_id":"&lt;id&gt;",...}</c>.</item>
/// <item>Out, the words as they come (<c>--include-partial-messages</c>): <c>{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"..."}}}</c>.</item>
/// <item>Out, a whole assistant message, whose content may hold <c>{"type":"tool_use","name":"Bash","input":{"command":"pilot status"}}</c>: what it is doing.</item>
/// <item>Out, a tool's answer, as a <c>user</c> message with a <c>tool_result</c> block: the tool has finished.</item>
/// <item>Out, the end of a turn: <c>{"type":"result","subtype":"success","is_error":false,"duration_ms":1234,"session_id":"&lt;id&gt;",...}</c>, one per user message, in order.</item>
/// </list>
/// <para>A message sent while a turn runs is written to stdin at once, never held: stream-json takes it at the model's next step,
/// inside the running turn (a message sent during a 20 s tool call is answered in that same turn). It is listed in
/// <see cref="ReadAtNextStep"/> until a tool's answer (the step boundary) shows claude has taken it. A turn that ends with one still
/// unread (no step came) hands the turn to it: claude reads it next, so its turn begins (and is timed from) that result.</para>
/// <para>The queue (<see cref="Queued"/>) is only for a message sent while the process is starting or restarting (<see cref="Start"/>
/// with <c>starting</c>, until <see cref="ReadyAsync"/>): nothing can be written to it yet, so it is held and written, in order, once
/// the process is up.</para>
/// <para>A permission prompt or an <c>AskUserQuestion</c> arrives, with <c>--permission-prompt-tool stdio</c>, on stdout as
/// <c>{"type":"control_request","request_id":"&lt;id&gt;","request":{"subtype":"can_use_tool","tool_name":"Bash","input":{...},"tool_use_id":"&lt;id&gt;"}}</c>
/// and claude waits for <c>{"type":"control_response","response":{"subtype":"success","request_id":"&lt;id&gt;","response":{"behavior":"allow","updatedInput":{...}}}}</c>
/// (or <c>"behavior":"deny","message":"..."</c>). Each is listed in <see cref="Pending"/> until <see cref="AnswerAsync"/> writes its response, once:
/// a second answer to the same request is refused. A question's answer is the input again with <c>answers</c> (question text to the chosen label) added.
/// What <see cref="AutoAnswer"/> allows is answered by the session itself and never listed. Claude calls an ask off with
/// <c>control_cancel_request</c>, and a turn that ends has none left.</para>
/// <para>Anything else claude prints is ignored, and logged once per kind.</para>
/// </remarks>
public sealed class StreamSession : IAsyncDisposable
{
    /// <summary>How many turns' timings are kept.</summary>
    public const int TimingsKept = 20;

    private readonly IStreamProcess _process;
    private readonly TimeProvider _time;
    private readonly Action<string>? _log;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _reader;
    private readonly HashSet<string> _unknown = [];
    // Held while the process starts or restarts: not written yet.
    private readonly List<(string Text, DateTimeOffset At)> _queued = [];
    // Written mid-turn, not yet read at a step.
    private readonly List<(string Text, DateTimeOffset At)> _midTurn = [];
    private readonly Queue<TurnTiming> _timings = new();
    // can_use_tool requests claude waits on, oldest first, until a control response goes out or claude calls them off.
    private readonly List<PendingAsk> _pending = [];
    // The questions that claude called off, by the id of their call: answered in the Claude app, or not at all. The call's result says which.
    private readonly Dictionary<string, PendingAsk> _calledOff = new(StringComparer.Ordinal);
    private int _requests;
    private bool _stopping;
    private bool _starting;
    private string _sessionId;
    private string? _model;
    private bool _working;
    // The stop written for the running turn (one per turn), and the last turn that ended stopped, kept until the turn after it ends.
    private TurnStopped? _turnStop;
    private TurnStopped? _lastStop;
    // The current turn's words as they stream: appended to, and made a string only when read (PartialTextNow), which is kept until
    // more come. `+=` copied the whole reply at every delta, so a long reply's last hundreds of deltas each made a string of tens of
    // KB, on the large object heap past 42,500 characters (pilot #1443).
    private System.Text.StringBuilder _partial = new();
    private string? _partialText = "";

    private string PartialTextNow => _partialText ??= _partial.ToString();
    private string? _doing;

    // The shell calls asked for and not yet answered, by tool_use id: a refused one is told by its result, which names only the id.
    private readonly Dictionary<string, string> _shellCalls = new(StringComparer.Ordinal);
    // The watchtower's own tool calls started and not yet answered, by tool_use id, oldest first (PIL1856).
    private readonly List<string> _running = [];
    // The same calls by tool_use id with their tool's name and message input, kept until the result names them (ToolFinished).
    private readonly Dictionary<string, (string Tool, string? Message)> _calls = new(StringComparer.Ordinal);
    // Remote Control (PIL1861): the name the session is asked to share under (null: none asked), the id of that control request, and what came back.
    private readonly string? _remoteName;
    private string? _remoteRequestId;
    private string? _remoteUrl;
    private string? _remoteRefused;
    // The running turn was begun by nobody the node wrote for: a message typed on the phone reaches the session past the node's stdin.
    private bool _notTheNodes;
    private int? _exitCode;
    private long _contextTokens;
    private DateTimeOffset _turnStarted;
    private TimeSpan _turnWaited;
    private TimeSpan? _firstWord;

    private StreamSession(IStreamProcess process, string sessionId, TimeProvider time, Action<string>? log, bool starting, string? remoteName)
    {
        _remoteName = remoteName;
        _process = process;
        _sessionId = sessionId;
        _time = time;
        _log = log;
        _starting = starting;
        _reader = Task.Run(ReadAsync);
    }

    /// <summary>
    /// The arguments of the process: print mode with stream-json both ways and partial words, then the shared session options
    /// (<see cref="ClaudeWorkerLauncher.SessionArguments"/>), then <c>--session-id</c> for a fresh session or <c>--resume</c> for a
    /// crash restart of <paramref name="sessionId"/>.
    /// </summary>
    public static IReadOnlyList<string> Arguments(WorkerStart start, string sessionId, bool resume) =>
    [
        "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
        resume ? "--resume" : "--session-id", sessionId,
        // Never --remote-control: print mode takes the flag and does nothing with it (probed on Claude Code 2.1.348: no bridge id on the init
        // line or in the session's record). Remote Control is a control request on stdin, written once the process is up (RequestRemoteControlAsync).
        .. ClaudeWorkerLauncher.SessionArguments(start, remoteControlFlag: false),
        // Every permission prompt and every question arrives on stdout as a can_use_tool control request, answered by AnswerAsync.
        "--permission-prompt-tool", PermissionPromptTool,
    ];

    /// <summary>The value of <c>--permission-prompt-tool</c> that has claude ask on the stream itself.</summary>
    public const string PermissionPromptTool = "stdio";

    /// <summary>
    /// Starts the process in the start's repo folder: a fresh session under a new id, or, with <paramref name="resumeId"/>, that session
    /// again. Pass the start through <see cref="ClaudeWorkerLauncher.WithMcp"/> first to have the lean MCP config.
    /// With <paramref name="starting"/> the session holds every message sent to it (<see cref="Queued"/>) until <see cref="ReadyAsync"/>,
    /// for a caller that has more to do before the process takes input (a fresh start, a restart).
    /// </summary>
    public static StreamSession Start(WorkerStart start, string? resumeId, IStreamProcessLauncher launcher, TimeProvider? time = null, Action<string>? log = null, bool starting = false)
    {
        var id = resumeId ?? Guid.NewGuid().ToString();
        var process = launcher.Start(Arguments(start, id, resumeId is not null), start.RepoPath);
        var session = new StreamSession(process, id, time ?? TimeProvider.System, log, starting, start.RemoteControl ? start.Name : null);
        if (!starting && session._remoteName is not null)
        {
            // Nothing holds this one's writes back: the request goes out now. Failing to write it is the reader's exit to report.
            _ = session.RequestRemoteControlAsync(CancellationToken.None);
        }
        return session;
    }

    /// <summary>
    /// The link to this session on the phone (<c>https://claude.ai/code/session_...</c>), as Claude Code answered the Remote Control request; null
    /// until it has, when none was asked for, and when it was refused (<see cref="RemoteControlRefused"/>).
    /// </summary>
    public string? RemoteControlUrl => Read(() => _remoteUrl);

    /// <summary>Why Claude Code refused the Remote Control request (its own words), null when it did not.</summary>
    public string? RemoteControlRefused => Read(() => _remoteRefused);

    /// <summary>
    /// The Remote Control control request line: <c>{"type":"control_request","request_id":"&lt;id&gt;","request":{"subtype":"remote_control","enabled":true,"name":"&lt;name&gt;"}}</c>;
    /// Claude Code answers <c>{"type":"control_response","response":{"subtype":"success","request_id":"&lt;id&gt;","response":{"session_url":"https://claude.ai/code/session_...","bridge_session_id":"cse_...",...}}}</c>
    /// (the recorded wire is Fixtures/RemoteControl/remote-control-probe.jsonl).
    /// </summary>
    public static string RemoteControlLine(string requestId, string name) =>
        new JsonObject
        {
            ["type"] = "control_request", ["request_id"] = requestId,
            ["request"] = new JsonObject { ["subtype"] = "remote_control", ["enabled"] = true, ["name"] = name },
        }.ToJsonString();

    // Written once per process, ahead of anything held back: a control request is no message and begins no turn.
    private async Task RequestRemoteControlAsync(CancellationToken cancellationToken)
    {
        if (_remoteName is not { } name)
        {
            return;
        }
        string id;
        lock (_lock)
        {
            if (_remoteRequestId is not null)
            {
                return;
            }
            id = _remoteRequestId = $"rc-{++_requests}";
        }
        try
        {
            await _writes.WaitAsync(cancellationToken);
            try
            {
                await _process.WriteLineAsync(RemoteControlLine(id, name), cancellationToken);
            }
            finally
            {
                _writes.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            _log?.Invoke($"stream session: the Remote Control request could not be written: {ex.Message}");
        }
    }

    /// <summary>Raised, on the thread that saw it and never under a lock, for each change; a handler that throws is logged, not fatal.</summary>
    public event Action<StreamSessionChange>? Changed;

    /// <summary>The id of the process behind it (<see cref="IStreamProcess.Id"/>).</summary>
    public int ProcessId => _process.Id;

    /// <summary>The session id: the one asked for until claude's init line says (a resume may continue under another).</summary>
    public string SessionId => Read(() => _sessionId);

    /// <summary>
    /// The model Claude Code says it runs on, from the start (<c>claude-sonnet-5-5</c>), so the sessions view names the model and not the alias it
    /// was started with (<c>sonnet</c>); null before the start is read.
    /// </summary>
    public string? Model => Read(() => _model);

    /// <summary>True while a turn runs (from the message taken to its result).</summary>
    public bool Working => Read(() => _working);

    /// <summary>The stop written for the turn that runs now, null when none was: the turn still runs until its result arrives.</summary>
    public TurnStopped? TurnStop => Read(() => _turnStop);

    /// <summary>The last turn that a stop ended, with who stopped it; kept until the turn after it ends, so a queued message taken at once does not hide it.</summary>
    public TurnStopped? LastStop => Read(() => _lastStop);

    /// <summary>The words of the current turn so far, or of the last one once it has ended; empty before the first.</summary>
    public string PartialText => Read(() => PartialTextNow);

    /// <summary>What it is doing in plain words ("running pilot status"); null when it is not in a tool.</summary>
    public string? Doing => Read(() => _doing);

    /// <summary>
    /// The ids of the tool calls it has started and not had answered, oldest first (several run in parallel); a subagent's calls are not its own
    /// and are left out. Empty when none runs, after a turn's result and after the process exits.
    /// </summary>
    public IReadOnlyList<string> Running => Read(() => (IReadOnlyList<string>)[.. _running]);

    /// <summary>The messages held while the process starts or restarts (not written yet), oldest first; empty once it is up.</summary>
    public IReadOnlyList<string> Queued => Read(() => (IReadOnlyList<string>)[.. _queued.Select(q => q.Text)]);

    /// <summary>The messages written to stdin mid-turn that claude has not read yet (it reads them at its next step), oldest first.</summary>
    public IReadOnlyList<string> ReadAtNextStep => Read(() => (IReadOnlyList<string>)[.. _midTurn.Select(q => q.Text)]);

    /// <summary>True while the session holds messages for a process that is starting or restarting.</summary>
    public bool Starting => Read(() => _starting);

    /// <summary>The timings of the last <see cref="TimingsKept"/> turns, oldest first.</summary>
    public IReadOnlyList<TurnTiming> Timings => Read(() => (IReadOnlyList<TurnTiming>)[.. _timings]);

    /// <summary>The asks claude waits on (a permission prompt, a question), oldest first; empty when none.</summary>
    public IReadOnlyList<PendingAsk> Pending => Read(() => (IReadOnlyList<PendingAsk>)[.. _pending]);

    /// <summary>
    /// Decides a request before it is listed: an answer here is written at once and the ask is never <see cref="Pending"/> (the node answers the
    /// safe tools itself); null leaves it to the person. Never asked for a question. Set before the first line is read.
    /// </summary>
    public Func<PendingAsk, AskAnswer?>? AutoAnswer { get; set; }

    /// <summary>The exit code once the process has ended; null while it runs.</summary>
    public int? ExitCode => Read(() => _exitCode);

    /// <summary>What its latest assistant message read: input, cache creation and cache read tokens (<c>message.usage</c>), so the size of its context; 0 before the first.</summary>
    public long ContextTokens => Read(() => _contextTokens);

    /// <summary>The tool names the latest init line listed (<c>tools</c>), so what Claude Code really gave the session; null when that line listed none or none was read yet.</summary>
    public IReadOnlyList<string>? Tools => Read(() => _tools);

    /// <summary>Each MCP server the latest init line named, with its status (<c>connected</c>, <c>failed</c>, <c>pending</c>; null when it gave none); null when the line had no <c>mcp_servers</c>.</summary>
    public IReadOnlyList<McpServerStatus>? McpServers => Read(() => _mcpServers);

    private IReadOnlyList<string>? _tools;
    private IReadOnlyList<McpServerStatus>? _mcpServers;

    private static IReadOnlyList<string>? ToolNames(JsonElement init) =>
        init.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array
            ? [.. tools.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString() ?? "").Where(t => t.Length > 0)]
            : null;

    private static IReadOnlyList<McpServerStatus>? McpServersOf(JsonElement init) =>
        init.TryGetProperty("mcp_servers", out var servers) && servers.ValueKind == JsonValueKind.Array
            ? [.. servers.EnumerateArray().Where(s => Str(s, "name") is { Length: > 0 }).Select(s => new McpServerStatus(Str(s, "name") ?? "", Str(s, "status")))]
            : null;

    private T Read<T>(Func<T> read)
    {
        lock (_lock)
        {
            return read();
        }
    }

    /// <summary>
    /// Writes <paramref name="text"/> as a user message at once. It begins a turn when the session is idle; while a turn runs it is
    /// written all the same and read by claude at its next step (<see cref="ReadAtNextStep"/>). Only while the process is starting or
    /// restarting is it held (<see cref="Queued"/>), until <see cref="ReadyAsync"/>. Throws when the process has ended.
    /// </summary>
    public async Task SendAsync(string text, CancellationToken cancellationToken = default)
    {
        await _writes.WaitAsync(cancellationToken);
        try
        {
            await DeliverAsync(text, null, cancellationToken);
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>
    /// The process is up: the messages held while it started are written now, in order, the first beginning the turn and the rest
    /// read at its steps. Does nothing when it was not starting.
    /// </summary>
    public async Task ReadyAsync(CancellationToken cancellationToken = default)
    {
        if (Starting)
        {
            // Remote Control first, so the phone has the session while the brief is still being read.
            await RequestRemoteControlAsync(cancellationToken);
        }
        await _writes.WaitAsync(cancellationToken);
        try
        {
            (string Text, DateTimeOffset At)[] held;
            lock (_lock)
            {
                if (!_starting)
                {
                    return;
                }
                _starting = false;
                held = [.. _queued];
                _queued.Clear();
            }
            Raise([new StreamSessionChange(StreamChangeKind.Queued)]);
            foreach (var (text, at) in held)
            {
                await DeliverAsync(text, at, cancellationToken);
            }
        }
        finally
        {
            _writes.Release();
        }
    }

    // With the write gate held. `heldSince` is when a message held while the process started was sent, for how long it waited.
    private async Task DeliverAsync(string text, DateTimeOffset? heldSince, CancellationToken cancellationToken)
    {
        var changes = new List<StreamSessionChange>();
        var held = false;
        lock (_lock)
        {
            if (_exitCode is not null)
            {
                throw new InvalidOperationException($"the session has ended (exit {_exitCode})");
            }
            var now = _time.GetUtcNow();
            if (_starting)
            {
                _queued.Add((text, now));
                changes.Add(new StreamSessionChange(StreamChangeKind.Queued));
                held = true;
            }
            else if (_working)
            {
                _midTurn.Add((text, now));
                changes.Add(new StreamSessionChange(StreamChangeKind.Queued));
            }
            else
            {
                BeginTurn(now, heldSince is { } at ? now - at : TimeSpan.Zero, changes);
            }
        }
        if (held)
        {
            Raise(changes);
            return;
        }
        // Written inside the write gate, so lines go out in the order the state saw them. Raised after the write: a handler
        // never delays the message.
        await _process.WriteLineAsync(UserLine(text), cancellationToken);
        Raise(changes);
    }

    /// <summary>Writes the interrupt control request: claude ends the running turn with a result, then takes the next queued message.</summary>
    public Task InterruptAsync(CancellationToken cancellationToken = default) => InterruptCoreAsync(null, cancellationToken);

    /// <summary>
    /// The interrupt, written only while a turn runs and <paramref name="queued"/> is the first message written but not yet read (the one
    /// claude takes next), so an answer-now never cancels the very turn it asked for when that turn began meanwhile. Returns whether it was written.
    /// </summary>
    public Task<bool> InterruptBeforeAsync(string queued, CancellationToken cancellationToken = default) => InterruptCoreAsync(queued, cancellationToken);

    /// <summary>
    /// Stops the running turn on <paramref name="who"/>'s word: writes one interrupt, only while a turn runs. Null when it was written;
    /// otherwise why not: the process has ended, no turn runs, or a stop was written for this turn already (a second press writes nothing).
    /// The turn is marked stopped (<see cref="TurnTiming.StoppedBy"/>) only when its result arrives. Messages written meanwhile stay
    /// queued and are read next. Unlike <see cref="InterruptBeforeAsync"/> (answer-now), this is a stop and is recorded.
    /// </summary>
    public async Task<string?> StopTurnAsync(string who, CancellationToken cancellationToken = default)
    {
        await _writes.WaitAsync(cancellationToken);
        try
        {
            string id;
            TurnStopped stop;
            lock (_lock)
            {
                if (_exitCode is not null)
                {
                    return $"the session has ended (exit {_exitCode})";
                }
                if (!_working)
                {
                    return "nothing is running: the session is idle, so there is no turn to stop";
                }
                if (_turnStop is { } already)
                {
                    return $"the running turn is already being stopped (by {already.By}): a second stop writes nothing more";
                }
                id = $"pilot-interrupt-{++_requests}";
                // Marked under the same lock as the checks, before the write: a result arriving meanwhile ends this turn with
                // the mark, and cannot leave it behind on the next one.
                stop = new TurnStopped(who, _time.GetUtcNow());
                _turnStop = stop;
            }
            try
            {
                await _process.WriteLineAsync(InterruptLine(id), cancellationToken);
            }
            catch
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_turnStop, stop))
                    {
                        _turnStop = null;
                    }
                }
                throw;
            }
            Raise([new StreamSessionChange(StreamChangeKind.Stopping)]);
            return null;
        }
        finally
        {
            _writes.Release();
        }
    }

    private async Task<bool> InterruptCoreAsync(string? onlyBefore, CancellationToken cancellationToken)
    {
        await _writes.WaitAsync(cancellationToken);
        try
        {
            string id;
            lock (_lock)
            {
                if (_exitCode is not null || onlyBefore is not null && (!_working || _midTurn.Count == 0 || _midTurn[0].Text != onlyBefore))
                {
                    return false;
                }
                id = $"pilot-interrupt-{++_requests}";
            }
            await _process.WriteLineAsync(InterruptLine(id), cancellationToken);
            return true;
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>
    /// Writes the control response to the pending ask <paramref name="requestId"/>, once. Null when it was written; otherwise why it was
    /// not: the ask is not pending (answered already, called off, or never asked: a second answer is refused, whoever gives it), the
    /// session has ended, or a question's answer lacks one of its questions.
    /// </summary>
    public async Task<string?> AnswerAsync(string requestId, AskAnswer answer, CancellationToken cancellationToken = default)
    {
        PendingAsk ask;
        lock (_lock)
        {
            if (_exitCode is not null)
            {
                return $"the session has ended (exit {_exitCode})";
            }
            var found = _pending.FindIndex(a => a.Id == requestId);
            if (found < 0)
            {
                return $"ask {requestId} is not waiting: it was answered already, or claude called it off";
            }
            ask = _pending[found];
            if (answer.Allow && ask.IsQuestion && ask.Questions is { Count: > 0 } questions
                && questions.FirstOrDefault(q => answer.Answers is null || !answer.Answers.ContainsKey(q.Question)) is { } missing)
            {
                return $"ask {requestId} needs an answer to \"{missing.Question}\"";
            }
            // Taken off the list before the write, under the lock: a second answer arriving meanwhile finds nothing to answer.
            _pending.RemoveAt(found);
        }
        try
        {
            await _writes.WaitAsync(cancellationToken);
            try
            {
                await _process.WriteLineAsync(ControlResponseLine(ask, answer), cancellationToken);
            }
            finally
            {
                _writes.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            lock (_lock)
            {
                if (_exitCode is null)
                {
                    _pending.Insert(0, ask);
                }
            }
            return $"the answer to {requestId} could not be written: {ex.Message}";
        }
        var notKept = answer is { Allow: true, KeepRule: { } keep } ? await keep() : null;
        Raise([new StreamSessionChange(StreamChangeKind.Answered, Ask: ask, Outcome: OutcomeOf(ask, answer, notKept))]);
        return null;
    }

    private static string OutcomeOf(PendingAsk ask, AskAnswer answer, string? notKept) =>
        !answer.Allow ? answer.Message is { Length: > 0 } why ? $"denied: {why}" : "denied"
        : ask.IsQuestion ? "answered: " + string.Join("; ", (answer.Answers ?? new Dictionary<string, string>()).Select(a => $"{a.Key} {a.Value}"))
        : notKept is not null ? ChatAnswer.RuleNotKept + notKept
        : answer.RuleWords is { Length: > 0 } rule ? $"always allowed: {rule}" : "allowed";

    /// <summary>
    /// The control response line for <paramref name="ask"/>: <c>allow</c> with the tool's input as it was (a question's gains its
    /// <c>answers</c>), or <c>deny</c> with a message claude is told.
    /// </summary>
    public static string ControlResponseLine(PendingAsk ask, AskAnswer answer)
    {
        JsonObject decision;
        if (answer.Allow)
        {
            var input = JsonNode.Parse(ask.Input.ValueKind == JsonValueKind.Undefined ? "{}" : ask.Input.GetRawText()) as JsonObject ?? new JsonObject();
            if (ask.IsQuestion)
            {
                var answers = new JsonObject();
                foreach (var (question, chosen) in answer.Answers ?? new Dictionary<string, string>())
                {
                    answers[question] = chosen;
                }
                input["answers"] = answers;
            }
            decision = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = input };
        }
        else
        {
            decision = new JsonObject
            {
                ["behavior"] = "deny",
                ["message"] = answer.Message is { Length: > 0 } message ? message : ask.IsQuestion ? "The person declined to answer." : "The person denied this call.",
            };
        }
        return new JsonObject
        {
            ["type"] = "control_response",
            ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = ask.Id, ["response"] = decision },
        }.ToJsonString();
    }

    /// <summary>The user message line for <paramref name="text"/>.</summary>
    public static string UserLine(string text) =>
        new JsonObject { ["type"] = "user", ["message"] = new JsonObject { ["role"] = "user", ["content"] = text } }.ToJsonString();

    /// <summary>The interrupt control request line for request <paramref name="requestId"/>.</summary>
    public static string InterruptLine(string requestId) =>
        new JsonObject { ["type"] = "control_request", ["request_id"] = requestId, ["request"] = new JsonObject { ["subtype"] = "interrupt" } }.ToJsonString();

    private void BeginTurn(DateTimeOffset now, TimeSpan waited, List<StreamSessionChange> changes)
    {
        _working = true;
        // A long reply's room is let go with it.
        _partial = _partial.Capacity > 256 * 1024 ? new System.Text.StringBuilder() : _partial.Clear();
        _partialText = "";
        _doing = null;
        _turnStarted = now;
        _turnWaited = waited;
        _firstWord = null;
        _notTheNodes = false;
        changes.Add(new StreamSessionChange(StreamChangeKind.TurnStarted));
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _process.ReadLineAsync(_stop.Token) is { } line)
            {
                try
                {
                    Handle(line);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log?.Invoke($"stream session: could not handle a line: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log?.Invoke($"stream session: reading its output failed: {ex.Message}");
        }

        int code;
        try
        {
            code = await _process.Exited;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"stream session: its exit could not be read: {ex.Message}");
            code = -1;
        }
        var changes = new List<StreamSessionChange>();
        bool requested;
        lock (_lock)
        {
            requested = _stopping;
            _exitCode = code;
            _working = false;
            _doing = null;
            _running.Clear();
            _queued.Clear();
            _midTurn.Clear();
            _starting = false;
            CallOffAll(changes);
            _shellCalls.Clear();
            changes.Add(new StreamSessionChange(StreamChangeKind.Exited, ExitCode: code, Requested: requested, Error: requested ? null : _process.ErrorTail));
        }
        Raise(changes);
    }

    private void Handle(string line)
    {
        line = line.Trim();
        if (line.Length == 0)
        {
            return;
        }
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            LogOnce("non-json", line);
            return;
        }
        using (doc)
        {
            var root = doc.RootElement;
            var type = Str(root, "type");
            var changes = new List<StreamSessionChange>();
            PendingAsk? arrived = null;
            if (type == "control_request" && AskOf(root, _time.GetUtcNow()) is { } asked)
            {
                // Decided outside the lock: the node's own rules (what only acts inside the plane) answer the safe ones at once.
                if (!asked.IsQuestion && AutoAnswer?.Invoke(asked) is { } auto)
                {
                    _ = Task.Run(() => AnswerAutomaticallyAsync(asked, auto));
                    return;
                }
                arrived = asked;
            }
            lock (_lock)
            {
                var now = _time.GetUtcNow();
                switch (type)
                {
                    case "system" when Str(root, "subtype") == "init":
                        if (Str(root, "model") is { Length: > 0 } model)
                        {
                            _model = model;
                        }
                        // Kept from each init line, replaced whole (a resumed process says it again): null when the line has none (PIL1862).
                        _tools = ToolNames(root);
                        _mcpServers = McpServersOf(root);
                        if (Str(root, "session_id") is { Length: > 0 } id)
                        {
                            _sessionId = id;
                            changes.Add(new StreamSessionChange(StreamChangeKind.Init));
                        }
                        break;
                    case "system" when Str(root, "subtype") == "compact_boundary":
                        // #1413: a /compact ends with this line; its post_tokens is the size left, so the row published at the
                        // end of the turn reads the compacted context, not the one before it. Absent, the reading stays.
                        if (root.TryGetProperty("compact_metadata", out var compact) && compact.ValueKind == JsonValueKind.Object
                            && compact.TryGetProperty("post_tokens", out var post) && post.ValueKind == JsonValueKind.Number
                            && post.TryGetInt64(out var postTokens) && postTokens > 0)
                        {
                            _contextTokens = postTokens;
                        }
                        break;
                    case "stream_event":
                        if (root.TryGetProperty("event", out var ev) && Str(ev, "type") == "content_block_delta"
                            && ev.TryGetProperty("delta", out var delta) && Str(delta, "type") == "text_delta" && Str(delta, "text") is { Length: > 0 } words)
                        {
                            if (!_working)
                            {
                                // Words nobody asked for in this session's view (a turn claude began itself): adopted as a turn.
                                BeginTurn(now, TimeSpan.Zero, changes);
                                _notTheNodes = true;
                            }
                            _firstWord ??= now - _turnStarted;
                            _partial.Append(words);
                            _partialText = null;
                            if (_doing is not null)
                            {
                                _doing = null;
                                changes.Add(new StreamSessionChange(StreamChangeKind.Doing));
                            }
                            changes.Add(new StreamSessionChange(StreamChangeKind.Text));
                        }
                        break;
                    case "assistant":
                        if (!_working && !(root.TryGetProperty("parent_tool_use_id", out var subagent) && subagent.ValueKind == JsonValueKind.String))
                        {
                            // A reply with no turn of the node's before it (partial words off, or none came first): a message typed on the phone,
                            // which reaches the session past the node's stdin. It is a turn all the same, so its result closes it.
                            BeginTurn(now, TimeSpan.Zero, changes);
                            _notTheNodes = true;
                        }
                        if (ContextOf(root) is { } context)
                        {
                            _contextTokens = context;
                        }
                        foreach (var (callId, command) in ShellCalls(root))
                        {
                            _shellCalls[callId] = command;
                        }
                        var doingChanged = false;
                        if (ToolUse(root) is { } doing && doing != _doing)
                        {
                            _doing = doing;
                            doingChanged = true;
                        }
                        foreach (var (callId2, tool, message) in ToolCalls(root))
                        {
                            _calls[callId2] = (tool, message);
                        }
                        foreach (var startedId in ToolUseIds(root))
                        {
                            if (!_running.Contains(startedId))
                            {
                                _running.Add(startedId);
                                doingChanged = true;
                            }
                        }
                        if (doingChanged)
                        {
                            changes.Add(new StreamSessionChange(StreamChangeKind.Doing));
                        }
                        break;
                    case "user":
                        AnsweredInClaude(root, changes);
                        // A tool's answer: the tool has finished, and the model's next step reads what was written meanwhile.
                        var answered = false;
                        foreach (var (answeredId, _) in ToolResults(root))
                        {
                            answered |= _running.Remove(answeredId);
                        }
                        if (_doing is not null || answered)
                        {
                            _doing = null;
                            changes.Add(new StreamSessionChange(StreamChangeKind.Doing));
                        }
                        if (_midTurn.Count > 0 && _working)
                        {
                            _midTurn.Clear();
                            changes.Add(new StreamSessionChange(StreamChangeKind.Queued));
                        }
                        foreach (var (resultId, text) in ToolResults(root))
                        {
                            if (_calls.Remove(resultId, out var call))
                            {
                                changes.Add(new StreamSessionChange(StreamChangeKind.ToolFinished, Outcome: text, Command: call.Message, Tool: call.Tool));
                            }
                            if (_shellCalls.Remove(resultId, out var command) && TranscriptBook.DenialOf(text) is { } refused)
                            {
                                changes.Add(new StreamSessionChange(StreamChangeKind.Refused, Outcome: refused, Command: command));
                            }
                        }
                        break;
                    case "result":
                        // Claude waits on nothing once the turn is over: what was asked and not answered is moot, and no result of a later
                        // turn answers a call of this one.
                        CallOffAll(changes);
                        _calledOff.Clear();
                        _shellCalls.Clear();
                        _calls.Clear();
                        if (_running.Count > 0)
                        {
                            _running.Clear();
                            changes.Add(new StreamSessionChange(StreamChangeKind.Doing));
                        }
                        EndTurn(root, now, changes);
                        break;
                    case "control_request" when arrived is not null:
                        _pending.Add(arrived);
                        changes.Add(new StreamSessionChange(StreamChangeKind.Asked, Ask: arrived));
                        break;
                    case "control_cancel_request":
                        if (Str(root, "request_id") is { } cancelled && _pending.FindIndex(a => a.Id == cancelled) is >= 0 and var at)
                        {
                            if (_pending[at] is { IsQuestion: true, ToolUseId: { } call } question)
                            {
                                _calledOff[call] = question;
                            }
                            changes.Add(new StreamSessionChange(StreamChangeKind.Answered, Ask: _pending[at], Outcome: "cancelled"));
                            _pending.RemoveAt(at);
                        }
                        break;
                    case "control_response" when _remoteRequestId is { } rcId && root.TryGetProperty("response", out var rcAnswer) && Str(rcAnswer, "request_id") == rcId:
                        if (Str(rcAnswer, "subtype") == "success" && rcAnswer.TryGetProperty("response", out var rcBody) && Str(rcBody, "session_url") is { Length: > 0 } url)
                        {
                            _remoteUrl = url;
                            _remoteRefused = null;
                        }
                        else
                        {
                            _remoteRefused = Str(rcAnswer, "error") ?? "no session_url in its answer";
                            _log?.Invoke($"stream session: Remote Control was not given: {_remoteRefused}");
                        }
                        changes.Add(new StreamSessionChange(StreamChangeKind.RemoteControl));
                        break;
                    case "control_response" or "control_request" or "rate_limit_event":
                        break;
                    default:
                        LogOnce(type is null ? "no-type" : Str(root, "subtype") is { } sub ? $"{type}/{sub}" : type, line);
                        break;
                }
            }
            Raise(changes);
        }
    }

    // With the lock held.
    // Under the lock. The result of a question that the node did not answer: the person did, in the Claude app, and the line has their answers. One that the node answered is in neither list, and a line about several
    // calls, or of a subagent, says nothing about whose the answers are.
    private void AnsweredInClaude(JsonElement line, List<StreamSessionChange> changes)
    {
        if (Str(line, "parent_tool_use_id") is not null || ToolResults(line).ToArray() is not [var (call, _)])
        {
            return;
        }
        if (!_calledOff.Remove(call, out var question))
        {
            // Claude did not call it off first.
            if (_pending.FindIndex(a => a.IsQuestion && a.ToolUseId == call) is not (>= 0 and var at))
            {
                return;
            }
            question = _pending[at];
            _pending.RemoveAt(at);
            changes.Add(new StreamSessionChange(StreamChangeKind.Answered, Ask: question, Outcome: "cancelled"));
        }
        if (line.TryGetProperty("tool_use_result", out var result) && result.ValueKind == JsonValueKind.Object && result.TryGetProperty("answers", out var given) && given.ValueKind == JsonValueKind.Object)
        {
            var answers = given.EnumerateObject().Where(a => a.Value.ValueKind == JsonValueKind.String).ToDictionary(a => a.Name, a => a.Value.GetString() ?? "", StringComparer.Ordinal);
            changes.Add(new StreamSessionChange(StreamChangeKind.AnsweredInClaude, Ask: question) { Answers = answers });
        }
    }

    private void CallOffAll(List<StreamSessionChange> changes)
    {
        foreach (var ask in _pending)
        {
            changes.Add(new StreamSessionChange(StreamChangeKind.Answered, Ask: ask, Outcome: "cancelled"));
        }
        _pending.Clear();
    }

    /// <summary>The ask a <c>can_use_tool</c> control request line is; null for any other control request.</summary>
    private static PendingAsk? AskOf(JsonElement line, DateTimeOffset now)
    {
        if (Str(line, "request_id") is not { Length: > 0 } id || !line.TryGetProperty("request", out var request) || Str(request, "subtype") != "can_use_tool"
            || Str(request, "tool_name") is not { Length: > 0 } tool)
        {
            return null;
        }
        var input = request.TryGetProperty("input", out var given) && given.ValueKind == JsonValueKind.Object ? given.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
        return new PendingAsk(id, tool, input, Str(request, "tool_use_id"), now, tool == PendingAsk.QuestionTool ? QuestionsOf(input) : null)
        {
            SuggestedPrefix = tool is "Bash" or "PowerShell" ? PrefixOf(request, tool) : null,
        };
    }

    // The prefix of the first addRules suggestion for the tool whose ruleContent ends in ' *' or ':*' (the dialog writes the first, the docs call them
    // equal). One with a star left in it is a pattern, not the start of a command, so it is no prefix.
    private static string? PrefixOf(JsonElement request, string tool)
    {
        if (!request.TryGetProperty("permission_suggestions", out var suggestions) || suggestions.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        foreach (var suggestion in suggestions.EnumerateArray())
        {
            if (Str(suggestion, "type") != "addRules" || !suggestion.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var rule in rules.EnumerateArray())
            {
                if (Str(rule, "toolName") == tool && Str(rule, "ruleContent") is { } content
                    && (content.EndsWith(" *", StringComparison.Ordinal) || content.EndsWith(":*", StringComparison.Ordinal))
                    && content[..^2].Trim() is { Length: > 0 } prefix && !prefix.Contains('*'))
                {
                    return prefix;
                }
            }
        }
        return null;
    }

    internal static IReadOnlyList<AskQuestion> QuestionsOf(JsonElement input)
    {
        var questions = new List<AskQuestion>();
        if (input.TryGetProperty("questions", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (Str(item, "question") is not { Length: > 0 } text)
                {
                    continue;
                }
                var options = new List<AskOption>();
                if (item.TryGetProperty("options", out var offered) && offered.ValueKind == JsonValueKind.Array)
                {
                    options.AddRange(offered.EnumerateArray().Select(o => Str(o, "label") is { Length: > 0 } label ? new AskOption(label, Str(o, "description")) : null).OfType<AskOption>());
                }
                questions.Add(new AskQuestion(text, Str(item, "header"), item.TryGetProperty("multiSelect", out var multi) && multi.ValueKind == JsonValueKind.True, options));
            }
        }
        return questions;
    }

    // The node's own answer to a safe tool: written without the person, and never listed.
    private async Task AnswerAutomaticallyAsync(PendingAsk ask, AskAnswer answer)
    {
        try
        {
            await _writes.WaitAsync(_stop.Token);
            try
            {
                await _process.WriteLineAsync(ControlResponseLine(ask, answer), _stop.Token);
            }
            finally
            {
                _writes.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            _log?.Invoke($"stream session: the answer to {ask.Tool} ({ask.Id}) could not be written: {ex.Message}");
        }
    }

    private void EndTurn(JsonElement result, DateTimeOffset now, List<StreamSessionChange> changes)
    {
        if (!_working)
        {
            return;
        }
        TimeSpan? reported = result.TryGetProperty("duration_ms", out var ms) && ms.ValueKind == JsonValueKind.Number && ms.TryGetDouble(out var d)
            ? TimeSpan.FromMilliseconds(d)
            : null;
        var isError = result.TryGetProperty("is_error", out var err) && err.ValueKind == JsonValueKind.True;
        var timing = new TurnTiming(_turnStarted, _firstWord, now - _turnStarted, _turnWaited, reported, isError, BrainClient.IsAnswer(PartialTextNow) && BrainClient.ForPerson(PartialTextNow).Length == 0, _turnStop?.By,
            // A standing run's reply that is only the quiet marker (#1858): nothing needed the person.
            Quiet: !isError && StandingJobs.IsQuiet(PartialTextNow), NotTheNodes: _notTheNodes);
        // A stopped turn's mark is kept past the next turn's start; an unstopped turn ending clears it.
        _lastStop = _turnStop;
        _turnStop = null;
        _timings.Enqueue(timing);
        while (_timings.Count > TimingsKept)
        {
            _timings.Dequeue();
        }
        _doing = null;
        if (_midTurn.Count > 0)
        {
            // No step came to read it in the turn: claude takes the next written message now. Its turn begins here.
            var (_, at) = _midTurn[0];
            _midTurn.RemoveAt(0);
            _working = false;
            changes.Add(new StreamSessionChange(StreamChangeKind.TurnEnded, Turn: timing));
            changes.Add(new StreamSessionChange(StreamChangeKind.Queued));
            BeginTurn(now, now - at, changes);
        }
        else
        {
            _working = false;
            changes.Add(new StreamSessionChange(StreamChangeKind.TurnEnded, Turn: timing));
        }
    }

    private void Raise(List<StreamSessionChange> changes)
    {
        if (Changed is not { } handler)
        {
            return;
        }
        foreach (var change in changes)
        {
            try
            {
                handler(change);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"stream session: a change handler failed on {change.Kind}: {ex.Message}");
            }
        }
    }

    private void LogOnce(string kind, string line)
    {
        if (_unknown.Add(kind))
        {
            _log?.Invoke($"stream session: ignored a '{kind}' line: {(line.Length > 200 ? line[..200] + "…" : line)}");
        }
    }

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The context an assistant message of the session itself (not a subagent's) read; null when it carries no usage.</summary>
    private static long? ContextOf(JsonElement assistant)
    {
        if (assistant.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind == JsonValueKind.String
            || !assistant.TryGetProperty("message", out var message) || !message.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        long Count(string name) => usage.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out var v) ? v : 0;
        var total = Count("input_tokens") + Count("cache_creation_input_tokens") + Count("cache_read_input_tokens");
        return total > 0 ? total : null;
    }

    /// <summary>
    /// The shell calls (Bash, PowerShell) of an assistant message of the session itself, by tool_use id, and its calls of pilot's own MCP
    /// tools as the command line they run (<c>mcp__pilot__answer {"card":"c1","choice":"1"}</c> is <c>pilot answer c1 1</c>): a press refused
    /// on either road is the same press.
    /// </summary>
    private static IEnumerable<(string Id, string Command)> ShellCalls(JsonElement assistant)
    {
        if (assistant.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind == JsonValueKind.String
            || !assistant.TryGetProperty("message", out var message) || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }
        foreach (var block in content.EnumerateArray())
        {
            if (Str(block, "type") != "tool_use" || Str(block, "id") is not { } id || Str(block, "name") is not { } name || !block.TryGetProperty("input", out var input))
            {
                continue;
            }
            if (name is "Bash" or "PowerShell" && Str(input, "command") is { Length: > 0 } command)
            {
                yield return (id, command);
            }
            else if (name.StartsWith(PilotMcpTool, StringComparison.Ordinal) && input.ValueKind == JsonValueKind.Object)
            {
                // The tool's name is the command's path joined by '_' (McpServer). Its input is by name, in the model's order, options among the
                // arguments: a card and its choice are put where pilot answer takes them, and an option (why, words, node) is no word of the line.
                var path = name[PilotMcpTool.Length..].Split('_');
                // A value as words, as McpServer.Values reads it: a string is one, an array (pilot answer's choice is Words, a string[] in
                // the schema) is its items, a number or a boolean as JSON writes it.
                static IEnumerable<string> Words(JsonElement v) => v.ValueKind switch
                {
                    JsonValueKind.String => [v.GetString() ?? ""],
                    JsonValueKind.Array => v.EnumerateArray().SelectMany(Words).ToArray(),
                    JsonValueKind.Null or JsonValueKind.Undefined => [],
                    _ => [v.GetRawText()],
                };
                string? Word(string key) => input.TryGetProperty(key, out var v) && string.Join(' ', Words(v)) is { Length: > 0 } words ? words : null;
                string[] given = Word("card") is { } card ? [card, .. Word("choice") is { } choice ? [choice] : Array.Empty<string>()]
                    : [.. input.EnumerateObject().Where(p => !McpOptions.Contains(p.Name) && p.Name != "leg").SelectMany(p => Words(p.Value))];
                // The leg is an option of the CLI (--leg), and the why stays at the end as --why with its words quoted, so a refused call's
                // line carries what RefusedCommand reads back (pilot #1353). Watchtower.Refused reads the line up to its first option.
                string[] options = [.. Word("leg") is { } leg ? ["--leg", leg] : Array.Empty<string>(), .. Word("why") is { } why ? ["--why", QuoteWhy(why)] : Array.Empty<string>()];
                yield return (id, string.Join(' ', ["pilot", .. path, .. given, .. options]));
            }
        }
    }

    private const string PilotMcpTool = "mcp__pilot__";

    // The words in the quote the line's reader (Watchtower.OwnWords, RefusedCommand) keeps whole: one line, in the quote the text does not hold.
    // A text holding both has its double quotes made single, as the line has no escape.
    private static string QuoteWhy(string why)
    {
        why = why.ReplaceLineEndings(" ").Trim();
        return why.Contains('"') && !why.Contains('\'') ? $"'{why}'" : $"\"{why.Replace('"', '\'')}\"";
    }

    // The options pilot's MCP tools take beside their arguments, which name no target and are left out of the line.
    private static readonly HashSet<string> McpOptions = new(StringComparer.Ordinal) { "why", "words", "node", "acting-on", "output-format", "detail" };

    /// <summary>The ids of the tool calls of an assistant message of the session itself; a subagent's message (parent_tool_use_id set) has none of the watchtower's.</summary>
    private static IEnumerable<string> ToolUseIds(JsonElement assistant)
    {
        if (assistant.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind == JsonValueKind.String
            || !assistant.TryGetProperty("message", out var message) || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }
        foreach (var block in content.EnumerateArray())
        {
            if (Str(block, "type") == "tool_use" && Str(block, "id") is { Length: > 0 } id)
            {
                yield return id;
            }
        }
    }

    /// <summary>The tool calls of an assistant message of the session itself: id, tool name and the call's <c>message</c> input when it has one.</summary>
    private static IEnumerable<(string Id, string Tool, string? Message)> ToolCalls(JsonElement assistant)
    {
        if (assistant.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind == JsonValueKind.String
            || !assistant.TryGetProperty("message", out var message) || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }
        foreach (var block in content.EnumerateArray())
        {
            if (Str(block, "type") == "tool_use" && Str(block, "id") is { Length: > 0 } id && Str(block, "name") is { Length: > 0 } name)
            {
                yield return (id, name, block.TryGetProperty("input", out var input) ? Str(input, "message") : null);
            }
        }
    }

    /// <summary>The tool results of a user message, by the tool_use id they answer, as text.</summary>
    private static IEnumerable<(string Id, string Text)> ToolResults(JsonElement user)
    {
        if (!user.TryGetProperty("message", out var message) || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }
        foreach (var block in content.EnumerateArray())
        {
            if (Str(block, "type") == "tool_result" && Str(block, "tool_use_id") is { } id)
            {
                yield return (id, TranscriptBook.ResultText(block).Trim());
            }
        }
    }

    /// <summary>The last tool_use of an assistant message, in plain words; null when it has none.</summary>
    private static string? ToolUse(JsonElement assistant)
    {
        if (!assistant.TryGetProperty("message", out var message) || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        string? doing = null;
        foreach (var block in content.EnumerateArray())
        {
            if (Str(block, "type") == "tool_use" && Str(block, "name") is { } name)
            {
                doing = Describe(name, block.TryGetProperty("input", out var input) ? input : default);
            }
        }
        return doing;
    }

    /// <summary>What a tool call is, in plain words: <c>running pilot status</c>, <c>reading Program.cs</c> (<see cref="ToolCallWords.Doing"/>).</summary>
    public static string Describe(string tool, JsonElement input)
    {
        var (line, full) = TranscriptBook.Asked(input, tool);
        return ToolCallWords.Doing(tool, full ?? line, input.ValueKind == JsonValueKind.Object ? Str(input, "description") : null);
    }

    /// <summary>Ends the process (the exit is then reported as requested) and waits briefly for its output to end.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            if (_stopping)
            {
                return;
            }
            _stopping = true;
        }
        try
        {
            _process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Gone already.
        }
        try
        {
            await _reader.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            await _stop.CancelAsync();
        }
        await _process.DisposeAsync();
        _stop.Dispose();
    }
}

/// <summary><see cref="IStreamProcessLauncher"/> by the claude CLI, windowless, held by Node.Lib's ContainedProcess so the node's end is its end.</summary>
public sealed class ClaudeStreamProcessLauncher : IStreamProcessLauncher
{
    public IStreamProcess Start(IReadOnlyList<string> arguments, string workingFolder)
    {
        var exe = ClaudeCli.FindOnPath() ?? throw new FileNotFoundException("claude is not on PATH");
        // ContainedProcess.Start (Normal priority, DiesWithParent) carries stdin, stdout and stderr as streams, so the plumbing moves over
        // as it is. No Release: a session dies with the node, as it did in the old job.
        var contained = global::Node.Lib.Processes.ContainedProcess.Start(ClaudeCli.StartInfo(exe, arguments, workingFolder), new global::Node.Lib.Processes.ProcessLimits { DiesWithParent = true });
        return new RealStreamProcess(contained);
    }

    private sealed class RealStreamProcess : IStreamProcess
    {
        private readonly System.Diagnostics.Process _process;
        private readonly global::Node.Lib.Processes.ContainedProcess _contained;
        private readonly StreamWriter _stdin;
        private readonly StreamReader _stdout;
        private readonly StreamReader _stderr;
        private readonly Lock _lock = new();
        private readonly Queue<string> _errors = new();
        private readonly Task<int> _exited;

        // Read once: Dispose closes the Process, and the id is asked for after.
        public int Id { get; }

        public RealStreamProcess(global::Node.Lib.Processes.ContainedProcess contained)
        {
            _contained = contained;
            var process = _process = contained.Process;
            Id = process.Id;
            _stdin = new StreamWriter(contained.StandardInput ?? throw new InvalidOperationException("the contained claude process has no redirected standard input"), new System.Text.UTF8Encoding(false));
            _stdout = new StreamReader(contained.StandardOutput ?? throw new InvalidOperationException("the contained claude process has no redirected standard output"), System.Text.Encoding.UTF8);
            _stderr = new StreamReader(contained.StandardError ?? throw new InvalidOperationException("the contained claude process has no redirected standard error"), System.Text.Encoding.UTF8);
            // Standard error is drained, or a chatty claude would block on a full pipe; the last lines are kept for an exit report.
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await _stderr.ReadLineAsync() is { } line)
                    {
                        lock (_lock)
                        {
                            _errors.Enqueue(line);
                            while (_errors.Count > 10)
                            {
                                _errors.Dequeue();
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                }
            });
            // Not process.WaitForExitAsync: on Windows it races ContainedProcess's own exit watchers for the Exited event, and a lost handler
            // would leave the session's end unseen for good (#1511). The wait is registered here, before the constructor returns.
            var exit = ProcessContainment.WaitForExitAsync(process, CancellationToken.None);
            _exited = Task.Run(async () =>
            {
                await exit;
                return process.ExitCode;
            });
        }

        public async Task WriteLineAsync(string line, CancellationToken cancellationToken)
        {
            await _stdin.WriteLineAsync(line.AsMemory(), cancellationToken);
            await _stdin.FlushAsync(cancellationToken);
        }

        public async Task<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await _stdout.ReadLineAsync(cancellationToken);

        public Task<int> Exited => _exited;

        public string ErrorTail
        {
            get
            {
                lock (_lock)
                {
                    return string.Join('\n', _errors);
                }
            }
        }

        public void Kill() => _process.Kill(entireProcessTree: true);

        public ValueTask DisposeAsync()
        {
            _contained.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
