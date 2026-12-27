namespace Pilot.Node.Flights;

/// <summary>
/// The arguments of a one-shot <c>claude -p</c> that judges or words something from what an issue or an idea says. It has the tools that are named and no other, no MCP
/// server, none of a person's or a repo's settings, and leaves no session. So whatever the text it is given asks for, it runs nothing, and what it answers is a proposal.
/// </summary>
internal static class OneShotCall
{
    /// <summary>The tools of a call that may look into files: those of the folder it runs in, and of the one it is given.</summary>
    public const string Reading = "Read,Glob,Grep";

    /// <param name="tools">The tools it has, by their names with commas between; none by default.</param>
    /// <param name="folder">A folder beside its own that it may read.</param>
    public static string[] Args(string model, string tools = "", string? folder = null) =>
        ["-p", "--model", model, "--tools", tools, "--strict-mcp-config", "--no-session-persistence", "--restricted", .. folder is null ? Array.Empty<string>() : ["--add-dir", folder]];
}
