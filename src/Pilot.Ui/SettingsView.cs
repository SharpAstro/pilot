using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The Settings page: the setup checklist (what it takes for this machine's node to be part of the fleet, each item with
/// the fix the node can make) above the node's settings (on the LAN, its prefix, repo roots, the update channel and
/// policy, jobs). The settings are read from the node's settings route while the page is shown and are drawn as soon as they
/// come; the setup checks run programs, so they are read on their own task from their own route and each row says
/// "checking…" until they answer, then how old they are. A button or a field's Enter is one verb on the node
/// (<c>setup node</c>, <c>set node</c>); the control shows it is working until the node answers, and a changed setting is
/// shown from the answer's row, never from the click and with no second read. This machine's node only: a node on the LAN
/// does not show its settings to another machine, so the title names this node's owner, the top bar offers no node pills, and
/// a line under the bar says another node's settings are changed on that machine. Generic over the surface, as the other pages are.
/// </summary>
internal sealed partial class SettingsView<TSurface>(Renderer<TSurface> renderer) : PilotWidgetBase<TSurface>(renderer)
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    // The checks are read quietly this often while shown (the node re-measures once its cache is 10 s old); their age is shown meanwhile.
    private static readonly TimeSpan ChecksEvery = TimeSpan.FromSeconds(30);

    // The sign-in's check alone is read this often while its code waits for the person, who looks here for what came of it.
    private static readonly TimeSpan CodeEvery = TimeSpan.FromSeconds(2);

    // The node's repos change rarely (a clone is added): read on the first show, and again this often while shown.
    private static readonly TimeSpan ReposEvery = TimeSpan.FromSeconds(60);

    // A measurement older than this is marked stale rather than shown as current.
    private static readonly TimeSpan ChecksStale = TimeSpan.FromSeconds(90);

    // The page stops reading once it has not been drawn for this long: it is not shown.
    private static readonly TimeSpan Unseen = TimeSpan.FromSeconds(3);

    private const float Gutter = 16f;
    private const float StripeWidth = 4f;
    private const float RowHeight = 54f;
    private const float TitleHeight = 22f;
    private const float TitleWidth = 230f;

    // What a row's sentence leaves for the buttons beside it before it goes on a line of its own.
    private const float FixWidth = 200f;

    private static RGBAColor32 Ground => Palette.Current.Ground;
    private static RGBAColor32 HeaderBg => Palette.Current.HeaderBg;
    private static RGBAColor32 RowAltBg => Palette.Current.RowAltBg;
    private static RGBAColor32 Bright => Palette.Current.Bright;
    private static RGBAColor32 Body => Palette.Current.Body;
    private static RGBAColor32 Dim => Palette.Current.Dim;
    private static RGBAColor32 Faint => Palette.Current.Faint;
    private static RGBAColor32 Ok => Palette.Current.Flying;
    private static RGBAColor32 Todo => Palette.Current.Held;
    private static RGBAColor32 Optional => Palette.Current.Away;
    private static RGBAColor32 Neutral => UiThemes.NeutralNow.Bg;
    private static RGBAColor32 NeutralHover => UiThemes.NeutralNow.Hover;
    private static RGBAColor32 Chosen => Palette.Current.Chosen;
    private static RGBAColor32 FieldBg => Palette.Current.MenuBg;

    private ListScrollController _scroll = new() { Mode = ScrollBarMode.Interactive };


    /// <summary>The lists this page scrolls, whose scroll bars <see cref="PilotWidgetBase{TSurface}.WithoutScrollBars"/> takes away.</summary>

    protected override IEnumerable<ListScrollController> PageScrolls => [_scroll, _jumpScroll, _auditScroll];
    private readonly Dictionary<string, TextInputState> _fields = new(StringComparer.Ordinal);

    /// <summary>The text box of the setting <paramref name="key"/> once drawn, for a test.</summary>
    internal TextInputState? FieldOf(string key) => _fields.GetValueOrDefault(key);
    // What the page has read, as one immutable record swapped whole: reads land on the pool, the render thread draws what
    // it finds, and neither waits on the other.
    // Checks: what the node last measured (null until it first answers); Checking: a read the person is waiting on is out
    // (the first, a refresh, or the one after a fix), so the rows say so; the controls pressed and not yet answered are <see cref="Presses"/>'s.
    // Repos: the node's tracked repos the list pickers offer (null until read); ReposProblem: why they could not be read.
    // ChecksTicket: the ticket of the checks read shown, so a slower, older read cannot put its answer over a newer one.
    private sealed record Seen(SettingsPage? Page, SetupChecks? Checks, bool Checking, string? ChecksProblem, GrantInfo[] Given, Pilot.Contracts.HeldGrant[] Held, string? Problem, RepoInfo[]? Repos = null, string? ReposProblem = null, long ChecksTicket = 0, SetupCheck? SignIn = null, long SignInTicket = 0);

    private Seen _read = new(null, null, false, null, [], [], null);
    private CancellationTokenSource? _reading;
    private CancellationTokenSource? _readingChecks;
    private CancellationTokenSource? _readingRepos;
    private CancellationTokenSource? _readingCode;

    // A list picker's own state, which is the person's choice and not a setting's value: the repo picked (and the tracker for
    // repo-trackers) before Add sends it, and the list whose repo choices are open. A choice goes once the node has taken it.
    // Swapped whole like Seen, so the render thread and a click never wait on each other.
    private sealed record Choice(System.Collections.Immutable.ImmutableDictionary<string, string> Picked, System.Collections.Immutable.ImmutableDictionary<string, string> Tracker, string? Opened);

    private Choice _choice = new(System.Collections.Immutable.ImmutableDictionary<string, string>.Empty, System.Collections.Immutable.ImmutableDictionary<string, string>.Empty, null);
    private DateTimeOffset _drawnAt;

    // Counts the settings a reply swapped in, so a read that began before one does not put the old row back.
    private long _swaps;
    // Orders the checks reads: each takes a ticket, and an answer older than the one in Seen.ChecksTicket is dropped;
    // _waited counts the reads someone waits on.
    private long _ticket;
    private int _waited;

    /// <summary>Reads the node's settings page (its settings alone, which the node answers at once); null where there is no node to read (a snapshot file).</summary>
    public Func<CancellationToken, Task<SettingsPage>>? Load { get; set; }

    /// <summary>Reads the setup checks on their own (<c>true</c> asks the node to measure them again); null where there is no node to read.</summary>
    public Func<bool, CancellationToken, Task<SetupChecks>>? LoadChecks { get; set; }

    /// <summary>Reads the setup checks as the node last measured them, which it has at once: the page stands on them while <see cref="LoadChecks"/> runs them, so its groups are where they will be. Null leaves one row to stand for them.</summary>
    public Func<CancellationToken, Task<SetupChecks?>>? LoadHeldChecks { get; set; }

    /// <summary>Reads the sign-in's check on its own, which the node answers at once; null where there is no node to read, and from one that has none.</summary>
    public Func<CancellationToken, Task<SetupCheck?>>? LoadSignIn { get; set; }

    /// <summary>Opens a web page; null where the host cannot, and a code then has no button.</summary>
    public Action<string>? OnOpen { get; set; }

    /// <summary>Puts text on the clipboard; null where the host has none.</summary>
    public Action<string>? CopyText { get; set; }

    internal override Action<string>? SelectionCopy => CopyText;

    protected override RectF32 SelectionViewport => Scroll.Viewport;

    internal override bool SelectionBlocked => base.SelectionBlocked || About is { IsOpen: true };

    /// <summary>Reads the node's repos (its repos route), which the lists of repos offer by name; null where there is no node to read.</summary>
    public Func<CancellationToken, Task<RepoInfo[]>>? LoadRepos { get; set; }

    /// <summary>Sends one verb to the node (<c>set</c>, <c>setup</c>) with its words; returns what became of it, with the changed setting's row.</summary>
    public Func<string, string[], CancellationToken, Task<SettingsReply>>? Send { get; set; }

    /// <summary>Reads the grants this node has given (its grants route); null where there is no node to read.</summary>
    public Func<CancellationToken, Task<GrantInfo[]>>? LoadGrants { get; set; }

    /// <summary>The nodes this user holds a token for, each by its machine name with the last address it answered at: read from the token file with each refresh.</summary>
    public Func<IReadOnlyList<Pilot.Contracts.HeldGrant>>? LoadHeld { get; set; }

    /// <summary>
    /// Drops what is held for a node, by its machine name (its address for an old entry), and says what came of it: one of the fleet is taken out of it. The host also recomputes the steerable set
    /// so its rows go on the next tick.
    /// </summary>
    public Func<string, Task<string>>? Forget { get; set; }

    /// <summary>The grants given, as last read.</summary>
    public GrantInfo[] Given => Volatile.Read(ref _read).Given;

    /// <summary>The grants this user holds, as last read: each node by its machine name with the address it last answered at.</summary>
    public Pilot.Contracts.HeldGrant[] Held => Volatile.Read(ref _read).Held;

    /// <summary>Called when what the page shows changed, from whichever thread: the host redraws.</summary>
    public Action? Changed { get => Presses.Changed; set => Presses.Changed = value; }

    /// <summary>The controls pressed and not yet answered, by their ids: each reads its working word, dimmed, and takes no second press.</summary>
    internal Presses Presses { get; } = new();

    private bool Busy(string control) => Presses.PendingOf(control) is not null;

    /// <summary>What the last button or field said, under the header.</summary>
    public string? Said { get; set; }

    /// <summary>The header's ? card: which pilot this is and where its things are.</summary>
    public AboutCard? About { get; set; }

    /// <summary>The header's Autopilot switch, the same on every page.</summary>
    public AutopilotSwitch? Autopilot { get; set; }
    
    /// <summary>The header's Night switch, the same on every page.</summary>
    public NightSwitch? Night { get; set; }

    /// <summary>The For you bar, whose history keep time the page sets; null leaves the section out.</summary>
    public NotificationsHost? Notifications { get; set; }

    /// <summary>The window's node selection, which names this node's owner; the Settings top bar shows no pills.</summary>
    public NodeFilter? Nodes { get; set; }

    /// <summary>The page as last read, or null before the first read.</summary>
    public SettingsPage? Page => Volatile.Read(ref _read).Page;

    /// <summary>The setup checks as last measured, or null before the node first answers.</summary>
    public SetupChecks? Checks => Volatile.Read(ref _read).Checks;

    public void Render(DateTimeOffset now, RectF32 bounds)
    {
        UsePalette(Night);
        BeginFrame();
        PageWidth = Scale.ToDesignX(bounds.Width);
        var tree = Tree(now);
        var top = _scroll.Offset;
        var arranged = RenderLayout(tree, bounds);
        if (AuditShown)
        {
            // The settings are not drawn, and stand where they stood when it is left.
            return;
        }
        var jumped = RevealJump(arranged);
        if (jumped)
        {
            LeavePlace();
        }
        if (jumped || KeepInPlace(arranged, top))
        {
            Render(now, bounds);
            return;
        }
        NoteHere();
    }

    /// <summary>The room's width in design units as the last <see cref="Render"/> or <c>Tree(now, width)</c> had it; null before the first. A range row lays its captions out against it (#770).</summary>
    internal float? PageWidth { get; set; }

    // Settings guesses until it has a width of its own, as before the lift.
    protected override bool CanMeasure => base.CanMeasure && PageWidth is not null;

    /// <summary>The page as a tree: what <see cref="Render"/> paints, and what pilot-tui arranges in cells.</summary>
    internal Layout.Node Tree(DateTimeOffset now, float? width = null)
    {
        UsePalette(Night);
        // The wall clock, not `now`: _drawnAt only feeds the poll loop's liveness check against DateTimeOffset.UtcNow,
        // so an injected (pinned) clock in the past must not make the page look unseen and stop reading.
        _drawnAt = DateTimeOffset.UtcNow;
        ResetTextWidth();
        // A host with no render of its own (pilot-tui) hands the room's width in design units, as PullRequests.Tree takes it.
        PageWidth = width ?? PageWidth;
        Read();
        if (AuditShown)
        {
            var log = WithPageSelection(AuditTree(now).Bg(Ground).Stretch());
            return About?.Over(log) ?? log;
        }
        var read = Volatile.Read(ref _read);
        var page = read.Page;
        var problem = read.Problem;
        // The line waiting for the page sits at the top, in the gutter, where the page's first row will be: stretched on its own
        // it was drawn two thirds down, against the rail.
        var body = page is null
            ? Layout.Builder.VStack([.. OtherNodesRow(), Layout.Builder.Text(problem is null ? (Load is null ? "settings are the node's: open pilot on a node" : "reading the node's settings…") : $"the node did not send its settings: {problem}", 13f, Dim).RowH(28f)]).Pad(Gutter, 8f)
            : Main(page, read, now);
        var header = Header(page, read.Checks, problem);
        var tree = WithPageSelection(Layout.Builder.VStack(header, body.Stretch()).Bg(Ground).Stretch());
        return About?.Over(tree) ?? tree;
    }

    /// <summary>Up and Down, left by everything painted, walk the groups' headings (<see cref="HandleGroupKey"/> folds the one they stand on).</summary>
    public override bool HandleInput(InputEvent evt) => evt is InputEvent.KeyDown key && MoveGroup(key);

    /// <summary>Reads the settings now, and again every few seconds while it is drawn; the checks are read beside them, on their own task.</summary>
    private void Read()
    {
        if (_reading is null && Load is { } load)
        {
            var reading = _reading = new CancellationTokenSource();
            _ = LoopAsync(token => RefreshAsync(load, token), Every, reading, () => _reading = null);
        }
        if (_readingChecks is null && LoadChecks is not null)
        {
            var reading = _readingChecks = new CancellationTokenSource();
            _ = LoopAsync(token => ReadChecksAsync(refresh: false, waited: Checks is null, token), ChecksEvery, reading, () => _readingChecks = null);
        }
        if (_readingCode is null && LoadSignIn is { } loadSignIn && CodeWaits)
        {
            var reading = _readingCode = new CancellationTokenSource();
            _ = LoopAsync(async token =>
            {
                await ReadSignInAsync(loadSignIn, token).ConfigureAwait(false);
                if (!CodeWaits)
                {
                    await reading.CancelAsync().ConfigureAwait(false);
                }
            }, CodeEvery, reading, () => _readingCode = null);
        }
        ReadRemotely();
        if (_readingCat is null && Buddy is not null)
        {
            var reading = _readingCat = new CancellationTokenSource();
            _ = LoopAsync(token => ReadCatAsync(CatDesk, token), CatEvery, reading, () => _readingCat = null);
        }
        if (_readingRepos is null && LoadRepos is { } loadRepos)
        {
            var reading = _readingRepos = new CancellationTokenSource();
            _ = LoopAsync(token => ReadReposAsync(loadRepos, token), ReposEvery, reading, () => _readingRepos = null);
        }
    }

    private async Task ReadReposAsync(Func<CancellationToken, Task<RepoInfo[]>> load, CancellationToken cancellationToken)
    {
        try
        {
            var repos = await load(cancellationToken).ConfigureAwait(false);
            System.Collections.Immutable.ImmutableInterlocked.Update(ref _read, read => read with { Repos = repos, ReposProblem = null });
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            // The picker keeps the repos it had, and says it could not read them again.
            System.Collections.Immutable.ImmutableInterlocked.Update(ref _read, read => read with { ReposProblem = ex.Message });
        }
        Changed?.Invoke();
    }

    private async Task LoopAsync(Func<CancellationToken, Task> step, TimeSpan every, CancellationTokenSource reading, Action done)
    {
        try
        {
            // Wall clock on purpose: this is liveness of the poll loop (when was the page last drawn),
            // not a time the page shows, so the chrome's injected clock does not apply.
            while (!reading.IsCancellationRequested && DateTimeOffset.UtcNow - _drawnAt < Unseen)
            {
                await step(reading.Token).ConfigureAwait(false);
                await Task.Delay(every, reading.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            // Unseen: the next draw reads again from the start.
            done();
            reading.Dispose();
        }
    }

    private async Task RefreshAsync(Func<CancellationToken, Task<SettingsPage>> load, CancellationToken cancellationToken)
    {
        var swaps = Volatile.Read(ref _swaps);
        try
        {
            var page = await load(cancellationToken).ConfigureAwait(false);
            // A reply put a newer row in while this read was out: this read may carry the old one, so the next read shows the page.
            if (swaps == Volatile.Read(ref _swaps))
            {
                System.Collections.Immutable.ImmutableInterlocked.Update(ref _read, read => read with { Page = page, Problem = null });
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            System.Collections.Immutable.ImmutableInterlocked.Update(ref _read, read => read with { Problem = ex.Message });
        }
        // The settings are drawn now; the grants below them come after.
        Changed?.Invoke();
        await RefreshGrantsAsync(cancellationToken).ConfigureAwait(false);
        Changed?.Invoke();
    }

    // They are of an earlier time, so their rows say "checking…" until the read after this one has answered.
    private async Task ReadHeldChecksAsync(Func<CancellationToken, Task<SetupChecks?>> load, CancellationToken cancellationToken)
    {
        try
        {
            if (await load(cancellationToken).ConfigureAwait(false) is { Checks.Length: > 0 } held)
            {
                System.Collections.Immutable.ImmutableInterlocked.Update(ref _read, read => read.Checks is null ? read with { Checks = held } : read);
                Changed?.Invoke();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            // What is wrong, the read after this one says.
        }
    }

    /// <summary>
    /// Reads the setup checks. <paramref name="waited"/> says someone waits on this read (the first, a refresh, the one after a fix):
    /// the rows then say "checking…" until it answers; the quiet read the page makes now and then does not blank them.
    /// </summary>
    private async Task ReadChecksAsync(bool refresh, bool waited, CancellationToken cancellationToken)
    {
        if (LoadChecks is not { } load)
        {
            return;
        }
        var ticket = Interlocked.Increment(ref _ticket);
        if (waited)
        {
            Interlocked.Increment(ref _waited);
            System.Collections.Immutable.ImmutableInterlocked.Update(ref _read, read => read with { Checking = true });
            Changed?.Invoke();
        }
        try
        {
            if (Checks is null && LoadHeldChecks is { } loadHeld)
            {
                await ReadHeldChecksAsync(loadHeld, cancellationToken).ConfigureAwait(false);
            }
            var measured = await load(refresh, cancellationToken).ConfigureAwait(false);
            // An answer older than the one already shown (a slow read passed by a refresh) is not shown.
            System.Collections.Immutable.ImmutableInterlocked.Update(ref _read, read => ticket > read.ChecksTicket
                // The sign-in's row read alone after this read went out is the newer one, and stays.
                ? read with { Checks = read.SignIn is { } row && read.SignInTicket > ticket ? WithRow(measured, row) : measured, ChecksProblem = null, ChecksTicket = ticket }
                : read);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            // The rows keep what was measured, with its age; the Setup heading says the read failed.
            System.Collections.Immutable.ImmutableInterlocked.Update(ref _read, read => read with { ChecksProblem = ex.Message });
        }
        finally
        {
            if (waited && Interlocked.Decrement(ref _waited) == 0)
            {
                System.Collections.Immutable.ImmutableInterlocked.Update(ref _read, read => read with { Checking = false });
            }
            Changed?.Invoke();
        }
    }

    // Whether a code stands on the page for the person to enter.
    private bool CodeWaits => Checks?.Checks.Any(c => c.Code is not null) == true;

    private static SetupChecks WithRow(SetupChecks checks, SetupCheck row) => checks with { Checks = [.. checks.Checks.Select(c => c.Key == row.Key ? row : c)] };

    // Reads the sign-in's check and puts it in its place among the ones shown, which stay as they were measured.
    // It takes a ticket of the checks reads, so neither an older whole read nor an older row read is put over it.
    private async Task ReadSignInAsync(Func<CancellationToken, Task<SetupCheck?>> load, CancellationToken cancellationToken)
    {
        var ticket = Interlocked.Increment(ref _ticket);
        try
        {
            if (await load(cancellationToken).ConfigureAwait(false) is { } now)
            {
                System.Collections.Immutable.ImmutableInterlocked.Update(ref _read, read => ticket > read.ChecksTicket && ticket > read.SignInTicket
                    ? read with { Checks = read.Checks is { } shown ? WithRow(shown, now) : null, SignIn = now, SignInTicket = ticket }
                    : read);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            // The row stays as it was, and the page's next read says what is wrong.
        }
        Changed?.Invoke();
    }

    private async Task RefreshGrantsAsync(CancellationToken cancellationToken)
    {
        GrantInfo[]? given = null;
        if (LoadGrants is { } loadGrants)
        {
            try
            {
                given = await loadGrants(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or System.Text.Json.JsonException)
            {
                // The list keeps what it had: the settings above it are still good.
            }
        }
        var held = LoadHeld?.Invoke();
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _read, read => read with { Given = given ?? read.Given, Held = held is null ? read.Held : [.. held] });
    }

    /// <summary>Drops what is held for <paramref name="endpoint"/> and shows the list without it at once.</summary>
    private void ForgetNode(string endpoint)
    {
        // At once in the list; the files and the node (Forget, and the lists read back) on the pool.
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _read, read => read with { Held = [.. read.Held.Where(h => !string.Equals(h.Name, endpoint, StringComparison.OrdinalIgnoreCase))] });
        Said = $"forgetting {endpoint}…";
        Changed?.Invoke();
        _ = Task.Run(async () =>
        {
            if (Forget is { } forget)
            {
                Said = await forget(endpoint).ConfigureAwait(false);
            }
            // The grants too: a machine that is out of the fleet has none here any more.
            await RefreshGrantsAsync(CancellationToken.None).ConfigureAwait(false);
            Changed?.Invoke();
        });
    }

    /// <summary>
    /// Sends <paramref name="verb"/> and says what became of it. <paramref name="control"/> shows it is working until the node
    /// answers; the answer's row (a <c>set</c>) replaces the shown one, and nothing is read again but what the verb touches: a setup
    /// fix reads the checks, a revoke the grants. A refusal changes no row: the node's value stays, and the line says why.
    /// </summary>
    private void Act(string verb, string[] args, string doing, string control, Action? taken = null)
    {
        if (Send is not { } send)
        {
            return;
        }
        if (Busy(control))
        {
            return;
        }
        Said = doing;
        _ = ActAsync();

        async Task ActAsync()
        {
            SettingsReply? reply = null;
            // Working at once; the answer's row goes in before the control stops working, so no draw shows the old row with the control idle.
            await Presses.PressAsync(control, control, async ct =>
            {
                reply = await Task.Run(() => send(verb, args, ct), ct).ConfigureAwait(false);
                if (reply.Row is not null)
                {
                    Interlocked.Increment(ref _swaps);
                }
                System.Collections.Immutable.ImmutableInterlocked.Update(ref _read, read => read with
                {
                    Page = reply.Row is { } row && read.Page is { } page ? page with { Settings = [.. page.Settings.Select(s => s.Key == row.Key ? row : s)] } : read.Page,
                });
                if (reply.Kind == ReplyKind.Done)
                {
                    // What the person chose for this verb goes only once the node has taken it: a refusal leaves the choice to amend.
                    taken?.Invoke();
                }
                if (verb == Verbs.Set && reply.Row is null && reply.Kind == ReplyKind.NoAnswer && Load is { } load)
                {
                    // No row came (the node may be restarting for the change): read the settings, as the only way to know. The
                    // pill keeps saying it is setting until that read is in, so it never reads done for a change not yet seen.
                    try
                    {
                        await RefreshAsync(load, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // A client timeout while the node is still down: the line below says there was no answer, and the
                        // page's own next read shows the outcome. Unhandled, it left the header on "setting …" for good.
                    }
                }
                // The node's words, refusal included, are the page's line (Said); the control itself is back to its label. A
                // single value taken names what was set, from the row the node sent back; a list's value is lines, so its line is
                // the node's own, on one line as the header has. The code of a sign-in is in its row, and goes there when it is over.
                Said = reply.Kind == ReplyKind.Done && args is [SignInKeys.Check, ..] ? null : SaidOf(reply);
                return null;
            }).ConfigureAwait(false);
            if (reply is null)
            {
                return;
            }
            if (args is [SignInKeys.Check or SignInKeys.End or SignInKeys.Setting, ..] && LoadSignIn is { } loadSignIn)
            {
                await ReadSignInAsync(loadSignIn, CancellationToken.None).ConfigureAwait(false);
                await ReadRemoteAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else if (args is [RemoteKeys.Setting or RemoteKeys.Access or RemoteKeys.Allow or RemoteKeys.Block or RemoteKeys.Disconnect or RemoteKeys.Revoke, ..])
            {
                await ReadRemoteAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else if (verb == Verbs.Setup)
            {
                await ReadChecksAsync(refresh: false, waited: true, CancellationToken.None).ConfigureAwait(false);
            }
            else if (verb == Verbs.RevokeGrant)
            {
                await RefreshGrantsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            Changed?.Invoke();
        }
    }

    /// <summary>Whose settings these are: this machine's node, named as the Chat page names its watchtower's owner.</summary>
    internal string Owner => TopBar.ThisNodeName(Nodes);

    /// <summary>The line under the bar while the window knows more than one node: the settings route is this machine's only.</summary>
    internal const string OtherNodesLine = "another node's settings are changed on that machine";

    /// <summary>The line about other nodes, as the page's first row, while there is more than one node.</summary>
    private IEnumerable<Layout.Node> OtherNodesRow() => Nodes is { } nodes && nodes.Choices.Count() > 1
        ? [Layout.Builder.Text(OtherNodesLine, 12f, Dim).RowH(22f).Pad(Gutter, 0f)]
        : [];

    private Layout.Node Header(SettingsPage? page, SetupChecks? checks, string? problem) =>
        // No node pills: these settings are this machine's, and a pill would leave them silently on this node.
        TopBar.Build(new PageHeader($"{Owner}'s settings (this machine)")
        {
            Counts = page is null ? "" : Summary(page, checks),
            Source = Said ?? page?.Restart ?? (page is null ? (problem ?? "") : $"saved in {page.File} · the command line wins over it"),
        }, new TopBarParts(null, null, Autopilot, About, Night));

    /// <summary>The header's counts: the setup steps left only once the checks are known, then what is saved for the next start.</summary>
    internal static string Summary(SettingsPage page, SetupChecks? checks)
    {
        var pending = page.Settings.Count(s => s.Pending);
        var pendingText = pending == 0 ? "" : $"{pending} saved for the next start";
        if (checks is null)
        {
            return pendingText;
        }
        var needed = checks.Checks.Where(c => !c.Optional).ToArray();
        var left = needed.Count(c => !c.Ok);
        var text = left == 0 ? "set up" : $"{left} of {needed.Length} setup steps left";
        return pending == 0 ? text : $"{text} · {pendingText}";
    }

    /// <summary>The search box above the list: filters every row by title, description and key.</summary>
    public TextInputState Search { get; } = new() { Placeholder = "Search settings" };

    /// <summary>What a list piece is, so the filter can drop a heading with no row under it.</summary>
    internal enum Part { Section, Subhead, Row }

    /// <summary>One piece of the list: its kind, the texts a query is matched against (title, description, key) and what is drawn.</summary>
    internal readonly record struct Piece<T>(Part Part, string[] Texts, T Node);

    /// <summary>Whether <paramref name="query"/> (trimmed, any case) is in one of <paramref name="texts"/>; an empty query matches everything.</summary>
    internal static bool Matches(string query, params string?[] texts)
    {
        var wanted = query.Trim();
        return wanted.Length == 0 || texts.Any(t => t is not null && t.Contains(wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The pieces a query keeps: a row stays when one of its texts holds the query, a Subhead when a row under it stays, a Section when
    /// a row anywhere under it stays. An empty query keeps everything, headings with no row of their own included.
    /// </summary>
    internal static List<T> Filter<T>(IReadOnlyList<Piece<T>> pieces, string query)
    {
        if (query.Trim().Length == 0)
        {
            return [.. pieces.Select(p => p.Node)];
        }
        var keep = new bool[pieces.Count];
        var section = -1;
        var subhead = -1;
        for (var i = 0; i < pieces.Count; i++)
        {
            switch (pieces[i].Part)
            {
                case Part.Section:
                    section = i;
                    subhead = -1;
                    break;
                case Part.Subhead:
                    subhead = i;
                    break;
                default:
                    if (Matches(query, pieces[i].Texts))
                    {
                        keep[i] = true;
                        if (section >= 0)
                        {
                            keep[section] = true;
                        }
                        if (subhead >= 0)
                        {
                            keep[subhead] = true;
                        }
                    }
                    break;
            }
        }
        return [.. pieces.Where((_, i) => keep[i]).Select(p => p.Node)];
    }

    /// <summary>How far the list is scrolled, in pixels.</summary>
    internal float ScrollOffset => _scroll.Offset;

    /// <summary>The scroll of the list that is shown, the settings' or the audit log's. A test turns the wheel on it, which the router of the host does live.</summary>
    internal ListScrollController Scroll => _auditOpen ? _auditScroll : _scroll;

    private string _searched = "";
    private const float SearchFloor = 110f;
    // Wide enough that the box takes the row's width at any window size; a long query stays inside it.
    private const float SearchWidth = 4000f;
    private const float SearchRowHeight = 36f;

    /// <summary>Clears the box (the list goes back to the top on the next draw).</summary>
    internal void ClearSearch()
    {
        Search.Text = "";
        Search.CursorPos = 0;
        Changed?.Invoke();
    }

    /// <summary>Puts the keyboard in the search box (Ctrl+F).</summary>
    internal void FocusSearch()
    {
        Ui.Focus.Focus(Search);
        Changed?.Invoke();
    }

    /// <summary>
    /// The page's own keys, ahead of a focused field (the chrome asks first): Ctrl+F focuses the search box, Escape clears it.
    /// Escape is the search box's only while the box has the keyboard, or while nothing else would take it: no other field being edited and
    /// nothing open above the page (<paramref name="overlayOpen"/>, a menu the chrome shows). Otherwise, and with the box empty, it is left to
    /// the router. True for a key taken.
    /// </summary>
    internal bool HandleSearchKey(InputEvent evt, bool overlayOpen = false)
    {
        switch (evt)
        {
            case InputEvent.KeyDown { Key: InputKey.F, Modifiers: InputModifier.Ctrl } when AuditShown:
                Ui.Focus.Focus(AuditSearch);
                Changed?.Invoke();
                return true;
            case InputEvent.KeyDown { Key: InputKey.Escape } when AuditShown && !overlayOpen:
                LeaveAudit();
                return true;
            case InputEvent.KeyDown { Key: InputKey.F, Modifiers: InputModifier.Ctrl }:
                FocusSearch();
                return true;
            case InputEvent.KeyDown { Key: InputKey.Escape } when Search.Text.Length > 0 && EscapeIsTheSearchs(overlayOpen):
                ClearSearch();
                return true;
            default:
                return false;
        }
    }

    private bool EscapeIsTheSearchs(bool overlayOpen) => Ui.Focus.Current is not { } field ? !overlayOpen : ReferenceEquals(field, Search);

    /// <summary>
    /// The page's text boxes' colours: the palette's (or the library's own, in Standard) with the hint made to read at AA on the box's own ground. The
    /// library's grey hint is 3.3:1 on its slate and Night's dim red 1.7:1 on its black, so "Search settings" was there and could not be read (the owner saw the box empty).
    /// </summary>
    internal static TextInputColors FieldColors()
    {
        var colors = Palette.Input ?? new TextInputColors();
        return colors with { Placeholder = Contrast.Readable(colors.Placeholder, colors.Background, Palette.Current.Bright) };
    }

    private Layout.Node SearchRow() =>
        Layout.Builder.HStack(Layout.Builder.TextInput(Search, 13f, FieldColors()).Bg(FieldBg).WStar(1f, SearchFloor, SearchWidth).HFixed(AboutCard.HeaderButton))
            .WithGap(8f).CrossCenter().Pad(Gutter, 4f).RowH(SearchRowHeight);

    /// <summary>The Desktop cat's settings, as the file says them (the cat's own card writes the same file); null leaves the section out (a host with no buddy settings path).</summary>
    public BuddySettingsSource? Buddy { get; set; }

    /// <summary>Whether the cat runs on this desktop, and a launcher for it; null leaves the Running row out (a host that cannot start the cat).</summary>
    public ICatDesk? CatDesk { get; set; }

    private static readonly TimeSpan CatEvery = TimeSpan.FromSeconds(3);

    /// <summary>The node's setup keys for the cat's start at logon (NodeSetup.BuddyAutostartKey and NoBuddyAutostartKey): the check's key, and the verb that turns it on or off.</summary>
    internal const string BuddyAutostartKey = "buddy-autostart";

    internal const string NoBuddyAutostartKey = "no-buddy-autostart";

    // -1 until the probe first answers, then 0, 1 or 2 (the host cannot tell): what the cat's gate said last, never what a click expected.
    private int _catRunning = -1;
    private CancellationTokenSource? _readingCat;

    /// <summary>Reads how the cat's wake hotkey stands (the file the cat writes beside its settings); null reads the real file. Read on the cat probe's cadence, never per frame.</summary>
    public Func<BuddyHotkeyStatus?>? LoadHotkeyStatus { get; set; }

    private BuddyHotkeyStatus? _hotkeyStatus;

    /// <summary>The wake hotkey's status as last read from the cat's file; null until a read found one.</summary>
    public BuddyHotkeyStatus? HotkeyStatus => Volatile.Read(ref _hotkeyStatus);

    /// <summary>Whether this platform has the wake hotkey at all (Windows only); the row says so when not, even before the cat has run and written its report.</summary>
    public bool HotkeyPlatformSupported { get; set; } = OperatingSystem.IsWindows();

    private async Task ReadCatAsync(ICatDesk? desk, CancellationToken cancellationToken)
    {
        var load = LoadHotkeyStatus ?? (() => BuddyHotkeyStatus.Load());
        var status = await Task.Run(() => load(), cancellationToken).ConfigureAwait(false);
        if (!Equals(Interlocked.Exchange(ref _hotkeyStatus, status), status))
        {
            Changed?.Invoke();
        }
        if (desk is null)
        {
            return;
        }
        int now;
        try
        {
            now = await desk.IsRunningAsync(cancellationToken).ConfigureAwait(false) switch { true => 1, false => 0, null => 2 };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // The row keeps its last answer: a probe that failed is not "not running".
            return;
        }
        if (Interlocked.Exchange(ref _catRunning, now) != now)
        {
            Changed?.Invoke();
        }
    }

    private void StartCat()
    {
        if (CatDesk is not { } desk)
        {
            return;
        }
        // Working at once; the row shows the probe's answer once the cat has had its moment to take its gate, not the click.
        _ = Presses.PressAsync(CatStartAction, CatStartAction, async ct =>
        {
            var why = await Task.Run(() => desk.StartAsync(ct), ct).ConfigureAwait(false);
            await ReadCatAsync(desk, ct).ConfigureAwait(false);
            return why;
        });
    }

    private const string CatOnAction = "settings:buddy-on";

    private const string CatOnHint = "Grump on this desktop, who sleeps until something needs you; off, it leaves, stays away at logon too, and its other settings are hidden";

    // The desktop shows what the switch says: on starts the cat, off sees it off. The file comes first, as a cat that starts reads it and one that runs leaves by it.
    private void ShowCat(bool on) => _ = Presses.PressAsync(CatOnAction, CatOnAction, async ct =>
    {
        // Not saved: the section's own line says why, and the switch stands as the file does. Where the host cannot tell whether a cat runs, there is none to start or to wait for.
        if (!await CatSave("switch", s => s with { On = on }).ConfigureAwait(false) || CatDesk is not { } desk || await desk.IsRunningAsync(ct).ConfigureAwait(false) is null)
        {
            return null;
        }
        var why = await Task.Run(() => on ? desk.StartAsync(ct) : desk.StopAsync(ct), ct).ConfigureAwait(false);
        if (why is not null)
        {
            Volatile.Write(ref _catFault, new CatFault(on ? "The cat did not start" : "The cat is still there", why));
        }
        await ReadCatAsync(desk, ct).ConfigureAwait(false);
        return why;
    });

    private const string CatStartAction = "settings:buddy-start";

    private const string CatRunningHint = "whether the cat runs on this desktop now; one per desktop, a second start is refused";

    // The Running row: what the probe last said, and Start while it says the cat is not there. Before the first answer it says so.
    private Layout.Node CatRunningRow()
    {
        // While the switch is at work, what the last probe said is of the cat before it.
        var running = Busy(CatOnAction) ? -1 : Volatile.Read(ref _catRunning);
        const string hint = CatRunningHint;
        var word = running switch { 1 => "Running", 0 => "Not running", 2 => "Cannot tell here", _ => "checking…" };
        var color = running switch { 1 => Ok, 0 => Todo, _ => Dim };
        var controls = new List<Layout.Node> { Layout.Builder.Text(word, 13f, color).Selectable().WAuto() };
        if (running == 0 && CatDesk is not null)
        {
            controls.Add(Presses.Button(CatStartAction, CatStartAction,
                () => Pill("Start", CatStartAction, StartCat),
                _ => Dead("Start…", "Waiting for the cat"), doneMark: false));
        }
        return CatRow("Running", hint, controls);
    }

    // The one-line description of the logon row: when the cat is not allowed in remote sessions it says it stays hidden there.
    private string LogonHint() => SettingsLogonWording.Hint(Buddy?.Current ?? new BuddySettings());

    // The setup check beside autostart: the cat's own start at logon, shown here (and only here, when this section is on the page) as a switch.
    private Layout.Node CatLogonRow(SetupCheck? check)
    {
        var hint = LogonHint();
        if (check is null)
        {
            return CatRow("Start at logon", hint, [Layout.Builder.Text("checking…", 13f, Dim).WAuto()]);
        }
        if (!check.Ok && check.Fix is null)
        {
            // Nothing to switch: no cat beside the node, or not Windows. The check's own line says which, whole on hover.
            return CatRow("Start at logon", hint, [Layout.Builder.Text("unavailable", 13f, Dim).WAuto(), WrappedProse.OneLine(check.Line, 12f, Dim)]);
        }
        var action = $"settings:fix:{BuddyAutostartKey}";
        var on = check.Ok;
        var key = on ? NoBuddyAutostartKey : BuddyAutostartKey;
        var pill = Send is null
            ? SwitchOf(on, null, action)
            : NodeSwitch(on, action, () => Act(Verbs.Setup, [key], $"Desktop cat at logon: {(on ? "turning off" : "turning on")}…", action));
        return CatRow("Start at logon", hint, [pill]);
    }

    // The toasts row: what the node's toasts setting does while the cat shows the cards (#1357), with the setting's own value read from its row.
    private Layout.Node CatToastsRow(SettingsPage page)
    {
        var value = page.Settings.FirstOrDefault(s => s.Key == "toasts")?.Value;
        return CatRow("Toasts", "while the cat shows the cards, normal toasts wait for it; urgent ones still toast",
            [Layout.Builder.Text(value is null ? "see Desktop toasts" : $"Desktop toasts: {value}", 13f, Bright).Selectable().WAuto()]);
    }

    // What the wake hotkey row says under its control: the cat's own report when it is about the chosen key and is not good news, else what the key does.
    private string HotkeyHint(BuddySettings cat)
    {
        var status = Volatile.Read(ref _hotkeyStatus);
        if (!HotkeyPlatformSupported || status?.State == BuddyHotkeyStatus.Unsupported)
        {
            return "the wake hotkey is Windows only; here the cat wakes by a click";
        }
        if (status?.State == BuddyHotkeyStatus.Taken && status.Key == cat.HotkeyLabel)
        {
            return $"{cat.HotkeyLabel} is taken by another program; choose another key (it is not tried again until the choice changes or the cat restarts), or the cat wakes by a click";
        }
        return "a global key that wakes the cat and opens its chat, even while it is click-through";
    }

    // One row of the Desktop cat section: the title and its control on one line, the one-line description under it.
    private static Layout.Node CatRow(string title, string hint, IEnumerable<Layout.Node> controls) =>
        Layout.Builder.VStack(
                Layout.Builder.HStack([Layout.Builder.Text(title, 13f, Body).Selectable().WFixed(CatTitleWidth), .. controls]).WithGap(8f).CrossCenter().RowH(30f),
                // The hint wraps (never an ellipsis) and the row takes the height it asks for, at least the old one line's.
                WrappedProse.Of(hint, 12f, Dim).HAuto())
            .Pad(Gutter, 4f).WStar().HAuto();

    private const float CatTitleWidth = 130f;

    // The last refused save of a cat setting, or a cat that did not do as its switch says, and why: kept as page state until the next save that works (#1788).
    private CatFault? _catFault;

    private sealed record CatFault(string What, string Why);

    /// <summary>The words of the line in the Desktop cat section: what did not work and why; null when the last save worked.</summary>
    internal string? CatFaultLine => Volatile.Read(ref _catFault) is { } fault ? $"{fault.What}: {fault.Why}" : null;

    // The tail of the saves in flight: each save waits for the one pressed before it, so they land in the order pressed (a lock-free queue: one atomic swap).
    private Task _catSaves = Task.CompletedTask;

    /// <summary>Completes when every cat save pressed so far has ended, for a test to wait on.</summary>
    internal Task CatSaved => Volatile.Read(ref _catSaves);

    // A save of the cat's file off the render thread: a held file makes it wait up to AtomicFile.Deadline. The answer is kept with the setting's name, and whether it was saved is told to who waits.
    private Task<bool> CatSave(string name, Func<BuddySettings, BuddySettings> change)
    {
        if (Buddy is not { } source)
        {
            return Task.FromResult(false);
        }
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var before = Interlocked.Exchange(ref _catSaves, done.Task);
        _ = Task.Run(async () =>
        {
            var saved = false;
            try
            {
                await before.ConfigureAwait(false);
                var result = source.TryUpdate(change);
                saved = result.Saved;
                Volatile.Write(ref _catFault, result.Saved ? null : NotSaved(result.Why ?? "the file could not be written."));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Volatile.Write(ref _catFault, NotSaved(ex.Message.ReplaceLineEndings(" ").Trim()));
            }
            finally
            {
                done.SetResult(saved);
                Changed?.Invoke();
            }
        });
        return done.Task;

        CatFault NotSaved(string why) => new($"Could not save the cat's {name}", why);
    }

    // A switch: the library's, turning the other way; what it shows is the file's state after the save.
    private Layout.Node CatSwitch(string key, string name, bool on, Func<BuddySettings, bool, BuddySettings> set) =>
        SwitchOf(on, v => CatSave(name, s => set(s, v)), $"settings:{key}");

    private IEnumerable<Layout.Node> CatSegments(string key, IReadOnlyList<string> choices, int chosen, string name, Func<int, Func<BuddySettings, BuddySettings>> change) =>
        [Bar($"settings:{key}", [.. choices.Select((label, i) => (label, $"settings:{key}:{i}"))], chosen, i => CatSave(name, change(i)))];

    private void CatPieces(BuddySettingsSource source, Action<Part, Layout.Node, string?[]> add, DateTimeOffset now, SetupCheck? logon, SettingsPage page)
    {
        var cat = source.Current;
        add(Part.Section, Anchor("section:cat", "Desktop cat", CatSection()), []);
        add(Part.Row, CatRow("Show the cat", CatOnHint, [NodeSwitch(cat.IsOn, CatOnAction, () => ShowCat(!cat.IsOn))]), ["Show the cat", CatOnHint, "buddy-on", "on", "off"]);
        if (!cat.IsOn)
        {
            // There is no cat for the others to be about.
            return;
        }
        if (CatDesk is not null)
        {
            add(Part.Row, CatRunningRow(), ["Running", CatRunningHint, "buddy-running", "Start", "Not running"]);
        }
        add(Part.Row, CatLogonRow(logon), ["Start at logon", LogonHint(), BuddyAutostartKey, "autostart"]);
        add(Part.Row, CatRow("Wake for asks", "a session asks you something", [CatSwitch("buddy-wake-ask", "wake for asks", cat.WakesForAsk, (s, v) => s with { WakeAsk = v })]),
            ["Wake for asks", "a session asks you something", "buddy-wake-ask", "Wakes for"]);
        add(Part.Row, CatRow("Wake for merges", "a PR merged or a flight landed", [CatSwitch("buddy-wake-merged", "wake for merges", cat.WakesForMerged, (s, v) => s with { WakeMerged = v })]),
            ["Wake for merges", "a PR merged or a flight landed", "buddy-wake-merged", "landings", "Wakes for"]);
        add(Part.Row, CatRow("Wake for failures", "CI failed or a session got stuck", [CatSwitch("buddy-wake-failed", "wake for failures", cat.WakesForFailed, (s, v) => s with { WakeFailed = v })]),
            ["Wake for failures", "CI failed or a session got stuck", "buddy-wake-failed", "CI failures and stuck sessions", "Wakes for"]);
        add(Part.Row, CatRow("Placement", "snap to a corner when dropped, or stay where you drop it (remembered per monitor)",
                CatSegments("buddy-placement", BuddySettings.PlacementChoices, cat.PlacementIndex, "placement", i => s => s with { Placement = i })),
            ["Placement", "snap to a corner when dropped, or stay where you drop it (remembered per monitor)", "buddy-placement"]);
        // The corner means something only while the cat snaps to one: in Free the row is not shown, so no control is dead.
        if (!cat.IsFree)
        {
            add(Part.Row, CatRow("Corner", "which corner of the screen the cat sits in",
                    CatSegments("buddy-corner", BuddySettings.CornerChoices, cat.CornerIndex, "corner", i => s => s with { Corner = i })),
                ["Corner", "which corner of the screen the cat sits in", "buddy-corner"]);
        }
        add(Part.Row, CatRow("Size", "how big the cat is; the text in its bubble keeps the system text size",
                CatSegments("buddy-size", BuddySettings.SizeChoices, cat.SizeIndex, "size", i => s => s with { Size = i })),
            ["Size", "how big the cat is; the text in its bubble keeps the system text size", "buddy-size"]);
        add(Part.Row, CatRow("Go away after", "a quiet sleep this long and the cat leaves a paw at the edge; a wake brings it back",
                CatSegments("buddy-long-sleep", BuddySettings.LongSleepLabels, cat.LongSleepIndex, "go away time", i => s => s with { LongSleepMinutes = BuddySettings.LongSleepChoices[i] })),
            ["Go away after", "a quiet sleep this long and the cat leaves a paw at the edge; a wake brings it back", "buddy-long-sleep"]);
        add(Part.Row, CatRow("Away after", "a lock always counts; nothing pops while you are away, and one digest shows when you are back",
                CatSegments("buddy-away-after", BuddySettings.AwayAfterLabels, cat.AwayAfterIndex, "away time", i => s => s with { AwayAfterMinutes = BuddySettings.AwayAfterChoices[i] })),
            ["Away after", "a lock always counts; nothing pops while you are away, and one digest shows when you are back", "buddy-away-after"]);
        add(Part.Row, CatRow("In remote sessions", "show the cat inside a remote desktop session; off, it stays hidden there and the node's toasts carry on",
                [CatSwitch("buddy-remote", "remote sessions", cat.ShowsInRemoteSessions, (s, v) => s with { ShowInRemoteSessions = v })]),
            ["In remote sessions", "show the cat inside a remote desktop session; off, it stays hidden there and the node's toasts carry on", "buddy-remote"]);
        var clickHint = cat.ClickThroughHintFor(HotkeyPlatformSupported);
        add(Part.Row, CatRow("Click-through", clickHint, [CatSwitch("buddy-click-through", "click-through", cat.ClicksPassThrough, (s, v) => s with { ClickThrough = v })]),
            ["Click-through", clickHint, "buddy-click-through"]);
        var hotkeyHint = HotkeyHint(cat);
        add(Part.Row, CatRow("Wake hotkey", hotkeyHint,
                CatSegments("buddy-hotkey", BuddySettings.HotkeyChoices, cat.HotkeyIndex, "wake hotkey", i => s => s with { Hotkey = i })),
            ["Wake hotkey", hotkeyHint, "buddy-hotkey", "keyboard shortcut"]);
        add(Part.Row, CatRow("Snooze for", "nothing wakes the cat until the snooze ends",
                CatSegments("buddy-snooze", BuddySettings.SnoozeChoices, cat.SnoozeIndex, "snooze", i => s => s.WithSnooze(i, source.Time.GetUtcNow(), source.Zone))),
            ["Snooze for", "nothing wakes the cat until the snooze ends", "buddy-snooze"]);
        add(Part.Row, CatToastsRow(page), ["Toasts", "while the cat shows the cards, normal toasts wait for it; urgent ones still toast", "buddy-toasts", "desktop toasts"]);
        if (cat.IsSnoozed(now) && cat.SnoozedUntil is { } snoozedUntil)
        {
            var until = TimeZoneInfo.ConvertTime(snoozedUntil, source.Zone).ToString("ddd HH:mm", System.Globalization.CultureInfo.CurrentCulture);
            add(Part.Row, CatRow("Snoozed until", "the cat is asleep to everything until then",
                    [Layout.Builder.Text(until, 13f, Bright).Selectable().WAuto(), Pill("Wake now", "settings:buddy-wake-now", () => CatSave("snooze", s => s.WithSnooze(0, now, source.Zone)))]),
                ["Snoozed until", "the cat is asleep to everything until then", "buddy-snoozed-until", "Wake now"]);
        }
    }

    private Layout.Node Main(SettingsPage page, Seen read, DateTimeOffset now)
    {
        var lead = new List<Layout.Node>(OtherNodesRow());
        _anchors = [];
        _jumps = [];
        _names = new(ReferenceEqualityComparer.Instance);
        // Known before any row is built: the rows' room is the page's less the list of groups.
        _jumpShown = (PageWidth ?? WideRoom) >= JumpListMinPage;
        var pieces = new List<Piece<Layout.Node>>();
        void Add(Part part, Layout.Node node, params string?[] texts)
        {
            pieces.Add(new Piece<Layout.Node>(part, [.. texts.OfType<string>()], node));
            Name(part, node, texts.FirstOrDefault());
        }
        if (LoadChecks is not null)
        {
            Add(Part.Section, Anchor("section:setup", "Setup", SetupSection(read)));
            if (read.Checks is not { } measured)
            {
                // Before the node's first answer the page does not know the rows: one stands for them.
                Add(Part.Row, PendingChecksRow(read.ChecksProblem), "Setup checks", read.ChecksProblem ?? "checking…");
            }
            else
            {
                for (var i = 0; i < measured.Checks.Length; i++)
                {
                    var check = measured.Checks[i];
                    if (check.Key == BuddyAutostartKey && Buddy is not null)
                    {
                        // Shown once: as the Desktop cat section's Start at logon switch.
                        continue;
                    }
                    Add(Part.Row, CheckRow(check, i, measured.CheckedAt, now, read.Checking), check.Title, check.Line, check.Key, check.Fix, check.Key == SignInKeys.Check ? "sign in, log in, login, account" : null);
                }
            }
        }
        GroupedSettings(page, Search.Text.Trim(), Add, now);
        if (Buddy is { } buddy)
        {
            CatPieces(buddy, (part, node, texts) => Add(part, node, texts), now, read.Checks?.Checks.FirstOrDefault(c => c.Key == BuddyAutostartKey), page);
        }
        if (Notifications is { } bar)
        {
            Add(Part.Section, Anchor("section:notifications", "Notifications", Section("Notifications", "how long the Notifications page keeps what happened; what needs you stays until it is answered")));
            Add(Part.Row, Layout.Builder.HStack([
                    Layout.Builder.Text("Keep history for", 13f, Body).Selectable().WAuto(),
                    Bar("settings:keep", [.. NotificationsHost.KeepChoices.Select(c => (c.Label, $"settings:keep:{c.Label}"))],
                        Array.FindIndex([.. NotificationsHost.KeepChoices], c => c.Keep == bar.KeepFor), i => bar.KeepFor = NotificationsHost.KeepChoices[i].Keep)])
                .WithGap(8f).CrossCenter().Pad(Gutter, 4f).RowH(34f), "Keep history for", "how long the Notifications page keeps what happened", "notifications");
        }
        var given = read.Given;
        var held = read.Held;
        if (LoadGrants is not null || LoadHeld is not null)
        {
            Add(Part.Section, Anchor("section:grants", "Grants", Section("Grants", "who may command this node, and which nodes you may command")));
            Add(Part.Subhead, Subhead("Given by this node"));
            if (given.Length == 0)
            {
                const string none = "no machine on the LAN holds a grant here";
                Add(Part.Row, Layout.Builder.Text(none, 12f, Dim).RowH(26f).Pad(Gutter, 2f), none);
            }
            for (var i = 0; i < given.Length; i++)
            {
                // By its id first, which names it: its machine may be among the held ones too.
                Add(Part.Row, GrantRow(given[i], i), given[i].Id, given[i].Name, "may command this node");
            }
            Add(Part.Subhead, Subhead("Held by you"));
            if (held.Length == 0)
            {
                const string none = "no other node is commanded from here: Pair on its Fleet row pairs this machine with it";
                Add(Part.Row, Layout.Builder.Text(none, 12f, Dim).RowH(26f).Pad(Gutter, 2f), none);
            }
            for (var i = 0; i < held.Length; i++)
            {
                Add(Part.Row, HeldRow(held[i], i, given), held[i].Name, held[i].Address, "you may command it");
            }
        }
        var query = Search.Text.Trim();
        if (!string.Equals(query, _searched, StringComparison.Ordinal))
        {
            // The list is shorter or longer now: it starts again at the top, so what was found is in view.
            _searched = query;
            // The controller has no setter for its offset, so a fresh one (same mode) is the top.
            _scroll = new ListScrollController { Mode = ScrollBarMode.Interactive };
        }
        var kept = Filter(pieces, query);
        _order = kept;
        // The jump list names only the sections the query left on the page, so it never offers a jump to nothing.
        _jumps.RemoveAll(j => !_anchors.TryGetValue(j.Key, out var anchor) || !kept.Any(k => ReferenceEquals(k, anchor)));
        // The search row is outside the scroll and always the same height, so nothing under the pointer moves as the list changes.
        var shown = kept.Count == 0
            ? Layout.Builder.VStack(Layout.Builder.HStack(
                    Layout.Builder.Text($"No setting matches '{query}'", 13f, Body).Whole($"No setting matches '{query}'").WStar(),
                    Pill("Clear", "settings:search:clear", ClearSearch)).WithGap(12f).CrossCenter().Pad(8f, 10f).RowH(38f))
            : Layout.Builder.VStack([.. lead, .. kept]);
        var list = shown.WithScroll(_scroll).Pad(Gutter, 8f).Stretch();
        return Layout.Builder.VStack(SearchRow(), _jumpShown ? Layout.Builder.HStack(JumpList(), list).Stretch() : list).Stretch();
    }

    // The Desktop cat heading with the line of a refused save under it: its height is reserved (two lines) whether or not there is something to say, so no control moves.
    private Layout.Node CatSection()
    {
        var words = CatFaultLine;
        var line = words is null
            ? Layout.Builder.Spacer().WStar().HFixed(CatFaultHeight)
            : WrappedProse.Of(words, 12f, Todo, maxLines: 2).WithTooltip(words).HFixed(CatFaultHeight);
        return Layout.Builder.VStack(Section("Desktop cat", "what wakes the cat, where it sits and how long it sleeps; the cat's own card changes the same file"), line.Pad(Gutter, 0f))
            .WStar().HAuto();
    }

    private const float CatFaultHeight = 34f;

    // A hint is body text, so it takes the Dim ink (5.4:1 on the Standard ground), as a group's does: Faint is 2.9:1, for marks and not for words.
    private static Layout.Node Section(string title, string hint) =>
        Layout.Builder.HStack(
                Layout.Builder.Text(title, 15f, Bright).Selectable().WAuto(),
                WrappedProse.Of(hint, 12f, Dim).HAuto())
            .WithGap(12f).Pad(8f, 10f).WStar().HAuto();

    // Setup's heading carries the refresh: it measures the checks again, and shows it is working until the node answers.
    private Layout.Node SetupSection(Seen read)
    {
        var hint = read.ChecksProblem is { } problem ? $"could not read the checks again: {problem}" : $"what it takes for {Owner} to be part of the fleet";
        return Layout.Builder.HStack(
                Layout.Builder.Text("Setup", 15f, Bright).WAuto(),
                WrappedProse.Of(hint, 12f, read.ChecksProblem is null ? Dim : Todo, selectable: false).HAuto(),
                read.Checking ? Dead("refresh", "Reading the checks") : Pill("refresh", "settings:checks:refresh", () => _ = ReadChecksAsync(refresh: true, waited: true, CancellationToken.None)))
            .WithGap(12f).Pad(8f, 10f).WStar().HAuto();
    }

    private static Layout.Node PendingChecksRow(string? problem)
    {
        var row = Layout.Builder.HStack(
                Layout.Builder.Spacer().Bg(problem is null ? Faint : Todo).WFixed(StripeWidth).HStar(),
                Layout.Builder.VStack(
                        Layout.Builder.Text("Setup checks", 14f, Bright).RowH(22f),
                        Layout.Builder.Text(problem is null ? "checking…" : "not read", 11f, problem is null ? Dim : Todo).RowH(18f))
                    .WFixed(TitleWidth),
                Layout.Builder.Text(problem is null ? "checking… (runs netsh and gh)" : $"the node did not send its setup checks: {problem}", 12f, Body).WStar(),
                Layout.Builder.Spacer().WFixed(FixWidth))
            .WithGap(14f).Pad(8f, 6f).RowH(RowHeight);
        return row;
    }

    private static Layout.Node Subhead(string text) =>
        Layout.Builder.Text(text, 12f, Dim).RowH(24f).Pad(Gutter, 2f);

    private Layout.Node GrantRow(GrantInfo grant, int index)
    {
        var row = Layout.Builder.HStack(
                Layout.Builder.Spacer().Bg(Ok).WFixed(StripeWidth).HStar(),
                Layout.Builder.VStack(
                        Layout.Builder.Text(grant.Name, 14f, Bright).RowH(22f),
                        Layout.Builder.Text($"since {grant.GrantedAt.ToLocalTime():yyyy-MM-dd HH:mm}", 11f, Dim).RowH(18f))
                    .WFixed(TitleWidth),
                Whole(grant switch
                {
                    // Who goes with it stands first: a narrow page ends the sentence early.
                    { Fleet: { } by, Along: { Length: > 0 } along } => $"in your fleet; Revoke takes it and {string.Join(", ", along)}, which it brought in, out on every machine. Paired on {by}: may command this node, encrypted",
                    { Fleet: { } by } => $"in your fleet, paired on {by}: may command this node, encrypted; Revoke takes it out of the fleet, on every machine",
                    _ => "may command this node, encrypted; Revoke ends that at once",
                }),
                Buttons(Send is null ? [] : [NodePill("Revoke", $"settings:revoke:{grant.Id}", () => Act(Verbs.RevokeGrant, [grant.Id], $"revoking {grant.Name}…", $"settings:revoke:{grant.Id}"))]))
            .WithGap(14f).Pad(8f, 6f).RowH(RowHeight);
        return (index & 1) == 1 ? row.Bg(RowAltBg) : row;
    }

    // A row's sentence, on the line of its title: a narrow page ends it in an ellipsis, and the whole is on hover.
    private static Layout.Node Whole(string text) => Layout.Builder.Text(text, 12f, Body).Whole(text).Selectable().WStar().HFixed(TitleHeight);

    // A row's buttons: they end at the page's right edge, as Setup's refresh does, in the middle of the row, and each is as wide as its label.
    private static Layout.Node Buttons(IReadOnlyList<Layout.Node> buttons) =>
        Layout.Builder.HStack([.. buttons]).WithGap(6f).CrossCenter().WAuto().HStar();

    private Layout.Node HeldRow(Pilot.Contracts.HeldGrant grant, int index, IEnumerable<GrantInfo> given)
    {
        var member = PairedNode.TryRead(grant.Token, out var peer) ? given.FirstOrDefault(g => g.Fleet is not null && g.Key == peer.ToString()) : null;
        var title = grant.Address.Length > 0 ? $"{grant.Name} · {grant.Address}" : grant.Name;
        var row = Layout.Builder.HStack(
                Layout.Builder.Spacer().Bg(Ok).WFixed(StripeWidth).HStar(),
                Layout.Builder.VStack(
                        Layout.Builder.Text(title, 14f, Bright).RowH(22f),
                        Layout.Builder.Text("you may command it, encrypted", 11f, Dim).RowH(18f))
                    .WFixed(TitleWidth),
                Whole(member is { Along: { Length: > 0 } along } ? $"in your fleet; Forget takes it and {string.Join(", ", along)}, which it brought in, out on every machine"
                    : member is not null ? "in your fleet; Forget takes it out, on every machine" : "Forget drops the pairing: the Fleet page then offers to pair with it, and nothing else shows it"),
                Buttons(Forget is null ? [] : [Pill("Forget", $"settings:forget:{grant.Name}", () => ForgetNode(grant.Name))]))
            .WithGap(14f).Pad(8f, 6f).RowH(RowHeight);
        return (index & 1) == 1 ? row.Bg(RowAltBg) : row;
    }

    // A line this long does not fit the row's middle column on one line (the defender check lists every folder it misses): it
    // wraps full width under the row instead, so the whole text is shown, never cut.
    private const int CheckLineFits = 100;

    // Under the title's column: the row's padding (8), the stripe (StripeWidth, 4) and the gap (14) in.
    private const float CheckLineIndent = 26f;

    // A check row: the measured line with how old it is; while the node measures again, what that runs instead. The old line is
    // not shown then, as it would read as current. A measurement past ChecksStale is marked, so it never passes for current.
    private Layout.Node CheckRow(SetupCheck check, int index, DateTimeOffset checkedAt, DateTimeOffset now, bool checking)
    {
        // Nobody is asked about a sign-in until there is a login, so its row is as it stands all the while: its code and its buttons do not go away, and it has no age, which would be that of the checks around it.
        var stands = check.Key == SignInKeys.Check && !check.Ok;
        checking &= !stands;
        var line = checking ? $"checking… ({check.Runs ?? "reads files"})" : check.Line;
        // Beside the title only where it fits the room the title and the buttons leave, measured; a narrow page has much less than CheckLineFits letters.
        var tooLong = line.Length > CheckLineFits || TextWidth()(line, 12f) > RowRoom - SlackAround - TitleWidth - FixWidth - 2 * 14f;
        var age = now - checkedAt;
        var stale = !stands && age > ChecksStale;
        var waiting = !checking && check.Waiting == true;
        var action = $"settings:fix:{check.Key}";
        // While the node says the check waits for Windows (its prompt is up) the buttons are held, in this window and every other, since the
        // node's check says it and not this window's press: a refreshed or second page shows the same.
        var buttons = new List<Layout.Node>();
        if (!checking && Send is not null)
        {
            if (waiting)
            {
                buttons.Add(Dead("Waiting", "Windows is asking for administrator rights: answer its prompt"));
            }
            else
            {
                if (check.Fix is { } label)
                {
                    buttons.Add(NodePill(label, action, () => Act(Verbs.Setup, [check.Key], $"{check.Title}: {label}…", action)));
                }
                if (check.Also is { } also)
                {
                    var alsoAction = $"settings:fix:{also.Key}";
                    buttons.Add(NodePill(also.Label, alsoAction, () => Act(Verbs.Setup, [also.Key], $"{check.Title}: {also.Label}…", alsoAction)));
                }
            }
        }
        var status = checking ? "checking…" : waiting ? "waiting for Windows" : check.Code is not null ? "waiting for you"
            : $"{(check.Ok ? "done" : check.Optional ? "optional" : "to do")}{(stands ? "" : $" · checked {SessionLine.Ago(age)}{(stale ? " (stale)" : "")}")}";
        var statusColor = checking ? Dim : waiting || check.Code is not null ? Todo : stale ? Todo : check.Ok ? Ok : check.Optional ? Dim : Todo;
        var row = Layout.Builder.HStack(
                Layout.Builder.Spacer().Bg(checking ? Faint : check.Ok ? Ok : check.Optional ? Optional : Todo).WFixed(StripeWidth).HStar(),
                Layout.Builder.VStack(
                        Layout.Builder.Text(check.Title, 14f, Bright).Selectable().RowH(TitleHeight),
                        Layout.Builder.Text(status, 11f, statusColor).Selectable().RowH(18f))
                    .WFixed(TitleWidth),
                tooLong ? Layout.Builder.Spacer().WStar() : Whole(line),
                Buttons(buttons))
            .WithGap(14f).Pad(8f, 6f).RowH(RowHeight);
        // Under the row, full width: a line too long for its column, what the last press came to (a refusal or a failure, in words, in the
        // warning colour so the colour is never alone: the words say it), and the commands to run by hand, selectable to copy.
        var below = new List<Layout.Node>();
        if (tooLong)
        {
            below.Add(WrappedProse.Paragraphs(line, 12f, Body, 40).Pad(CheckLineIndent, 2f));
        }
        if (!checking && check.Code is { } code)
        {
            below.Add(CodeRow(code, $"settings:code:{check.Key}").Pad(CheckLineIndent, 2f).HAuto());
        }
        if (!checking && check.Said is { Length: > 0 } said)
        {
            below.Add(WrappedProse.Of(said, 12f, Todo).Pad(CheckLineIndent, 2f).HAuto());
        }
        if (!checking && check.ByHand is { Length: > 0 } commands)
        {
            var open = _commandsShown.Contains(check.Key);
            var toggle = $"settings:commands:{check.Key}";
            below.Add(Layout.Builder.HStack(Pill(open ? "Hide the commands" : "Show the commands", toggle, () => ToggleCommands(check.Key))).Pad(CheckLineIndent, 2f).HAuto());
            if (open)
            {
                foreach (var command in commands)
                {
                    below.Add(WrappedProse.Of(command, 12f, Bright).Pad(CheckLineIndent, 2f).HAuto());
                }
            }
        }
        if (below.Count == 0)
        {
            return (index & 1) == 1 ? row.Bg(RowAltBg) : row;
        }
        var whole = Layout.Builder.VStack([row, .. below]).WStar().HAuto();
        return (index & 1) == 1 ? whole.Bg(RowAltBg) : whole;
    }

    // A code for a web page, large enough to be typed on another device, with the button that takes the person there on this one.
    private Layout.Node CodeRow(SetupCode code, string action)
    {
        var shown = Layout.Builder.Text(code.Code, 24f, Bright).Bold().Selectable().WAuto();
        return OnOpen is not { } open ? Layout.Builder.HStack(shown) : Layout.Builder.HStack(
            shown,
            Pill((CopyText is null ? "Open in browser" : "Copy code and open browser") + Followable.Away, action, () =>
            {
                CopyText?.Invoke(code.Code);
                open(code.Address);
            })).WithGap(14f).CrossCenter();
    }

    // The checks whose commands are shown: a person's own opening, kept by key across the page's redraws and the checks' re-reads.
    private System.Collections.Immutable.ImmutableHashSet<string> _commandsShown = System.Collections.Immutable.ImmutableHashSet<string>.Empty;

    private void ToggleCommands(string key)
    {
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _commandsShown, shown => shown.Contains(key) ? shown.Remove(key) : shown.Add(key));
        Changed?.Invoke();
    }

    private Layout.Node SettingRowNode(SettingRow setting, int index)
    {
        if (IsRange(setting))
        {
            return RangeRowNode(setting, index);
        }
        var state = setting.Source == SettingSources.CommandLine ? "from the node's command line, which wins"
            : setting.Pending ? $"saved as {(setting.Saved ?? "the default")}: applies at the next start"
            : setting.Source == SettingSources.File ? "saved" : "default";
        // Beside its title when the editor's line fits the room left of it; else under the title with the row's whole width, where
        // what still does not fit flows onto lines of its own (#770), so no pill or chip is cut by the page's edge.
        var measure = TextWidth();
        var need = EditorNeed(setting, measure);
        var room = RowRoom;
        var stacked = room - SlackAround - 14f - TitleWidth < need;
        var width = Math.Max(0f, room - SlackAround - (stacked ? 0f : 14f + TitleWidth));
        var stripe = Layout.Builder.Spacer().Bg(setting.Pending ? Todo : Faint).WFixed(StripeWidth).HStar();
        var title = Layout.Builder.VStack(
            Layout.Builder.Text(setting.Label, 14f, Bright).Selectable().RowH(22f),
            Layout.Builder.Text(state, 11f, setting.Pending ? Todo : Dim).Selectable().RowH(18f));
        var body = Layout.Builder.VStack(
            Editor(setting, width, need, measure),
            // The description wraps and the row takes the height it asks for; it is never cut (the owner's screenshot had every one ended in an ellipsis).
            WrappedProse.Of(setting.Detail, 11f, Dim).HAuto());
        Layout.Node row;
        if (stacked)
        {
            // WStar: as the range row's, the row is Auto wide by default and an Auto stack counts its Star body as nothing.
            row = Layout.Builder.HStack(stripe, Layout.Builder.VStack(title.WStar().HAuto(), body.WithGap(4f).WStar().HAuto()).WithGap(4f).WStar().HAuto())
                .WithGap(14f).Pad(8f, 6f).WStar().HAuto();
        }
        else
        {
            row = Layout.Builder.HStack(stripe, title.WFixed(TitleWidth), body.WStar().HAuto()).WithGap(14f).Pad(8f, 6f);
            // The row takes the height its lines ask for: a repo root a line per folder, a description as many lines as it wraps to.
            // WStar as the range row's: an Auto wide row counts its Star body as nothing, so the list's wrapping controls measured against no width.
            row = row.WStar().HAuto();
        }
        return (index & 1) == 1 ? row.Bg(RowAltBg) : row;
    }

    // What a setting's editor asks for on one line, in design units: its pills (and the reset after them) or its field. A list is a chip a line,
    // each cut to the room it has, so it asks for what a chip can read in.
    private const float EditorGap = 6f;
    private const float PillPad = 12f;
    private const float SwitchNeed = 80f;
    private const float FieldWidth = 220f;
    private const float ListNeed = 240f;

    internal static float EditorNeed(SettingRow setting, Func<string, float, float> measure)
    {
        if (setting.Many)
        {
            return ListNeed;
        }
        float PillOf(string label) => measure(label, 12f) + 2 * PillPad;
        // A switch is its track and its On/Off word; a bar is its segments joined.
        var width = IsOnOff(setting)
            ? SwitchNeed
            : setting.Choices.Length > 0
                ? setting.Choices.Sum(c => PillOf(c == "none" ? "default" : c)) + (OwnValue(setting) is { } own ? PillOf(own) : 0f)
                : FieldWidth;
        return setting.Saved is not null && setting.Source != SettingSources.CommandLine ? width + EditorGap + PillOf("reset") : width;
    }

    /// <summary>
    /// The index of the choice in force: the node's own answer (<see cref="SettingRow.Chosen"/>, matched on what the value means), or from an
    /// older node that sends none the spelling compared as it always was. -1 when the value is none of the choices.
    /// </summary>
    internal static int ChosenIndex(SettingRow setting)
    {
        if (setting.Chosen is { } chosen)
        {
            return Array.FindIndex(setting.Choices, c => string.Equals(c, chosen, StringComparison.OrdinalIgnoreCase));
        }
        // A saved value the node does not run yet (Pending) is said by the line under the row; the lit segment is what runs now, so the saved one can be pressed again.
        var current = setting.Pending ? setting.Value : setting.Saved ?? setting.Value;
        return Array.FindIndex(setting.Choices, c => string.Equals(c, current, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The running value as a segment of its own (32, 22:30-06:00) when it is none of the choices, so the row never looks unset; null when a choice is lit.</summary>
    internal static string? OwnValue(SettingRow setting) =>
        !setting.Many && !IsOnOff(setting) && !IsRange(setting) && setting.Choices.Length > 0 && setting.Value.Length > 0 && ChosenIndex(setting) < 0 ? setting.Value : null;

    // A role's range (#599): its key ends in -range and its choices are the line of pairs, in order.
    internal static bool IsRange(SettingRow setting) => setting.Key.EndsWith("-range", StringComparison.Ordinal) && setting.Choices.Length > 1;

    // Which handle a pair press moves (default or max, "" for the nearer one) and whether a press sets this node's range or the fleet's, by key.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _handle = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _fleetScope = new(StringComparer.Ordinal);

    /// <summary>Where a range's two ends sit on the line of pairs; a bare model sits on its lowest effort. -1 for what is not on the line.</summary>
    internal static (int Default, int Max) HandlesOf(SettingRow setting, bool fleet = false) => HandlesOf(setting, EditedText(setting, fleet));

    /// <summary>The stored text of the range a press edits: the fleet's when the fleet scope is on and one is set, else the row's own.</summary>
    internal static string EditedText(SettingRow setting, bool fleet) => fleet && setting.FleetValue is { Length: > 0 } fv ? fv : setting.Value;

    /// <summary>The range a press on pair <paramref name="pick"/> sends: <paramref name="text"/> with only the end that moved replaced, so a bare end stays bare; null when nothing moves.</summary>
    internal static string? PressedRange(SettingRow setting, string text, int pick, string handle)
    {
        var now = HandlesOf(setting, text);
        if (Moved(now, pick, handle) is not { } next)
        {
            return null;
        }
        var ends = text.Split("..", 2);
        var def = ends[0].Trim();
        var max = ends.Length > 1 ? ends[1].Trim() : def;
        if (next.Default != now.Default)
        {
            // a bare max has no effort, so a default on its own pair or above it would send "opus-low..opus", which TryParse refuses
            return !max.Contains('-') && next.Default >= now.Max ? null : $"{setting.Choices[pick]}..{max}";
        }
        return $"{def}..{setting.Choices[pick]}";
    }

    private static (int Default, int Max) HandlesOf(SettingRow setting, string text)
    {
        int At(string pair)
        {
            var found = Array.FindIndex(setting.Choices, c => string.Equals(c, pair, StringComparison.OrdinalIgnoreCase));
            return found >= 0 ? found : Array.FindIndex(setting.Choices, c => c.StartsWith(pair + "-", StringComparison.OrdinalIgnoreCase));
        }
        var ends = text.Split("..", 2);
        var def = At(ends[0].Trim());
        var max = ends.Length > 1 ? At(ends[1].Trim()) : def;
        return (def, max);
    }

    /// <summary>
    /// The range the handles hold after pair <paramref name="pick"/> is pressed: the chosen handle ("default" or "max") moves to
    /// it, or with none chosen the nearer one does. A press that would put the max below the default, or the default above the max,
    /// changes nothing (null), so no handle ever lands on a pair the range does not allow.
    /// </summary>
    internal static (int Default, int Max)? Moved((int Default, int Max) now, int pick, string handle)
    {
        var moving = handle is "default" or "max" ? handle
            : pick < now.Default ? "default"
            : pick > now.Max ? "max"
            : Math.Abs(pick - now.Default) <= Math.Abs(pick - now.Max) ? "default" : "max";
        var next = moving == "default" ? (pick, now.Max) : (now.Default, pick);
        return next.Item1 > next.Item2 || next == now ? null : next;
    }

    private static string SourceWords(SettingRow setting) => setting.Source switch
    {
        SettingSources.Fleet => "set for the fleet",
        SettingSources.ThisNode => "set on this node",
        SettingSources.BuiltIn or SettingSources.Default => "built in",
        SettingSources.CommandLine => "from the node's command line, which wins",
        _ => setting.Source,
    };

    // What the room around a range row's line of pairs takes, in design units: the page's gutters (2 x 16), the row's padding (2 x 8), the
    // stripe (4), a gap (14) and a scroll bar's slack, so the width worked out is never more than the line gets.
    private const float SlackAround = 2 * Gutter + 16f + StripeWidth + 14f + 16f;
    private const float WideRoom = 900f;
    private const float PairGap = 2f;
    private const float TextMargin = 6f;

    private Layout.Node RangeRowNode(SettingRow setting, int index)
    {
        var key = setting.Key;
        var handle = _handle.GetValueOrDefault(key, "");
        var fleet = _fleetScope.GetValueOrDefault(key);
        var (def, max) = HandlesOf(setting, fleet);
        var n = setting.Choices.Length;
        var measure = TextWidth();
        // Beside its title when the line has room for a cell a pair can read in; else under the title, with the row's whole width.
        var room = RowRoom;
        var beside = room - SlackAround - 14f - TitleWidth;
        var stacked = beside < n * 30f;
        var lineWidth = Math.Max(n * 12f, stacked ? room - SlackAround : beside);
        var cellWidth = RangeCaptions.Column(n, lineWidth, PairGap);
        var form = RangeCaptions.LabelForm(setting.Choices, cellWidth - 2 * 2f, TextMargin, text => measure(text, 11f));
        var cells = new List<Layout.Node>();
        for (var i = 0; i < n; i++)
        {
            var pair = setting.Choices[i];
            var at = i;
            var end = i == def || i == max;
            var inside = i > def && i < max;
            var allowed = PressedRange(setting, EditedText(setting, fleet), i, handle) is not null;
            var action = $"settings:{key}:pair:{pair}";
            var label = RangeCaptions.Label(pair, form);
            // A pair whose press is with the node reads as working, as the done mark does: off the neutral grey that says it can be pressed,
            // onto the menu ground in the dim ink (4.6:1; Dim on the neutral fill is only 3.3:1). A handle's pair keeps its Chosen mark and its Bright ink
            // (5.1:1; Body on Chosen is only 3.7:1), as a chosen working Pill does: it shows it is working by the missing hit alone.
            Layout.Node CellOf(bool working) => Layout.Builder.Text(label, 11f, end ? Bright : working ? Dim : allowed || inside ? Body : Faint, TextAlign.Center).Pad(2f, 4f).WStar().HFixed(ControlH)
                .Bg(end ? Chosen : working || inside ? FieldBg : Neutral).WithTooltip(pair);
            // A pair that can be pressed asks the node, so it goes through Presses (working at once, no second press while it is out);
            // one that cannot is a plain control label.
            var cell = allowed
                ? Presses.Button(action, action,
                    () => CellOf(false).BgHover(end ? Chosen : NeutralHover).Follows(new HitResult.ButtonHit(action), _ => PickPair(setting, at)),
                    _ => CellOf(true), doneMark: false)
                : CellOf(false);
            cells.Add(cell);
        }
        var pairLines = new List<Layout.Node>();
        if (form > 0)
        {
            // The effort alone says nothing of the model: it shows once over its run of pairs, in full when the run is wide enough.
            var models = RangeCaptions.Groups(setting.Choices).Select(g =>
            {
                var span = (g.To - g.From + 1) * cellWidth + (g.To - g.From) * PairGap;
                var name = measure(g.Model, 10f) + TextMargin <= span ? g.Model : g.Model.Length > 0 ? char.ToUpperInvariant(g.Model[0]).ToString() : "?";
                return (name, g.From, g.To);
            });
            pairLines.Add(CaptionLine(models, n, lineWidth, Dim, null, ""));
        }
        // WStar on every line: a stack of Star cells is Auto wide by default, and measures to its gaps alone, so its cells were given no width.
        pairLines.Add(Layout.Builder.HStack([.. cells]).WithGap(PairGap).WStar().HFixed(ControlH));
        var captions = RangeCaptions.Place(n, def, max, lineWidth, PairGap, TextMargin, text => measure(text, 10f));
        foreach (var line in captions.Select(c => c.Line).Distinct().Order())
        {
            pairLines.Add(CaptionLine(captions.Where(c => c.Line == line).Select(c => (c.Text, c.From, c.To)), n, lineWidth, Body, Bright, handle));
        }
        // The four pills flow onto a second line where the row is too narrow for them on one: Auto wide pills in a stack ran past the page's edge (#770).
        var scope = Layout.Builder.WrapH(
                Bar($"settings:{key}:scope", [("this node", $"settings:{key}:scope:node"), ("fleet", $"settings:{key}:scope:fleet")], fleet ? 1 : 0, i => SetScope(key, i == 1)),
                Bar($"settings:{key}:handle", [("default handle", $"settings:{key}:handle:default"), ("max handle", $"settings:{key}:handle:max")],
                    handle == "default" ? 0 : handle == "max" ? 1 : -1, i => SetHandle(key, i == 0 ? "default" : "max")))
            .WithGap(6f).WithLineGap(4f).WStar().HAuto();
        var pressLine = $"{(fleet ? "setting the fleet's range" : "setting this node's range")}: a press moves {(handle.Length > 0 ? "the " + handle + " handle" : "the nearer handle")}";
        var lines = new List<Layout.Node>(pairLines)
        {
            Layout.Builder.Text(pressLine, 11f, Dim).Whole(pressLine).Selectable().RowH(16f),
            scope,
        };
        if ((setting.Saved is not null && setting.Source != SettingSources.CommandLine && !fleet) || (fleet && setting.FleetValue is not null))
        {
            var action = $"settings:{key}:default:{(fleet ? "fleet" : "node")}";
            var args = fleet ? new[] { key, "default", "--fleet" } : [key, "default"];
            lines.Add(Layout.Builder.HStack(NodePill(fleet ? "reset the fleet's" : "reset", action, () => Act(Verbs.Set, args, $"{setting.Label}: back to the default…", action)), Layout.Builder.Spacer().WStar()).RowH(ControlH));
        }
        var fleetLine = setting.FleetValue is { } fv ? $"the fleet's range is {fv}" : "no fleet range is set";
        // The tooltip is the line's own whole text: the page cuts it with an ellipsis where it is narrow, and the fleet's range would be unreadable (#887).
        var summaryLine = $"{setting.Value} · {SourceWords(setting)} · {fleetLine}";
        lines.Add(Layout.Builder.Text(summaryLine, 11f, Body).Whole(summaryLine).Selectable().RowH(18f));
        if (setting.Deviations.Length > 0)
        {
            var text = "differs from the fleet's: " + string.Join("; ", setting.Deviations.Select(d => $"{d.Node} runs {d.Value}"));
            lines.Add(WrappedProse.Paragraphs(text, 11f, Todo, 40));
        }
        lines.Add(WrappedProse.Of(setting.Detail, 11f, Dim).HAuto());
        var title = Layout.Builder.VStack(
            Layout.Builder.Text(setting.Label, 14f, Bright).Selectable().RowH(22f),
            Layout.Builder.Text(SourceWords(setting), 11f, Dim).Selectable().RowH(18f));
        var body = Layout.Builder.VStack([.. lines]).WithGap(4f);
        var stripe = Layout.Builder.Spacer().Bg(setting.Deviations.Length > 0 ? Todo : Faint).WFixed(StripeWidth).HStar();
        var row = (stacked
                ? Layout.Builder.HStack(stripe, Layout.Builder.VStack(title.WStar().HAuto(), body.WStar().HAuto()).WithGap(4f).WStar().HAuto())
                : Layout.Builder.HStack(stripe, title.WFixed(TitleWidth), body.WStar().HAuto()))
            // WStar: the row is Auto wide by default, and an Auto stack counts its Star body as nothing, so it was as wide as the stripe and the title and no more.
            .WithGap(14f).Pad(8f, 6f).WStar().HAuto();
        return (index & 1) == 1 ? row.Bg(RowAltBg) : row;
    }

    // One line of captions under (or, for the models, over) the line of pairs: runs over their columns, spacers between, each run as wide as its columns.
    private static Layout.Node CaptionLine(IEnumerable<(string Text, int From, int To)> runs, int columns, float width, RGBAColor32 colour, RGBAColor32? chosen, string handle)
    {
        var parts = RangeCaptions.Segments(runs, columns, width, PairGap).Select(s => s.Text is { } text
            ? Layout.Builder.Text(text, 10f, chosen is { } bright && handle.Length > 0 && text.StartsWith(handle, StringComparison.Ordinal) ? bright : colour, TextAlign.Center).Selectable().WStar(s.Width).HFixed(14f)
            : Layout.Builder.Spacer().WStar(s.Width).HFixed(14f));
        return Layout.Builder.HStack([.. parts]).WStar().HFixed(14f);
    }

    private void SetScope(string key, bool fleet)
    {
        _fleetScope[key] = fleet;
        Changed?.Invoke();
    }

    private void SetHandle(string key, string handle)
    {
        _handle[key] = _handle.GetValueOrDefault(key, "") == handle ? "" : handle;
        Changed?.Invoke();
    }

    private void PickPair(SettingRow setting, int pick)
    {
        var fleet = _fleetScope.GetValueOrDefault(setting.Key);
        if (PressedRange(setting, EditedText(setting, fleet), pick, _handle.GetValueOrDefault(setting.Key, "")) is not { } range)
        {
            return;
        }
        string[] args = fleet ? [setting.Key, range, "--fleet"] : [setting.Key, range];
        var action = $"settings:{setting.Key}:pair:{setting.Choices[pick]}";
        Act(Verbs.Set, args, $"{setting.Label}: {range}{(fleet ? " for the fleet" : "")}…", action);
    }

    // How a setting is changed: a pill per choice, a field (Enter saves), or for repo roots each folder with an x and a field to add one.
    // It has `width` design units: on one line where its `need` fits, else its pills flow onto lines of their own (#770).
    private Layout.Node Editor(SettingRow setting, float width, float need, Func<string, float, float> measure)
    {
        if (setting.Many)
        {
            // WStar: the list's controls wrap, and a wrap in an Auto wide stack measures against no width, so each pill took a line of its own.
            return ListEditor(setting, width, measure).WStar().HAuto();
        }
        var parts = new List<Layout.Node>();
        if (IsOnOff(setting))
        {
            // An on | off pair is a switch: the node's press parks the knob, its refusal rings the track. It shows what is set, also while that waits for a
            // restart (the line under the title says so): a knob left at what runs would look unpressed and send the same side again.
            var on = string.Equals(SettingApplies.Meant(setting), "on", StringComparison.OrdinalIgnoreCase);
            var action = $"settings:{setting.Key}:{(on ? "off" : "on")}";
            parts.Add(NodeSwitch(on, action, () => Act(Verbs.Set, [setting.Key, on ? "off" : "on"], $"setting {setting.Label} to {(on ? "off" : "on")}…", action)));
        }
        else if (setting.Choices.Length > 0)
        {
            // The wire value for "leave it to Claude Code" is none; the button says default, as the help line does.
            string LabelOf(string choice) => choice == "none" ? "default" : choice;
            // The lit segment stays what runs now; a value that is none of the choices is one more, lit, that reads the value itself and does nothing when pressed.
            var items = setting.Choices.Select(c => (LabelOf(c), $"settings:{setting.Key}:{c}")).ToList();
            var own = OwnValue(setting);
            if (own is not null)
            {
                items.Add((own, $"settings:{setting.Key}:own"));
            }
            parts.Add(Bar($"settings:{setting.Key}", items, own is not null ? setting.Choices.Length : ChosenIndex(setting),
                i =>
                {
                    if (i < setting.Choices.Length)
                    {
                        Act(Verbs.Set, [setting.Key, setting.Choices[i]], $"setting {setting.Label} to {LabelOf(setting.Choices[i])}…", $"settings:{setting.Key}:{setting.Choices[i]}");
                    }
                }));
        }
        else
        {
            var fieldWidth = Math.Min(FieldWidth, width);
            parts.Add(Field(setting, setting.Value, text => [setting.Key, text], fieldWidth, setting.Value, TextWidth()).WFixed(fieldWidth));
        }
        if (setting.Saved is not null && setting.Source != SettingSources.CommandLine)
        {
            var action = $"settings:{setting.Key}:default";
            // "reset" takes the saved value out (back to what the node does unset); no choice on the row reads the same.
            parts.Add(NodePill("reset", action, () => Act(Verbs.Set, [setting.Key, "default"], $"{setting.Label}: back to the default…", action)));
        }
        if (need <= width)
        {
            parts.Add(Layout.Builder.Spacer().WStar());
            return Layout.Builder.HStack([.. parts]).WithGap(EditorGap).RowH(ControlH);
        }
        return Layout.Builder.WrapH([.. parts.Select(p => p)]).WithGap(EditorGap).WithLineGap(4f).WStar().HAuto();
    }

    // The lists of repos (named by folder) offer the node's repos to choose from; repo roots hold folders, which are not repos.
    private static bool IsRepoList(string key) => key is "priority-repos" or "no-auto-merge-repos" or "repo-trackers";

    // The most repos the open choice lists at once (the field above narrows them), and the longest an entry is spelt before its middle is elided.
    private const int OfferedRows = 10;
    private const int ChipChars = 44;
    private const float ControlH = 28f;
    private const float OfferedWidth = 320f;
    private const float OfferedRowH = 24f;

    /// <summary>
    /// A list setting: each entry as a chip with a × (the list without it is what is sent), then for a list of repos a choice of
    /// the node's repos by name with an Add (and for repo-trackers the tracker), and a free entry for a folder outside them.
    /// </summary>
    private Layout.Node ListEditor(SettingRow setting, float width, Func<string, float, float> measure)
    {
        var key = setting.Key;
        var entries = Roots(setting);
        var read = Volatile.Read(ref _read);
        var choice = Volatile.Read(ref _choice);
        var trackers = key == "repo-trackers";
        var pick = choice.Picked.GetValueOrDefault(key);
        var tracker = choice.Tracker.GetValueOrDefault(key, "github");
        string Entry(string name) => trackers ? $"{name}={tracker}" : name;

        // A row a chip, left-aligned: the height is what the rows add up to, whatever the width.
        var stack = new List<Layout.Node>();
        if (entries.Length == 0)
        {
            stack.Add(Layout.Builder.Text("none yet", 12f, Dim).RowH(ControlH));
        }
        foreach (var entry in entries)
        {
            stack.Add(Layout.Builder.HStack(Chip(setting, entry, entries, width, measure), Layout.Builder.Spacer().WStar()).RowH(ControlH));
        }
        var controls = new List<Layout.Node>();
        var offering = IsRepoList(key) && LoadRepos is not null;
        if (offering)
        {
            controls.Add(read.Repos is null
                ? Dead(read.ReposProblem is null ? "reading repos…" : "repos not read", read.ReposProblem is null ? "the node's repos are being read" : $"the node did not list its repos: {read.ReposProblem}")
                : ChoosePill(key, pick));
            if (trackers)
            {
                var trackerItems = new List<(string, string)>();
                foreach (var which in new[] { "github", "shortcut" })
                {
                    trackerItems.Add((which, $"settings:{key}:tracker:{which}"));
                }
                controls.Add(Bar($"settings:{key}:tracker", trackerItems, tracker == "shortcut" ? 1 : 0, i => SetTracker(key, i == 1 ? "shortcut" : "github")));
            }
            var add = $"settings:{key}:add";
            controls.Add(pick is null
                ? Dead("Add", "choose a repo to add", add)
                : NodePill("Add", add, () => Act(Verbs.Set, [key, .. entries, Entry(pick)], $"{setting.Label}: adding {pick}…", add, () => ClearPick(key))));
        }
        var field = Field(setting, offering ? "or a folder's path, then Enter" : "add a folder, then Enter", text => [key, .. entries, trackers && !HasTracker(text) ? $"{text}={tracker}" : text]);
        if (offering)
        {
            // The pills flow onto a second line where the row is too narrow for them (a long picked repo's name widens its pill): an Auto wide stack ran past the page's edge.
            stack.Add(Layout.Builder.WrapH([.. controls]).WithGap(6f).WithLineGap(4f).WStar().HAuto());
            if (choice.Opened == key && read.Repos is { } repos)
            {
                stack.Add(Layout.Builder.HStack(Offered(key, repos, entries, pick), Layout.Builder.Spacer().WStar()).HAuto());
            }
            stack.Add(Layout.Builder.HStack(field.WFixed(Math.Min(280f, width)), Layout.Builder.Spacer().WStar()).RowH(ControlH));
        }
        else
        {
            stack.Add(field);
        }
        return Layout.Builder.VStack([.. stack]).WithGap(6f);
    }

    // The pill that opens the repo menu: the picked repo's name cut to a chip's room, the whole name on hover.
    private Layout.Node ChoosePill(string key, string? pick)
    {
        var pill = Pill(pick is null ? "Choose a repo" : Elide(pick), $"settings:{key}:choose", () => Toggle(key), opens: true);
        return pick is null ? pill : pill.WithTooltip(pick);
    }

    private static bool HasTracker(string text) => text.EndsWith("=github", StringComparison.OrdinalIgnoreCase) || text.EndsWith("=shortcut", StringComparison.OrdinalIgnoreCase);

    // An entry as the library's chip with a close mark: its text (a long one elided in the middle to the room the chip has, the whole on hover);
    // pressing it sends the list without it. The library has no removable chip form, so the chip's own Close icon is the nearest.
    private Layout.Node Chip(SettingRow setting, string entry, string[] entries, float width, Func<string, float, float> measure)
    {
        var action = $"settings:{setting.Key}:remove:{entry}";
        // The room the text has: the chip's width less its padding (2 x ChipPad) and the close mark with a margin for a measure's rounding.
        var budget = width - 2 * ChipPad - ChipIcon - TextMargin;
        var label = ElideToFit(entry, budget, measure);
        return Presses.Button(action, action,
            () => Layout.Builder.Chip(label, false, _ => Act(Verbs.Set, [setting.Key, .. entries.Where(e => e != entry).DefaultIfEmpty("default")], $"{setting.Label}: removing {entry}…", action),
                UiThemes.Current, Layout.IconKind.Close, tooltip: $"Remove {entry}", hit: new HitResult.ButtonHit(action)),
            _ => Layout.Builder.Chip(label, false, static _ => { }, UiThemes.Current, Layout.IconKind.Close, disabledReason: "Waiting for the node", hit: new HitResult.ButtonHit(action)),
            doneMark: false);
    }

    private const float ChipPad = 12f;
    private const float ChipIcon = 20f;

    // A setting that is one on | off pair is a switch, not two buttons.
    internal static bool IsOnOff(SettingRow setting) =>
        !setting.Many && setting.Choices.Length == 2
        && setting.Choices.Any(c => string.Equals(c, "on", StringComparison.OrdinalIgnoreCase))
        && setting.Choices.Any(c => string.Equals(c, "off", StringComparison.OrdinalIgnoreCase));

    // The node's repos not yet in the list, by name with the folder on hover, narrowed by what the field holds; a press picks one.
    private Layout.Node Offered(string key, RepoInfo[] repos, string[] entries, string? pick)
    {
        var listed = entries.Select(e => key == "repo-trackers" ? e.Split('=')[0] : e).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var narrow = _fields.TryGetValue(key, out var input) ? input.Text.Trim() : "";
        var fits = repos
            .Where(r => !listed.Contains(r.Name) && (narrow.Length == 0 || r.Name.Contains(narrow, StringComparison.OrdinalIgnoreCase) || r.Path.Contains(narrow, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        var rows = new List<Layout.Node>();
        foreach (var repo in fits.Take(OfferedRows))
        {
            rows.Add(Indented(Layout.Builder.Text(Elide(repo.Name), 12f, repo.Name == pick ? Bright : Body))
                .WithTooltip(repo.Path)
                .BgHover(NeutralHover)
                .Follows(new HitResult.ButtonHit($"settings:{key}:pick:{repo.Name}"), _ => Pick(key, repo.Name)));
        }
        if (fits.Length == 0)
        {
            rows.Add(Indented(Layout.Builder.Text(repos.Length == 0 ? "the node lists no repos: give a folder's path below" : "no repo left to add" + (narrow.Length > 0 ? $" matching {Elide(narrow)}" : ""), 12f, Dim)));
        }
        else if (fits.Length > OfferedRows)
        {
            rows.Add(Indented(Layout.Builder.Text($"{fits.Length - OfferedRows} more: type in the field to narrow them", 11f, Dim)));
        }
        return Layout.Builder.VStack([.. rows]).Bg(Neutral).WFixed(OfferedWidth).HAuto();
    }

    // A menu row's text, set in from the row's edge.
    private static Layout.Node Indented(Layout.Node text) =>
        Layout.Builder.HStack(Layout.Builder.Spacer().WFixed(10f), text.WStar()).RowH(OfferedRowH);

    private void Toggle(string key)
    {
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _choice, c => c with { Opened = c.Opened == key ? null : key });
        Changed?.Invoke();
    }

    private void Pick(string key, string repo)
    {
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _choice, c => c with { Picked = c.Picked.SetItem(key, repo), Opened = null });
        Changed?.Invoke();
    }

    private void SetTracker(string key, string tracker)
    {
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _choice, c => c with { Tracker = c.Tracker.SetItem(key, tracker) });
        Changed?.Invoke();
    }

    private void ClearPick(string key) =>
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _choice, c => c with { Picked = c.Picked.Remove(key) });

    // Long text elided in the middle (a path's ends say the most); where it is shown the whole of it is on hover.
    internal static string Elide(string text, int chars = ChipChars) =>
        text.Length <= chars ? text : $"{text[..(chars / 3)]}…{text[^(chars - chars / 3 - 1)..]}";

    // The most a chip's text is cut to (a path's drive and last folders, still), however narrow the room.
    private const int LeastChars = 9;

    // The text elided as little as the room (design units, at 12 units) allows, never past LeastChars and never longer than ChipChars.
    // A binary search over the character counts (the elided text only gets shorter as the count falls): log2(35) measures, not up to 35 a chip a frame.
    internal static string ElideToFit(string text, float room, Func<string, float, float> measure)
    {
        var most = Math.Min(text.Length, ChipChars);
        if (most <= LeastChars || measure(Elide(text, most), 12f) <= room)
        {
            return Elide(text, most);
        }
        var low = LeastChars;
        var high = most;
        while (high - low > 1)
        {
            var mid = (low + high) / 2;
            if (measure(Elide(text, mid), 12f) <= room)
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }
        return Elide(text, low);
    }

    // A setting whose value is a secret (the node says which): the field shows the word set, which must never be edited in place nor saved as the secret.
    // An older node says nothing, and a value that reads set is then taken for one.
    private static bool IsSecret(SettingRow setting) => setting.Secret ?? setting.Value == "set";

    // The fields that had the keyboard on the last frame, by setting: a field that gains it takes the current value to edit, one that loses it lets the value go.
    private readonly HashSet<string> _fieldHadKeyboard = new(StringComparer.Ordinal);

    // The room a field's text has inside its box, in design units at 12: the box less its padding and border.
    private const float FieldInset = 16f;

    // A field's working id is its own: Enter sends, and the field says "saving…" until the node answers (a second Enter is ignored meanwhile).
    // <paramref name="room"/> is the box's width: a long placeholder is elided to it (the library clips only a focused field) and its whole text is on hover.
    // <paramref name="current"/> is the value a scalar field edits: it is put in the box when the field gets the keyboard, so a long one can be read and edited
    // (the library scrolls it), and leaving or Escape puts the box back empty with the value as its placeholder, unchanged.
    private Layout.Node Field(SettingRow setting, string placeholder, Func<string, string[]> args, float? room = null, string? current = null, Func<string, float, float>? measure = null)
    {
        var control = $"settings:{setting.Key}:field";
        if (!_fields.TryGetValue(setting.Key, out var input))
        {
            input = new TextInputState();
            _fields[setting.Key] = input;
        }
        var shown = placeholder;
        if (room is { } width && measure is not null)
        {
            shown = ElideToFit(placeholder, width - FieldInset, measure);
        }
        var editable = current is not null && !IsSecret(setting);
        if (current is { } value && editable)
        {
            if (input.IsActive && _fieldHadKeyboard.Add(setting.Key))
            {
                input.Text = value;
                input.SelectAll();
            }
            else if (!input.IsActive && _fieldHadKeyboard.Remove(setting.Key))
            {
                input.Clear();
            }
        }
        input.Placeholder = Busy(control) ? "saving…" : shown;
        input.OnCommit = text =>
        {
            var trimmed = text.Trim();
            if (trimmed.Length > 0 && !Busy(control))
            {
                if (!(editable && trimmed == current))
                {
                    Act(Verbs.Set, args(trimmed), IsSecret(setting) ? $"{setting.Label}…" : $"{setting.Label}: {trimmed}…", control);
                }
                // A secret's box is emptied as it is sent: it is not editable, so nothing later would, and what was typed would stay readable.
                // Sending makes the control busy at once, so whether it is busy now says nothing of a secret.
                if (IsSecret(setting) || !Busy(control))
                {
                    input.Clear();
                }
            }
            return Task.CompletedTask;
        };
        var box = Layout.Builder.TextInput(input, 13f, FieldColors()).Bg(FieldBg).HFixed(ControlH);
        return shown != placeholder && !input.IsActive ? box.WithTooltip(placeholder) : box;
    }

    private static string[] Roots(SettingRow setting) =>
        (setting.Saved ?? setting.Value).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>What a setting's choice pill reads while its <c>set</c> is with the node (the owner, 2026-11-07: "when clicking 'on' instead of 'done' it should show 'Setting...'").</summary>
    internal const string SettingWord = "setting";

    /// <summary>
    /// The header's line for a reply: the node's own words when it said more than a bare "done"; a single value taken with a bare
    /// "done" names the setting and what it is now ("LAN set to off", the wire's
    /// none read as "default", as its pill says); anything else, a list's change and a refusal included, is the node's own
    /// words on one line, as the header has one.
    /// </summary>
    internal static string SaidOf(SettingsReply reply) =>
        reply.Kind == ReplyKind.Done && reply.Row is { Many: false } set && reply.Line == SettingsCommands.BareDone
            ? $"{set.Label} set to {(set.Value == "none" ? "default" : set.Value.ReplaceLineEndings(" ").Trim())}"
            : reply.Line.ReplaceLineEndings(" ").Trim();

    // A node-bound button: while its press is with the node it is the library's disabled button reading "label…", and no second press is taken.
    private Layout.Node NodePill(string label, string action, Action onClick, bool opens = false) =>
        Presses.Button(action, action, () => Pill(label, action, onClick, opens), _ => Dead($"{label}…", "Waiting for the node"));

    // The library's Standard button, its hit the row's action id.
    private static Layout.Node Pill(string label, string action, Action onClick, bool opens = false) =>
        Layout.Builder.Button(label, Layout.ButtonKind.Standard, onClick, UiThemes.Current, opens: opens, hit: new HitResult.ButtonHit(action));

    private static Layout.Node Dead(string label, string reason, string? action = null)
    {
        if (action is not null)
        {
            Presses.MarkMade(action);
        }
        return Layout.Builder.Button(label, Layout.ButtonKind.Standard, static () => { }, UiThemes.Current, disabledReason: reason, hit: action is null ? null : new HitResult.ButtonHit(action));
    }

    // The library's switch on a row, its track the hit action: On/Off beside it, so the state is never the colour alone.
    private static Layout.Node SwitchOf(bool on, Action<bool>? toggle, string action, string? refused = null) =>
        Layout.Builder.Switch(on, toggle, UiThemes.Current, Layout.SwitchSize.Regular, stateLabel: on ? "On" : "Off", refusedReason: refused, hit: new HitResult.ButtonHit(action));

    // A switch whose press is with the node: the knob parks in the middle and no second press is taken; a refusal rings the track with its reason.
    private Layout.Node NodeSwitch(bool on, string action, Action onToggle) =>
        Presses.Button(action, action,
            () => SwitchOf(on, _ => onToggle(), action, Presses.RefusedOf(action)),
            _ => Layout.Builder.Switch(on, null, UiThemes.Current, Layout.SwitchSize.Regular, stateLabel: $"{SettingWord}…", changing: true),
            doneMark: false);

    private readonly ListCursor _bars = new();

    // One-of-few as the library's accent Segmented bar, each segment its own hit; while a segment's press is with the node that one shows chosen and the bar takes no press.
    private Layout.Node Bar(string listId, IReadOnlyList<(string Label, string Action)> items, int chosen, Action<int> pick) =>
        PressBar.Build(Presses, _bars, listId, items, chosen, pick);
}

/// <summary>How the node took a verb.</summary>
internal enum ReplyKind
{
    Done,
    Refused,
    /// <summary>The connection closed before the answer was read (a restart for the change can do that).</summary>
    NoAnswer,
}

/// <summary>What became of a verb, in a line; for a <c>set</c> that saved, the setting's row as the node says it stands now.</summary>
internal sealed record SettingsReply(string Line, ReplyKind Kind = ReplyKind.Done, SettingRow? Row = null);

/// <summary>The Settings page's verbs on the node, for either host: what became of each, in a line, with the changed row.</summary>
internal static class SettingsCommands
{
    /// <summary>How many lines of the audit log are read at a time.</summary>
    public const int AuditPart = 200;

    /// <summary>A reply's line when the node took the verb and said nothing of how (no <c>Way</c>).</summary>
    public const string BareDone = "done";

    public static async Task<SettingsReply> SendAsync(NodeClient client, string verb, string[] args, string who, CancellationToken cancellationToken)
    {
        try
        {
            var envelope = await client.SendAsync(new CommandRequest { Verb = verb, Target = Verbs.NodeTarget, Args = args, Who = who }, cancellationToken);
            return envelope.Success && envelope.Response is { Ok: true } result
                ? new SettingsReply(result.Way ?? BareDone, ReplyKind.Done, result.Setting)
                : new SettingsReply($"refused: {envelope.Response?.Error ?? envelope.Error}", ReplyKind.Refused);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException)
        {
            // A restart for the change can close the connection before the answer is read: the page reads again.
            return new SettingsReply($"no answer ({ex.Message}); the node may be restarting", ReplyKind.NoAnswer);
        }
    }
}
