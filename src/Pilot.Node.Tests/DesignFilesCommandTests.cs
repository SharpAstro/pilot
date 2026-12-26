using System.Net;
using System.Net.Sockets;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Designs;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary><c>design-files</c> (PIL1164): a version's or the draft's files as relative paths and bytes with one hash, unchanged on a held hash, bounded, and refused in the words design-renders uses.</summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class DesignFilesCommandTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node { get => _nodeOrNull ?? throw new InvalidOperationException("_node is not set: InitializeAsync has not run"); set => _nodeOrNull = value; }

    public async ValueTask InitializeAsync() => _node = await NodeHarness.StartAsync(Ct);

    public async ValueTask DisposeAsync() => await _node.DisposeAsync();

    private string DesignFolder => Path.Combine(_node.Options.DataFolder, "designs", "DSN-1");

    private string Draft(string file) => Path.Combine(DesignFolder, "draft", file);

    private string Version(string file) => Path.Combine(DesignFolder, "versions", "v1", file);

    private async Task<(int Exit, string Output)> Pilot(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, .. args], _node.Folder, output, error, Ct);
        return (exit, output.ToString() + error);
    }

    private const string Document = """
        # A fleet screen

        **Objective:** Shows the sample: a home screen, its settings and a confirm modal.

        ## Home

        **Objective:** Shows the fleet at a glance.

        ```screen id=home
        ```

        ## Settings

        **Objective:** Shows what can be changed.

        ```screen id=settings size=Phone
        ```

        ## Confirm

        **Objective:** Shows the question asked before a change.

        ```screen id=confirm
        ```

        """;

    /// <summary>A design with the sample's three screens, rendered and, unless <paramref name="publish"/> is false, published as v1.</summary>
    private async Task Made(bool publish = true)
    {
        (await Pilot("design", "new", "--", "A fleet screen")).Exit.ShouldBe(0);
        (await Pilot("design", "draft", "DSN-1")).Exit.ShouldBe(0);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Designs", "sample.prototype.json"), Draft("prototype.json"), overwrite: true);
        Directory.Delete(Draft("screens"), recursive: true);
        File.WriteAllText(Draft("DESIGN.md"), Document);
        File.WriteAllText(Draft("NOTES.md"), "The sample.");
        (await Pilot("design", "render", "DSN-1")).Exit.ShouldBe(0);
        if (publish)
        {
            var (exit, said) = await Pilot("design", "publish", "DSN-1", "--why", "brief");
            exit.ShouldBe(0, said);
        }
    }

    private async Task<CommandResult> Send(params string[] args)
    {
        var answer = await _node.Client.SendAsync(new CommandRequest { Verb = Verbs.DesignFiles, Target = Verbs.DesignTarget("DSN-1"), Args = args, Who = "test" }, Ct);
        return answer.Response.ShouldNotBeNull();
    }

    private async Task<DesignFileSet> Ask(params string[] args)
    {
        var response = await Send(args);
        response.Ok.ShouldBeTrue(response.Error);
        return response.DesignFiles.ShouldNotBeNull();
    }

    private async Task<string> Refused(params string[] args)
    {
        var response = await Send(args);
        response.Ok.ShouldBeFalse();
        response.DesignFiles.ShouldBeNull();
        return response.Error.ShouldNotBeNull();
    }

    [Fact]
    public async Task AVersionsWholeSetComesBackWithTheBytesAsWritten()
    {
        await Made();

        var set = await Ask("", "");

        set.Design.ShouldBe("DSN-1");
        set.Version.ShouldBe(1);
        set.Unchanged.ShouldBeFalse();
        set.NotSent.ShouldBeEmpty();
        set.Sha256.ShouldNotBeNullOrEmpty();
        var paths = set.Files.Select(f => f.Path).ToArray();
        paths.ShouldBe([.. paths.Order(StringComparer.Ordinal)]);
        paths.ShouldContain("DESIGN.md");
        paths.ShouldContain("NOTES.md");
        paths.ShouldContain("prototype.json");
        paths.ShouldContain("renders/home.png");
        foreach (var file in set.Files)
        {
            file.Bytes.ShouldBe(await File.ReadAllBytesAsync(Version(file.Path.Replace('/', Path.DirectorySeparatorChar)), Ct));
        }
        (await Ask("1", "")).Sha256.ShouldBe(set.Sha256);
    }

    [Fact]
    public async Task AVersionInTheOldSingleFileShapeIsSentAsTheOneFileItHolds()
    {
        await Made();
        var folder = Path.Combine(DesignFolder, "versions", "v1");
        var prototype = await File.ReadAllBytesAsync(Version("prototype.json"), Ct);
        TestDirs.DeleteTree(folder);
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Version("prototype.json"), prototype, Ct);

        var set = await Ask("v1", "");

        set.Files.Select(f => f.Path).ShouldBe(["prototype.json"]);
    }

    [Fact]
    public async Task TheDraftIsSentWithoutRendersAndItsHashMovesWhenItsDocumentChanges()
    {
        await Made(publish: false);
        Directory.Exists(Draft("renders")).ShouldBeTrue();

        var draft = await Ask("draft", "");

        draft.Version.ShouldBeNull();
        draft.Files.Select(f => f.Path).ShouldContain("DESIGN.md");
        draft.Files.Select(f => f.Path).ShouldNotContain(p => p.StartsWith("renders/", StringComparison.Ordinal));
        draft.Files.Single(f => f.Path == "DESIGN.md").Bytes.ShouldBe(await File.ReadAllBytesAsync(Draft("DESIGN.md"), Ct));

        await File.WriteAllTextAsync(Draft("DESIGN.md"), Document + "\nMore words.\n", Ct);

        (await Ask("draft", "")).Sha256.ShouldNotBe(draft.Sha256);
    }

    [Fact]
    public async Task TheHeldHashAnswersUnchangedWithNoBytesAndAStaleOneGetsTheFiles()
    {
        await Made();
        var set = await Ask("", "");

        var same = await Ask("", set.Sha256);
        same.Unchanged.ShouldBeTrue();
        same.Files.ShouldBeEmpty();
        same.Sha256.ShouldBe(set.Sha256);

        var stale = await Ask("", "0000");
        stale.Unchanged.ShouldBeFalse();
        stale.Files.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task AFileBesideTheVersionThatTheRuleDoesNotAllowIsLeftOut()
    {
        await Made();
        await File.WriteAllTextAsync(Version("secret.txt"), "not a version file", Ct);
        Directory.CreateDirectory(Version(Path.Combine("renders", "deeper")));
        await File.WriteAllBytesAsync(Version(Path.Combine("renders", "deeper", "a.png")), [1, 2, 3], Ct);

        var set = await Ask("", "");

        var paths = set.Files.Select(f => f.Path).ToArray();
        paths.ShouldNotContain("secret.txt");
        paths.ShouldNotContain("renders/deeper/a.png");
        paths.ShouldAllBe(p => DesignPaths.IsVersionFile(p));
        set.NotSent.ShouldBeEmpty();
    }

    [Fact]
    public async Task RendersPastTheBoundAreNamedAndLeftOutAndTheDocumentAndPrototypeStay()
    {
        await Made();
        for (var i = 0; i < DesignFileCaps.RenderFiles + 5; i++)
        {
            await File.WriteAllBytesAsync(Version(Path.Combine("renders", $"extra{i:D3}.png")), [1, 2, 3], Ct);
        }

        var set = await Ask("", "");

        set.NotSent.ShouldNotBeEmpty();
        set.NotSent.ShouldAllBe(p => p.StartsWith("renders/", StringComparison.Ordinal));
        set.Files.Count(f => f.Path.StartsWith("renders/", StringComparison.Ordinal)).ShouldBeLessThanOrEqualTo(DesignFileCaps.RenderFiles);
        set.Files.Select(f => f.Path).ShouldContain("DESIGN.md");
        set.Files.Select(f => f.Path).ShouldContain("prototype.json");
    }

    [Fact]
    public async Task EachRefusalSaysWhatIsMissing()
    {
        var response = await _node.Client.SendAsync(new CommandRequest { Verb = Verbs.DesignFiles, Target = Verbs.DesignTarget("DSN-9"), Args = ["", ""], Who = "test" }, Ct);
        response.Response.ShouldNotBeNull().Ok.ShouldBeFalse();

        (await Pilot("design", "new", "--", "Empty")).Exit.ShouldBe(0);
        (await Refused("", "")).ShouldContain("has no published version");
        (await Refused("draft", "")).ShouldContain("has no draft");
        (await Refused("seven", "")).ShouldContain("is not a version number");
        (await Refused("99999999999", "")).ShouldContain("is not a version number");

        await Made();
        (await Refused("9", "")).ShouldContain("has no version 9");
    }

    [Fact]
    public async Task OverTheLanItIsRefusedWithoutAGrantAndAnsweredWithOne()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port);
        var output = new StringWriter();
        var error = new StringWriter();
        (await PilotCommand.RunAsync(["--node-socket", node.SocketPath, "design", "new", "--", "Lan"], node.Folder, output, error, Ct)).ShouldBe(0);
        var draft = Path.Combine(node.Options.DataFolder, "designs", "DSN-1", "draft");
        (await PilotCommand.RunAsync(["--node-socket", node.SocketPath, "design", "draft", "DSN-1"], node.Folder, output, error, Ct)).ShouldBe(0);
        await File.WriteAllTextAsync(Path.Combine(draft, "DESIGN.md"), Document, Ct);

        var request = new CommandRequest { Verb = Verbs.DesignFiles, Target = Verbs.DesignTarget("DSN-1"), Args = ["draft", ""], Who = "tests" };
        using (var anonymous = NodeClient.Remote($"127.0.0.1:{port}", "a token it does not know"))
        {
            (await anonymous.SendAsync(request, Ct)).Error.ShouldNotBeNull().ShouldContain("needs a grant");
        }

        using var granted = NodeClient.Remote($"127.0.0.1:{port}", await GrantTokenAsync(node, port, "SE2"));
        var answered = (await granted.SendAsync(request, Ct)).Response.ShouldNotBeNull();
        answered.Ok.ShouldBeTrue(answered.Error);
        answered.DesignFiles.ShouldNotBeNull().Files.Single(f => f.Path == "DESIGN.md").Bytes.ShouldBe(await File.ReadAllBytesAsync(Path.Combine(draft, "DESIGN.md"), Ct));
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<string> GrantTokenAsync(NodeHarness node, int port, string name)
    {
        using var asking = NodeClient.Remote($"127.0.0.1:{port}");
        var ticket = (await asking.AskGrantAsync(name, Ct)).Response.ShouldNotBeNull();
        var card = node.State.Cards(openOnly: true).First(c => c.Kind == NodeLan.AskedKind);
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [card.Choices[0].Label], Who = "controller" }, Ct)).Success.ShouldBeTrue();
        var token = (await asking.GrantTicketAsync(ticket.Id, Ct)).Response.ShouldNotBeNull().Token;
        token.ShouldNotBeNullOrEmpty();
        return token.ShouldNotBeNull();
    }

    [Fact]
    public async Task AVersionsArtGoesOutWithItsFiles()
    {
        await Made(publish: false);
        Directory.CreateDirectory(Path.Combine(Draft("art"), "sub"));
        await File.WriteAllTextAsync(Path.Combine(Draft("art"), "cat.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>", Ct);
        await File.WriteAllBytesAsync(Path.Combine(Draft("art"), "sub", "dog.png"), [1, 2, 3], Ct);
        (await Pilot("design", "render", "DSN-1")).Exit.ShouldBe(0);
        var (exit, said) = await Pilot("design", "publish", "DSN-1", "--why", "art");
        exit.ShouldBe(0, said);

        var paths = (await Ask("", "")).Files.Select(f => f.Path).ToArray();

        paths.ShouldContain("art/cat.svg");
        paths.ShouldContain("art/sub/dog.png");
    }
}
