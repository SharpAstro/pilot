using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>One plain-words phrasing of a tool call (PIL1856): a short name for the chat's tool column and what it runs.</summary>
public sealed class ToolCallWordsTests
{
    [Theory]
    [InlineData("Bash", "Bash")]
    [InlineData("PowerShell", "PowerShell")]
    [InlineData("Read", "Read")]
    [InlineData("mcp__pilot__flight_create", "pilot")]
    [InlineData("mcp__github__create_issue", "github")]
    [InlineData("Whatever", "Whatever")]
    public void TheNameIsShortAndAnMcpToolIsNamedByItsServer(string tool, string expected) =>
        ToolCallWords.Name(tool).ShouldBe(expected);

    [Theory]
    [InlineData("Bash", "dotnet test --filter Clock", "Run the clock tests", "Run the clock tests")]
    [InlineData("Bash", "dotnet test --filter Clock", null, "dotnet test --filter Clock")]
    [InlineData("PowerShell", "Get-ChildItem\nSelect-Object", null, "Get-ChildItem")]
    [InlineData("Read", @"C:\src\Clock.cs", null, "Clock.cs")]
    [InlineData("Edit", "/repo/a/b.md", null, "b.md")]
    [InlineData("Write", "/repo/a/c.md", null, "c.md")]
    [InlineData("Write", "", null, "a file")]
    [InlineData("Grep", "TODO.*fix", null, "TODO.*fix")]
    [InlineData("Glob", "**/*.cs", null, "**/*.cs")]
    [InlineData("WebFetch", "https://example.com/x", null, "https://example.com/x")]
    [InlineData("WebSearch", "dotnet 10 release", null, "dotnet 10 release")]
    [InlineData("Agent", "survey the repo", null, "survey the repo")]
    [InlineData("Task", "", null, "a helper")]
    [InlineData("mcp__pilot__flight_create", "1856", null, "flight create 1856")]
    [InlineData("mcp__pilot__status", "", null, "status")]
    [InlineData("mcp__github__create_issue", "a title", null, "create issue a title")]
    [InlineData("Whatever", "", null, "Whatever")]
    [InlineData("Whatever", "its line", null, "its line")]
    public void WhatItRunsIsTheDescriptionElseTheCommandFileOrPatternInPlainWords(string tool, string line, string? description, string expected) =>
        ToolCallWords.Does(tool, line, description).ShouldBe(expected);

    [Theory]
    [InlineData("Bash", "pilot status --json", null, "running pilot status")]
    [InlineData("Bash", "sleep 20", null, "running sleep 20")]
    [InlineData("Bash", "git status\nls", null, "running git status")]
    [InlineData("Bash", "", null, "running a command")]
    [InlineData("Bash", "pilot status", "Check the fleet", "Check the fleet")]
    [InlineData("Read", @"C:\repo\src\Program.cs", null, "reading Program.cs")]
    [InlineData("Edit", "/repo/a/b.md", null, "editing b.md")]
    [InlineData("Grep", "x", null, "searching the repo")]
    [InlineData("WebFetch", "https://example.com", null, "searching the web")]
    [InlineData("Agent", "", null, "asking a helper")]
    [InlineData("mcp__pilot__flight_plan", "", null, "running pilot flight plan")]
    [InlineData("mcp__github__create_issue", "", null, "using github create issue")]
    [InlineData("Whatever", "", null, "using Whatever")]
    public void TheDoingLineKeepsTheWordingTheStreamSessionPins(string tool, string line, string? description, string expected) =>
        ToolCallWords.Doing(tool, line, description).ShouldBe(expected);

    [Fact]
    public void ALongCommandIsCutInTheDoingLineAndKeptWholeInWhatItRuns()
    {
        var command = new string('x', 80);
        ToolCallWords.Doing("Bash", command, null).ShouldBe("running " + new string('x', ToolCallWords.DoingCommandMax) + "…");
        ToolCallWords.Does("Bash", command, null).ShouldBe(command);
    }
}
