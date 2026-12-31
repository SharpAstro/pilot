using System.Globalization;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The closed PR reviews the node took out of its live state (#2280), one file per PR: <c>pr-reviews/&lt;owner&gt;/&lt;name&gt;-&lt;n&gt;.json</c> in the node's data
/// folder, in lower case as GitHub's names do not differ by case. A review is written before the event that drops it, so a crash between leaves a file for a review still
/// live, which the next drop overwrites; the live one is always asked first.
/// </summary>
public sealed class PrReviewRecords(string dataFolder) : IPrReviewRecords
{
    /// <summary>Where this says what it would have said on stderr: the node's log, nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    // Null for a repo that is no owner/name as GitHub has them, as it would name another path.
    private string? FileOf(string repo, int number) =>
        PrRef.Parse($"{repo}#{number.ToString(CultureInfo.InvariantCulture)}") is { } pr
            ? Path.Combine(dataFolder, "pr-reviews", pr.Owner.ToLowerInvariant(), $"{pr.Name.ToLowerInvariant()}-{pr.Number.ToString(CultureInfo.InvariantCulture)}.json")
            : null;

    /// <summary>Writes each review of <paramref name="reviews"/>, each by a file beside it moved into place.</summary>
    public void Save(IEnumerable<PrReviewRow> reviews)
    {
        foreach (var review in reviews)
        {
            var file = FileOf(review.Repo, review.Number) ?? throw new InvalidOperationException($"{review.Repo}#{review.Number} names no PR to keep a review of");
            Directory.CreateDirectory(PathFolder.Of(file));
            var beside = file + ".tmp";
            File.WriteAllText(beside, JsonSerializer.Serialize(review, PilotJsonContext.Default.PrReviewRow));
            AtomicFile.Replace(beside, file);
        }
    }

    /// <summary>The kept review of a PR, or null when none is kept (or its file cannot be read).</summary>
    public PrReviewRow? Read(string repo, int number)
    {
        if (FileOf(repo, number) is not { } file || !File.Exists(file))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(file), PilotJsonContext.Default.PrReviewRow);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Error.WriteLine($"pr reviews: the kept review of {repo}#{number} is not read: {ex.Message}");
            return null;
        }
    }
}
