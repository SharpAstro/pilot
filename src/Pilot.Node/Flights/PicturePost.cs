using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>What a save with pictures left on GitHub.</summary>
/// <param name="Body">The text GitHub holds after it.</param>
/// <param name="Failure">Why not every picture went up, in gh's words; null when all did.</param>
public sealed record AttachedPictures(string Body, string? Failure);

/// <summary>What came of the pictures of a text: the link each got, by the id its marker names, and why some got none.</summary>
/// <param name="Links">The GitHub link of each picture that went up, by its marker's id.</param>
/// <param name="Body">The text GitHub holds now; a picture that did not go up may stand in it as a local file name, for the caller to put right.</param>
/// <param name="Failure">Why a picture is missing from <paramref name="Links"/>; null when none is.</param>
/// <param name="Sent">The names of the files sent, as the text saved named them (<c>./&lt;name&gt;</c>).</param>
public sealed record PostedPictures(IReadOnlyDictionary<string, string> Links, string Body, string? Failure, IReadOnlyList<string> Sent)
{
    /// <summary>Whether <paramref name="text"/> points at one of the files sent by its local name, as gh leaves a picture it could not upload.</summary>
    public bool LeftFileNames(string text) =>
        IdeaImages.Spans(text).Any(s => s.Url.StartsWith("./", StringComparison.Ordinal) && Sent.Contains(s.Url[2..]));
}

/// <summary>
/// The one way a picture the node holds reaches GitHub: the text of an issue or a pull request names it by a marker (<see cref="IdeaImages.Marker"/>), and the
/// text is saved with the files attached, so each link stands where its marker was. An upload cannot be undone or asked for again, so a picture that has its
/// link is never sent twice: the text is saved with the link in place of the marker.
/// </summary>
public static class PicturePost
{
    /// <summary>The most files gh attaches in one command.</summary>
    public const int AtOnce = 50;

    /// <summary>Whether gh attaches a picture of extension <paramref name="ext"/> (no dot). The node also keeps bmp, which GitHub does not take.</summary>
    public static bool Takes(string ext) => ext.ToLowerInvariant() is "png" or "jpg" or "jpeg" or "gif" or "webp";

    /// <summary><paramref name="body"/> with the marker of each picture that has a link in <paramref name="links"/> replaced by it; any other marker stays.</summary>
    public static string Linked(string body, IReadOnlyDictionary<string, string> links) =>
        IdeaImages.ReplaceMarkers(body, (alt, id, ext) => links.TryGetValue(id, out var url) ? $"![{alt}]({url})" : IdeaImages.Marker(alt, id, ext));

    /// <summary>
    /// Saves <paramref name="body"/> as the text of issue or pull request <paramref name="number"/> with the pictures its markers name attached.
    /// <paramref name="find"/> gives a picture's file (all of them in one folder) or null when it is not held, and its marker then stays as it is.
    /// <paramref name="before"/> is the text GitHub held until now: a link that stood in it is no new picture's.
    /// </summary>
    /// <exception cref="FlightException">GitHub could not be read after the save.</exception>
    public static async Task<PostedPictures> SaveAsync(IGitHub github, string repoPath, bool pullRequest, int number, string before, string body, Func<string, string, string?> find, CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, string>();
        IdeaImages.ReplaceMarkers(body, (alt, id, ext) =>
        {
            if (Takes(ext) && find(id, ext) is { } file)
            {
                files[id] = file;
            }
            return alt;
        });
        var links = new Dictionary<string, string>();
        var held = before;
        var names = new List<string>();
        foreach (var some in files.Chunk(AtOnce))
        {
            var ids = some.ToDictionary();
            var sent = IdeaImages.ReplaceMarkers(Linked(body, links), (alt, id, ext) => ids.TryGetValue(id, out var file) ? $"![{alt}](./{Path.GetFileName(file)})" : IdeaImages.Marker(alt, id, ext));
            names.AddRange(ids.Values.Select(file => Path.GetFileName(file)));
            var saved = await github.AttachPicturesAsync(repoPath, pullRequest, number, sent, [.. ids.Values], cancellationToken);
            foreach (var (name, url) in LinksIn(held, sent, saved.Body))
            {
                links[ids.First(i => Path.GetFileName(i.Value) == name).Key] = url;
            }
            held = saved.Body;
            if (saved.Failure is { } why)
            {
                // The next files would most likely fail the same way, and each try is a save of the text.
                return new PostedPictures(links, held, why, names);
            }
        }
        return new PostedPictures(links, held, null, names);
    }

    /// <summary>
    /// The link each file named in <paramref name="sent"/> (<c>./&lt;name&gt;</c>) got in <paramref name="now"/>, by its name: gh changes only where a picture points, so the
    /// pictures of both texts stand in the same order. A link <paramref name="before"/> held already was not made by this save (a save that wrote nothing leaves the
    /// old text, whose pictures may stand in the same places). None when the texts do not match, as when somebody saved in between.
    /// </summary>
    internal static IReadOnlyList<(string Name, string Url)> LinksIn(string before, string sent, string now)
    {
        var was = IdeaImages.Spans(sent);
        var has = IdeaImages.Spans(now);
        return was.Length != has.Length
            ? []
            : [.. was.Zip(has)
                .Where(p => p.First.Url.StartsWith("./", StringComparison.Ordinal) && IdeaImages.AssetOf(p.Second.Url) is not null && !before.Contains(p.Second.Url, StringComparison.OrdinalIgnoreCase))
                .Select(p => (p.First.Url[2..], p.Second.Url))
                .DistinctBy(p => p.Item1)];
    }
}
