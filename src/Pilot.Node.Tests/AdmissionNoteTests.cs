using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Which waits keep the "peers not counted" note: only one behind a silent peer, named by its grant key or its machine prefix. Pure, in memory.</summary>
public sealed class AdmissionNoteTests
{
    [Theory]
    [InlineData("LE1", "LE1")]
    [InlineData("DE1.local:47731", "DE1.local:47731,DE1")]
    [InlineData("192.168.1.5:47731", "192.168.1.5:47731")]
    public void APeerGoesByItsGrantKeyAndItsMachinePrefix(string peer, string names)
        => FleetAdmission.NamesOf(peer).ShouldBe(names.Split(','));

    [Fact]
    public void AWaitWhoseWhyNamesASilentPeersLeaseKeepsTheNote()
        => AdmissionGate.Concerns(new AdmissionDecision.Wait("waiting for an Opus slot: 2/2 counted (PIL1 on DE1)"), ["DE1.local:47731", "DE1"]).ShouldBeTrue();

    [Fact]
    public void AWaitBehindASilentPeerKeepsTheNoteThroughBehindAlone()
        => AdmissionGate.Concerns(new AdmissionDecision.Wait("waiting for the repo tianwen", "TIA2 on LE1"), ["LE1"]).ShouldBeTrue();

    [Fact]
    public void AWaitForMemoryOrAReviewSlotDropsTheNote()
    {
        AdmissionGate.Concerns(new AdmissionDecision.Wait("waiting for memory: 1 GB free"), ["LE1"]).ShouldBeFalse();
        AdmissionGate.Concerns(new AdmissionDecision.Wait("waiting for a review slot"), ["LE1"]).ShouldBeFalse();
    }

    [Fact]
    public void AWaitBehindAFlightHereDropsTheNoteWhateverTheFreeTextOfTheReasonSays()
        // A reason with "; " in it used to put its fragments among the names: the silent peers are a list now, not text read back.
        => AdmissionGate.Concerns(new AdmissionDecision.Wait("waiting for the repo tianwen: PIL1 holds it (a leg is flying)", "PIL1"), ["LE1"]).ShouldBeFalse();
}
