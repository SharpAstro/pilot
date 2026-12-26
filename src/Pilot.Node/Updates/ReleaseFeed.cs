// Copied from sebgod/YtPlayer (src/YtPlayer/UpdateCheck.cs) and made to take its repo as a parameter, so it can move to
// SharpAstro.AppShell with ReleaseInstall and UpdatePolicy: no pilot type in it. YtPlayer's repo is public and asks the
// API anonymously; this one goes through gh, so a private repo's releases are seen with gh's login.
using System.Diagnostics;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Updates;

/// <summary>A release on GitHub: its version (the tag without its <c>v</c>), its page, and its downloads.</summary>
public sealed record Release(string Version, string Tag, string Url)
{
    public IReadOnlyList<ReleaseAsset> Assets { get; init; } = [];
}

/// <summary>A release's download: its file name, where it is, and its SHA-256 as GitHub computed it on upload (null when
/// GitHub gave none).</summary>
public sealed record ReleaseAsset(string Name, string Url, string? Sha256)
{
    /// <summary>The asset's REST address (<c>https://api.github.com/repos/&lt;repo&gt;/releases/assets/&lt;id&gt;</c>), which a
    /// download goes through so it spends no GraphQL points; null when the release gave none of this repo's.</summary>
    public string? ApiUrl { get; init; }
}

/// <summary>Where releases come from: the latest one, a download of one of its assets, and who built that.</summary>
public interface IReleaseFeed
{
    /// <summary>The latest release (never a draft, nor a prerelease off the beta channel); null when there is no answer to be had. Never throws
    /// for want of one: an update check is not worth failing anything over.</summary>
    Task<Release?> LatestAsync(CancellationToken cancellationToken);

    /// <summary>Downloads <paramref name="asset"/> of <paramref name="release"/> to <paramref name="file"/>.</summary>
    /// <exception cref="IOException">It could not be had.</exception>
    Task DownloadAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken);

    /// <summary>Returns once it is certain that <paramref name="file"/>, the download of <paramref name="asset"/>, was built by the one who builds
    /// this feed's releases. Asked before anything of the file is unpacked.</summary>
    /// <exception cref="ReleaseInstallException">Nothing valid says so.</exception>
    /// <exception cref="ReleaseBuilderUnknownException">Nobody could be asked now.</exception>
    Task VerifyBuilderAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken);
}

/// <summary>Versions as a release's tag and a build's informational version spell them.</summary>
public static class ReleaseVersions
{
    /// <summary>Whether <paramref name="latest"/> is newer than <paramref name="current"/>; a version either cannot read as
    /// one is not.</summary>
    public static bool IsNewer(string current, string latest) => Compare(latest, current) > 0;

    /// <summary>
    /// <paramref name="a"/> against <paramref name="b"/> as semantic versions: the numbers first, then a release above
    /// its own prereleases (<c>2.0.4</c> &gt; <c>2.0.4-beta.9</c>), then the prereleases' parts in turn, a number by
    /// value (<c>beta.10</c> &gt; <c>beta.9</c>). Null when either is not a version.
    /// </summary>
    public static int? Compare(string a, string b)
    {
        var (numbersA, suffixA) = Split(a);
        var (numbersB, suffixB) = Split(b);
        if (!System.Version.TryParse(numbersA, out var va) || !System.Version.TryParse(numbersB, out var vb))
        {
            return null;
        }
        var byNumbers = va.CompareTo(vb);
        if (byNumbers != 0 || suffixA == suffixB)
        {
            return byNumbers;
        }
        if (suffixA.Length == 0 || suffixB.Length == 0)
        {
            return suffixA.Length == 0 ? 1 : -1;
        }
        var partsA = suffixA.Split('.');
        var partsB = suffixB.Split('.');
        for (var i = 0; i < Math.Min(partsA.Length, partsB.Length); i++)
        {
            var numericA = long.TryParse(partsA[i], out var na);
            var numericB = long.TryParse(partsB[i], out var nb);
            var byPart = numericA && numericB ? na.CompareTo(nb)
                : numericA != numericB ? (numericA ? -1 : 1)
                : string.CompareOrdinal(partsA[i], partsB[i]);
            if (byPart != 0)
            {
                return Math.Sign(byPart);
            }
        }
        return partsA.Length.CompareTo(partsB.Length);
    }

    /// <summary>A tag's or a build's version as people read it: no v in front, no commit after (<c>2.0.12+3969354…</c>).</summary>
    public static string Plain(string version)
    {
        var v = version.Trim();
        if (v.StartsWith('v') || v.StartsWith('V'))
        {
            v = v[1..];
        }
        var plus = v.IndexOf('+');
        return plus < 0 ? v : v[..plus];
    }

    /// <summary>Whether <paramref name="text"/> is a version: <c>2.0.12</c>, or <c>2.1.0-rc1</c>.</summary>
    public static bool IsVersion(string text) => Version.TryParse(text.Split('-')[0], out _);

    // The numbers, for Version, and a pre-release's suffix after them (2.1.0-rc1 is 2.1.0 and rc1).
    private static (string Numbers, string Suffix) Split(string version)
    {
        var v = Plain(version);
        var dash = v.IndexOf('-');
        return dash < 0 ? (v, "") : (v[..dash], v[(dash + 1)..]);
    }
}

/// <summary>
/// Releases as zips in a folder, <c>&lt;product&gt;-&lt;version&gt;-&lt;rid&gt;.zip</c>, the latest the highest version
/// there (prereleases left out, as GitHub's latest leaves them): for a machine with no way to GitHub, and for trying an
/// update end to end without publishing one. The folder is given by hand on this computer and trusted: a zip's SHA-256 is its own,
/// and nobody is asked who built it.
/// </summary>
public sealed class FolderReleaseFeed(string folder, string product) : IReleaseFeed
{
    public Task<Release?> LatestAsync(CancellationToken cancellationToken)
    {
        var prefix = product + "-";
        var zips = Directory.Exists(folder) ? Directory.GetFiles(folder, prefix + "*.zip") : [];
        var latest = zips
            .Select(zip => (Zip: zip, Name: Path.GetFileName(zip)))
            .Select(z => (z.Zip, z.Name, Version: z.Name[prefix.Length..].Split('-')[0]))
            .Where(z => System.Version.TryParse(z.Version, out _))
            .GroupBy(z => z.Version)
            .MaxBy(g => System.Version.Parse(g.Key));
        return Task.FromResult(latest is null ? null : new Release(latest.Key, "v" + latest.Key, new Uri(Path.GetFullPath(folder)).AbsoluteUri)
        {
            Assets = [.. latest.Select(z => new ReleaseAsset(z.Name, new Uri(z.Zip).AbsoluteUri, ReleaseInstall.Sha256Of(z.Zip)))],
        });
    }

    public Task DownloadAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken)
    {
        File.Copy(Path.Combine(folder, asset.Name), file, overwrite: true);
        return Task.CompletedTask;
    }

    public Task VerifyBuilderAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// A GitHub repo's releases through the <c>gh</c> CLI: <c>gh api repos/&lt;repo&gt;/releases/latest</c> and
/// the asset's REST download (<c>gh api -H "Accept: application/octet-stream" repos/&lt;repo&gt;/releases/assets/&lt;id&gt;</c>, never
/// <c>gh release download</c>, which asks GraphQL), so a private repo works with the login gh already has, and no token is read here.
/// Who built a download, GitHub's attestations say (<see cref="ReleaseBuilder"/>).
/// </summary>
/// <param name="repo"><c>owner/name</c>.</param>
/// <param name="workflows">The workflow files that build the repo's zips: no other file's build is one of its releases.</param>
/// <param name="channel">On <see cref="UpdateChannel.Beta"/>, the <see cref="BetaTag"/> prerelease is looked at too, and
/// the newer of it and the latest release is the latest.</param>
public sealed class GhReleaseFeed(string repo, ReleaseWorkflows workflows, string gh = "gh", UpdateChannel channel = UpdateChannel.Stable, NodeTraffic? traffic = null) : IReleaseFeed
{
    /// <summary>The tag of the prerelease every push to main replaces the zips of; its title is their version.</summary>
    public const string BetaTag = "beta";

    /// <summary>Where a release's page must be for it to count as one of this repo's.</summary>
    public string ReleasesPage { get; } = $"https://github.com/{repo}/releases/";

    /// <summary>Runs gh for its exit code and the text it writes; -1 and why, when it did not start or took too long. A test replaces it, so that no
    /// gh starts. A download, which is bytes, does not go through it.</summary>
    public Func<string[], TimeSpan, CancellationToken, Task<(int Exit, string Output, string Error)>> Run { get => field ??= RunAsync; init; }

    public async Task<Release?> LatestAsync(CancellationToken cancellationToken)
    {
        var (exit, output, _) = await Run(["api", $"repos/{repo}/releases/latest"], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        var latest = exit == 0 ? ParseLatest(output, ReleasesPage) : null;
        if (channel != UpdateChannel.Beta)
        {
            return latest;
        }
        var (betaExit, betaOutput, _) = await Run(["api", $"repos/{repo}/releases/tags/{BetaTag}"], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        var beta = betaExit == 0 ? ParseBeta(betaOutput, ReleasesPage) : null;
        return Newer(latest, beta);
    }

    /// <summary>The beta channel's pick: whichever of the two is missing gives the other, else the one with the higher version, the release on a tie.</summary>
    public static Release? Newer(Release? latest, Release? beta) =>
        latest is null ? beta
        : beta is null ? latest
        : ReleaseVersions.Compare(beta.Version, latest.Version) > 0 ? beta : latest;

    /// <summary>Reads GitHub's answer for the <see cref="BetaTag"/> prerelease, whose version is its title; null when it is
    /// not one, or its page is not under <paramref name="releasesPage"/>.</summary>
    public static Release? ParseBeta(string json, string releasesPage)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                   && root.TryGetProperty("tag_name", out var tag) && tag.GetString() == BetaTag
                   && root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                   && root.TryGetProperty("html_url", out var url) && url.ValueKind == JsonValueKind.String
                   && name.GetString() is { } nameText && ReleaseVersions.Plain(nameText) is { Length: > 0 } version && ReleaseVersions.IsVersion(version)
                   && url.GetString() is { } page && page.StartsWith(releasesPage, StringComparison.Ordinal)
                ? new Release(version, BetaTag, page) { Assets = AssetsOf(root, releasesPage + "download/", ApiPrefix(releasesPage)) }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // https://github.com/<repo>/releases/ -> https://api.github.com/repos/<repo>/releases/assets/
    private static string ApiPrefix(string releasesPage)
        => "https://api.github.com/repos/" + releasesPage["https://github.com/".Length..] + "assets/";

    /// <summary>The gh arguments of a download: the asset's REST address with the octet-stream Accept header. Never
    /// <c>release download</c> nor GraphQL, so it spends no GraphQL points (<c>GhBudget.Spends</c> is false).</summary>
    /// <exception cref="IOException">The asset has no REST address.</exception>
    public static string[] DownloadArgs(string repo, ReleaseAsset asset)
    {
        if (asset.ApiUrl is not { } api)
        {
            throw new IOException($"{asset.Name} has no REST API address, so it cannot be downloaded without GraphQL");
        }
        var id = api[(api.LastIndexOf('/') + 1)..];
        return ["api", "-H", "Accept: application/octet-stream", $"repos/{repo}/releases/assets/{id}"];
    }

    /// <summary>What a failed download's stderr means: a rate limit (<c>GhBudget.IsRefusal</c>) is a
    /// <see cref="ReleaseRateLimitedException"/>, anything else a plain <see cref="IOException"/>. The reset is the ISO time the
    /// text names; failing that, <paramref name="coreReset"/>, the answer to <see cref="CoreResetArgs"/> (epoch seconds); else null.</summary>
    public static IOException DownloadFailure(string assetName, string error, string? coreReset = null)
    {
        var text = error.Trim();
        var message = $"gh could not download {assetName}: {text}";
        return Flights.GhBudget.IsRefusal(text) ? new ReleaseRateLimitedException(message, ResetAtIn(text) ?? ResetAtEpoch(coreReset)) : new IOException(message);
    }

    /// <summary>The gh arguments that read when the REST core limit resets, as epoch seconds. <c>gh api</c> prints a REST
    /// refusal with no reset time (it is only in the <c>x-ratelimit-reset</c> header), and GitHub does not count a
    /// <c>rate_limit</c> read against the limit. It answers only while the core points are spent: the reset is the end of
    /// the hourly window whether or not they are, so a secondary refusal (points left) gets no answer and keeps the
    /// updater's short hold (<c>GhBudget.UnknownReset</c>) instead of waiting up to an hour.</summary>
    public static IReadOnlyList<string> CoreResetArgs { get; } =
        ["api", "rate_limit", "--jq", "if .resources.core.remaining == 0 then .resources.core.reset else empty end"];

    // The reset CoreResetArgs answered, in epoch seconds ("1764424800"); null when there is no such answer.
    private static DateTimeOffset? ResetAtEpoch(string? answer)
        => long.TryParse(answer?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    // A reset time the text names as an ISO time ("2026-11-29T14:05:00Z"); null otherwise.
    private static DateTimeOffset? ResetAtIn(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, @"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z");
        return m.Success && DateTimeOffset.TryParse(m.Value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;
    }

    public async Task DownloadAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken)
    {
        var args = DownloadArgs(repo, asset);
        var target = Path.GetFullPath(file);
        var partial = target + ".part-" + Guid.NewGuid().ToString("N")[..8];
        var start = StartInfo(args);
        Process process;
        NodeTraffic.Child counted;
        try
        {
            (process, counted) = await (traffic ?? NodeTraffic.Shared).StartAsync("gh", start, cancellationToken: cancellationToken, caller: "GhReleaseFeed").ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new IOException($"gh did not start: {ex.Message}", ex);
        }
        var moved = false;
        try
        {
            using (process)
            using (counted)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(10));
                var error = process.StandardError.ReadToEndAsync(timeout.Token);
                try
                {
                    await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        // Bytes, not text: the zip goes from gh's stdout to the file untouched.
                        await process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token).ConfigureAwait(false);
                    }
                    if (!await Flights.ProcessContainment.WaitForExitAsync(process, TimeSpan.FromMinutes(10), TimeProvider.System, cancellationToken).ConfigureAwait(false))
                    {
                        throw new OperationCanceledException(timeout.Token);
                    }
                }
                catch (Exception ex)
                {
                    // Whatever broke the copy or the wait (a cancel, a full disk, a read of gh's stdout), gh does not run on
                    // after it, and the stderr read's own fault is observed rather than left unobserved.
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: true);
                        }
                    }
                    catch (Exception kill) when (kill is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        // It exited between the look and the kill, or cannot be killed from here: nothing more to end.
                    }
                    _ = error.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                    {
                        throw new IOException($"gh took longer than 600 s to download {asset.Name}");
                    }
                    throw;
                }
                if (process.ExitCode != 0)
                {
                    var text = await error.ConfigureAwait(false);
                    // A REST refusal names no reset: ask for it once, so the wait ends when GitHub's limit does.
                    var coreReset = Flights.GhBudget.IsRefusal(text) && ResetAtIn(text) is null
                        ? await CoreResetAsync(cancellationToken).ConfigureAwait(false)
                        : null;
                    throw DownloadFailure(asset.Name, text, coreReset);
                }
            }
            AtomicFile.Replace(partial, target);
            moved = true;
        }
        finally
        {
            if (!moved && File.Exists(partial))
            {
                File.Delete(partial);
            }
        }
    }

    /// <summary>Who builds <paramref name="release"/>'s zips: the release workflow on the tag of its version, or, for the <see cref="BetaTag"/>
    /// prerelease, the beta's workflow on main.</summary>
    public ReleaseBuilder BuilderOf(Release release) => release.Tag == BetaTag
        ? new ReleaseBuilder(repo, workflows.Beta, "refs/heads/main")
        : new ReleaseBuilder(repo, workflows.Release, "refs/tags/v" + release.Version);

    public async Task VerifyBuilderAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken)
    {
        var builder = BuilderOf(release);
        var (exit, output, error) = await Run(builder.VerifyArgs(file), TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
        builder.Read(asset.Name, exit, output, error);
    }

    /// <summary>Reads GitHub's answer for the latest release; null when it is not one, or its page is not under
    /// <paramref name="releasesPage"/>.</summary>
    public static Release? ParseLatest(string json, string releasesPage)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                   && root.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String
                   && root.TryGetProperty("html_url", out var url) && url.ValueKind == JsonValueKind.String
                   && tag.GetString() is { } tagText && ReleaseVersions.Plain(tagText) is { Length: > 0 } version && ReleaseVersions.IsVersion(version)
                   && url.GetString() is { } page && page.StartsWith(releasesPage, StringComparison.Ordinal)
                ? new Release(version, tagText, page) { Assets = AssetsOf(root, releasesPage + "download/", ApiPrefix(releasesPage)) }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The release's downloads that are ours; one without a name or an address of ours is left out.
    private static ReleaseAsset[] AssetsOf(JsonElement release, string downloads, string apiAssets)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var list = new List<ReleaseAsset>();
        foreach (var a in assets.EnumerateArray())
        {
            if (a.ValueKind == JsonValueKind.Object
                && a.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && name.GetString() is { } assetName
                && a.TryGetProperty("browser_download_url", out var url) && url.ValueKind == JsonValueKind.String
                && url.GetString() is { } address && address.StartsWith(downloads, StringComparison.Ordinal))
            {
                var digest = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                const string sha256 = "sha256:";
                var api = a.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String
                          && u.GetString() is { } apiAddress && apiAddress.StartsWith(apiAssets, StringComparison.Ordinal)
                    ? apiAddress
                    : null;
                list.Add(new ReleaseAsset(assetName, address,
                    digest is not null && digest.StartsWith(sha256, StringComparison.OrdinalIgnoreCase)
                        ? digest[sha256.Length..].ToLowerInvariant()
                        : null)
                { ApiUrl = api });
            }
        }
        return [.. list];
    }

    private ProcessStartInfo StartInfo(string[] args)
    {
        var start = new ProcessStartInfo(gh)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        // gh asks nothing of a terminal it does not have, and says nothing about updates of its own.
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        start.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        return start;
    }

    // The core limit's reset as gh answered CoreResetArgs; null when it did not answer.
    private async Task<string?> CoreResetAsync(CancellationToken cancellationToken)
    {
        var (exit, output, _) = await Run([.. CoreResetArgs], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return exit == 0 ? output : null;
    }

    private async Task<(int Exit, string Output, string Error)> RunAsync(string[] args, TimeSpan budget, CancellationToken cancellationToken)
    {
        var start = StartInfo(args);
        Process process;
        NodeTraffic.Child counted;
        try
        {
            (process, counted) = await (traffic ?? NodeTraffic.Shared).StartAsync("gh", start, cancellationToken: cancellationToken, caller: "GhReleaseFeed").ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (-1, "", $"gh did not start: {ex.Message}");
        }
        using (process)
        using (counted)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(budget);
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                if (!await Flights.ProcessContainment.WaitForExitAsync(process, budget, TimeProvider.System, cancellationToken).ConfigureAwait(false))
                {
                    throw new OperationCanceledException(timeout.Token);
                }
                return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                return (-1, "", $"gh took longer than {budget.TotalSeconds:0} s");
            }
        }
    }
}

/// <summary>A download GitHub refused for its rate limit: waiting for <see cref="ResetAt"/> (when known) is the answer, not
/// an install that could not be made.</summary>
public sealed class ReleaseRateLimitedException(string message, DateTimeOffset? resetAt = null) : IOException(message)
{
    /// <summary>When the limit resets, if the refusal said; null otherwise.</summary>
    public DateTimeOffset? ResetAt { get; } = resetAt;
}
