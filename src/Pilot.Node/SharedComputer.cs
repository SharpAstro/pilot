using Microsoft.Win32;

namespace Pilot.Node;

/// <summary>
/// Whether other people have an account on this computer. The node's loopback ports, for Claude Code's hooks and the MCP server, are its own only
/// while it runs: what a session says there meanwhile goes to whoever listens, and the answer is theirs. Its socket is in a folder of its user's
/// alone, so on such a computer the hooks and the MCP server go by the socket (the <c>pilot-node hook</c> command and stdio; <see cref="OffThePorts"/>).
/// </summary>
internal static class SharedComputer
{
    private static readonly Lazy<bool> Others = new(() => Any(Accounts, Environment.UserName));

    /// <summary>Whether somebody else has one, asked once a run. A computer that cannot say counts as one with others.</summary>
    public static bool HasOthers => Others.Value;

    /// <summary>
    /// Whether <paramref name="accounts"/> names anybody but <paramref name="own"/>; true when they cannot be read, and when <paramref name="own"/> is not
    /// among them, as they are then not kept in that place (a directory's, on Linux).
    /// </summary>
    internal static bool Any(Func<IEnumerable<string>> accounts, string own)
    {
        try
        {
            var same = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var all = accounts().ToHashSet(same);
            return !all.Contains(own) || all.Count > 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return true;
        }
    }

    private static IEnumerable<string> Accounts() =>
        OperatingSystem.IsWindows() ? OfProfiles()
        : OperatingSystem.IsMacOS() ? Directory.EnumerateDirectories("/Users").Select(Path.GetFileName).OfType<string>().Where(name => name is not ("Shared" or "Guest") && !name.StartsWith('.'))
        : OfPasswd(File.ReadAllLines("/etc/passwd"), Environment.UserName);

    // The people who have signed in to Windows here have a profile: an account of this computer or a domain (S-1-5-21-) or of Entra (S-1-12-1-).
    // The others in the list are services. The one that is this user's own is named as this user, whatever its folder is called.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IEnumerable<string> OfProfiles()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        using var list = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList") ?? throw new IOException("Windows does not say who has a profile");
        return [.. OfProfiles(list.GetSubKeyNames(), identity.User?.Value ?? "", Environment.UserName)];
    }

    /// <summary>The people among the profiles <paramref name="sids"/>: <paramref name="user"/> for the one whose SID is <paramref name="own"/>, the SID for any other.</summary>
    internal static IEnumerable<string> OfProfiles(IEnumerable<string> sids, string own, string user) =>
        sids.Where(sid => sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || sid.StartsWith("S-1-12-1-", StringComparison.Ordinal))
            .Select(sid => string.Equals(sid, own, StringComparison.OrdinalIgnoreCase) || sid.StartsWith(own + ".", StringComparison.OrdinalIgnoreCase) ? user : sid);

    /// <summary>The people in <c>/etc/passwd</c>: <paramref name="own"/>, and the accounts from 1000 up that may log in, less the one for files whose owner is nobody.</summary>
    internal static IEnumerable<string> OfPasswd(IEnumerable<string> lines, string own) =>
        from line in lines
        let fields = line.Split(':')
        where fields.Length >= 7 && int.TryParse(fields[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
            && (fields[0] == own || (id is >= 1000 and < 65534
                && !fields[6].EndsWith("/nologin", StringComparison.Ordinal) && !fields[6].EndsWith("/false", StringComparison.Ordinal)))
        select fields[0];
}
