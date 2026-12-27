// Generic, with ReleaseFeed, ReleaseInstall and UpdatePolicy: the repo and its workflow files are parameters, and no pilot type is in it.
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pilot.Node.Updates;

/// <summary>The files under <c>.github/workflows/</c> that build a repo's release zips and attest them: the tagged releases', which runs on
/// the release's tag, and the beta channel's, which runs on main.</summary>
public sealed record ReleaseWorkflows(string Release, string Beta);

/// <summary>
/// Who builds a release's zips: one workflow file of one repo, run on one ref (<c>refs/tags/v2.3.0</c>, <c>refs/heads/main</c>) by a runner of
/// GitHub's. That run attests the zip (GitHub's artifact attestations): it signs the file's SHA-256, with a certificate in which GitHub names
/// the run. <c>gh attestation verify</c> finds the attestations of a file and checks them; this puts the question and reads the answer.
/// </summary>
public sealed record ReleaseBuilder(string Repo, string Workflow, string Ref)
{
    /// <summary>The first gh that takes all of <see cref="VerifyArgs"/>: <c>--source-ref</c> is from then.</summary>
    public static readonly Version GhSince = new(2, 68);

    /// <summary>The gh arguments that ask whether this builder built <paramref name="file"/>. gh works out the file's digest itself, so its answer is
    /// about this very file.</summary>
    public string[] VerifyArgs(string file) =>
    [
        "attestation", "verify", file, "--repo", Repo, "--signer-workflow", $"{Repo}/.github/workflows/{Workflow}", "--source-ref", Ref,
        "--deny-self-hosted-runners", "--format", "json",
    ];

    /// <summary>Reads what gh answered to <see cref="VerifyArgs"/>, and returns only when it is that <paramref name="name"/> was built so.</summary>
    /// <exception cref="ReleaseInstallException">The file has no valid attestation of that, or this gh is too old to say and will be the next time too.</exception>
    /// <exception cref="ReleaseBuilderUnknownException">gh did not say.</exception>
    public void Read(string name, int exit, string output, string error)
    {
        if (exit == 0 && IsNamedIn(output))
        {
            return;
        }
        var why = exit == 0 ? "what gh verified names another build" : Said(error);
        // A gh that does not know the question answers it no better at the next look: that is told to the person, as nothing is installed until they update it.
        if (exit != 0 && why.StartsWith("unknown ", StringComparison.Ordinal))
        {
            throw new ReleaseInstallException($"this gh is too old to say who built {name} ({why}): gh {GhSince} or newer can. Update it, then install again");
        }
        if (exit != 0 && !IsNone(why))
        {
            throw new ReleaseBuilderUnknownException($"gh could not say: {why}");
        }
        throw new ReleaseInstallException($"{name} has no valid attestation that {Repo}'s {Workflow} built it on {Ref}: {why}");
    }

    // Whether one of the attestations gh verified (--format json) is of this builder, by the names in its certificate, which GitHub wrote and not
    // the workflow. They are compared here too, and whole: a gh before 2.102 compares the workflow's file name only as far as it was given.
    private bool IsNamedIn(string output)
    {
        try
        {
            using var doc = JsonDocument.Parse(output);
            return doc.RootElement.EnumerateArray().Any(a =>
            {
                var certificate = a.GetProperty("verificationResult").GetProperty("signature").GetProperty("certificate");
                bool Is(string field, string value) => certificate.TryGetProperty(field, out var named) && named.ValueKind == JsonValueKind.String && named.ValueEquals(value);
                return Is("subjectAlternativeName", $"https://github.com/{Repo}/.github/workflows/{Workflow}@{Ref}")
                       && Is("sourceRepositoryURI", $"https://github.com/{Repo}")
                       && Is("sourceRepositoryRef", Ref)
                       && Is("runnerEnvironment", "github-hosted");
            });
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ReleaseBuilderUnknownException($"gh's answer could not be read: {ex.Message}");
        }
    }

    // gh exits with 1 whatever the matter is, so its words tell its no from a question that got no answer. These are its no: GitHub has no
    // attestation of the file (a 404 or an empty list), none is signed by this workflow file on GitHub's runners, or one is of another repo or ref.
    private bool IsNone(string said) =>
        said == "no attestations found"
        || said.StartsWith($"HTTP 404: Not Found (https://api.github.com/repos/{Repo}/attestations/", StringComparison.Ordinal)
        || said.StartsWith("verifying with issuer ", StringComparison.Ordinal)
        || said.StartsWith("expected ", StringComparison.Ordinal);

    // gh's reason: its "Error: " line, else the first it wrote. An address in it is cut at its query, which is long and can hold a signature.
    private static string Said(string error)
    {
        const string prefix = "Error: ";
        var lines = error.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var line = lines.FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..] ?? lines.FirstOrDefault() ?? "it gave no reason";
        return Regex.Replace(line, @"\?[^\s"")]*", "");
    }
}

/// <summary>Nobody could say who built a download: no network, GitHub or Sigstore down, a gh that is missing or not signed in. Asking
/// again later is the answer, not an install that could not be made.</summary>
public sealed class ReleaseBuilderUnknownException(string message) : IOException(message);
