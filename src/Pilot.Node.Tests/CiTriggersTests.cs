using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>PIL987: <see cref="CiTriggers"/> reads a workflow's <c>on:</c> as text, over the shapes pilot's and tianwen's workflows use.</summary>
public sealed class CiTriggersTests
{
    private const string PilotShape = """
        name: CI
        on:
          push:
            branches: [main]
          pull_request:
          merge_group:
        jobs:
          build:
            runs-on: ubuntu-latest
        """;

    private const string TianwenShape = """
        name: v2 (.NET)
        'on':
          push:
            branches:
              - main
              - 'release/**'
            paths-ignore:
              - '**.md'
          pull_request:
            branches: [ main ]   # the base
          workflow_dispatch:
        env:
          X: 1
        """;

    [Fact]
    public void ABlockMapWithInlineAndEmptyEntriesIsRead()
    {
        var triggers = CiTriggers.Read(PilotShape);

        triggers.Select(t => t.Event).ShouldBe(["push", "pull_request", "merge_group"]);
        triggers[0].Branches.ShouldBe(["main"]);
        triggers[1].Branches.ShouldBeNull();
    }

    [Fact]
    public void AQuotedOnKeyAndListFiltersAndTrailingCommentsAreRead()
    {
        var triggers = CiTriggers.Read(TianwenShape);

        triggers.Select(t => t.Event).ShouldBe(["push", "pull_request", "workflow_dispatch"]);
        triggers[0].Branches.ShouldBe(["main", "release/**"]);
        triggers[1].Branches.ShouldBe(["main"]);
    }

    [Theory]
    [InlineData("on: push", new[] { "push" })]
    [InlineData("on: [push, pull_request]", new[] { "push", "pull_request" })]
    [InlineData("on:\n  - push\n  - workflow_dispatch\njobs:\n  a: {}", new[] { "push", "workflow_dispatch" })]
    [InlineData("on:\n  workflow_dispatch:\n", new[] { "workflow_dispatch" })]
    [InlineData("name: x\njobs:\n  a: {}", new string[0])]
    public void TheScalarInlineListAndListFormsAreRead(string workflow, string[] events) =>
        CiTriggers.Read(workflow).Select(t => t.Event).ShouldBe(events);

    [Fact]
    public void ABranchesIgnoreFilterAndANegatedPatternTakeABranchOut()
    {
        var ignore = CiTriggers.Read("on:\n  push:\n    branches-ignore:\n      - 'flight/**'\n").Single();
        CiTriggers.Passes(ignore, "flight/PIL1").ShouldBeFalse();
        CiTriggers.Passes(ignore, "main").ShouldBeTrue();

        var negated = CiTriggers.Read("on:\n  push:\n    branches: ['**', '!flight/**']\n").Single();
        CiTriggers.Passes(negated, "feature/x").ShouldBeTrue();
        CiTriggers.Passes(negated, "flight/PIL1").ShouldBeFalse();
    }

    [Fact]
    public void APushFilterIsMatchedAgainstTheBranchAndAPullRequestFilterAgainstItsBase()
    {
        // Pilot's shape: push only on main, every pull request: the flight branch triggers through its pull request.
        CiTriggers.TriggersOn(PilotShape, "flight/PIL1", "main").ShouldBeTrue();
        CiTriggers.TriggersOn("on:\n  push:\n    branches: [main]\n", "flight/PIL1", "main").ShouldBeFalse();
        CiTriggers.TriggersOn("on:\n  push:\n    branches: ['flight/**']\n", "flight/PIL1", "main").ShouldBeTrue();
        CiTriggers.TriggersOn("on:\n  pull_request:\n    branches: [develop]\n", "flight/PIL1", "main").ShouldBeFalse();
        CiTriggers.TriggersOn("on:\n  workflow_dispatch:\n", "flight/PIL1", "main").ShouldBeFalse();
    }

    [Fact]
    public void ASelfMadeTriggerIsOneTheHeadHasAndTheBaseLacks()
    {
        const string soak = "on:\n  pull_request:\njobs:\n  a: {}\n";
        const string manual = "on:\n  workflow_dispatch:\n";

        CiBudgets.TriggersOnItsOwnPush("flight/PIL1", "main", soak, null).ShouldBeTrue("the file is new");
        CiBudgets.TriggersOnItsOwnPush("flight/PIL1", "main", soak, manual).ShouldBeTrue("the diff added the trigger");
        CiBudgets.TriggersOnItsOwnPush("flight/PIL1", "main", soak, soak).ShouldBeFalse("the base triggers too");
        CiBudgets.TriggersOnItsOwnPush("flight/PIL1", "main", manual, null).ShouldBeFalse();
        CiBudgets.TriggersOnItsOwnPush("flight/PIL1", "main", null, soak).ShouldBeFalse("the file is gone at the head");
    }

    [Fact]
    public void ThisReposWorkflowTakesWorkflowDispatchAndAGroupPerDispatchedBranch()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, ".github", "workflows", "dotnet.yml")))
        {
            dir = Path.GetDirectoryName(dir);
        }
        var text = File.ReadAllText(Path.Combine(dir ?? throw new InvalidOperationException("the repo root with .github/workflows/dotnet.yml was not found above the tests"), ".github", "workflows", "dotnet.yml"));
        CiTriggers.Read(text).Select(t => t.Event).ShouldContain("workflow_dispatch");
        // A newer dispatch of a branch cancels the older one, and the beta jobs stay on a push to main.
        text.ShouldContain("github.event_name == 'workflow_dispatch' && github.ref_name");
        text.ShouldContain("cancel-in-progress: ${{ github.event_name == 'pull_request' || github.event_name == 'workflow_dispatch' }}");
        text.ShouldContain("if: github.event_name == 'push' && github.ref == 'refs/heads/main'");
    }
}
