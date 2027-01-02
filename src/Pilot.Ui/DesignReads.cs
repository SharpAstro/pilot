using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// What the Designs page reads from the fleet: this window's node's list through the <c>designs</c> command and every other node's the same way, each on its own (PIL1164), and an
/// open design through <c>design-show</c>; another node's design is played from files that node sent (<c>design-files</c>) into a cache, never from a path it named. A read runs on
/// the pool, is kept for <see cref="Every"/> and asked for again once older, as <see cref="SpendReads"/> is, so a slow or dead node delays nobody. Every request of an open design goes
/// to the node it belongs to.
/// A redraw means the read that asked for it is over: its time is stamped and its busy flag cleared first, so the next ask, forced or not, is free to run.
/// </summary>
internal sealed class DesignReads(NodeClient? client, string who, Action redraw)
{
    /// <summary>How a command goes to a node.</summary>
    internal delegate Task<ResponseEnvelope<CommandResult>> Sender(CommandRequest command, CancellationToken cancellationToken);

    /// <summary>
    /// How a command goes to this window's node: the client's <see cref="NodeClient.SendAsync"/>, or what a test puts in its place to see the requests the
    /// page's chat, typing and buttons make without a node, as <see cref="NodeClient"/> is a socket (#1158 R1.10, #1170 R1.3).
    /// </summary>
    internal Func<CommandRequest, CancellationToken, Task<ResponseEnvelope<CommandResult>>> Send { get; init; } =
        (command, cancellationToken) => client is not null ? client.SendAsync(command, cancellationToken) : throw new InvalidOperationException("no node to send to");

    /// <summary>The window's node selection: which nodes there are (this window's first) and which are away since when. Without one, this window's node is the only one.</summary>
    internal NodeFilter? Filter { get; init; }

    /// <summary>The clients of the other nodes: a command on another node needs a held grant, and one that refuses it is noted.</summary>
    internal FleetClients? Clients { get; init; }

    /// <summary>Where another node's designs are kept once fetched; without one another node's design cannot be opened.</summary>
    internal DesignFileCache? Cache { get; init; }

    /// <summary>The clock the <see cref="Every"/> of each read counts on.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>How a command goes to another node: null when there is no way (no grant). Defaults to <see cref="Clients"/>; a test puts fake nodes here.</summary>
    internal Func<NodeMark, Sender?>? SenderFor { get; init; }

    public static readonly TimeSpan Every = TimeSpan.FromSeconds(15);

    private DesignRow[]? _rows;
    private DateTimeOffset _rowsAt;
    private int _rowsBusy;

    // One per other node: its own pace and busy flag, and what it last said, one immutable value swapped whole.
    private sealed class Slot
    {
        public DateTimeOffset At;
        public int Busy;
        public NodeDesigns? Said;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    // Goes up whenever any node's answer is swapped, so the screen made from them is made again.
    private int _fleetVersion;

    private DesignPage? _page;
    private string? _pageId;
    private int? _pageVersion;
    private DateTimeOffset _pageAt;
    private int _pageBusy;

    /// <summary>The page as last read for the design and version asked for; null before the first answer or when none is open.</summary>
    public DesignPage? Page => Volatile.Read(ref _page);

    // The screen last made, kept while what it is made from (the rows read, every node's answer, the node pick, the source, the time, the open page) stands: the same reference
    // back on an unchanged frame, so PilotChrome's event watch compares by reference and walks nothing (#193).
    private DesignsScreen? _screen;
    private DesignPage? _screenPage;
    private string? _screenFleet;

    private IReadOnlyList<NodeMark> Nodes => Filter?.Choices ?? [];

    private Slot SlotOf(NodeMark node) => _slots.GetOrAdd(node.Key, _ => new Slot());

    /// <summary>The screen as last read; null before the node's first answer. The same instance while the rows, source, time and open page are the same.</summary>
    public DesignsScreen? Screen(string source, DateTimeOffset at, string? open)
    {
        if (Volatile.Read(ref _rows) is not { } rows)
        {
            return null;
        }
        var page = open is not null && Page is { } p && p.Is(open) ? p : null;
        var fleet = FleetSignature();
        if (_screen is { } kept && ReferenceEquals(kept.Rows, rows) && ReferenceEquals(_screenPage, page) && kept.Source == source && kept.AsOf == at && _screenFleet == fleet)
        {
            return kept;
        }
        _screenPage = page;
        _screenFleet = fleet;
        var (lines, notes) = Fleet(rows);
        return _screen = new DesignsScreen(rows, source, at, page) { Lines = lines, Notes = notes };
    }

    // What the merged list depends on besides this node's rows: the nodes there are, which are down, which are shown, and every node's last answer.
    private string FleetSignature()
    {
        if (Filter is not { } filter)
        {
            return "";
        }
        var text = new System.Text.StringBuilder().Append(Volatile.Read(ref _fleetVersion));
        foreach (var node in filter.Choices)
        {
            text.Append('|').Append(node.Key).Append(filter.Shows(node) ? "+" : "-");
            if (filter.Down.TryGetValue(node.Key, out var since))
            {
                text.Append("down").Append(since?.UtcTicks);
            }
        }
        return text.ToString();
    }

    // The merged lines and what could not be read: the nodes the window shows, this one first, each with what it last said; a node down keeps its rows, marked away since.
    private (IReadOnlyList<DesignLine> Lines, IReadOnlyList<DesignNodeNote> Notes) Fleet(DesignRow[] hereRows)
    {
        var choices = Nodes;
        if (choices.Count < 2 || Filter is not { } filter)
        {
            return ([.. hereRows.Select(r => new DesignLine(r, null))], []);
        }
        List<(NodeMark Mark, NodeMark? Shown, NodeDesigns Said)> shown = [];
        List<DesignNodeNote> notes = [];
        foreach (var node in choices.Where(filter.Shows))
        {
            if (node.Here)
            {
                shown.Add((node, node, new NodeDesigns(hereRows, null, null)));
                continue;
            }
            var said = _slots.TryGetValue(node.Key, out var slot) ? Volatile.Read(ref slot.Said) : null;
            said ??= new NodeDesigns(null, $"{node.Name}'s designs have not been read since this window opened", null);
            if (filter.Down.TryGetValue(node.Key, out var since))
            {
                said = said with { Reason = $"{node.Name} is not answering; its designs are as last read", Since = since ?? said.Since };
            }
            shown.Add((node, node, said));
            if (said.Reason is { } why)
            {
                notes.Add(new DesignNodeNote(node, why, said.Since));
            }
        }
        return (DesignFleet.Merge(shown), notes);
    }

    /// <summary>The designs this window's node lists, read once; null when it did not answer with a list. A capture reads this as the window's pool read does.</summary>
    public async Task<DesignRow[]?> ListAsync(CancellationToken cancellationToken)
    {
        var answer = await Send(new CommandRequest { Verb = Verbs.Designs, Target = Verbs.NodeTarget, Who = who }, cancellationToken).ConfigureAwait(false);
        return answer is { Success: true, Response: { Ok: true, Designs: { } list } } ? list.Rows : null;
    }

    /// <summary>How a command goes to <paramref name="node"/>: this window's own for its node, else the way <see cref="SenderFor"/> or <see cref="Clients"/> gives; null with no grant.</summary>
    private Func<CommandRequest, CancellationToken, Task<ResponseEnvelope<CommandResult>>>? SenderOf(NodeMark? node)
    {
        if (node is null or { Here: true })
        {
            return Send;
        }
        if (SenderFor is { } given)
        {
            return given(node) is { } sender ? sender.Invoke : null;
        }
        return Clients?.For(node) is { } remote ? remote.SendAsync : null;
    }

    // The node and the design's own id a key names: another node's keys begin with the node's key; anything else is this window's.
    private (NodeMark? Node, string Id) Route(string key)
    {
        foreach (var node in Nodes.Where(n => !n.Here))
        {
            if (key.StartsWith(node.Key + "/", StringComparison.Ordinal))
            {
                return (node, key[(node.Key.Length + 1)..]);
            }
        }
        return Page is { Node: { Here: false } owner } page && page.Key == key ? (owner, page.Detail.Row.Id) : (null, key);
    }

    // Sends a command for the design a key names to the node that owns it. A refusal of the grant is noted. Throws when there is no way to that node (no grant).
    private async Task<ResponseEnvelope<CommandResult>> ToOwnerAsync(string key, string verb, string[] args, CancellationToken cancellationToken)
    {
        var (node, id) = Route(key);
        var answer = await ToAsync(node, new CommandRequest { Verb = verb, Target = Verbs.DesignTarget(id), Args = args, Who = who }, cancellationToken).ConfigureAwait(false);
        return answer;
    }

    private async Task<ResponseEnvelope<CommandResult>> ToAsync(NodeMark? node, CommandRequest command, CancellationToken cancellationToken)
    {
        var sender = SenderOf(node) ?? throw new InvalidOperationException(FleetClients.WatchOnly(node));
        var answer = await sender(command, cancellationToken).ConfigureAwait(false);
        Clients?.NoteRefusal(node, answer);
        return answer;
    }

    /// <summary>Design <paramref name="key"/>'s page at <paramref name="version"/> (null: the current one), read once; null when the node did not answer with the design.</summary>
    public async Task<DesignPage?> PageAsync(string key, int? version, CancellationToken cancellationToken)
    {
        var (node, id) = Route(key);
        var answer = await ToAsync(node, new CommandRequest { Verb = Verbs.DesignShow, Target = Verbs.DesignTarget(id), Who = who }, cancellationToken).ConfigureAwait(false);
        if (answer is not { Success: true, Response: { Ok: true, Design: { } design } })
        {
            return null;
        }
        if (node is not { Here: false })
        {
            return DesignPages.Load(design, version);
        }
        return await RemotePageAsync(node, design, version, cancellationToken).ConfigureAwait(false);
    }

    // Another node's design: its record from design-show, its files from design-files into the cache, and the page read from the cache's folders, never from a path the node named.
    private async Task<DesignPage> RemotePageAsync(NodeMark node, DesignDetail design, int? version, CancellationToken cancellationToken)
    {
        var id = design.Row.Id;
        if (Cache is not { } cache)
        {
            return new DesignPage(design with { Folder = null, DraftFolder = null, CurrentFolder = null }, null, null, null, [], $"{node.Name}'s design cannot be opened here: this window keeps no cache for it") { Node = node };
        }
        var local = cache.Localise(node, design);
        var number = version ?? design.Row.Current;
        var tooOld = false;
        async Task<(DesignFileSet? Set, string? Error)> Fetch(string[] args, CancellationToken ct)
        {
            var reply = await ToAsync(node, new CommandRequest { Verb = Verbs.DesignFiles, Target = Verbs.DesignTarget(id), Args = args, Who = who }, ct).ConfigureAwait(false);
            if (reply is { Success: true, Response: { Ok: true, DesignFiles: { } set } })
            {
                return (set, null);
            }
            var error = reply.Response?.Error is { Length: > 0 } said ? said : reply.Error;
            tooOld |= DesignNodeReads.UnknownVerb(error);
            return (null, error);
        }
        if (number is { } n)
        {
            if (await cache.EnsureVersionAsync(node, id, n, Fetch, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                return new DesignPage(local, n, null, null, [], tooOld ? DesignNodeReads.TooOld(node) : problem) { Node = node };
            }
            if (n == design.Row.Current)
            {
                await cache.SyncDraftAsync(node, id, Fetch, cancellationToken).ConfigureAwait(false);
            }
        }
        return DesignPages.Load(local, version) with { Node = node };
    }

    /// <summary>Reads the list of this window's node, and of every other node on its own, unless that was done less than <see cref="Every"/> ago.</summary>
    public void AskList(bool force = false)
    {
        foreach (var node in Nodes.Where(n => !n.Here))
        {
            AskNode(node, force);
        }
        if (!force && Time.GetUtcNow() - _rowsAt < Every || Interlocked.Exchange(ref _rowsBusy, 1) == 1)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            var swapped = false;
            try
            {
                if (await ListAsync(CancellationToken.None).ConfigureAwait(false) is { } rows)
                {
                    Volatile.Write(ref _rows, rows);
                    swapped = true;
                }
            }
            catch (Exception)
            {
                // The node did not answer: the page keeps the list it had and asks again after Every.
            }
            finally
            {
                _rowsAt = Time.GetUtcNow();
                Volatile.Write(ref _rowsBusy, 0);
            }
            if (swapped)
            {
                redraw();
            }
        });
    }

    // One other node's list, on the pool with its own pace and busy flag: a node that is slow or dead keeps its last rows and delays nobody.
    private void AskNode(NodeMark node, bool force)
    {
        var slot = SlotOf(node);
        if (!force && Time.GetUtcNow() - slot.At < Every || Interlocked.Exchange(ref slot.Busy, 1) == 1)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            var swapped = false;
            try
            {
                var said = await ReadNodeAsync(node, Volatile.Read(ref slot.Said), CancellationToken.None).ConfigureAwait(false);
                Volatile.Write(ref slot.Said, said);
                Interlocked.Increment(ref _fleetVersion);
                swapped = true;
            }
            catch (Exception)
            {
                // Said as a reason by ReadNodeAsync; anything else leaves the last answer.
            }
            finally
            {
                slot.At = Time.GetUtcNow();
                Volatile.Write(ref slot.Busy, 0);
            }
            if (swapped)
            {
                redraw();
            }
        });
    }

    /// <summary>What <paramref name="node"/> says of its designs now: its list, or why not, keeping the rows <paramref name="last"/> had (a node not answering is marked away since it first failed).</summary>
    internal async Task<NodeDesigns> ReadNodeAsync(NodeMark node, NodeDesigns? last, CancellationToken cancellationToken)
    {
        var keep = last?.Rows;
        var sender = SenderOf(node);
        if (sender is null)
        {
            return new NodeDesigns(keep, DesignNodeReads.NoGrant(node), null);
        }
        if (node.Remote)
        {
            return new NodeDesigns(keep, DesignNodeReads.NotRemotely(node), null);
        }
        ResponseEnvelope<CommandResult> answer;
        try
        {
            answer = await sender(new CommandRequest { Verb = Verbs.Designs, Target = Verbs.NodeTarget, Who = who }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new NodeDesigns(keep, DesignNodeReads.NotAnswering(node, e.Message), last?.Since ?? Time.GetUtcNow());
        }
        if (answer is { Success: true, Response: { Ok: true, Designs: { } list } })
        {
            return new NodeDesigns(list.Rows, null, null);
        }
        if (Clients?.NoteRefusal(node, answer) == true || answer is { StatusCode: 401 or 403 })
        {
            return new NodeDesigns(keep, DesignNodeReads.Refused(node), null);
        }
        var error = answer.Response?.Error is { Length: > 0 } said ? said : answer.Error;
        return DesignNodeReads.UnknownVerb(error)
            ? new NodeDesigns(keep, DesignNodeReads.TooOld(node), null)
            : new NodeDesigns(keep, DesignNodeReads.NotAnswering(node, error), last?.Since ?? Time.GetUtcNow());
    }

    /// <summary>
    /// Sends <c>design-new</c> with <paramref name="brief"/> to the node the page reads (what <c>pilot design new</c> does) and says the made design's id, or
    /// the node's refusal. The list is read again at once so the new design is on it.
    /// </summary>
    public async Task<(string? Id, string? Error)> StartAsync(string brief, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await Send(new CommandRequest { Verb = Verbs.DesignNew, Target = Verbs.NodeTarget, Args = ["", "", brief], Who = who }, cancellationToken).ConfigureAwait(false);
            if (answer.Response is { Ok: true, Made: { Length: > 0 } id })
            {
                AskList(force: true);
                return (id, null);
            }
            return (null, answer.Response?.Error ?? answer.Error ?? "the node did not answer");
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (null, e.Message);
        }
    }

    /// <summary>
    /// Sends <c>design-from-idea</c> for <paramref name="idea"/> to the node the page reads (what <c>pilot idea I&lt;n&gt; design start</c> does) and says the made design's
    /// id, or the node's refusal. The list is read again at once so the design is on it.
    /// </summary>
    public async Task<(string? Id, string? Error)> StartFromIdeaAsync(IdeaRow idea, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await Send(new CommandRequest { Verb = Verbs.DesignFromIdea, Target = IdeaIds.Target(idea.Repo, idea.Number), Who = who }, cancellationToken).ConfigureAwait(false);
            if (answer.Response is { Ok: true, Made: { Length: > 0 } id })
            {
                AskList(force: true);
                return (id, null);
            }
            return (null, answer.Response?.Error ?? answer.Error ?? "the node did not answer");
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (null, e.Message);
        }
    }

    /// <summary>
    /// Sends <c>design-build</c> for version <paramref name="version"/> of design <paramref name="id"/> (what <c>pilot design build</c> does), with the repo and the
    /// milestone when the page asked for them, and says the made flight's code, or the node's refusal.
    /// </summary>
    public async Task<(string? Flight, string? Error)> BuildAsync(string id, int version, string? repo, string? milestone, CancellationToken cancellationToken)
    {
        try
        {
            var args = new[] { version.ToString(System.Globalization.CultureInfo.InvariantCulture), repo ?? "", milestone ?? "" };
            var answer = await ToOwnerAsync(id, Verbs.DesignBuild, args, cancellationToken).ConfigureAwait(false);
            if (answer.Response is { Ok: true, Made: { Length: > 0 } code })
            {
                AskDesign(id, version, force: true);
                return (code, null);
            }
            return (null, answer.Response?.Error ?? answer.Error ?? "the node did not answer");
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (null, e.Message);
        }
    }

    /// <summary>The flights built from version <paramref name="version"/> of design <paramref name="id"/> among <paramref name="flights"/>, oldest first: the snapshot's <c>FromDesign</c> and <c>FromDesignVersion</c>.</summary>
    public static FlightRow[] BuiltOf(IEnumerable<FlightRow>? flights, string id, int version) =>
        [.. (flights ?? []).Where(f => f.Designs.Any(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase) && d.Version == version)).OrderBy(f => f.CreatedAt)];

    /// <summary>The flights built from version <paramref name="version"/> of <paramref name="design"/>: a flight's record names the design by its local key or, from a build after #1502, its repo-relative id, and both find it.</summary>
    public static FlightRow[] BuiltOf(IEnumerable<FlightRow>? flights, DesignRow design, int version) => BuiltOf(flights, design, version, null);

    /// <summary>
    /// The same for the design as <paramref name="node"/> holds it (null: this window's). The flights are this window's node's, so a local key in a flight's record names a design of
    /// this node only; a repo-relative id names it on any (<see cref="DesignMatch"/>).
    /// </summary>
    public static FlightRow[] BuiltOf(IEnumerable<FlightRow>? flights, DesignRow design, int version, NodeMark? node)
    {
        var line = new DesignLine(design, node);
        return [.. (flights ?? []).Where(f => f.Designs.Any(d => DesignMatch.Names(line, d.Id, null) && d.Version == version)).OrderBy(f => f.CreatedAt)];
    }

    /// <summary>
    /// Reads design <paramref name="id"/>'s chat after entry <paramref name="after"/> (all of it for a negative one): the node's <c>design-chat</c>, which the chat
    /// on the design's page follows at the Chat page's pace, asking only for what came after its last index. A refusal or a silent node throws, which the chat
    /// shows as its problem and tries again at its next look.
    /// </summary>
    public async Task<ChatPage> ChatAsync(string id, int after, CancellationToken cancellationToken)
    {
        var answer = await ToOwnerAsync(id, Verbs.DesignChat, after >= 0 ? [after.ToString(System.Globalization.CultureInfo.InvariantCulture)] : [], cancellationToken).ConfigureAwait(false);
        if (answer is { Success: true, Response: { Ok: true, DesignChat: { } page } })
        {
            return page;
        }
        throw new InvalidOperationException(answer.Response?.Error ?? answer.Error ?? "the node did not send the design's chat");
    }

    /// <summary>
    /// Hands the page's chat what it reads and sends (PIL1151): the open design's feed through <see cref="ChatAsync"/>, and what is typed (with a pasted picture)
    /// through <see cref="SayAsync"/>. One wiring for the window and the terminal.
    /// </summary>
    internal void Follow<TSurface>(DesignsView<TSurface> designs, Action<Func<Task>, string>? track, Action redraw)
    {
        var chat = designs.Chat;
        chat.Load = (after, ct) => designs.OpenId is { } id ? ChatAsync(id, after, ct) : throw new InvalidOperationException("no design is open");
        // A message for a design whose node is away is refused here with the reason, never sent to this node or queued for later.
        chat.OnSend = text => designs.AwayWhy is { } away ? Task.FromResult<string?>(away) : designs.OpenId is { } id ? SayAsync(id, text, null, CancellationToken.None) : Task.FromResult<string?>("no design is open");
        chat.OnSendWithPicture = (text, picture) => designs.AwayWhy is { } away ? Task.FromResult<string?>(away) : designs.OpenId is { } id ? SayAsync(id, text, picture, CancellationToken.None) : Task.FromResult<string?>("no design is open");
        chat.Track = track;
        chat.Changed = redraw;
        // Build a version (PIL1153): design-build for it, the answer shown on the page at the next frame.
        designs.OnBuild = (id, version, repo, milestone) => _ = Task.Run(async () =>
        {
            var (flight, error) = await BuildAsync(id, version, repo, milestone, CancellationToken.None).ConfigureAwait(false);
            designs.Built(id, version, flight, error);
            redraw();
        });
        // Typing into the design (PIL1171): design-edit, design-publish as the owner, design-discard; the page is read again at once so the draft shows.
        designs.OnEdit = (id, part, cell, text, heading) => _ = Task.Run(async () =>
        {
            designs.Typed(await TypeAsync(Verbs.DesignEdit, id, heading is null ? [part, cell, text] : [part, cell, text, heading], CancellationToken.None).ConfigureAwait(false));
            redraw();
        });
        designs.OnPublishTyped = (id, why, pending) => _ = Task.Run(async () =>
        {
            string? error = null;
            if (pending is { } p)
            {
                error = await TypeAsync(Verbs.DesignEdit, id, [p.Part, p.Cell, p.Text], CancellationToken.None).ConfigureAwait(false);
            }
            error ??= await TypeAsync(Verbs.DesignPublish, id, [why, "owner"], CancellationToken.None).ConfigureAwait(false);
            designs.Typed(error);
            redraw();
        });
        designs.OnGitHub = (id, action, key) => _ = Task.Run(async () =>
        {
            designs.Typed(await TypeAsync(Verbs.DesignGitHub, id, [action, key], CancellationToken.None).ConfigureAwait(false));
            redraw();
        });
        designs.OnLinkIssue = (id, reference) => _ = Task.Run(async () =>
        {
            designs.Typed(await TypeAsync(Verbs.DesignIssue, id, [reference], CancellationToken.None).ConfigureAwait(false));
            redraw();
        });
        designs.OnLinkIdea = (id, idea, link) => _ = Task.Run(async () =>
        {
            designs.Typed(await TypeAsync(link ? Verbs.DesignLink : Verbs.DesignUnlink, id, [idea], CancellationToken.None).ConfigureAwait(false));
            redraw();
        });
        designs.OnDiscard = id => _ = Task.Run(async () =>
        {
            designs.Typed(await TypeAsync(Verbs.DesignDiscard, id, [], CancellationToken.None).ConfigureAwait(false));
            redraw();
        });
        // Start its design on a waiting idea (PIL1152): the same wiring in both hosts; the made design's page opens at the next frame.
        designs.OnStartIdea = (idea, node) => _ = Task.Run(async () =>
        {
            var (id, error) = await StartFromIdeaAsync(idea, CancellationToken.None).ConfigureAwait(false);
            if (id is not null)
            {
                designs.StartedFromIdea(idea.Qualified, id);
            }
            else
            {
                designs.StartFailedFromIdea(idea.Qualified, error ?? "the node refused");
            }
            redraw();
        });
    }

    /// <summary>
    /// Says <paramref name="text"/> in design <paramref name="id"/>'s chat (what <c>pilot design say</c> does), with a picture when there is one: null when the node took
    /// it, else what it said in refusing it.
    /// </summary>
    public async Task<string?> SayAsync(string id, string text, (string Name, byte[] Bytes)? picture, CancellationToken cancellationToken)
    {
        try
        {
            string[] args = picture is { } p ? [text, p.Name, Convert.ToBase64String(p.Bytes)] : [text];
            var answer = await ToOwnerAsync(id, Verbs.DesignSay, args, cancellationToken).ConfigureAwait(false);
            return answer.Response is { Ok: true } ? null : answer.Response?.Error ?? answer.Error ?? "the node did not answer";
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return e.Message;
        }
    }

    /// <summary>Sends a typing verb (<c>design-edit</c>, <c>design-publish</c> as the owner, <c>design-discard</c>) for design <paramref name="id"/>: null when the node took it, else what it said in refusing it. The page is read again after.</summary>
    public async Task<string?> TypeAsync(string verb, string id, string[] args, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await ToOwnerAsync(id, verb, args, cancellationToken).ConfigureAwait(false);
            AskDesign(id, null, force: true);
            return answer.Response is { Ok: true } ? null : answer.Response?.Error ?? answer.Error ?? "the node did not answer";
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return e.Message;
        }
    }

    /// <summary>Reads design <paramref name="id"/> and its version <paramref name="version"/> (null: the current one), unless that was done less than <see cref="Every"/> ago.</summary>
    public void AskDesign(string id, int? version, bool force = false)
    {
        if (!force && _pageId == id && _pageVersion == version && Time.GetUtcNow() - _pageAt < Every || Interlocked.Exchange(ref _pageBusy, 1) == 1)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            var swapped = false;
            try
            {
                if (await PageAsync(id, version, CancellationToken.None).ConfigureAwait(false) is { } page)
                {
                    Volatile.Write(ref _page, page);
                    _pageId = id;
                    _pageVersion = version;
                    swapped = true;
                }
            }
            catch (Exception)
            {
                // The node did not answer: the page keeps what it had.
            }
            finally
            {
                _pageAt = Time.GetUtcNow();
                Volatile.Write(ref _pageBusy, 0);
            }
            if (swapped)
            {
                redraw();
            }
        });
    }
}

/// <summary>The words of what could not be read of another node's designs: each names the node and says what to do.</summary>
internal static class DesignNodeReads
{
    public static string NoGrant(NodeMark node) => $"{node.Name} is not paired with this machine: pair with {node.Name} to read its designs";

    public static string Refused(NodeMark node) => $"{node.Name} no longer lets this machine in: pair with {node.Name} again to read its designs";

    public static string TooOld(NodeMark node) => $"{node.Name} has to be updated: it does not know this command of designs";

    public static string NotRemotely(NodeMark node) => $"{node.Name} is connected remotely, and shows its designs only on the same network";

    public static string NotAnswering(NodeMark node, string? why) => $"{node.Name} did not answer{(string.IsNullOrWhiteSpace(why) ? "" : $": {why}")}";

    /// <summary>Whether a node's refusal says it does not know the verb: an older node.</summary>
    public static bool UnknownVerb(string? error) =>
        error is { Length: > 0 } && (error.Contains("not a command", StringComparison.OrdinalIgnoreCase)
            || error.Contains("verb", StringComparison.OrdinalIgnoreCase) && (error.Contains("unknown", StringComparison.OrdinalIgnoreCase) || error.Contains("unsupported", StringComparison.OrdinalIgnoreCase) || error.Contains("no such", StringComparison.OrdinalIgnoreCase)));
}
