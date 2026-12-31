using System.Runtime.Versioning;
using SharpAstro.AppShell;

namespace Pilot.Contracts;

/// <summary>
/// Where the small secrets of this user are kept: in Windows' Credential Manager (under <c>pilot/</c>), elsewhere in files that only the user can read. A data folder other than the user's own (a second node's, a test's) has
/// its own, in files in that folder.
/// </summary>
/// <param name="Store">What keeps them, each under its name.</param>
/// <param name="Where">Where the one of a name is, for a sentence to the person.</param>
public sealed record UserSecrets(ICredentialStore Store, Func<string, string> Where)
{
    /// <summary>
    /// Set by the test assemblies; null in production. Called before the user's own secrets are touched, it throws to refuse: a test has a folder of its own (its node's data folder, or the one <c>PILOT_CLIENT_GRANTS</c>
    /// names a file in).
    /// </summary>
    public static Action? Guard { get; set; }

    /// <summary>The secrets that go with the data folder <paramref name="folder"/>: the user's own for the default one.</summary>
    public static UserSecrets For(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (AreTheUsersOwn(folder) && OperatingSystem.IsWindows())
        {
            return new(OfWindows("pilot"), static name => $"Windows' Credential Manager (pilot/{name})");
        }
        return new(new FileCredentialStore(folder), name => Path.Combine(folder, name + ".cred"));
    }

    /// <summary>Whether what goes with the data folder <paramref name="folder"/> is the user's own: it is the default one. A test that asks for that is refused (<see cref="Guard"/>).</summary>
    public static bool AreTheUsersOwn(string folder)
    {
        var isDefault = string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(NodeSocket.DefaultDataFolder)),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        if (isDefault)
        {
            Guard?.Invoke();
        }
        return isDefault;
    }

    /// <summary>Windows' Credential Manager, for secrets of any length, under names that begin with <paramref name="prefix"/>.</summary>
    [SupportedOSPlatform("windows")]
    internal static LongSecrets OfWindows(string prefix) => new(new WindowsCredentialStore(prefix), LongSecrets.MostOfWindows);
}
