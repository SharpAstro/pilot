using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;

namespace Pilot.Node;

/// <summary>
/// The Windows System event log read of #1765: from the events' XML (User32 1074 and Kernel-General 12) to the
/// <see cref="MachineRestart"/> the exit record asks for. The parser is pure (a string in, a record out); <see cref="Query"/> is the one real read.
/// </summary>
internal static class MachineRestarts
{
    /// <summary>The longest the event log read may take; a slow or hung wevtutil falls back to the TickCount64 boot.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Each shutdown (1074) after <paramref name="after"/> and the first boot (Kernel-General 12) following it, up to <paramref name="before"/> (this node's start);
    /// null when there is neither. The result's boot is the last boot before <paramref name="before"/>, its shutdown the first, and <see cref="MachineRestart.Restarts"/>
    /// names each one when several fell in the gap. A shutdown with no boot event after it still names a restart (its boot is null).
    /// </summary>
    public static MachineRestart? Parse(string eventsXml, DateTimeOffset after, DateTimeOffset before)
    {
        var shutdowns = new List<(DateTimeOffset At, string By, string Kind)>();
        var boots = new List<DateTimeOffset>();
        foreach (var e in Events(eventsXml))
        {
            var id = e.Id;
            if (id == 1074 && e.Provider.EndsWith("User32", StringComparison.Ordinal) && e.At > after && e.At <= before)
            {
                var (who, what) = Classify(e.Data);
                shutdowns.Add((e.At, who, what));
            }
            else if (id == 12 && e.Provider.EndsWith("Kernel-General", StringComparison.Ordinal) && e.Data.TryGetValue("StartTime", out var start)
                && DateTimeOffset.TryParse(start, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var boot) && boot > after && boot <= before)
            {
                boots.Add(boot);
            }
        }
        if (shutdowns.Count == 0 && boots.Count == 0)
        {
            return null;
        }
        shutdowns.Sort((a, b) => a.At.CompareTo(b.At));
        boots.Sort();
        if (shutdowns.Count == 0)
        {
            return new MachineRestart(boots[^1]);
        }
        var each = new List<MachineRestart>();
        for (var i = 0; i < shutdowns.Count; i++)
        {
            var next = i + 1 < shutdowns.Count ? shutdowns[i + 1].At : DateTimeOffset.MaxValue;
            DateTimeOffset? bootOf = boots.Cast<DateTimeOffset?>().FirstOrDefault(b => b > shutdowns[i].At && b < next);
            each.Add(new MachineRestart(bootOf, shutdowns[i].At, shutdowns[i].By, shutdowns[i].Kind));
        }
        var lastBoot = boots.Count > 0 && boots[^1] > shutdowns[0].At ? boots[^1] : (DateTimeOffset?)null;
        // The restart is the person's only when every shutdown in the gap was; one Windows Update or unknown restart makes it for them.
        var kind = each.FirstOrDefault(r => !r.ByThePerson)?.Kind ?? each[0].Kind;
        var by = string.Join(", then ", each.Select(r => r.By));
        return new MachineRestart(lastBoot, shutdowns[0].At, by, kind, each.Count > 1 ? each : null);
    }

    /// <summary>Who shut down and of what kind, from a 1074 event's parameters: param1 the process, param4 the reason code, param5 restart or power off, param7 the user.</summary>
    internal static (string By, string Kind) Classify(IReadOnlyDictionary<string, string> data)
    {
        string P(string name) => data.TryGetValue(name, out var v) ? v : "";
        var process = P("param1");
        var exe = process.Split('(')[0].Trim();
        exe = exe[(exe.LastIndexOfAny(['\\', '/']) + 1)..];
        var user = P("param7");
        var reason = P("param4");
        var action = P("param5");
        var planned = P("param3").Contains("(Planned)", StringComparison.OrdinalIgnoreCase);
        var name = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
        var by = $"{name} ({(user.Length > 0 ? user : "unknown user")}, {(action.Length > 0 ? action : "restart")}, reason {(reason.Length > 0 ? reason : "?")})";
        if (name.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) || name.Equals("explorer", StringComparison.OrdinalIgnoreCase))
        {
            return (by, MachineRestart.UserKind);
        }
        if (name.Equals("winlogon", StringComparison.OrdinalIgnoreCase) && action.Equals("power off", StringComparison.OrdinalIgnoreCase)
            && user.Equals("NT AUTHORITY\\SYSTEM", StringComparison.OrdinalIgnoreCase) && !planned)
        {
            return (by, MachineRestart.PowerButtonKind);
        }
        if (name.Equals("MoUsoCoreWorker", StringComparison.OrdinalIgnoreCase) || name.Equals("TrustedInstaller", StringComparison.OrdinalIgnoreCase)
            || name.Equals("usoclient", StringComparison.OrdinalIgnoreCase) || name.Equals("wuauclt", StringComparison.OrdinalIgnoreCase))
        {
            return (by, MachineRestart.WindowsUpdateKind);
        }
        return (by, MachineRestart.UnknownKind);
    }

    private sealed record Ev(int Id, string Provider, DateTimeOffset At, Dictionary<string, string> Data);

    private static IEnumerable<Ev> Events(string xml)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse($"<Events>{StripDeclaration(xml)}</Events>");
        }
        catch (System.Xml.XmlException)
        {
            yield break;
        }
        foreach (var e in doc.Descendants().Where(x => x.Name.LocalName == "Event" && x.Parent?.Name.LocalName == "Events"))
        {
            var system = e.Elements().FirstOrDefault(x => x.Name.LocalName == "System");
            var id = system?.Elements().FirstOrDefault(x => x.Name.LocalName == "EventID")?.Value;
            var provider = system?.Elements().FirstOrDefault(x => x.Name.LocalName == "Provider")?.Attribute("Name")?.Value ?? "";
            var created = system?.Elements().FirstOrDefault(x => x.Name.LocalName == "TimeCreated")?.Attribute("SystemTime")?.Value;
            if (!int.TryParse(id, CultureInfo.InvariantCulture, out var number)
                || !DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            {
                continue;
            }
            var data = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var d in e.Elements().Where(x => x.Name.LocalName == "EventData").Elements().Where(x => x.Name.LocalName == "Data"))
            {
                if (d.Attribute("Name")?.Value is { } name)
                {
                    data[name] = d.Value;
                }
            }
            yield return new Ev(number, provider, at, data);
        }
    }

    private static string StripDeclaration(string xml) =>
        xml.StartsWith("<?xml", StringComparison.Ordinal) && xml.IndexOf("?>", StringComparison.Ordinal) is var end and >= 0 ? xml[(end + 2)..] : xml;

    private const string EventFilter = "*[System[(EventID=1074 or EventID=12) and TimeCreated[@SystemTime>='{0}']]]";

    /// <summary>
    /// The real read: <c>wevtutil</c> as a child process (told to <see cref="ProcessStarts"/>), newest first, within <see cref="Deadline"/>. Plain XML in, no
    /// reflection, so it stays Native AOT clean. Returns the output, or null with <paramref name="why"/> set on any failure or timeout.
    /// </summary>
    internal static string? Query(DateTimeOffset after, out string? why)
    {
        why = null;
        try
        {
            var start = new ProcessStartInfo("wevtutil") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("qe");
            start.ArgumentList.Add("System");
            start.ArgumentList.Add("/q:" + string.Format(CultureInfo.InvariantCulture, EventFilter, after.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)));
            start.ArgumentList.Add("/f:xml");
            start.ArgumentList.Add("/rd:true");
            start.ArgumentList.Add("/c:200");
            ProcessStarts.Observe("wevtutil", start);
            using var process = Process.Start(start);
            if (process is null)
            {
                why = "wevtutil did not start";
                return null;
            }
            using var cts = new CancellationTokenSource(Deadline + TimeSpan.FromSeconds(1));
            var output = process.StandardOutput.ReadToEndAsync(cts.Token);
            process.StandardError.ReadToEndAsync(cts.Token).ContinueWith(static _ => { }, TaskScheduler.Default);
            try
            {
                // The shared bounded wait (#1516): it ends the tree when the deadline passes first.
                if (!Flights.ProcessContainment.WaitForExitAsync(process, Deadline, TimeProvider.System, cts.Token).GetAwaiter().GetResult())
                {
                    why = $"wevtutil took more than {Deadline.TotalSeconds:0} s";
                    return null;
                }
                var text = output.GetAwaiter().GetResult();
                if (process.ExitCode != 0)
                {
                    why = $"wevtutil exited {process.ExitCode}";
                    return null;
                }
                return text;
            }
            catch (OperationCanceledException)
            {
                why = $"wevtutil took more than {Deadline.TotalSeconds:0} s";
                return null;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            why = $"{e.GetType().Name}: {e.Message}";
            return null;
        }
    }
}
