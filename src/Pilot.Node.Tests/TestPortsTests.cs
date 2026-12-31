using System.Net;
using System.Net.Sockets;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The ports that tests start their servers on: no two of them are given the same one, whether they run beside each other or in another run at the same time.</summary>
public sealed class TestPortsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TestsBesideEachOtherHaveOnesOfTheirOwn()
    {
        using var run = new TestPorts();

        // Half of them: it does not begin anew then, even where something listens on some.
        var ports = await Task.WhenAll(Enumerable.Range(0, TestPorts.InBlock / 2).Select(_ => Task.Run(run.Next, Ct)));

        ports.Distinct().Count().ShouldBe(ports.Length);
        // The system gives none of these to an outgoing connection.
        ports.ShouldAllBe(p => p > 20_000 && p < 32_768);
    }

    [Fact]
    public void AnotherRunHasOthers()
    {
        using var run = new TestPorts();
        using var beside = new TestPorts();

        (run.Next() / TestPorts.InBlock).ShouldNotBe(beside.Next() / TestPorts.InBlock);
    }

    [Fact]
    public void OneThatSomebodyListensOnIsNotGiven()
    {
        using var run = new TestPorts();
        var first = run.Next();
        using var somebody = new TcpListener(IPAddress.Loopback, first + 1);
        somebody.Start();

        run.Next().ShouldBeGreaterThan(first + 1);
    }
}
