using Console.Lib;
using Pilot.Cli;
using Pilot.Commands;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What another machine names becomes a file's name here only in the form that pilot gives such a name, and of what a rendered text names only pilot's own files are read or linked to.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class NamesFromElsewhereTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Shot = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private static Artifact Made(string title, string location, string? attachment = null, string? ext = null, string? on = null) =>
        new() { Title = title, Location = location, At = DateTimeOffset.UnixEpoch, Attachment = attachment, AttachmentExt = ext, MadeOn = on };

    private static SnapshotEvent Snapshot(params Artifact[] artifacts) => new()
    {
        Seq = 1, At = DateTimeOffset.UnixEpoch, Stream = "s", Sessions = [], Notes = [],
        Flights = [new FlightRow { Code = "VMX1", Repo = "r", RepoPath = "/r", Issue = 1, Branch = "b", Worktree = "/w", Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch }],
        Legs = [new LegRow { Flight = "VMX1", Name = "one", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, Artifacts = artifacts }],
    };

    [Theory]
    [InlineData("0f3a9c12bd77", "png", "png")]
    [InlineData("0f3a9c12bd77", ".PNG", "png")]
    [InlineData("0f3a9c12bd77", "webp", "webp")]
    [InlineData("0f3a9c12bd77", "cmd", null)]
    [InlineData("0f3a9c12bd77", "png/x", null)]
    [InlineData("0f3a9c12bd77", "", null)]
    [InlineData("0f3a9c12bd77", null, null)]
    [InlineData("", "png", null)]
    [InlineData("..", "png", null)]
    [InlineData("../a", "png", null)]
    [InlineData(@"..\a", "png", null)]
    [InlineData("/etc/a", "png", null)]
    [InlineData(@"C:\a", "png", null)]
    [InlineData(@"\\share\a", "png", null)]
    [InlineData("a:b", "png", null)]
    [InlineData("01234567890123456789012345678901234567890123456789012345678901234", "png", null)]
    public void ACopyIsOneOnlyUnderACopysName(string attachment, string? ext, string? held)
    {
        var copies = AttachmentCopies.Of(Snapshot(Made("shot", "/w/shot.png", attachment, ext)));

        if (held is null)
        {
            copies.ShouldBeEmpty();
        }
        else
        {
            copies.ShouldHaveSingleItem().ShouldSatisfyAllConditions(c => c.Id.ShouldBe(attachment), c => c.Ext.ShouldBe(held));
        }
    }

    /// <summary>Of another node's artifacts a copy is fetched and drawn, a web page linked to, and a path on that machine is words, which name the machine.</summary>
    [Fact]
    public async Task OfAnotherNodesArtifactsOnlyACopyIsAFileHere()
    {
        var (second, port, held) = await McpNodePerCallTests.GrantedSecondNodeAsync();
        await using var _ = second;
        var picture = Path.Combine(second.Folder, "shot.png");
        await File.WriteAllBytesAsync(picture, Shot, Ct);
        second.State.PutFlight(Snapshot().Flights[0]);
        second.State.PutLeg(Snapshot().Legs[0] with { Artifacts = [Made("A report", picture + ".html"), Made("Not kept", picture), Made("A page", "https://example.org/a.png")] });
        (await second.Client.SendAsync(new CommandRequest { Verb = Verbs.AddArtifact, Target = "flight/VMX1/one", Args = [picture, "The", "shot"], Who = "tests" }, Ct)).Response.ShouldNotBeNull().Error.ShouldBeNull();

        var (drawn, named, listed) = ("", (IReadOnlySet<string>)new HashSet<string>(), "");
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", held);
        try
        {
            async Task<string> RunAsync(string command, bool draws = true)
            {
                var said = new StringWriter();
                (await PilotCommand.RunAsync([command, "--node", $"127.0.0.1:{port}"], second.Folder, said, said, Ct, rich: async (_, markdown, files, _, _) =>
                {
                    if (draws)
                    {
                        (drawn, named) = (await markdown(), files);
                    }
                    return draws;
                })).ShouldBe(0, said.ToString());
                return said.ToString();
            }
            // Where nothing is drawn nothing is fetched.
            (await RunAsync("status", draws: false)).ShouldContain("artifact The shot");
            Directory.EnumerateDirectories(ScratchFolder.Of("pilot-attachments"), $"127.0.0.1_{port}*").ShouldBeEmpty();
            await RunAsync("status");
            listed = await RunAsync("attachments");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
        }

        var copy = named.ShouldHaveSingleItem();
        (await File.ReadAllBytesAsync(copy, Ct)).ShouldBe(Shot);
        copy.ShouldStartWith(ScratchFolder.Of("pilot-attachments").Replace('\\', '/'));
        listed.Trim().Replace('\\', '/').ShouldEndWith("The shot  " + copy);
        drawn.ShouldContain("![The shot](");
        drawn.ShouldContain("- one: [A page](https://example.org/a.png)");
        foreach (var (title, path) in new[] { ("A report", picture + ".html"), ("Not kept", picture) })
        {
            drawn.ShouldContain($"- one: {title} ({Markdown.Text(path)} on 127.0.0.1:{port})");
        }
        File.Delete(copy);
    }

    /// <summary>On this machine a leg's files are drawn and linked to, but for one that was made on another before the flight came here.</summary>
    [Fact]
    public void AFileOfThisMachineIsNamedAndOneMadeElsewhereIsWords()
    {
        var files = new HashSet<string>();

        var text = StatusMarkdown.Build(Snapshot(Made("Here", @"C:\w\a b.png"), Made("Report", "/w/report.html"), Made("There", @"C:\w\c.png", on: "SE1")), files: files);

        files.ShouldBe(["C:/w/a b.png", "/w/report.html"], ignoreOrder: true);
        text.ShouldContain("![Here](<C:/w/a b.png>)");
        text.ShouldContain("- one: [Report](/w/report.html)");
        text.ShouldContain($"- one: There ({Markdown.Text(@"C:\w\c.png")} on SE1)");
    }

    /// <summary>In the terminal a picture is read, and a file linked to, only where pilot named it. Of what else a text names web pages and pilot's own pages are linked to.</summary>
    [Fact]
    public void OfWhatARenderedTextNamesOnlyPilotsFilesAreRead()
    {
        const string own = "C:/kept/a b.png";
        const string report = "C:/kept/report.html";
        var named = new NamedByPilot(new HashSet<string> { own, report });
        var read = new List<string>();
        string Render(string markdown)
        {
            var drawn = new StringWriter();
            MarkdownRenderer.Render(markdown, drawn, 80, colorMode: ColorMode.TrueColor, linkResolver: url => named.Link(url, "C:/work"), images: new MarkdownImageOptions(source => named.Picture(source, path =>
            {
                read.Add(path);
                return PngWriter.Encode(new byte[4 * 4 * 4], 4, 4);
            }), BoxRenderMode.Sextant));
            return drawn.ToString();
        }

        Render($"![one](<{own}>)\n\n![two](//share/x.png)\n\n![three](C:/kept/other.png)\n\n![four](shots/x.png)\n\n![five](file://share/x.png)\n\n![six](https://example.org/x.png)").ShouldSatisfyAllConditions(
            s => s.ShouldNotContain("one"), s => s.ShouldContain("two"), s => s.ShouldContain("three"), s => s.ShouldContain("four"), s => s.ShouldContain("five"), s => s.ShouldContain("six"));
        read.ShouldBe([own]);

        const string open = "\u001b" + "]8;;";
        foreach (var (target, leads) in new[]
        {
            ("https://example.org/a", "https://example.org/a"), ("pilot://card/c3", "pilot://card/c3"), (report, MarkdownOutput.ResolveLocalLink(report, "C:/work")),
            ("C:/kept/other.html", null), ("file:///C:/Windows/x.exe", null), ("file://share/x", null), ("//share/x", null), ("docs/x.md", null), ("ms-settings:", null),
        })
        {
            var drawn = Render($"[words]({target})");
            drawn.ShouldContain("words");
            if (leads is null)
            {
                drawn.ShouldNotContain(open, customMessage: target);
            }
            else
            {
                drawn.ShouldContain(open + leads, customMessage: target);
            }
        }
    }

    /// <summary>A design's pictures come from the node that has it, and each is written into the folder of that design's version, whatever it is called there.</summary>
    [Fact]
    public void ADesignsPicturesAreWrittenIntoItsOwnFolder()
    {
        var design = "d" + Guid.NewGuid().ToString("N")[..8];
        DesignRenderPicture Picture(string screen, string size, string? hash) => new() { Screen = screen, Size = size, PrototypeSha256 = hash, Png = Shot, Width = 1, Height = 1 };
        var files = new HashSet<string>();

        PilotCommand.DesignRendersMarkdown(new DesignRenders
        {
            Design = design, Version = 1,
            Pictures = [Picture("home", "80x24", "0f3a9c12bd77"), Picture("../home", "a/b", "0f3a9c12bd77"), Picture("home", "80x24", "/../../a"), Picture("home", "Phone", null)],
        }, files);

        var folder = Path.Combine(ScratchFolder.Of("pilot-renders"), design, "v1");
        files.Count.ShouldBe(4);
        files.ShouldAllBe(f => Path.GetDirectoryName(Path.GetFullPath(f)) == folder && File.Exists(f));
        Directory.Delete(Path.GetDirectoryName(folder) ?? folder, recursive: true);
    }

    /// <summary>What a command keeps to read again is in a folder that only this user can write to.</summary>
    [Fact]
    public void AScratchFolderIsThisUsersAlone()
    {
        var folder = ScratchFolder.Of("pilot-test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.Exists(folder).ShouldBeTrue();
            if (OperatingSystem.IsWindows())
            {
                folder.ShouldStartWith(Path.GetFullPath(Path.GetTempPath()));
            }
            else
            {
                folder.ShouldNotStartWith("/tmp/");
                File.GetUnixFileMode(folder).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        finally
        {
            Directory.Delete(folder);
        }
    }

    [Theory]
    [InlineData("home", true)]
    [InlineData("home.dark mode", true)]
    [InlineData("../home", false)]
    [InlineData(@"..\home", false)]
    [InlineData("/home", false)]
    [InlineData("//share/home", false)]
    [InlineData(@"\\share\home", false)]
    [InlineData("C:home", false)]
    [InlineData("", false)]
    public void AScreenIsDrawnIntoAFileOnlyUnderAPlainName(string screen, bool plain)
    {
        var folder = Path.Combine(Path.GetTempPath(), "design");
        string?[] files = [DesignPaths.ScreenRender(folder, screen), DesignPaths.ScreenRender(folder, screen, "Phone"), DesignPaths.TargetRender(folder, screen, "Phone"), DesignPaths.TerminalRender(folder, screen, 80, 24)];

        if (plain)
        {
            files.ShouldAllBe(f => Path.GetDirectoryName(f) == Path.Combine(folder, "renders"));
        }
        else
        {
            files.ShouldAllBe(f => f == null);
        }
        DesignPaths.TargetRender(folder, "home", screen).ShouldBe(plain ? Path.Combine(folder, "renders", $"home.{screen}.png") : null);
    }
}
