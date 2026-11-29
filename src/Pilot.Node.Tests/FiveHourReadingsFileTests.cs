using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The 5-hour readings' file (#1459): what it keeps, and that a missing or broken one reads as none.</summary>
public sealed class FiveHourReadingsFileTests : IDisposable
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-5h-" + Guid.NewGuid().ToString("N")[..8]);

    private static readonly DateTimeOffset T = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        if (Directory.Exists(_data))
        {
            TestDirs.DeleteTree(_data);
        }
    }

    [Fact]
    public void TheAccountAndTheRowsComeBackAsWritten()
    {
        var file = new FiveHourReadingsFile(FiveHourReadingsFile.FileIn(_data));
        FiveHourReading[] rows = [new(T, 72.5, T.AddHours(1)), new(T.AddMinutes(5), 75, T.AddHours(1))];

        file.Save("a@example.com", rows);
        var (account, read) = new FiveHourReadingsFile(FiveHourReadingsFile.FileIn(_data)).Read();

        account.ShouldBe("a@example.com");
        read.ShouldBe(rows);
        Path.GetFileName(FiveHourReadingsFile.FileIn(_data)).ShouldBe("five-hour-readings.json");
    }

    [Fact]
    public void ANullAccountAndOnlyTheNewestRowsAreKept()
    {
        var file = new FiveHourReadingsFile(FiveHourReadingsFile.FileIn(_data));
        var rows = Enumerable.Range(0, 20).Select(i => new FiveHourReading(T.AddMinutes(i), i, T.AddHours(1))).ToArray();

        file.Save(null, rows);
        var (account, read) = file.Read();

        account.ShouldBeNull();
        read.Length.ShouldBe(FiveHourReadingsFile.MaxRows);
        read[^1].UsedPercent.ShouldBe(19);
        read[0].UsedPercent.ShouldBe(5);
    }

    [Fact]
    public void AMissingFileAndABrokenOneReadAsNone()
    {
        var file = new FiveHourReadingsFile(FiveHourReadingsFile.FileIn(_data));
        file.Read().Rows.ShouldBeEmpty();

        Directory.CreateDirectory(_data);
        File.WriteAllText(FiveHourReadingsFile.FileIn(_data), "{ not json");
        var (account, rows) = file.Read();
        account.ShouldBeNull();
        rows.ShouldBeEmpty();
    }

    [Fact]
    public void ASaveLeavesNoTemporaryFileBehind()
    {
        var file = new FiveHourReadingsFile(FiveHourReadingsFile.FileIn(_data));

        file.Save("a@example.com", [new FiveHourReading(T, 72, T.AddHours(1))]);
        file.Save("a@example.com", [new FiveHourReading(T, 73, T.AddHours(1))]);

        Directory.GetFiles(_data).Select(Path.GetFileName).ShouldBe(["five-hour-readings.json"]);
    }
}
