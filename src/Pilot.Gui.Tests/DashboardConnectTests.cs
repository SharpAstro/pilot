using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>A window's Pair pairs this machine, whichever node the window is on (#2023): <c>pilot connect</c> refuses a <c>--node</c> that names another, so it is handed none.</summary>
public sealed class DashboardConnectTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PairHandsConnectThisMachinesSocketAndNoNode()
    {
        var socket = Path.Combine(Path.GetTempPath(), $"pilot-none-{Guid.NewGuid():N}.sock");

        DashboardCommands.ConnectArgs(socket).ShouldBe(["--node-socket", socket]);

        // Without a node named, connect gets as far as its own argument.
        var (granted, said) = await DashboardCommands.TryRunAsync("connect nowhere", DashboardCommands.ConnectArgs(socket), "gui", Ct);
        granted.ShouldBeFalse();
        said.ShouldContain("connect takes the node to pair with");
    }
}
