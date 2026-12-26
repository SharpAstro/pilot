namespace Pilot.Contracts;

/// <summary>
/// Folders for what a command writes down and can make again: copies of pictures, an answer until it is saved. Only this user can write to one. On Windows the temp folder is the user's own. Elsewhere it can be everybody's, and
/// a folder there belongs to who made it first, so it is under the user's cache folder (<c>$XDG_CACHE_HOME</c>, else <c>~/.cache</c>) there.
/// </summary>
public static class ScratchFolder
{
    /// <summary>The folder called <paramref name="name"/>, made when it is not there.</summary>
    public static string Of(string name)
    {
        if (OperatingSystem.IsWindows())
        {
            return Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), name)).FullName;
        }
        var cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { } named && Path.IsPathFullyQualified(named)
            ? named
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify), ".cache");
        return Directory.CreateDirectory(Path.Combine(cache, NodeSocket.FolderName, name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;
    }
}
