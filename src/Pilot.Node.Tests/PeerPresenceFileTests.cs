using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The failing peers a node keeps over its restart (#2211): written whole, and a file that cannot be read says nobody.</summary>
public sealed class PeerPresenceFileTests : IDisposable
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ppf-" + Guid.NewGuid().ToString("N")[..8]);

    private string FilePath => PeerPresenceFile.FileIn(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void WhatIsSavedIsReadBackByAnotherOne()
    {
        KeptPeer[] peers =
        [
            new("LE1", Noon, Noon.AddMinutes(5), "le1.local:47731", true),
            new("SE1", Noon.AddHours(1), Noon.AddHours(1), null, false),
        ];

        new PeerPresenceFile(FilePath).Save(peers);

        Path.GetFileName(FilePath).ShouldBe("peer-presence.json");
        new PeerPresenceFile(FilePath).Read().ShouldBe(peers);
    }

    [Fact]
    public void AMissingFileReadsAsNobody() => new PeerPresenceFile(FilePath).Read().ShouldBeEmpty();

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("{}")]
    [InlineData("[1, null, {}, {\"name\": 3}, {\"name\": \"LE1\", \"failingSince\": \"yesterday\"}]")]
    public void ABrokenFileReadsAsNobody(string content)
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(FilePath, content);

        new PeerPresenceFile(FilePath).Read().ShouldBeEmpty();
    }

    [Fact]
    public void AFailedWriteSaysSoAndThrowsNothing()
    {
        // A folder where the file should be: nothing can be written over it.
        Directory.CreateDirectory(FilePath);
        var error = new StringWriter();

        new PeerPresenceFile(FilePath) { Error = error }.Save([new("LE1", Noon, Noon, null, false)]);

        error.ToString().ShouldContain("peer presence: could not write");
    }
}
