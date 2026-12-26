using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Who has an account on a computer (<see cref="SharedComputer"/>), from what Windows and Linux say; what a node does with it is in <see cref="OwnUserOnlyTests"/> and <see cref="HttpHookInstallTests"/>.</summary>
public sealed class SharedComputerTests
{
    private const string Own = "S-1-12-1-1111111111-2222222222-3333333333-4444444444";

    [Fact]
    public void OnWindowsThePeopleAreThoseWithAProfileAndTheServicesAreNone()
    {
        string[] services = ["S-1-5-18", "S-1-5-19", "S-1-5-20", "S-1-5-80-1-2-3-4-5", "S-1-5-82-1-2-3-4-5"];

        SharedComputer.OfProfiles([.. services, Own], Own, "ada").ShouldBe(["ada"]);
        // A profile that Windows could not load is listed beside the one it made instead: both are the same person's.
        SharedComputer.OfProfiles([Own, Own + ".bak"], Own, "ada").ShouldBe(["ada", "ada"]);
        SharedComputer.OfProfiles([Own, "S-1-5-21-1-2-3-1001"], Own, "ada").ShouldBe(["ada", "S-1-5-21-1-2-3-1001"]);
        SharedComputer.OfProfiles([Own, Own + "5"], Own, "ada").ShouldBe(["ada", Own + "5"]);
    }

    [Fact]
    public void OnLinuxThePeopleAreTheAccountsThatMayLogIn() =>
        SharedComputer.OfPasswd(
        [
            "root:x:0:0:root:/root:/bin/bash",
            "daemon:x:1:1:daemon:/usr/sbin:/usr/sbin/nologin",
            "ada:x:1000:1000:Ada,,,:/home/ada:/bin/bash",
            "build:x:1001:1001::/home/build:/usr/sbin/nologin",
            "mail:x:1002:1002::/home/mail:/bin/false",
            "grace:x:1003:1003::/home/grace:/usr/bin/zsh",
            "nobody:x:65534:65534:nobody:/nonexistent:/bin/bash",
            "a line of another kind",
        ], "ada").ShouldBe(["ada", "grace"]);

    // A node's own user counts whatever its number and shell: a service's account, or root.
    [Fact]
    public void OnLinuxTheNodesOwnUserIsAmongThem() =>
        SharedComputer.OfPasswd(["root:x:0:0:root:/root:/bin/bash", "pilot:x:998:998::/var/lib/pilot:/usr/sbin/nologin", "bin:x:2:2::/bin:/usr/sbin/nologin"], "pilot").ShouldBe(["pilot"]);

    [Fact]
    public void ItIsSharedWhenSomebodyElseIsThereOrNobodyCanSay()
    {
        SharedComputer.Any(() => ["ada"], "ada").ShouldBeFalse();
        SharedComputer.Any(() => ["ada", "ada"], "ada").ShouldBeFalse();
        // The accounts are kept elsewhere then, in a directory, and who has one here is not said.
        SharedComputer.Any(() => [], "ada").ShouldBeTrue();
        SharedComputer.Any(() => ["grace"], "ada").ShouldBeTrue();
        SharedComputer.Any(() => ["ada", "grace"], "ada").ShouldBeTrue();
        SharedComputer.Any(() => throw new UnauthorizedAccessException(), "ada").ShouldBeTrue();
        SharedComputer.Any(() => throw new FileNotFoundException(), "ada").ShouldBeTrue();
    }
}
