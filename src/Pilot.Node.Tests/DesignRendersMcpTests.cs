using System.Diagnostics;
using System.Text.Json;
using Pilot.Commands;
using Shouldly;
using SharpAstro.Png;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// <c>design_renders</c> over MCP (PIL1186): the pictures come back as image content beside their lines, from this node, from
/// another one and through a real <c>pilot mcp</c> process. In the grants collection, as the calls that name a node set a process-global.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class DesignRendersMcpTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node { get => _nodeOrNull ?? throw new InvalidOperationException("_node is not set: InitializeAsync has not run"); set => _nodeOrNull = value; }

    public async ValueTask InitializeAsync() => _node = await NodeHarness.StartAsync(Ct);

    public async ValueTask DisposeAsync() => await _node.DisposeAsync();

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

    private static async Task Pilot(NodeHarness node, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", node.SocketPath, .. args], node.Folder, output, error, Ct);
        exit.ShouldBe(0, output.ToString() + error);
    }

    /// <summary>DSN-1 on the node: the sample's three screens, rendered, and published as v1 unless <paramref name="publish"/> is false.</summary>
    private static async Task MadeAsync(NodeHarness node, bool publish = true)
    {
        var draft = Path.Combine(node.Options.DataFolder, "designs", "DSN-1", "draft");
        await Pilot(node, "design", "new", "--", "A fleet screen");
        await Pilot(node, "design", "draft", "DSN-1");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Designs", "sample.prototype.json"), Path.Combine(draft, "prototype.json"), overwrite: true);
        Directory.Delete(Path.Combine(draft, "screens"), recursive: true);
        File.WriteAllText(Path.Combine(draft, "DESIGN.md"), Document);
        File.WriteAllText(Path.Combine(draft, "NOTES.md"), "The sample.");
        await Pilot(node, "design", "render", "DSN-1");
        if (publish)
        {
            await Pilot(node, "design", "publish", "DSN-1", "--why", "brief");
        }
    }

    private static byte[] Render(NodeHarness node, string screen) =>
        File.ReadAllBytes(Path.Combine(node.Options.DataFolder, "designs", "DSN-1", "versions", "v1", "renders", $"{screen}.png"));

    private static JsonElement[] ContentOf(JsonElement reply) => [.. reply.GetProperty("result").GetProperty("content").EnumerateArray()];

    private static string[] TextsOf(JsonElement[] content) => [.. content.Where(c => c.GetProperty("type").GetString() == "text").Select(c => c.GetProperty("text").GetString().ShouldNotBeNull())];

    private static JsonElement[] ImagesOf(JsonElement[] content) => [.. content.Where(c => c.GetProperty("type").GetString() == "image")];

    private McpServer Server() => new(_node.Folder, node: null, socket: _node.SocketPath);

    [Fact]
    public async Task TheEntryScreenComesBackAsAnImageBesideItsLine_AndTheOtherScreensAreNamed()
    {
        await MadeAsync(_node);

        var replies = await McpTests.Serve(Server(), McpTests.Initialize, McpTests.Call(2, "design_renders", """{"design":"DSN-1"}"""));

        var content = ContentOf(replies[1]);
        replies[1].GetProperty("result").GetProperty("isError").GetBoolean().ShouldBeFalse();
        var image = ImagesOf(content).ShouldHaveSingleItem();
        image.GetProperty("mimeType").GetString().ShouldBe("image/png");
        Convert.FromBase64String(image.GetProperty("data").GetString().ShouldNotBeNull()).ShouldBe(Render(_node, "home"));
        var texts = TextsOf(content);
        texts.ShouldContain(t => t.Contains("other screens: "));
        // The line sits right before its image.
        var at = Array.FindIndex(content, c => c.GetProperty("type").GetString() == "image");
        content[at - 1].GetProperty("text").GetString().ShouldStartWith("DSN-1 v1 screen home size design sha256 ");

        var named = await McpTests.Serve(Server(), McpTests.Initialize, McpTests.Call(2, "design_renders", """{"design":"DSN-1","screen":"settings"}"""));
        var settings = ContentOf(named[1]);
        ImagesOf(settings).ShouldNotBeEmpty();
        TextsOf(settings).ShouldContain(t => t.Contains("screen settings"));
        TextsOf(settings).ShouldNotContain(t => t.Contains("screen home"));
    }

    [Fact]
    public async Task APictureOverTheCapIsScaledAndASupersededDraftIsStale_BothInTheText()
    {
        await MadeAsync(_node, publish: false);
        var draft = Path.Combine(_node.Options.DataFolder, "designs", "DSN-1", "draft");
        await File.WriteAllBytesAsync(Path.Combine(draft, "renders", "home.png"), PngWriter.Encode(new byte[3000 * 1200 * 4], 3000, 1200), Ct);
        await File.AppendAllTextAsync(Path.Combine(draft, "prototype.json"), "\n", Ct);

        var replies = await McpTests.Serve(Server(), McpTests.Initialize, McpTests.Call(2, "design_renders", """{"design":"DSN-1","draft":true,"screen":"home"}"""));

        var content = ContentOf(replies[1]);
        ImagesOf(content).ShouldHaveSingleItem();
        var all = string.Join('\n', TextsOf(content));
        all.ShouldContain("scaled from 3000x1200");
        all.ShouldContain("stale");
        all.ShouldContain("DSN-1 draft screen home");
    }

    /// <summary>
    /// The branches of #1201's notes round (#1202 N2.1): a scaled picture is a box average (columns of black and white become grey, not one of them), an
    /// unreadable file over the byte cap is named as not sent and never sent unscaled, and a version that is no number is a refusal naming it.
    /// </summary>
    [Fact]
    public async Task AScaledPictureIsABoxAverageAnUnreadableOversizeFileIsNotSentAndABadVersionIsRefused()
    {
        await MadeAsync(_node, publish: false);
        var renders = Path.Combine(_node.Options.DataFolder, "designs", "DSN-1", "draft", "renders");
        var stripes = new byte[3200 * 100 * 4];
        for (var i = 0; i < 3200 * 100; i++)
        {
            var white = (i % 3200) % 2 == 0;
            stripes[i * 4] = stripes[i * 4 + 1] = stripes[i * 4 + 2] = white ? (byte)255 : (byte)0;
            stripes[i * 4 + 3] = 255;
        }
        await File.WriteAllBytesAsync(Path.Combine(renders, "home.png"), PngWriter.Encode(stripes, 3200, 100), Ct);
        foreach (var settings in Directory.GetFiles(renders, "settings*.png"))
        {
            await File.WriteAllBytesAsync(settings, new byte[global::Pilot.Contracts.DesignRenderCaps.Bytes + 10], Ct);
        }

        var replies = await McpTests.Serve(Server(), McpTests.Initialize, McpTests.Call(2, "design_renders", """{"design":"DSN-1","draft":true,"screen":"home"}"""),
            McpTests.Call(3, "design_renders", """{"design":"DSN-1","draft":true,"screen":"settings"}"""));

        var content = ContentOf(replies[1]);
        string.Join(' ', TextsOf(ContentOf(replies[2]))).ShouldContain("settings (design): too large to send and could not be scaled down");
        ImagesOf(ContentOf(replies[2])).ShouldBeEmpty("an unreadable file over the cap is never sent unscaled");
        var home = Convert.FromBase64String(ImagesOf(content).First().GetProperty("data").GetString().ShouldNotBeNull());
        SharpAstro.Codecs.ImageCodecs.TryReadInfo(home, out var info).ShouldBeTrue();
        info.Width.ShouldBe(global::Pilot.Contracts.DesignRenderCaps.LongestSide);
        var rgba = new byte[info.Width * info.Height * 4];
        SharpAstro.Codecs.ImageCodecs.TryDecodeIntoRgba8(home, rgba).ShouldBeTrue();
        var middle = (info.Height / 2 * info.Width + info.Width / 2) * 4;
        ((int)rgba[middle]).ShouldBeInRange(100, 155, "a pair of a white and a black column averages to grey");
        // The node's own refusal (the CLI's option is an int, so it never sends one): a version too large for an int names it, never an OverflowException.
        var refused = (await _node.Client.SendAsync(new global::Pilot.Contracts.CommandRequest { Verb = global::Pilot.Contracts.Verbs.DesignRenders, Target = global::Pilot.Contracts.Verbs.DesignTarget("DSN-1"), Args = ["v99999999999"], Who = "tests" }, Ct)).Response.ShouldNotBeNull();
        refused.Error.ShouldNotBeNull().ShouldContain("'v99999999999' is not a version number");
    }

    [Fact]
    public async Task DesignShowSaysDesignRendersGivesThePictures()
    {
        await MadeAsync(_node);

        var replies = await McpTests.Serve(Server(), McpTests.Initialize, McpTests.Call(2, "design_show", """{"design":"DSN-1"}"""));

        McpTests.Result(replies[1]).Text.ShouldContain("design_renders");
    }

    [Fact]
    public async Task ACallNamingAGrantedNodeReturnsThatNodesPictures_TheBytesTravelFromThere()
    {
        var (second, port, tokens) = await McpNodePerCallTests.GrantedSecondNodeAsync();
        await using var _ = second;
        await MadeAsync(second);
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", tokens);
        try
        {
            var replies = await McpTests.Serve(Server(), McpTests.Initialize,
                McpTests.Call(2, "design_renders", $$"""{"design":"DSN-1","node":"127.0.0.1:{{port}}"}"""),
                McpTests.Call(3, "design_renders", """{"design":"DSN-1"}"""));

            var image = ImagesOf(ContentOf(replies[1])).ShouldHaveSingleItem();
            Convert.FromBase64String(image.GetProperty("data").GetString().ShouldNotBeNull()).ShouldBe(Render(second, "home"));
            // This node has no such design: the call without node is refused, not answered from the other.
            replies[2].GetProperty("result").GetProperty("isError").GetBoolean().ShouldBeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARealPilotMcpProcessAnswersWithTheRenderFilesBytes()
    {
        await MadeAsync(_node);
        var exe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "pilot.exe" : "pilot");
        File.Exists(exe).ShouldBeTrue($"the built pilot CLI is beside the tests: {exe}");
        var start = new ProcessStartInfo(exe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            UseShellExecute = false,
            WorkingDirectory = _node.Folder,
        };
        foreach (var arg in new[] { "--node-socket", _node.SocketPath, "mcp" })
        {
            start.ArgumentList.Add(arg);
        }
        using var process = Process.Start(start).ShouldNotBeNull();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        // Drain stderr so a chatty child cannot block on a full pipe; awaited in the finally, so a timeout leaves no unobserved task.
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.StandardInput.WriteLineAsync(McpTests.Initialize.AsMemory(), deadline.Token);
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""".AsMemory(), deadline.Token);
            await process.StandardInput.WriteLineAsync(McpTests.Call(2, "design_renders", """{"design":"DSN-1"}""").AsMemory(), deadline.Token);
            await process.StandardInput.FlushAsync(deadline.Token);

            JsonElement? answer = null;
            while (answer is null && await process.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
            {
                var message = JsonDocument.Parse(line).RootElement.Clone();
                if (message.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt32() == 2)
                {
                    answer = message;
                }
            }
            answer.ShouldNotBeNull($"the server answered tools/call before its stdout closed; stderr: {(stderr.IsCompleted ? await stderr : "")}");
            var content = ContentOf(answer.Value);
            var image = ImagesOf(content).ShouldHaveSingleItem();
            image.GetProperty("mimeType").GetString().ShouldBe("image/png");
            Convert.FromBase64String(image.GetProperty("data").GetString().ShouldNotBeNull()).ShouldBe(Render(_node, "home"));
            string.Join('\n', TextsOf(content)).ShouldContain("DSN-1 v1 screen home size design sha256 ");
        }
        finally
        {
            process.Kill(entireProcessTree: true);
            await ExitWait.ForAsync(process, "the design MCP server", CancellationToken.None);
            // Its own deadline: the process is gone, so its stderr ends, but a stuck read must not hold the test (the review of #1201).
            await stderr.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>The path segment a render's names are made into (#1202 N2.3): two names never meet in one file, and Windows can make every one of them.</summary>
public sealed class RenderFileNameTests
{
    [Theory]
    [InlineData("home")]
    [InlineData("DSN-1")]
    [InlineData("80x24")]
    [InlineData("v1.2")]
    public void ANameThatIsFitAlreadyIsKept(string name) => Pilot.Commands.PilotCommand.SafeName(name).ShouldBe(name);

    [Fact]
    public void NamesThatChangeIntoTheSameTextStayTwo()
    {
        var spaced = Pilot.Commands.PilotCommand.SafeName("a b");
        var slashed = Pilot.Commands.PilotCommand.SafeName("a/b");
        spaced.ShouldStartWith("a_b-");
        slashed.ShouldStartWith("a_b-");
        spaced.ShouldNotBe(slashed);
        spaced.ShouldNotBe("a_b", "a name that changed never takes the text another name keeps as it is");
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("com1")]
    [InlineData("LPT9.png")]
    [InlineData("..")]
    [InlineData("home.")]
    public void AWindowsDeviceNameADotsOnlyNameAndATrailingDotAreMadeSafe(string name)
    {
        var safe = Pilot.Commands.PilotCommand.SafeName(name);
        safe.ShouldNotEndWith(".");
        safe.Split('.')[0].ToUpperInvariant().ShouldNotBeOneOf("CON", "PRN", "AUX", "NUL", "COM1", "LPT9");
        safe.Trim('.').ShouldNotBeEmpty();
    }
}
