using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// What a stored script's encoded text unpacks to, for a person who opens its card (#2127): the decoder of the review and its limits, run again on
/// the script. The last few answers are kept in memory only, so opening a card twice decodes once; nothing here is stored or run.
/// </summary>
public sealed class ScriptCardDecoder(ScriptBlobDecoder decoder, TimeProvider time)
{
    private const int Kept = 4;

    private readonly List<(string Key, CardDecoded? Decoded)> _kept = [];

    /// <summary>How many times a script was decoded, rather than answered from what is kept.</summary>
    internal int Decodes { get; private set; }

    /// <summary>The decoded files of <paramref name="request"/>'s script; null for one with nothing encoded that it runs or unpacks.</summary>
    public async Task<CardDecoded?> OfAsync(ScriptReviewRequest request, CancellationToken cancellationToken)
    {
        var key = ScriptReviewCache.HashOf(request.Shell, request.Cwd, request.Script);
        lock (_kept)
        {
            var at = _kept.FindIndex(k => k.Key == key);
            if (at >= 0)
            {
                return _kept[at].Decoded;
            }
        }
        CardDecoded? decoded;
        bool whole;
        try
        {
            (decoded, whole) = await DecodeAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The card opens whatever its script holds, and says why it shows no file.
            (decoded, whole) = (new CardDecoded { Files = [], NotRead = [$"the script could not be read for decoded text: {ex.GetType().Name}"] }, false);
        }
        lock (_kept)
        {
            Decodes++;
            // A reading cut short by the clock is not kept: the next opening may read it.
            if (whole)
            {
                _kept.RemoveAll(k => k.Key == key);
                _kept.Add((key, decoded));
                if (_kept.Count > Kept)
                {
                    _kept.RemoveAt(0);
                }
            }
        }
        return decoded;
    }

    private async Task<(CardDecoded? Decoded, bool Whole)> DecodeAsync(ScriptReviewRequest request, CancellationToken cancellationToken)
    {
        var first = OpaqueScan.Read(request.Script, request.Shell, null, request.Cwd);
        var all = first.Findings.SelectMany(f => f.Runs).Concat(first.Unpacked).Select(r => r.Blob).OfType<OpaqueBlob>().Distinct().OrderBy(b => b.Line).ToList();
        var notRead = new List<string>();
        var blobs = all.Take(ClaudeScriptReviewer.MaxBlobs).ToList();
        if (all.Count > blobs.Count)
        {
            notRead.Add($"the script decodes {all.Count} blobs; only the first {blobs.Count} are read");
        }
        var read = new Dictionary<OpaqueBlob, ScriptBlob>();
        var whole = true;
        using (var timeout = new CancellationTokenSource(ScriptBlobDecoder.MaxTime, time))
        using (var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
        {
            foreach (var blob in blobs)
            {
                try
                {
                    read[blob] = await decoder.DecodeAsync(blob.Literal, blob.Encoding, limited.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    notRead.Add("decoding it took too long");
                    whole = false;
                    break;
                }
            }
        }
        blobs = [.. blobs.Where(read.ContainsKey)];
        notRead.AddRange(blobs.SelectMany((b, i) => read[b].Reasons.Select(r => $"blob #{i + 1}: {r}")));

        var reading = OpaqueScan.Read(request.Script, request.Shell, b => read.GetValueOrDefault(b), request.Cwd);
        var files = ClaudeScriptReviewer.ShownFiles(reading, blobs, read, request.Shell, notRead);
        if (files.Count == 0 && notRead.Count == 0)
        {
            return (null, whole);
        }
        // The text of one card is held to what one review reads, over all its blobs together.
        long characters = 0;
        var shown = new List<CardDecodedFile>(files.Count);
        foreach (var file in files)
        {
            var text = file.Text;
            var why = file.NotRead;
            if (text is not null && (characters += text.Length) > ScriptBlobDecoder.MaxTextCharacters)
            {
                why = string.Create(CultureInfo.InvariantCulture, $"past the {ScriptBlobDecoder.MaxTextCharacters:N0} characters of text that are read");
                text = null;
            }
            shown.Add(new CardDecodedFile
            {
                Name = file.Name,
                Size = file.Size ?? 0,
                Line = file.Line,
                RunOn = [.. file.RunOn],
                Text = text,
                NotRead = why,
                Outside = file.Outside,
            });
        }
        return (new CardDecoded { Files = [.. shown], NotRead = [.. notRead.Distinct()] }, whole);
    }
}
