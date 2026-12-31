namespace Pilot.Node.Sessions;

/// <summary>
/// The folders of the node's own one-shot <c>claude -p</c> calls (the summary, a flight's doing line, an idea's merge or repo choice, a script's review), each a
/// folder under the data folder so no project's <c>CLAUDE.md</c> is read. One source for the folders' names: the callers run in them and the
/// tracker hides them (<see cref="SessionTrackerOptions.HiddenFolders"/>), so a listed one-shot is no session row (pilot #2038).
/// </summary>
public static class NodeFolders
{
    /// <summary>The summary model's folder.</summary>
    public static string Summary(string dataFolder) => Path.Combine(dataFolder, "summary");

    /// <summary>The doing line model's folder.</summary>
    public static string Doing(string dataFolder) => Path.Combine(dataFolder, "doing");

    /// <summary>The folder of the one-shots that need no repo (an idea's merge and repo choice), which ran in the temp folder.</summary>
    public static string OneShot(string dataFolder) => Path.Combine(dataFolder, "oneshot");

    /// <summary>The script reviewer's folder: a call per script a session hands the node, 5,315 of DE1's 8,845 session rows before it was hidden (2026-12-31).</summary>
    public static string ScriptReview(string dataFolder) => Path.Combine(dataFolder, "script-review");

    /// <summary>The relay's throwaway session's folder.</summary>
    public static string Relay(string dataFolder) => Path.Combine(dataFolder, "relay");

    /// <summary>Every folder whose sessions are the node's own plumbing and get no row.</summary>
    public static IReadOnlyList<string> Hidden(string dataFolder) => [Relay(dataFolder), Summary(dataFolder), Doing(dataFolder), OneShot(dataFolder), ScriptReview(dataFolder)];
}

/// <summary>Makes a one-shot's folder and answers it, or the temp folder for none.</summary>
internal static class OneShotFolder
{
    public static string Of(string? folder)
    {
        if (folder is null)
        {
            return Path.GetTempPath();
        }
        Directory.CreateDirectory(folder);
        return folder;
    }
}
