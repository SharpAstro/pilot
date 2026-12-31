using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>Where the closed PR reviews the node dropped from its live state are kept (#2280): <see cref="PrReviewRecords"/> on disk, or an in-memory store in a scale test.</summary>
public interface IPrReviewRecords
{
    /// <summary>Keeps each review of <paramref name="reviews"/>; it is saved before the event that drops it.</summary>
    void Save(IEnumerable<PrReviewRow> reviews);

    /// <summary>The kept review of PR <paramref name="number"/> of <paramref name="repo"/> (<c>owner/name</c>, in any case), or null when none is kept.</summary>
    PrReviewRow? Read(string repo, int number);
}
