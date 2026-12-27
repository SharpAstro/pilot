namespace Pilot.Node.Flights;

/// <summary>
/// The shared C# compiler server (VBCSCompiler), and whether a build that can be its client is alive (pilot #2164). The server outlives the
/// build that started it and computes for whichever build connects next, so its own parent and job say nothing about who it works for.
/// </summary>
internal static class CompilerServer
{
    /// <summary>
    /// Whether the process is the compiler server: the image VBCSCompiler, or dotnet running VBCSCompiler.dll (Linux, older SDKs). The command
    /// line is asked for only of a dotnet.
    /// </summary>
    public static bool Is(string name, Func<string?> commandLine) =>
        Image(name, "VBCSCompiler") || (Image(name, "dotnet") && commandLine() is { } line && Runs(Words(line), "VBCSCompiler.dll"));

    /// <summary>
    /// Whether some process of the table is a building dotnet or MSBuild (MSBuild's <c>/nodemode</c> workers, which outlive a build, are not),
    /// or a live C# or VB compiler, a client in its own right. A dotnet run (also written <c>dotnet file.cs</c>) or dotnet test past its build is none: it stays as the parent of its program, for days for a server (DE1, 2026-12-26),
    /// so it counts only while it has no child but the build's own tools. Command lines are asked for only of processes named dotnet or MSBuild,
    /// and an unreadable one is no evidence of a build. Not every build is seen (src/README.md, the stray sweep): a Visual Studio build, and
    /// the projects a dotnet test still compiles once a test host is its child.
    /// </summary>
    public static bool BuildAlive(IReadOnlyList<ProcessEntry> entries, Func<int, string?> commandLineOf, Func<int, DateTimeOffset?> startOf) =>
        entries.Any(e => IsCompiler(e, commandLineOf)
            || ((Image(e.Name, "dotnet") || Image(e.Name, "msbuild"))
                && commandLineOf(e.Pid) is { } line
                && Builds(line, out var runsAfter)
                && !(runsAfter && PastBuild(e.Pid, entries, commandLineOf, startOf))));

    private static bool IsCompiler(ProcessEntry entry, Func<int, string?> commandLineOf)
    {
        if (Image(entry.Name, "csc") || Image(entry.Name, "vbc"))
        {
            return true;
        }
        if (!Image(entry.Name, "dotnet") || commandLineOf(entry.Pid) is not { } line)
        {
            return false;
        }
        var words = Words(line);
        return Runs(words, "csc.dll") || Runs(words, "vbc.dll");
    }

    /// <summary>Whether a word of a command line starts an MSBuild worker or server node.</summary>
    internal static bool IsNodeSwitch(string word) =>
        word.StartsWith("-nodemode", StringComparison.OrdinalIgnoreCase) || word.StartsWith("/nodemode", StringComparison.OrdinalIgnoreCase);

    // Whether the command line is a build, and whether its process goes on once the build is done (dotnet run and test).
    private static bool Builds(string line, out bool runsAfter)
    {
        var words = Words(line);
        var verb = words.Length > 1 && Image(words[0], "dotnet") ? words.Skip(1).FirstOrDefault(w => !w.StartsWith('-')) ?? "" : "";
        // dotnet file.cs is dotnet run in short.
        var file = verb.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
        runsAfter = file || verb.Equals("run", StringComparison.OrdinalIgnoreCase) || verb.Equals("test", StringComparison.OrdinalIgnoreCase);
        // SiblingSet's reading leaves out dotnet msbuild, which the sibling holds do not count.
        return SiblingSet.IsBuilding(line)
            || (file && !words.Contains("--no-build", StringComparer.OrdinalIgnoreCase))
            || (verb.Equals("msbuild", StringComparison.OrdinalIgnoreCase) && !words.Any(IsNodeSwitch));
    }

    // A child that is no build tool means the program or the test host is up. A process that started before the parent is not its child: its
    // parent's pid was reused.
    private static bool PastBuild(int pid, IReadOnlyList<ProcessEntry> entries, Func<int, string?> commandLineOf, Func<int, DateTimeOffset?> startOf)
    {
        var started = startOf(pid);
        return entries.Any(c => c.ParentPid == pid && c.Pid != pid
            && !(startOf(c.Pid) is { } at && started is { } parent && at < parent)
            && !IsBuildTool(c, commandLineOf));
    }

    private static readonly string[] Tools = ["conhost", "msbuild", "csc", "vbc", "VBCSCompiler"];

    private static bool IsBuildTool(ProcessEntry child, Func<int, string?> commandLineOf)
    {
        if (Tools.Any(t => Image(child.Name, t)))
        {
            return true;
        }
        if (!Image(child.Name, "dotnet") || commandLineOf(child.Pid) is not { } line)
        {
            return false;
        }
        var words = Words(line);
        return Runs(words, "MSBuild.dll") || Runs(words, "csc.dll") || Runs(words, "vbc.dll") || Runs(words, "VBCSCompiler.dll");
    }

    internal static string[] Words(string line) => [.. JobKey.Segments(line).SelectMany(s => s)];

    private static string FileName(string path) => path.Replace('\\', '/').Split('/')[^1];

    internal static bool Runs(string[] words, string dll) => words.Skip(1).Any(w => FileName(w).Equals(dll, StringComparison.OrdinalIgnoreCase));

    // A process's image name, or a command line's first word, without folder or .exe (not Path's: VBCSCompiler.dll is no VBCSCompiler).
    internal static bool Image(string name, string image)
    {
        var file = FileName(name);
        return (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file).Equals(image, StringComparison.OrdinalIgnoreCase);
    }
}
