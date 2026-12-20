using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot.Node carries no public, non-abstract type whose name ends in <c>Signal</c> (#2044). DIR.Lib's SignalDirectoryGenerator takes each such type
/// as a bus signal and, in a Debug build only, emits <c>SignalDirectory</c> for it; the node's Debug build got that type twice, and the Debug
/// publish on main fails with CS0101/CS0111. The PR checks build Release, where the generator is off, so this test is what stops such a name before main.
/// </summary>
[Trait("Category", "Invariant")]
public sealed class NoPublicSignalTypeTests
{
    [Fact]
    public void NoTypeTheSignalDirectoryGeneratorWouldTakeIsInTheNode()
    {
        var taken = typeof(PeerProbe).Assembly.GetTypes()
            .Where(t => (t.IsPublic || t.IsNestedPublic) && !t.IsAbstract && !t.IsGenericTypeDefinition && t.Name.EndsWith("Signal", StringComparison.Ordinal))
            .Select(t => t.FullName ?? t.Name)
            .Order(StringComparer.Ordinal)
            .ToList();

        taken.ShouldBeEmpty("DIR.Lib's SignalDirectoryGenerator would emit SignalDirectory for these in a Debug build, which fails the Debug publish (#2044): rename them, or make them internal");
    }
}
