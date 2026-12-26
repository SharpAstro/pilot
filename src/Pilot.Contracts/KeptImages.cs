namespace Pilot.Contracts;

/// <summary>
/// How a node names the copies of images that it keeps (<c>&lt;id&gt;.&lt;ext&gt;</c>): letters and digits, and the extension of an image. The one rule for the node that keeps a copy and for who fetches it: a name that
/// comes from another machine is held to it before it becomes a file's here.
/// </summary>
public static class KeptImages
{
    /// <summary>The extensions of the images a node keeps, lower case and without the dot.</summary>
    public static readonly string[] Extensions = ["png", "jpg", "jpeg", "gif", "webp", "bmp"];

    /// <summary>Whether <paramref name="id"/> can be the id of a copy.</summary>
    public static bool IsId(string? id) => id is { Length: > 0 and <= 64 } && id.All(char.IsAsciiLetterOrDigit);

    /// <summary><paramref name="ext"/> (with or without its dot, in any case) as a copy has it, or null when it is not an image's.</summary>
    public static string? Extension(string? ext) => ext?.TrimStart('.').ToLowerInvariant() is { } e && Extensions.Contains(e) ? e : null;
}
