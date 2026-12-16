namespace Pilot.Contracts;

/// <summary>The folder a path sits in, for the places that wrote <c>Path.GetDirectoryName(path)!</c> (#1878): a path with no folder, a root or an empty
/// one throws naming the path, instead of passing a null on.</summary>
public static class PathFolder
{
    /// <summary>The folder of <paramref name="path"/>; throws <see cref="InvalidOperationException"/> naming the path when it has none (a root, or empty).</summary>
    public static string Of(string path) =>
        Path.GetDirectoryName(path) is { } folder
            ? folder
            : throw new InvalidOperationException($"the path '{path}' has no folder (it is a root or empty)");
}
