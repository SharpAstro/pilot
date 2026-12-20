using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>Where the rows of jobs the node dropped from its live state are kept (#2038): <see cref="JobRecords"/> on disk, or an in-memory store in a scale test.</summary>
public interface IJobRecords
{
    /// <summary>Keeps the row of each job in <paramref name="rows"/>; it is saved before the event that drops it.</summary>
    void Save(IEnumerable<JobRow> rows);

    /// <summary>The kept row of job <paramref name="id"/>, or null when none is kept.</summary>
    JobRow? Read(string id);
}
