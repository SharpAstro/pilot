using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1837: origin's main moves a submodule pin, the node merges the base into a flight's plane, and the plane's submodule follows the
/// recorded pin (git submodule update ran in the plane after the merge), so it does not read dirty.
/// </summary>
public sealed class SubmodulePinTests : ReviewTestsBase
{
    [Fact]
    public async Task TheNodesBaseMergeIsFollowedByASubmoduleUpdateInThePlane()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        var plane = F("TIA1").Worktree;
        File.WriteAllText(Path.Combine(plane, ".gitmodules"), "[submodule \"lib\"]\n\tpath = lib\n\turl = https://example.com/lib.git\n");
        Git(plane, "add", ".gitmodules");
        Git(plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "the plane holds a .gitmodules");
        File.WriteAllText(Path.Combine(Repo, "newer.cs"), "class Z {}\n");
        Git(Repo, "add", "newer.cs");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "main moves");
        Git(Repo, "push", "-q", "origin", "main");
        foreach (var leg in _state.Legs("TIA1"))
        {
            _state.PutLeg(leg with { State = LegState.Done });
        }
        var ran = new List<(string Args, string Cwd)>();
        // FakeRepoGit does not model submodules: the commands are answered here and recorded in order.
        _testGit.Intercept = (args, cwd) =>
        {
            if (args is ["submodule", ..])
            {
                ran.Add((string.Join(' ', args), cwd));
                return new GitRun(0, "", "");
            }
            if (args is ["merge", "--no-edit", ..])
            {
                ran.Add(("merge", cwd));
            }
            return null;
        };

        (await _legs.BringUpToDateAsync("TIA1", Ct)).ShouldBeNull();

        var merged = ran.FindIndex(r => r.Args == "merge");
        var updated = ran.FindIndex(r => r.Args == "submodule update --init --recursive");
        merged.ShouldBeGreaterThanOrEqualTo(0);
        updated.ShouldBeGreaterThan(merged);
        ran[updated].Cwd.ShouldBe(plane);
    }
}
