using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>A sibling clone a local build compiles against, and how many commits it is behind its upstream.</summary>
public sealed record SiblingBehind(string Name, string Path, int Behind);

/// <summary>
/// The sibling clones a plane's local build compiles against, and which of them are behind their origin. A repo's
/// <c>UseLocal*</c> properties self-enable when <c>../&lt;Sibling&gt;</c> exists, so the build compiles that clone's
/// source whatever its state: a clone three commits behind broke PIL118's first leg with errors that looked like the
/// leg's own (2026-10-23). The siblings are read from the plane's own props and project files, so a repo that gains one
/// is covered with nothing to list here.
/// </summary>
public sealed partial class SiblingWatch(IGit git, TimeProvider time)
{
    /// <summary>How long a sibling's answer holds: legs start in quick succession, and a fetch per sibling per leg is waste.</summary>
    public TimeSpan Fresh { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long one sibling's fetch may take before it is counted on what was last fetched.</summary>
    public TimeSpan FetchTimeout { get; init; } = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<string, (DateTimeOffset At, int Behind)> _seen = new(StringComparer.OrdinalIgnoreCase);

    // The whole opening tag, which for tianwen's UseLocalSiblings spans lines: the Exists() calls are in its Condition.
    [GeneratedRegex(@"<UseLocal\w*\b[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex UseLocalElement();

    [GeneratedRegex(@"Exists\(\s*'([^']*)'\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex ExistsCall();

    private static readonly string[] Skipped = ["bin", "obj", "node_modules", ".git", ".claude", ".vs"];

    /// <summary>
    /// The folder names of the siblings <paramref name="plane"/>'s <c>UseLocal*</c> properties probe: the first folder
    /// after the <c>..</c> steps (or after <c>$(SharpAstroRoot)</c>) of each <c>Exists()</c> in such a property's
    /// condition, in the order met. A probe of the repo's own files, or of a package folder, names none.
    /// </summary>
    public static IReadOnlyList<string> SiblingNames(string plane)
    {
        var names = new List<string>();
        foreach (var file in BuildFiles(plane, depth: 4))
        {
            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (Match element in UseLocalElement().Matches(text))
            {
                foreach (Match exists in ExistsCall().Matches(element.Value))
                {
                    if (NameOf(exists.Groups[1].Value) is { } name && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        names.Add(name);
                    }
                }
            }
        }
        return names;
    }

    // A SharpAstroRoot property: its value, set when its Condition's Exists() probe resolves (pilot's src/Directory.Build.props reaches the org
    // root through one, probed once there: 2 levels up from src in a main clone, 5 from a plane, the latter only with UseLocalSiblings on).
    [GeneratedRegex(@"<SharpAstroRoot\b([^>]*)>([^<]*)</SharpAstroRoot>", RegexOptions.CultureInvariant)]
    private static partial Regex SharpAstroRootElement();

    // A condition that opens only with UseLocalSiblings on: '$(UseLocalSiblings)' == 'true', either side.
    [GeneratedRegex(@"'\$\(UseLocalSiblings\)'\s*==\s*'true'|'true'\s*==\s*'\$\(UseLocalSiblings\)'", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex OptIn();

    private const string ThisFileDirectory = "$(MSBuildThisFileDirectory)";

    /// <summary>
    /// The sibling clones a build in <paramref name="checkout"/> really compiles: each <c>UseLocal*</c> property's
    /// <c>Exists()</c> probe resolved from the file that holds it, as MSBuild would, kept only when it exists, as the full
    /// path of the clone folder it reaches. A plane's <c>..\..\DIR.Lib</c> resolves inside <c>.claude\worktrees</c>, where no
    /// clone lives, so a tianwen or DIR.Lib plane, which builds on the published packages, holds nothing: the node held the
    /// clones beside the main clone for it anyway, and every plane job queued behind any build of them (PIL802, 2026-11-07).
    /// </summary>
    /// <remarks>
    /// <paramref name="useLocalSiblings"/> is the build's <c>UseLocalSiblings</c>: true opens a <c>SharpAstroRoot</c> probe whose
    /// condition asks for it (the plane probe in pilot's src/Directory.Build.props, opt-in since PIL802), false reaches nothing (the repo's props then
    /// turn <c>UseLocalSiblings</c> off), null leaves each probe to its own <c>Exists()</c>.
    /// </remarks>
    public static IReadOnlyList<string> ReachedClones(string checkout, bool? useLocalSiblings = null)
    {
        var clones = new List<string>();
        if (useLocalSiblings == false)
        {
            return clones;
        }
        foreach (var file in BuildFiles(checkout, depth: 4))
        {
            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            var folder = PathFolder.Of(file);
            string? root = null;
            foreach (Match element in SharpAstroRootElement().Matches(text))
            {
                // A probe that asks for UseLocalSiblings is shut unless the build turns it on (pilot's planes, PIL802).
                if (OptIn().IsMatch(element.Groups[1].Value) && useLocalSiblings != true)
                {
                    continue;
                }
                if (root is null && ExistsCall().Matches(element.Groups[1].Value).Any(e => Resolve(e.Groups[1].Value, folder, null) is { } at && (Directory.Exists(at) || File.Exists(at)))
                    && Resolve(element.Groups[2].Value.Trim(), folder, null) is { } value)
                {
                    root = value;
                }
            }
            foreach (Match element in UseLocalElement().Matches(text))
            {
                foreach (Match exists in ExistsCall().Matches(element.Value))
                {
                    var probe = exists.Groups[1].Value;
                    if (Resolve(probe, folder, root) is not { } at || !(Directory.Exists(at) || File.Exists(at)) || CloneOf(probe, folder, root) is not { } clone)
                    {
                        continue;
                    }
                    if (!clones.Contains(clone, StringComparer.OrdinalIgnoreCase))
                    {
                        clones.Add(clone);
                    }
                }
            }
        }
        return clones;
    }

    // The probe as a full path, or null when it starts with a property other than these two (or SharpAstroRoot is unset).
    private static string? Resolve(string probe, string folder, string? root)
    {
        string rest;
        string start;
        if (probe.StartsWith(ThisFileDirectory, StringComparison.OrdinalIgnoreCase))
        {
            (start, rest) = (folder, probe[ThisFileDirectory.Length..]);
        }
        else if (probe.StartsWith("$(SharpAstroRoot)", StringComparison.OrdinalIgnoreCase))
        {
            if (root is null)
            {
                return null;
            }
            (start, rest) = (root, probe["$(SharpAstroRoot)".Length..]);
        }
        else if (!probe.Contains("$(", StringComparison.Ordinal))
        {
            (start, rest) = (folder, probe);
        }
        else
        {
            return null;
        }
        if (rest.Contains("$(", StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            return Path.GetFullPath(Path.Combine(start, rest.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    // The clone folder a probe reaches: its path up to the first folder after the .. steps (or after SharpAstroRoot), or null
    // for a probe that stays inside the repo.
    private static string? CloneOf(string probe, string folder, string? root)
    {
        if (NameOf(probe) is null)
        {
            return null;
        }
        var path = probe.Replace('\\', '/');
        var prefix = path.StartsWith("$(SharpAstroRoot)", StringComparison.OrdinalIgnoreCase) ? "$(SharpAstroRoot)"
            : path.StartsWith(ThisFileDirectory, StringComparison.OrdinalIgnoreCase) ? ThisFileDirectory : "";
        var parts = path[prefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        var up = parts.TakeWhile(p => p == "..").Count();
        return Resolve(prefix + string.Join('/', parts[..(up + 1)]), folder, root) is { } clone ? Path.TrimEndingDirectorySeparator(clone) : null;
    }

    private static IEnumerable<string> BuildFiles(string folder, int depth)
    {
        string[] files, folders;
        try
        {
            files = Directory.GetFiles(folder);
            folders = Directory.GetDirectories(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || name is "Directory.Build.props" or "Directory.Build.targets")
            {
                yield return file;
            }
        }
        if (depth > 0)
        {
            foreach (var sub in folders.Where(f => !Skipped.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)))
            {
                foreach (var file in BuildFiles(sub, depth - 1))
                {
                    yield return file;
                }
            }
        }
    }

    private static string? NameOf(string probe)
    {
        var path = probe.Replace('\\', '/');
        var root = false;
        if (path.StartsWith("$(MSBuildThisFileDirectory)", StringComparison.OrdinalIgnoreCase))
        {
            path = path["$(MSBuildThisFileDirectory)".Length..];
        }
        else if (path.StartsWith("$(SharpAstroRoot)", StringComparison.OrdinalIgnoreCase))
        {
            path = path["$(SharpAstroRoot)".Length..];
            root = true;
        }
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var up = parts.TakeWhile(p => p == "..").Count();
        // Past the repo's own folder only: a probe that stays inside it (or in $(NuGetPackageRoot)) is not a sibling.
        if ((up == 0 && !root) || up >= parts.Length || parts[up].Contains("$(", StringComparison.Ordinal))
        {
            return null;
        }
        return parts[up];
    }

    /// <summary>
    /// The siblings <paramref name="plane"/> compiles against that are behind their upstream, each fetched first (quietly,
    /// within <see cref="FetchTimeout"/>). The clones are the folders beside <paramref name="repoPath"/>, the repo's main
    /// checkout. A sibling that is not a clone, has no upstream or cannot be asked is left out: this warns, it never blocks.
    /// </summary>
    public async Task<IReadOnlyList<SiblingBehind>> BehindAsync(string plane, string repoPath, CancellationToken cancellationToken)
    {
        var repoFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoPath));
        var orgRoot = Path.GetDirectoryName(repoFull);
        if (orgRoot is null)
        {
            return [];
        }
        var repoName = Path.GetFileName(repoFull);
        var clones = SiblingNames(plane)
            .Where(n => !string.Equals(n, repoName, StringComparison.OrdinalIgnoreCase))
            .Select(n => Path.Combine(orgRoot, n))
            .Where(p => Directory.Exists(p) && (Directory.Exists(Path.Combine(p, ".git")) || File.Exists(Path.Combine(p, ".git"))))
            .ToList();
        var counted = await Task.WhenAll(clones.Select(async path => (path, behind: await CountAsync(path, cancellationToken))));
        return [.. counted.Where(c => c.behind > 0).Select(c => new SiblingBehind(Path.GetFileName(c.path), c.path, c.behind))];
    }

    /// <summary>Forgets what was counted for <paramref name="path"/>: it was just pulled, and the next leg asks it afresh.</summary>
    public void Forget(string path) => _seen.TryRemove(path, out _);

    private async Task<int> CountAsync(string path, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (_seen.TryGetValue(path, out var seen) && now - seen.At < Fresh)
        {
            return seen.Behind;
        }
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(FetchTimeout);
            try
            {
                await git.RunAsync(["fetch", "--quiet"], path, budget.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Offline or slow: count against what was fetched last, which is still more than saying nothing.
            }
            var run = await git.RunAsync(["rev-list", "--count", "HEAD..@{upstream}"], path, cancellationToken);
            var behind = run.Ok && int.TryParse(run.Output.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
            _seen[path] = (now, behind);
            return behind;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return 0;
        }
    }
}
