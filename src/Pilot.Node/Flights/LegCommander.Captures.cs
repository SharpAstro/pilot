using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>The pictures a flight's legs recorded, shown in its PR.</summary>
public sealed partial class LegCommander
{
    /// <summary>
    /// The flight's PR shows each picture its legs recorded, as recorded last. A picture is uploaded once: its link is kept on the leg's artifact, and one recorded again under
    /// the same title is a new picture. GitHub's refusal is logged, never fails the PR, and is tried again at the next push.
    /// </summary>
    private async Task ShowCapturesAsync(FlightRow flight, int number, CancellationToken cancellationToken)
    {
        if (Attachments is not { } attachments)
        {
            return;
        }
        var legs = state.Legs(flight.Code);
        IReadOnlyDictionary<string, string> links;
        try
        {
            links = await OffLockAsync(null, () => PostCapturesAsync(flight, number, legs, attachments, cancellationToken));
        }
        catch (FlightException ex)
        {
            await Error.WriteLineAsync($"flight pr: {flight.Code}'s captures are not in PR #{number.ToString(CultureInfo.InvariantCulture)}: {ex.Message}");
            return;
        }
        // The legs are read again: a worker may have recorded something while the pictures went up.
        foreach (var leg in state.Legs(flight.Code).Where(l => l.Artifacts.Any(New)))
        {
            state.PutLeg(leg with { Artifacts = [.. leg.Artifacts.Select(a => New(a) ? a with { GitHubUrl = links[a.Attachment ?? ""] } : a)] });
        }

        bool New(Artifact a) => a.GitHubUrl is null && a.Attachment is { } id && links.ContainsKey(id);
    }

    private async Task<IReadOnlyDictionary<string, string>> PostCapturesAsync(FlightRow flight, int number, IReadOnlyList<LegRow> legs, Attachments attachments, CancellationToken cancellationToken)
    {
        string? File(string id, string ext) => attachments.PathOf(flight.Code, id, ext) is var path && System.IO.File.Exists(path) ? path : null;
        // What is uploaded already keeps its link, and what is not stands as a marker until it has one.
        string? Wanted(Artifact a) => a.GitHubUrl ?? (a is { Attachment: { } id, AttachmentExt: { } ext } && PicturePost.Takes(ext) && File(id, ext) is not null ? $"{IdeaImages.Scheme}{id}.{ext}" : null);

        // No leg recorded a picture (one that did only ever replaces it): the PR is not even read.
        if (!legs.SelectMany(l => l.Artifacts).Any(a => Wanted(a) is not null))
        {
            return new Dictionary<string, string>();
        }
        var before = await github.PullRequestBodyAsync(flight.RepoPath, number, cancellationToken) ?? "";
        var body = PrCaptures.Splice(before, PrCaptures.Section(legs, Wanted));
        if (body == before)
        {
            return new Dictionary<string, string>();
        }
        if (!body.Contains(IdeaImages.Scheme, StringComparison.Ordinal))
        {
            await github.EditPullRequestBodyAsync(flight.RepoPath, number, body, cancellationToken);
            return new Dictionary<string, string>();
        }
        var posted = await PicturePost.SaveAsync(github, flight.RepoPath, pullRequest: true, number, before, body, File, cancellationToken);
        if (posted.Failure is { } why)
        {
            await Error.WriteLineAsync($"flight pr: not every capture of {flight.Code} is in PR #{number.ToString(CultureInfo.InvariantCulture)}; the next push tries again: {why}");
            // One that did not go up is left out, so the PR never shows a broken picture.
            var settled = PrCaptures.Splice(posted.Body, PrCaptures.Section(legs, a => a.GitHubUrl ?? (a.Attachment is { } id ? posted.Links.GetValueOrDefault(id) : null)));
            if (settled != posted.Body)
            {
                try
                {
                    await github.EditPullRequestBodyAsync(flight.RepoPath, number, settled, cancellationToken);
                }
                catch (FlightException ex)
                {
                    // The links are still answered and kept on the legs: an upload cannot be undone, so what went up is never sent again.
                    await Error.WriteLineAsync($"flight pr: PR #{number.ToString(CultureInfo.InvariantCulture)} still names a file for a capture of {flight.Code} until the next push: {ex.Message}");
                }
            }
        }
        return posted.Links;
    }
}
