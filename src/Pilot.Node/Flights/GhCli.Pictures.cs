using System.Net;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>Pictures on GitHub: attached with the text that shows them, and read back.</summary>
public sealed partial class GhCli
{
    /// <summary>The first gh that attaches files to issues and pull requests (<c>--attach</c>, 2026-09-01).</summary>
    public static readonly Version AttachSince = new(2, 99, 0);

    // Up to 50 files of 10 MB in one command, over whatever uplink the machine has.
    private static readonly TimeSpan AttachTimeout = TimeSpan.FromMinutes(5);

    private static readonly HttpClient PictureHttp = new(new CountingHandler(NodeTraffic.Shared) { InnerHandler = new HttpClientHandler() })
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = IdeaImages.MaxBytes,
    };

    /// <summary>The version <c>gh --version</c> says (<c>gh version 2.108.0 (2026-12-16)</c>); null when it says none.</summary>
    internal static Version? VersionOf(string output) =>
        SaidVersion().Match(output) is { Success: true } match && Version.TryParse(match.Groups["v"].Value, out var version) ? version : null;

    [GeneratedRegex(@"^gh version (?<v>\d+\.\d+\.\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex SaidVersion();

    public async Task<AttachedPictures> AttachPicturesAsync(string repoPath, bool pullRequest, int number, string body, IReadOnlyList<string> pictures, CancellationToken cancellationToken)
    {
        // gh reads a name in the text from the folder of the text's file first, so the text lies beside the pictures for the length of the call.
        var text = Path.Combine(PathFolder.Of(pictures[0]), $"text-{Guid.NewGuid():N}.md");
        string? failure = null;
        try
        {
            await File.WriteAllTextAsync(text, body, cancellationToken);
            var (exit, output, error) = await RunAsync(
                [pullRequest ? "pr" : "issue", "edit", Text(number), "--body-file", text, .. pictures.SelectMany(p => new[] { "--attach", p })], repoPath, cancellationToken, AttachTimeout);
            if (exit != 0)
            {
                failure = (error.Trim().Length > 0 ? error : output).Trim();
                if (failure.Contains("unknown flag: --attach", StringComparison.Ordinal))
                {
                    failure = $"gh on this machine is older than {AttachSince}, the first that attaches pictures: update it";
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = $"the text could not be written beside its pictures: {ex.Message}";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            failure = $"gh had not uploaded them after {AttachTimeout.TotalMinutes:0} minutes";
        }
        finally
        {
            try
            {
                File.Delete(text);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Held open by a scanner: it goes with its folder.
            }
        }
        // Read back whatever gh said: the links are only in the text it saved, and a failed upload may have saved some of them.
        var now = pullRequest
            ? await PullRequestBodyAsync(repoPath, number, cancellationToken) ?? ""
            : (await IssueNowAsync(repoPath, number, cancellationToken) ?? throw new FlightException($"issue #{Text(number)} is not there any more")).Body;
        return new AttachedPictures(now, failure);
    }

    public async Task<(byte[] Bytes, string Ext)?> IssuePictureAsync(string repoPath, int number, string asset, CancellationToken cancellationToken)
    {
        // The link in the text needs a browser's sign-in on a private repo; in the text GitHub renders, each picture has a link signed for a few minutes.
        var (exit, output, error) = await RunAsync(
            ["api", "-H", "Accept: application/vnd.github.full+json", $"repos/{{owner}}/{{repo}}/issues/{Text(number)}", "--jq", ".body_html"], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not read the pictures of #{Text(number)}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        if (SignedPicture(output, asset) is not { } picture)
        {
            return null;
        }
        try
        {
            return (await PictureHttp.GetByteArrayAsync(picture.Url, cancellationToken), picture.Ext);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new FlightException($"the picture {asset} of #{Text(number)} could not be read from GitHub: {ex.Message}");
        }
    }

    [GeneratedRegex(@"\bsrc=""(?<url>https://private-user-images\.githubusercontent\.com/[^""\s]*?(?<id>[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})\.(?<ext>[A-Za-z0-9]+)\?[^""\s]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SignedPictures();

    /// <summary>The signed link and extension of picture <paramref name="asset"/> in <paramref name="html"/>, the text of an issue as GitHub renders it; null when it shows none of that id.</summary>
    internal static (Uri Url, string Ext)? SignedPicture(string html, string asset) =>
        SignedPictures().Matches(html)
            .Where(m => string.Equals(m.Groups["id"].Value.Replace("-", "", StringComparison.Ordinal), asset, StringComparison.OrdinalIgnoreCase))
            .Select(m => ((Uri, string)?)(new Uri(WebUtility.HtmlDecode(m.Groups["url"].Value)), m.Groups["ext"].Value.ToLowerInvariant()))
            .FirstOrDefault();
}
