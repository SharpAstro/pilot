using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A command's reply is always a <see cref="CommandResult"/> envelope (PIL413): a handler that throws is answered with an error
/// naming the verb, and one that outlasts the reply deadline is answered queued, never with the empty 500 body ASP.NET gives an
/// exception that escapes the route. The handler is <c>issue create</c>, whose work is the test's fake GitHub.
/// </summary>
public sealed class CommandReplyTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node { get => _nodeOrNull ?? throw new InvalidOperationException("_node is not set: InitializeAsync has not run"); set => _nodeOrNull = value; }

    // The node's own folder: its git is the in-memory model (#952), which owns it, so the repo made there is the node's and no git starts.
    private string _root => _node.Folder;

    private string Repo => Path.Combine(_root, "tianwen");

    public async ValueTask InitializeAsync()
    {
        // Its folder is a repo root, so bench finds the repo (#2092).
        _node = await NodeHarness.StartOnModelAsync(Ct, foldersRepoRoot: true);
        SeedRepo.MakeOn(_node.Repos.ShouldNotBeNull(), _root);
    }

    public async ValueTask DisposeAsync() => await _node.DisposeAsync();

    private CommandRequest CreateIssue() => new()
    {
        Verb = Verbs.CreateIssue, Target = Verbs.RepoTarget(Repo), Args = ["Planets"], Who = "gui",
    };

    [Fact]
    public async Task AHandlerThatThrowsIsAnsweredWithAnErrorEnvelopeNamingTheVerb()
    {
        _node.GitHub.CreateIssueHold = Task.FromException(new InvalidOperationException("gh fell over"));

        var envelope = await _node.Client.SendAsync(CreateIssue(), Ct);

        envelope.Success.ShouldBeFalse();
        envelope.Response.ShouldNotBeNull();
        envelope.Response.Ok.ShouldBeFalse();
        envelope.Response.Verb.ShouldBe(Verbs.CreateIssue);
        envelope.Error.ShouldNotBeNull().ShouldContain(Verbs.CreateIssue);
        envelope.Error.ShouldContain("gh fell over");
    }

    [Theory]
    [InlineData("run")]
    [InlineData("bench")]
    public async Task ARunTheNodeIsStillReviewingSaysQueuedAndNotRefused(string verb)
    {
        var release = new TaskCompletionSource();
        _node.Reviewer.Hold = release.Task;
        // Refused once released, so the node starts no job shell (#933).
        _node.Reviewer.Decide = request => FakeScriptReviewer.Refuse(request, 1, "held by the test");
        _node.App.Services.GetRequiredService<NodeCommands>().ReplyDeadline = TimeSpan.Zero;
        var output = new StringWriter();
        string[] words = verb == "bench" ? [verb, Repo, "--ref", "main"] : [verb];

        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, .. words, "--", "echo hi"], _root, output, new StringWriter(), Ct, agent: true);
        release.SetResult();

        exit.ShouldBe(PilotCommand.ExitQueued, output.ToString());
        output.ToString().ShouldStartWith($"queued: {verb}: still running");
        output.ToString().ShouldContain("do not send it again");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AHandlerThatOutlastsTheDeadlineIsAnsweredQueued()
    {
        var release = new TaskCompletionSource();
        _node.GitHub.CreateIssueHold = release.Task;
        _node.App.Services.GetRequiredService<NodeCommands>().ReplyDeadline = TimeSpan.FromMilliseconds(300);

        var envelope = await _node.Client.SendAsync(CreateIssue(), Ct);

        envelope.Success.ShouldBeTrue(envelope.Error);
        envelope.Response.ShouldNotBeNull().Waiting.ShouldNotBeNull().ShouldContain("still running");

        // It went on: once released it runs, once.
        release.SetResult();
        await Task.Delay(500, Ct);
        _node.GitHub.IssuesCreated.ShouldHaveSingleItem().Title.ShouldBe("Planets");
    }
}
