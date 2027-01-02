using System.Collections.Immutable;
using System.Globalization;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The group "Remote connections" of the Settings page (#774, design DSN-7): the switch, what is still to do before it can be pressed, how it stands, the paired devices, what they can do, and the newest lines
/// of the audit log; and the whole log, which takes the settings' place.
/// </summary>
internal sealed partial class SettingsView<TSurface>
{
    /// <summary>How many of the audit log's lines the group shows.</summary>
    internal const int AuditLines = 4;

    // The columns, design units. Below a room of this the parts of a row go under each other.
    private const float RemoteWideMin = 700f;
    private const float LastWidth = 190f;
    private const float AllowedWidth = 90f;
    private const float ButtonWidth = 200f;
    private const float AuditTimeWidth = 100f;
    private const float AuditDeviceWidth = 190f;
    private const float AuditResultWidth = 270f;
    private const float RemoteRowHeight = 36f;

    // After a button that leads to another page of pilot's.
    private const string Onward = " ›";

    /// <summary>Reads how the remote connections stand, with that many of the newest lines of the audit log; null where there is no node to read, and from one that has none.</summary>
    public Func<int, CancellationToken, Task<RemotePage?>>? LoadRemote { get; set; }

    /// <summary>Reads a part of the audit log: before the line with that number (the newest when null), with these words, and only one kind.</summary>
    public Func<long?, string?, string?, CancellationToken, Task<RemoteAuditPage>>? LoadRemoteAudit { get; set; }

    /// <summary>Goes where a device is paired; null where the host has no such page.</summary>
    public Action? OnPairDevice { get; set; }

    /// <summary>Opens a folder of this machine in another program; null where the host cannot.</summary>
    public Action<OwnPath>? OnOpenPath { get; set; }

    /// <summary>The clock of the person who looks, for a test to set.</summary>
    internal TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;

    private static RGBAColor32 Bad => Palette.Current.Failed;

    private RemotePage? _remote;
    private CancellationTokenSource? _readingRemote;
    private bool _remoteCanShown;

    /// <summary>How the remote connections stand, as last read; null before the first answer and on a node that has none.</summary>
    internal RemotePage? Remote => Volatile.Read(ref _remote);

    private void ReadRemotely()
    {
        if (_readingRemote is null && LoadRemote is not null)
        {
            var reading = _readingRemote = new CancellationTokenSource();
            _ = LoopAsync(ReadRemoteAsync, Every, reading, () => _readingRemote = null);
        }
        if (_readingAudit is null && _auditOpen && LoadRemoteAudit is not null)
        {
            var reading = _readingAudit = new CancellationTokenSource();
            _ = LoopAsync(token => _auditOpen ? ReadAuditAsync(older: false, token) : reading.CancelAsync(), Every, reading, () => _readingAudit = null);
        }
    }

    private async Task ReadRemoteAsync(CancellationToken cancellationToken)
    {
        if (LoadRemote is not { } load)
        {
            return;
        }
        try
        {
            if (await load(AuditLines, cancellationToken).ConfigureAwait(false) is { } page)
            {
                Volatile.Write(ref _remote, page);
                Changed?.Invoke();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            // What was read before stands, and the settings beside it say that the node does not answer.
        }
    }

    // --- the group ------------------------------------------------------------------------------------------------------------------------

    /// <summary>How it stands, in the heading: it is seen while the group is folded too.</summary>
    internal static (string Text, RGBAColor32 Ink)? RemoteState(RemotePage page) => page switch
    {
        { On: false } => ("off", Body),
        { State: RemoteStates.Connected } => (page.Devices.Where(d => d.ConnectedSince is not null).ToArray() is [var one] ? $"{one.Name} connected" : $"{page.Devices.Count(d => d.ConnectedSince is not null)} devices connected", Body),
        { State: RemoteStates.NoNetwork } => ("on, no network", Todo),
        { State: RemoteStates.Refused } => ("on, refused", Bad),
        { State: RemoteStates.NoLog } => ("on, stopped", Bad),
        _ => ("on", Body),
    };

    /// <param name="inClaude">The setting that has approvals asked in the Claude app too; null from a node without it.</param>
    private void RemotePieces(SettingRow allow, SettingRow? inClaude, RemotePage page, Action<Part, Layout.Node, string?[]> add, DateTimeOffset now)
    {
        var left = page.Steps.Count(s => !s.Ok);
        add(Part.Row, RemoteSwitchRow(allow, page, left), [allow.Label, allow.Detail, allow.Key]);
        if (!page.On || page.State == RemoteStates.Refused)
        {
            if (page.On)
            {
                add(Part.Row, RemoteStatePanel(page, now), ["Relay", page.Line]);
            }
            if (left > 0)
            {
                add(Part.Row, StepsPanel(page.Steps, left), ["Steps", "sign in, request access, pair a device, relay"]);
            }
            if (!page.On)
            {
                add(Part.Row, OutwardLine(page), ["connect from this computer", "to your other computers"]);
                return;
            }
        }
        else
        {
            add(Part.Row, RemoteStatePanel(page, now), ["Connected", page.Line, .. page.Devices.Select(d => d.Name)]);
        }
        add(Part.Row, DevicesHead(), ["Paired devices", "Last connected", "Allowed"]);
        if (page.Devices.Length == 0)
        {
            add(Part.Row, Layout.Builder.HStack(Layout.Builder.Text("No device is paired with this computer", 13f, Body).Selectable().WAuto(), PairButton()).WithGap(14f).CrossCenter().Pad(8f, 4f).RowH(RemoteRowHeight), ["no paired device"]);
        }
        foreach (var device in page.Devices)
        {
            add(Part.Row, DeviceRow(device, now), [device.Name, device.Key, "device"]);
            if (device.May.Length > 0)
            {
                add(Part.Row, MayRow(device), [device.Name, "without asking", "Revoke permission", .. device.May.Select(m => m.What)]);
            }
        }
        add(Part.Row, CanDo(), ["What remote devices can do", .. Can.SelectMany(c => c.What)]);
        if (inClaude is not null)
        {
            add(Part.Row, SwitchRow(inClaude, inClaude.Value == "on", locked: null, Faint), [inClaude.Label, inClaude.Detail, inClaude.Key]);
        }
        add(Part.Row, AuditHead(page), ["Audit log", "every connection and request"]);
        if (page.Audit.Length > 0)
        {
            add(Part.Row, AuditColumns(), ["Time", "Device", "Request", "Result"]);
        }
        foreach (var entry in page.Audit)
        {
            add(Part.Row, AuditRow(entry, now, whole: false), [entry.What, entry.Why, entry.Device]);
        }
    }

    // The other way round needs no switch: this computer connects to the others with the first two steps done. Said while the switch is off, as somebody who only wants that would else look for what to switch on.
    private Layout.Node OutwardLine(RemotePage page)
    {
        var first = page.Steps.TakeWhile(s => s.Key is SignInKeys.Check or RemoteKeys.Access).ToArray();
        return first.All(s => s.Ok)
            ? Framed(StateLine(Layout.IconKind.Success, Ok, "This computer can connect to your others remotely", "That works with the switch off. They have to allow remote connections themselves.", button: null), Palette.Current.CardBorder)
            : Framed(StateLine(Layout.IconKind.Info, Dim, "To connect from this computer to your others, steps 1 and 2 are enough", "The switch is for the other way round.", button: null), Palette.Current.CardBorder);
    }

    // The switch: locked while something is still to do before it can be turned on, and never when it is on.
    private Layout.Node RemoteSwitchRow(SettingRow allow, RemotePage page, int left) =>
        SwitchRow(allow, page.On, !page.On && left > 0 ? $"Finish the {(left == 1 ? "step" : $"{left} steps")} below first" : null,
            page.On && page.State is RemoteStates.Refused or RemoteStates.NoLog ? Bad : page.On && page.State == RemoteStates.NoNetwork ? Todo : Faint);

    // A switch of the group, its name and its control on one middle. <paramref name="locked"/> says why it takes no press.
    private Layout.Node SwitchRow(SettingRow setting, bool on, string? locked, RGBAColor32 edge)
    {
        var action = $"settings:set:{setting.Key}";
        var turn = on ? "off" : "on";
        var controls = new List<Layout.Node>
        {
            locked is not null || Send is null ? SwitchOf(on, null, action) : NodeSwitch(on, action, () => Act(Verbs.Set, [setting.Key, turn], $"{setting.Label}: turning {turn}…", action)),
        };
        if (locked is not null)
        {
            controls.Add(Layout.Builder.Text(locked, 12f, Todo).Selectable().WAuto());
        }
        var title = Layout.Builder.Text(setting.Label, 14f, Bright).Selectable();
        var state = Layout.Builder.Text(setting.Source == SettingSources.CommandLine ? "from the node's command line, which wins" : setting.Source == SettingSources.File ? "saved" : "default", 11f, Dim).Selectable().RowH(18f);
        var stripe = Layout.Builder.Spacer().Bg(edge).WFixed(StripeWidth).HStar();
        var hint = WrappedProse.Of(setting.Detail, 12f, Dim).HAuto();
        if (IsNarrow)
        {
            return Layout.Builder.HStack(stripe, Layout.Builder.VStack(Layout.Builder.HStack([title.WAuto(), .. controls]).WithGap(10f).CrossCenter().RowH(ControlH), hint).WithGap(4f).WStar().HAuto())
                .WithGap(14f).Pad(8f, 6f).WStar().HAuto();
        }
        return Layout.Builder.HStack(stripe, Layout.Builder.VStack(title.RowH(ControlH), state).WFixed(TitleWidth),
                Layout.Builder.VStack(Layout.Builder.HStack([.. controls]).WithGap(14f).CrossCenter().RowH(ControlH), hint).WithGap(4f).WStar().HAuto())
            .WithGap(14f).Pad(8f, 6f).WStar().HAuto();
    }

    // A framed part of the group, its edge the group's own colour for what it says.
    private static Layout.Node Framed(Layout.Node inside, RGBAColor32 edge) =>
        Layout.Builder.VStack(inside.Pad(12f, 8f).WStar().HAuto().Bg(Palette.Current.PanelBg).Border(edge, 1f, 6f)).Pad(0f, 4f).WStar().HAuto();

    // How it stands: one line with its mark, what helps, and the button for it. A connected device has a frame of its own.
    private Layout.Node RemoteStatePanel(RemotePage page, DateTimeOffset now)
    {
        if (page.State == RemoteStates.Connected)
        {
            return Layout.Builder.VStack([.. page.Devices.Where(d => d.ConnectedSince is not null).Select(d => Connected(d, now))]).WStar().HAuto();
        }
        var (icon, ink, title, sub) = page.State switch
        {
            RemoteStates.NoLog => (Layout.IconKind.Error, Bad, "The audit log cannot be written, so remote connections are stopped", page.Line),
            RemoteStates.Refused => (Layout.IconKind.Error, Bad, First(page.Line), Rest(page.Line)),
            RemoteStates.NoNetwork => (Layout.IconKind.Warning, Todo, First(page.Line), "It tries again by itself."),
            RemoteStates.Ready => (Layout.IconKind.Success, Ok, "Ready, no device connected", ""),
            _ => (Layout.IconKind.Info, Dim, "Connecting to the relay…", ""),
        };
        var since = page.State is RemoteStates.Refused or RemoteStates.NoNetwork && page.Since is { } at ? $", {Clock(at)}" : "";
        var button = page.Fix switch
        {
            SignInKeys.Check => NodePill("Sign in with GitHub", "settings:remote:sign-in", () => Act(Verbs.Setup, [SignInKeys.Check], "Signing in with GitHub…", "settings:remote:sign-in")),
            RemoteKeys.Access => AccessButton("Request access"),
            // No step here helps: the line says what does.
            _ => null,
        };
        return Framed(StateLine(icon, ink, title + since, sub, button), page.State is RemoteStates.Ready or RemoteStates.Connecting ? Palette.Current.CardBorder : ink);

        // The node says what is wrong, and after a colon what to do about it.
        static string First(string line) => line.Split(':', 2)[0];
        static string Rest(string line) => line.Split(':', 2) is [_, var rest] && rest.Trim() is { Length: > 0 } todo ? $"{char.ToUpperInvariant(todo[0])}{todo[1..]}." : "";
    }

    private Layout.Node Connected(RemoteDevice device, DateTimeOffset now)
    {
        var action = $"settings:remote:end:{device.Key}";
        var asked = device.LastRequest is { } at ? $"last request {(now - at < TimeSpan.FromSeconds(5) ? "just now" : SessionLine.Ago(now - at))}" : "no request yet";
        return Framed(StateLine(Layout.IconKind.Laptop, Chosen, $"{device.Name} connected, since {Clock(device.ConnectedSince ?? now)}", asked,
            Send is null ? null : NodePill("Disconnect", action, () => Act(Verbs.Setup, [RemoteKeys.Disconnect, device.Name], $"{device.Name}: disconnecting…", action))), Chosen);
    }

    private Layout.Node StateLine(Layout.IconKind icon, RGBAColor32 ink, string title, string sub, Layout.Node? button)
    {
        var words = new List<Layout.Node> { WrappedProse.Of(title, 14f, Bright).HAuto() };
        if (sub.Length > 0)
        {
            words.Add(WrappedProse.Of(sub, 12f, Body).HAuto());
        }
        var parts = new List<Layout.Node> { Layout.Builder.Icon(icon, 20f, ink).WFixed(24f).HFixed(24f), Layout.Builder.VStack([.. words]).WithGap(2f).WStar().HAuto() };
        if (button is not null)
        {
            parts.Add(button);
        }
        return Layout.Builder.HStack([.. parts]).WithGap(10f).CrossCenter().WStar().HAuto();
    }

    private Layout.Node AccessButton(string label)
    {
        const string action = "settings:remote:access";
        return NodePill(label, action, () => Act(Verbs.Setup, [RemoteKeys.Access], "Requesting access to the relay…", action));
    }

    private Layout.Node PairButton() => OnPairDevice is { } pair ? Pill("Pair a device" + Onward, "settings:remote:pair", pair) : Layout.Builder.Spacer().WFixed(0f);

    // What is still to do, in order: the next one has the edge of what is chosen, and each has its one button.
    private Layout.Node StepsPanel(SetupCheck[] steps, int left)
    {
        var next = Array.FindIndex(steps, s => !s.Ok);
        return Framed(Layout.Builder.VStack([
                Layout.Builder.Text($"{left} step{(left == 1 ? "" : "s")} left", 15f, Bright).Selectable().RowH(26f),
                .. steps.Select((step, i) => StepRow(step, i + 1, isNext: i == next))]).WithGap(6f).WStar().HAuto(), Palette.Current.CardBorder);
    }

    private Layout.Node StepRow(SetupCheck step, int number, bool isNext)
    {
        var asked = step is { Ok: false, ByHand.Length: > 0 };
        var line = step.Ok || step.Line.Trim() is not { Length: > 0 } said ? step.Line.Trim() : $"{char.ToUpperInvariant(said[0])}{said[1..]}{(char.IsPunctuation(said[^1]) ? "" : ".")}";
        var words = new List<Layout.Node>
        {
            Layout.Builder.HStack([Layout.Builder.Text(step.Title, 14f, Bright).Selectable().WAuto(), .. asked || step.Code is not null ? new[] { Layout.Builder.Text("Waiting", 12f, Todo).Selectable().WAuto() } : []]).WithGap(10f).CrossCenter().RowH(TitleHeight),
        };
        if (line.Length > 0)
        {
            words.Add(WrappedProse.Of(line, 12f, Body).HAuto());
        }
        if (step.Said is { Length: > 0 } refused)
        {
            words.Add(WrappedProse.Of(refused, 12f, Todo).HAuto());
        }
        if (step.Code is { } code)
        {
            words.Add(CodeRow(code, "settings:remote:code").HAuto());
        }
        // Without a clipboard the command is there to be read and marked.
        if (asked && CopyText is null)
        {
            words.AddRange((step.ByHand ?? []).Select(command => WrappedProse.Of(command, 12f, Bright).HAuto()));
        }
        var row = Layout.Builder.HStack(
                Layout.Builder.Spacer().Bg(step.Ok ? Ok : Todo).WFixed(StripeWidth).HStar(),
                Layout.Builder.Text(step.Ok ? "✓" : number.ToString(CultureInfo.InvariantCulture), step.Ok ? 16f : 13f, step.Ok ? Ok : Body).WFixed(20f),
                Layout.Builder.VStack([.. words]).WithGap(1f).WStar().HAuto(),
                Layout.Builder.HStack(StepButton(step)).WFixed(ButtonWidth))
            .WithGap(10f).CrossCenter().Pad(8f, 4f).WStar().HAuto();
        return isNext ? row.Bg(Palette.Current.RowHoverBg).Border(Chosen, 1f, 4f) : row;
    }

    private Layout.Node StepButton(SetupCheck step)
    {
        if (step.Ok)
        {
            return Layout.Builder.Text("Done", 12f, Ok).Selectable().WAuto();
        }
        if (step.ByHand is { Length: > 0 } commands)
        {
            return CopyText is { } copy ? Pill("Copy the command", "settings:remote:copy", () =>
            {
                copy(string.Join(Environment.NewLine, commands));
                Said = "the command is copied: run it in cloud-ops";
                Changed?.Invoke();
            }) : Layout.Builder.Spacer().WFixed(0f);
        }
        if (step.Fix is not { } fix || Send is null)
        {
            return step.Also is { } also && Send is not null
                ? NodePill(also.Label, $"settings:remote:fix:{also.Key}", () => Act(Verbs.Setup, [also.Key], $"{step.Title}: {also.Label}…", $"settings:remote:fix:{also.Key}"))
                : PairButton();
        }
        return step.Key == RemoteKeys.Access ? AccessButton(fix) : NodePill(fix, $"settings:remote:fix:{step.Key}", () => Act(Verbs.Setup, [step.Key], $"{step.Title}: {fix}…", $"settings:remote:fix:{step.Key}"));
    }

    // --- the devices ----------------------------------------------------------------------------------------------------------------------

    private static Layout.Node DevicesHead() =>
        Layout.Builder.HStack(
                Layout.Builder.Text("Paired devices", 15f, Bright).Selectable().WStar(),
                Layout.Builder.Text("Last connected", 12f, Dim).Selectable().WFixed(LastWidth),
                Layout.Builder.Text("Allowed", 12f, Dim).Selectable().WFixed(AllowedWidth))
            .WithGap(12f).CrossCenter().Pad(8f, 4f).RowH(RemoteRowHeight);

    private Layout.Node DeviceRow(RemoteDevice device, DateTimeOffset now)
    {
        var action = $"settings:remote:device:{device.Key}";
        var (verb, turn) = device.Allowed ? (RemoteKeys.Block, "off") : (RemoteKeys.Allow, "on");
        return Layout.Builder.HStack(
                Layout.Builder.Text(device.Name, 14f, Bright).Whole($"{device.Name} (key {device.Key})").Selectable().WStar(),
                Layout.Builder.Text(LastOf(device, now), 12f, Body).Selectable().WFixed(LastWidth),
                Layout.Builder.HStack(Send is null ? SwitchOf(device.Allowed, null, action) : NodeSwitch(device.Allowed, action, () => Act(Verbs.Setup, [verb, device.Name], $"{device.Name}: turning {turn}…", action))).WFixed(AllowedWidth))
            .WithGap(12f).CrossCenter().Pad(8f, 4f).RowH(RemoteRowHeight);
    }

    // What a device may do for its session without asking, under its own row, and the button that takes that back.
    private Layout.Node MayRow(RemoteDevice device)
    {
        var action = $"settings:remote:revoke:{device.Key}";
        var may = string.Join(" and ", device.May.Select(m => $"{m.What} without asking until {Clock(m.Until)}"));
        return Framed(StateLine(Layout.IconKind.Warning, Todo, $"{device.Name} may {may}", "You allowed it for this session. It ends when the device disconnects, too.",
            Send is null ? null : NodePill("Revoke permission", action, () => Act(Verbs.Setup, [RemoteKeys.Revoke, device.Name], $"{device.Name}: revoking the permission…", action))), Todo);
    }

    /// <summary>When a device was connected last: now, never, or from when to when.</summary>
    internal string LastOf(RemoteDevice device, DateTimeOffset now) => device switch
    {
        { ConnectedSince: { } since } => $"connected now, since {Clock(since)}",
        { LastConnected: { } from, LastEnded: { } to } => $"{DayOf(from, now)}, {Clock(from)} to {Clock(to)}",
        { LastConnected: { } from } => $"{DayOf(from, now)}, {Clock(from)}",
        _ => "never",
    };

    private DateTimeOffset Here(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, Zone);

    private string Clock(DateTimeOffset at) => Here(at).ToString("HH:mm", CultureInfo.InvariantCulture);

    private string DayOf(DateTimeOffset at, DateTimeOffset now) => (Here(now).Date - Here(at).Date).Days switch
    {
        0 => "today",
        1 => "yesterday",
        _ => Here(at).ToString(Here(at).Year == Here(now).Year ? "d MMM" : "d MMM yyyy", CultureInfo.InvariantCulture),
    };

    // --- what they can do -----------------------------------------------------------------------------------------------------------------

    /// <summary>What a remote device can do, in three lists: what the node's rules say (<c>RemoteRules</c>), for the person.</summary>
    internal static readonly (string Title, string[] What)[] Can =
    [
        ("Allowed", ["View flights, cards, sessions and decisions", "Message the watchtower", "Answer the cards that are for you", "View and cancel their own jobs"]),
        ("Needs your approval", ["Run a job, which can be any command", "Merge or land a flight", "Run failed checks again", "Answer a card that rings", "Update or restart pilot"]),
        ("Not allowed", ["Change settings or pair devices", "Read files, transcripts or this log"]),
    ];

    private Layout.Node CanDo()
    {
        const string title = "What remote devices can do";
        var heading = Layout.Builder.HStack(
                Layout.Builder.Icon(_remoteCanShown ? Layout.IconKind.CaretDown : Layout.IconKind.CaretRight, 12f, Body).WFixed(16f).HStar(),
                Layout.Builder.Text(title, 15f, Bright).WAuto(),
                Layout.Builder.Text(_remoteCanShown ? "" : "view, message the watchtower and answer cards", 12f, Dim).WStar())
            .WithGap(10f).CrossCenter().Pad(8f, 4f).RowH(RemoteRowHeight)
            .BgHover(Palette.Current.RowHoverBg)
            .Follows(new HitResult.ButtonHit("settings:remote:can"), _ => Toggle())
            .Activatable(_ => Toggle())
            .WithTooltip(_remoteCanShown ? $"Fold \"{title}\" away" : "Show what is allowed, what needs your approval and what is not allowed");
        if (!_remoteCanShown)
        {
            return heading;
        }
        var lists = Can.Select((list, i) =>
        {
            var (mark, ink) = i switch { 0 => ("✓", Ok), 1 => ("?", Todo), _ => ("✗", Bad) };
            return Layout.Builder.VStack([
                    Layout.Builder.HStack(Layout.Builder.Text(mark, 14f, ink).WFixed(16f), Layout.Builder.Text(list.Title, 14f, Bright).Selectable().WStar()).WithGap(4f).CrossCenter().RowH(TitleHeight),
                    .. list.What.Select(what => WrappedProse.Of(what, 12f, Body).HAuto())])
                .WithGap(4f).Pad(12f, 8f).WStar().HAuto().Bg(Palette.Current.PanelBg).Border(Palette.Current.CardBorder, 1f, 6f);
        }).ToArray();
        var body = IsNarrow ? Layout.Builder.VStack([.. lists]).WithGap(8f) : Layout.Builder.HStack([.. lists]).WithGap(8f);
        return Layout.Builder.VStack(heading, body.Pad(0f, 4f).WStar().HAuto()).WStar().HAuto();

        void Toggle()
        {
            _remoteCanShown = !_remoteCanShown;
            Changed?.Invoke();
        }
    }

    // --- the audit log --------------------------------------------------------------------------------------------------------------------

    private Layout.Node AuditHead(RemotePage page) =>
        Layout.Builder.HStack(
                Layout.Builder.Text("Audit log", 15f, Bright).Selectable().WAuto(),
                Layout.Builder.Text(page.Audit.Length == 0 ? "nothing yet" : "every connection and request, refused ones too", 12f, Dim).WStar(),
                page.AuditCount == 0 || LoadRemoteAudit is null ? Layout.Builder.Spacer().WFixed(0f) : Pill($"See all {page.AuditCount.ToString("N0", CultureInfo.InvariantCulture)}{Onward}", "settings:audit:open", OpenAudit))
            .WithGap(12f).CrossCenter().Pad(8f, 4f).RowH(RemoteRowHeight);

    private Layout.Node AuditColumns()
    {
        static Layout.Node Head(string text) => Layout.Builder.Text(text, 13f, Body);
        Layout.Node[] middle = IsNarrow ? [Head("Device and request").WStar()] : [Head("Device").WFixed(AuditDeviceWidth), Head("Request").WStar()];
        return Layout.Builder.HStack([Head("Time").WFixed(AuditTimeWidth), .. middle, Head("Result").WFixed(AuditResult)])
            .WithGap(12f).CrossCenter().Pad(8f, 0f).RowH(26f).Bg(HeaderBg);
    }

    private bool IsNarrow => RowRoom < RemoteWideMin;

    private float AuditResult => IsNarrow ? AuditTimeWidth * 2 : AuditResultWidth;

    // One line: when, whose, what and how it ended, with the reason under that. In the group a line of another day says its day.
    private Layout.Node AuditRow(RemoteAuditEntry entry, DateTimeOffset now, bool whole)
    {
        var (mark, ink, word) = entry switch
        {
            { Kind: RemoteAuditKinds.Disconnect } => ("", Body, ""),
            { Result: RemoteAuditResults.Allowed } => ("✓", Ok, "Allowed"),
            { Result: RemoteAuditResults.Refused } => ("✗", Bad, "Refused"),
            { Result: RemoteAuditResults.Failed } => ("✗", Bad, "Failed"),
            { Result: RemoteAuditResults.Waiting } => ("…", Todo, entry.Why is null ? "Waits for your approval" : "In progress"),
            _ => ("", Body, "Changed"),
        };
        var time = whole ? Here(entry.At).ToString("HH:mm:ss", CultureInfo.InvariantCulture) : DayOf(entry.At, now) is "today" ? Clock(entry.At) : $"{Here(entry.At).ToString("d MMM", CultureInfo.InvariantCulture)} {Clock(entry.At)}";
        var results = new List<Layout.Node>();
        if (word.Length > 0)
        {
            results.Add(Layout.Builder.HStack(Layout.Builder.Text(mark, 13f, ink).WFixed(16f), Layout.Builder.Text(word, 13f, Body).Selectable().WStar()).CrossCenter().RowH(20f));
        }
        if (entry.Why is { Length: > 0 } why)
        {
            results.Add(WrappedProse.Of(why, 12f, word.Length > 0 ? Dim : Body, maxLines: 3).HAuto().Pad(word.Length > 0 ? 16f : 0f, 0f));
        }
        var what = WrappedProse.Of(entry.What, 13f, Body, maxLines: 3).WithTooltip(entry.Sent is null ? entry.What : $"{entry.What}\n{entry.Sent}").HAuto();
        var device = Layout.Builder.Text(DeviceOf(entry), 13f, Body).Whole(entry.Key is null ? DeviceOf(entry) : $"{DeviceOf(entry)}, key {entry.Key}").Selectable();
        Layout.Node[] middle = IsNarrow ? [Layout.Builder.VStack(device.WStar().HFixed(20f), what).WStar().HAuto()] : [device.WFixed(AuditDeviceWidth), what.WStar()];
        return Layout.Builder.HStack([
                Layout.Builder.Text(time, 13f, Body).Selectable().WFixed(AuditTimeWidth), .. middle,
                Layout.Builder.VStack([.. results]).WFixed(AuditResult).HAuto()])
            .WithGap(12f).CrossCenter().Pad(8f, 4f).WStar().HAuto();
    }

    /// <summary>Whose an entry is: a device by its name, one that is not known by its key, and what was changed here by whoever did.</summary>
    internal static string DeviceOf(RemoteAuditEntry entry) => entry switch
    {
        { Device: { Length: > 0 } name } => name,
        { Kind: RemoteAuditKinds.Change, Doer: RemoteAuditDoers.Fleet } => "the fleet",
        { Kind: RemoteAuditKinds.Change, Doer: not null } => "this computer",
        { Kind: RemoteAuditKinds.Change, By: { Length: > 0 } by } => $"this computer ({by})",
        { Kind: RemoteAuditKinds.Change } => "this computer (you)",
        { Key: { Length: > 0 } key } => $"unknown device ({key})",
        _ => "unknown device",
    };

    // --- the whole log --------------------------------------------------------------------------------------------------------------------

    // The lines read so far, the newest first, for one search; Next: before which line there are more.
    private sealed record AuditSeen(string Query, string? Only, RemoteAuditEntry[] Entries, long? Next, int Unreadable, string? Problem = null);

    private static readonly (string Label, string? Only)[] AuditOnly = [("All", null), ("Refused", RemoteAuditResults.Refused), ("Changes", RemoteAuditKinds.Change)];

    private ListScrollController _auditScroll = new() { Mode = ScrollBarMode.Interactive };
    private AuditSeen? _audit;
    private CancellationTokenSource? _readingAudit;
    private volatile bool _auditOpen;
    private int _auditPart;
    private string _auditAsked = "";
    private long _auditTicket;

    /// <summary>The box above the whole audit log.</summary>
    internal TextInputState AuditSearch { get; } = new() { Placeholder = "Search the audit log" };

    /// <summary>Whether the whole audit log is shown, in the place of the settings.</summary>
    internal bool AuditShown => _auditOpen;

    /// <summary>Shows the whole audit log.</summary>
    internal void OpenAudit()
    {
        _auditOpen = true;
        Changed?.Invoke();
    }

    /// <summary>Goes back to the settings, which stand where they stood.</summary>
    internal void LeaveAudit()
    {
        _auditOpen = false;
        AuditSearch.Clear();
        (_auditPart, _auditAsked) = (0, "");
        Volatile.Write(ref _audit, null);
        Changed?.Invoke();
    }

    private async Task ReadAuditAsync(bool older, CancellationToken cancellationToken)
    {
        if (LoadRemoteAudit is not { } load)
        {
            return;
        }
        var (query, only, seen) = (AuditSearch.Text.Trim(), AuditOnly[_auditPart].Only, Volatile.Read(ref _audit));
        var same = seen is not null && seen.Query == query && seen.Only == only ? seen : null;
        if (older && same?.Next is null)
        {
            return;
        }
        var ticket = Interlocked.Increment(ref _auditTicket);
        AuditSeen next;
        try
        {
            var part = await load(older ? same?.Next : null, query.Length == 0 ? null : query, only, cancellationToken).ConfigureAwait(false);
            // What is read again takes the place of what it was; older lines that were read before stay after it.
            var last = part.Entries.Length > 0 ? part.Entries[^1].No : long.MaxValue;
            next = older && same is not null ? new AuditSeen(query, only, [.. same.Entries, .. part.Entries], part.Next, Math.Max(same.Unreadable, part.Unreadable))
                : same is not null && part.Next is not null && same.Entries.Any(e => e.No < last) ? new AuditSeen(query, only, [.. part.Entries, .. same.Entries.Where(e => e.No < last)], same.Next, Math.Max(same.Unreadable, part.Unreadable))
                : new AuditSeen(query, only, part.Entries, part.Next, part.Unreadable);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            next = (same ?? new AuditSeen(query, only, [], null, 0)) with { Problem = ex.Message };
        }
        // Only the newest answer counts: what was typed meanwhile has asked anew.
        if (_auditOpen && ticket == Interlocked.Read(ref _auditTicket))
        {
            Volatile.Write(ref _audit, next);
            Changed?.Invoke();
        }
    }

    private Layout.Node AuditTree(DateTimeOffset now)
    {
        var query = $"{_auditPart}/{AuditSearch.Text.Trim()}";
        if (query != _auditAsked)
        {
            _auditAsked = query;
            // Another search begins at the top, and a fresh controller is that.
            _auditScroll = new ListScrollController { Mode = ScrollBarMode.Interactive };
            _ = ReadAuditAsync(older: false, CancellationToken.None);
        }
        var seen = Volatile.Read(ref _audit);
        var count = Remote?.AuditCount ?? 0;
        var header = TopBar.Build(new PageHeader("Audit log")
        {
            Counts = $"{Owner} · {count.ToString("N0", CultureInfo.InvariantCulture)} line{(count == 1 ? "" : "s")}",
            Source = Said ?? "Written before a request is carried out, and never trimmed.",
        }, new TopBarParts(null, null, Autopilot, About, Night));
        var parts = new List<Layout.Node>
        {
            BackRow.Pill("Settings", "settings:audit:back", LeaveAudit),
            Layout.Builder.TextInput(AuditSearch, 13f, FieldColors()).Bg(FieldBg).WStar(1f, SearchFloor, SearchWidth).HFixed(AboutCard.HeaderButton),
            Bar("settings:audit:only", [.. AuditOnly.Select((o, i) => (o.Label, $"settings:audit:only:{i}"))], _auditPart, i =>
            {
                _auditPart = i;
                Changed?.Invoke();
            }),
        };
        if (OnOpenPath is { } open && Remote?.AuditFolder is { Length: > 0 } folder && OwnPath.Of(null, folder) is { } path)
        {
            parts.Add(Pill("Open the folder" + Followable.Away, "settings:audit:folder", () => open(path)));
        }
        var bar = IsNarrow && parts.Count > 3
            ? Layout.Builder.VStack(Layout.Builder.HStack([.. parts[..2]]).WithGap(8f).CrossCenter().RowH(SearchRowHeight), Layout.Builder.HStack([.. parts[2..]]).WithGap(8f).CrossCenter().RowH(SearchRowHeight)).Pad(Gutter, 0f).WStar().HAuto()
            : Layout.Builder.HStack([.. parts]).WithGap(8f).CrossCenter().Pad(Gutter, 4f).RowH(SearchRowHeight);

        var rows = new List<Layout.Node>();
        if (seen?.Problem is { } problem)
        {
            rows.Add(WrappedProse.Of($"The audit log could not be read: {problem}", 13f, Bad).Pad(8f, 8f).HAuto());
        }
        if (seen is { Unreadable: > 0 })
        {
            rows.Add(WrappedProse.Of($"{seen.Unreadable} line{(seen.Unreadable == 1 ? "" : "s")} cannot be read or {(seen.Unreadable == 1 ? "is" : "are")} missing: somebody or something changed the files", 13f, Bad).Pad(8f, 8f).HAuto());
        }
        if (seen is null)
        {
            rows.Add(Layout.Builder.Text("reading the audit log…", 13f, Dim).Pad(8f, 8f).RowH(RemoteRowHeight));
        }
        else if (seen is { Entries: [], Problem: null })
        {
            rows.Add(Layout.Builder.Text(seen.Query.Length > 0 ? $"No line has '{seen.Query}'" : "No such line", 13f, Body).Pad(8f, 8f).RowH(RemoteRowHeight));
        }
        string? day = null;
        foreach (var entry in seen?.Entries ?? [])
        {
            var its = LongDayOf(entry.At, now);
            if (its != day)
            {
                day = its;
                rows.Add(Layout.Builder.HStack(Layout.Builder.Text(its, 14f, Bright).Selectable().WStar()).CrossCenter().Pad(8f, 0f).RowH(30f));
            }
            rows.Add(AuditRow(entry, now, whole: true));
        }
        if (seen?.Next is not null)
        {
            rows.Add(Layout.Builder.HStack(Pill("Show older lines", "settings:audit:older", () => _ = ReadAuditAsync(older: true, CancellationToken.None))).Pad(8f, 8f).HAuto());
        }
        var list = Layout.Builder.VStack([.. rows]).WStar().HAuto().WithScroll(_auditScroll).Pad(Gutter, 0f).Stretch();
        return Layout.Builder.VStack(header, bar, Layout.Builder.VStack(AuditColumns()).Pad(Gutter, 0f).WStar().HAuto(), list);
    }

    private string LongDayOf(DateTimeOffset at, DateTimeOffset now) => DayOf(at, now) switch
    {
        "today" => "Today",
        "yesterday" => "Yesterday",
        _ => Here(at).ToString(Here(at).Year == Here(now).Year ? "dddd d MMMM" : "dddd d MMMM yyyy", CultureInfo.InvariantCulture),
    };
}
