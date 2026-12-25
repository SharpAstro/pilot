namespace Pilot.Contracts;

/// <summary>
/// The files a script card's encoded text unpacks to (#2127). The node makes it only for a <c>card-show</c> answer, by decoding the stored script
/// again; it is never stored.
/// </summary>
public sealed record CardDecoded
{
    public CardDecodedFile[] Files { get; init => field = value ?? []; } = [];

    /// <summary>What of the script's encoded text was not read, in words.</summary>
    public string[] NotRead { get; init => field = value ?? []; } = [];
}

/// <summary>One decoded file.</summary>
public sealed record CardDecodedFile
{
    /// <summary>Its name in the blob, on one line.</summary>
    public required string Name { get; init; }

    public long Size { get; init; }

    /// <summary>The script's line its encoded text stands on.</summary>
    public int Line { get; init; }

    /// <summary>The script's lines that run it; empty for a file the script does not run.</summary>
    public int[] RunOn { get; init => field = value ?? []; } = [];

    /// <summary>What it says; null when it was not read.</summary>
    public string? Text { get; init; }

    /// <summary>Why it has no text.</summary>
    public string? NotRead { get; init; }

    /// <summary>Its name leaves the folder it would be unpacked in.</summary>
    public bool Outside { get; init; }
}
