namespace Pilot.Node.Flights;

/// <summary>
/// The toolchain helpers a build leaves behind on purpose or by accident, which nobody needs to decide about (pilot #2142): the stray sweep
/// ends one by itself, once the job or session that left it has ended, and opens no card. This is the one list of them, matched on the
/// exact image name (and the command line where the image is dotnet). <c>mspdbsrv.exe</c> is left out on purpose: it was never seen as a
/// stray, and it serves other compiles.
/// </summary>
internal static class ToolchainHelpers
{
    /// <param name="What">What it is, as the node's line says it.</param>
    /// <param name="Shared">Whether others may be building through it (another job's build, or a person's), so it is ended only while no build is alive.</param>
    /// <param name="Matches">Whether the process is this helper, by its image name and, asked for only where the image is not enough, its command line.</param>
    internal sealed record Helper(string What, bool Shared, Func<string, Func<string?>, bool> Matches);

    internal static readonly IReadOnlyList<Helper> All =
    [
        // Microsoft's C++ telemetry, which cl.exe leaves running: it serves nobody.
        new("the C++ compiler's telemetry helper", Shared: false, (name, _) => CompilerServer.Image(name, "vctip")),
        new("the shared C# compiler server", Shared: true, CompilerServer.Is),
        new("an idle MSBuild node", Shared: true, IsMsBuildNode),
    ];

    /// <summary>The helper the process is, or null when it is none.</summary>
    public static Helper? Of(string name, Func<string?> commandLine) => All.FirstOrDefault(h => h.Matches(name, commandLine));

    // MSBuild.exe, or dotnet running MSBuild.dll, started as a worker or server node.
    private static bool IsMsBuildNode(string name, Func<string?> commandLine)
    {
        var exe = CompilerServer.Image(name, "msbuild");
        if (!exe && !CompilerServer.Image(name, "dotnet"))
        {
            return false;
        }
        if (commandLine() is not { } line)
        {
            return false;
        }
        var words = CompilerServer.Words(line);
        return (exe || CompilerServer.Runs(words, "MSBuild.dll")) && words.Any(CompilerServer.IsNodeSwitch);
    }
}
