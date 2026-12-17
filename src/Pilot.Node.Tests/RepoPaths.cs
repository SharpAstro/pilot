namespace Pilot.Node.Tests;

/// <summary>Finds the repo's folders by walking up from the test's directory to the one holding src/Pilot.slnx.</summary>
internal static class RepoPaths
{
    /// <summary>The folder that holds <c>src/Pilot.slnx</c>.</summary>
    public static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Pilot.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("no folder holding src/Pilot.slnx above the test's directory");
    }

    /// <summary>The <c>src</c> folder under <see cref="Root"/>.</summary>
    public static string Src() => Path.Combine(Root(), "src");
}
