using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1698: the Designs page plays a version's art. A version whose image node names art/cat.svg draws the picture (its colour, not the placeholder box) inside its
/// frame, for this node's design read from its version folder and for another node's design read through the window's cache. The version folder holds a solid red
/// SVG the test writes; the CPU render paints the page and the red pixels are counted inside the frame and outside it.
/// </summary>
public sealed class DesignPageImageTests : IDisposable
{
    private const int W = 1400, H = 900;
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    private static readonly NodeMark Se1 = new("node.sock", "node.sock", "SE1", true);
    private static readonly NodeMark De1 = new("10.0.0.9:47731", "10.0.0.9:47731", "DE1", Here: false);

    private const string RedSvg = """<svg xmlns="http://www.w3.org/2000/svg" width="40" height="40" viewBox="0 0 40 40"><rect width="40" height="40" fill="#ff00ff"/></svg>""";

    private const string Prototype = """
        { "width": 400, "height": 300, "entry": "home", "screens": [ { "id": "home", "title": "Home", "root": { "kind": "vstack", "background": "ContentBg", "padding": 20, "children": [
            { "kind": "image", "source": "art/cat.svg", "width": 200, "height": 120 } ] } } ] }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<string> _folders = [];

    private string Temp()
    {
        var folder = Directory.CreateTempSubdirectory("pilot-design-image-").FullName;
        _folders.Add(folder);
        return folder;
    }

    public void Dispose()
    {
        foreach (var folder in _folders)
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    // Magenta enough to be the SVG's fill and nothing the page or the placeholder draws (the palettes hold reds, no magenta).
    private static bool IsRed(byte[] p, int i) => p[i] > 200 && p[i + 1] < 60 && p[i + 2] > 200;

    private static (int Inside, int Outside) Red(byte[] pixels, RectInt frame)
    {
        int inside = 0, outside = 0;
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                if (!IsRed(pixels, (y * W + x) * 4))
                {
                    continue;
                }
                // RectInt as the page clips: lower right and upper left corners.
                if (x >= frame.UpperLeft.X && x < frame.LowerRight.X && y >= frame.UpperLeft.Y && y < frame.LowerRight.Y)
                {
                    inside++;
                }
                else
                {
                    outside++;
                }
            }
        }
        return (inside, outside);
    }

    private static (byte[] Pixels, RectInt Frame) Paint(DesignPage page)
    {
        using var renderer = new RgbaImageRenderer(W, H);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.Show(PilotPage.Designs);
        chrome.Designs.Open(page.Key);
        var data = PageData.For("sample");
        var screen = new DesignsScreen([page.Detail.Row], "test", Now, page);
        chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, W, H), data.Machines, null, data.Spend, screen);
        return ([.. renderer.Surface.Pixels], chrome.Designs.FrameClipOf() ?? throw new InvalidOperationException("no frame was painted"));
    }

    private DesignPage ThisNodesPage(bool withArt)
    {
        var folder = Temp();
        var version = Path.Combine(folder, "versions", "v1");
        Directory.CreateDirectory(Path.Combine(version, "art"));
        File.WriteAllText(Path.Combine(version, "prototype.json"), Prototype);
        if (withArt)
        {
            File.WriteAllText(Path.Combine(version, "art", "cat.svg"), RedSvg);
        }
        var detail = new DesignDetail
        {
            Row = new DesignRow { Id = "DSN-7", Title = "Art", Current = 1, Versions = 1, At = Now },
            Folder = folder,
            Versions = [new DesignVersionRow { Number = 1, At = Now, Why = "brief" }],
        };
        return DesignPages.Load(detail);
    }

    [Fact]
    public void APageReadFromAVersionFolderCarriesThatFolder()
    {
        var page = ThisNodesPage(withArt: true);

        page.Document.ShouldNotBeNull();
        page.Folder.ShouldBe(Path.Combine(page.Detail.Folder.ShouldNotBeNull(), "versions", "v1"));
    }

    [Fact]
    public void AnImageNodeDrawsItsArtInsideTheFrameOfThisNodesDesign()
    {
        var (pixels, frame) = Paint(ThisNodesPage(withArt: true));

        var (inside, outside) = Red(pixels, frame);
        inside.ShouldBeGreaterThan(1000, "the SVG's colour is drawn, not the placeholder box");
        outside.ShouldBe(0, "nothing of the picture lies outside the frame");
    }

    [Fact]
    public void WithoutTheArtFileTheImageIsAPlaceholderAndNothingIsRed()
    {
        var (pixels, frame) = Paint(ThisNodesPage(withArt: false));

        var (inside, outside) = Red(pixels, frame);
        inside.ShouldBe(0);
        outside.ShouldBe(0);
    }

    private sealed class FarNode
    {
        public ResponseEnvelope<CommandResult> Answer(CommandRequest c)
        {
            var ok = new CommandResult { Seq = 1, Verb = c.Verb, Target = c.Target, Who = c.Who ?? "", Ok = true };
            switch (c.Verb)
            {
                case Verbs.DesignShow:
                    return ResponseEnvelope<CommandResult>.Ok(ok with
                    {
                        Design = new DesignDetail
                        {
                            Row = new DesignRow { Id = "DSN-1", Title = "Theirs", Current = 1, Versions = 1, At = Now },
                            Folder = "/not/here",
                            Versions = [new DesignVersionRow { Number = 1, At = Now, Why = "brief" }],
                        },
                    });
                case Verbs.DesignFiles when c.Args is ["draft", ..]:
                    return ResponseEnvelope<CommandResult>.Ok(ok with { Ok = false, Error = "DSN-1 has no draft" });
                case Verbs.DesignFiles:
                    DesignFileEntry[] files =
                    [
                        new() { Path = "prototype.json", Bytes = System.Text.Encoding.UTF8.GetBytes(Prototype) },
                        new() { Path = "art/cat.svg", Bytes = System.Text.Encoding.UTF8.GetBytes(RedSvg) },
                    ];
                    var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(files.SelectMany(f => f.Bytes).ToArray()));
                    return ResponseEnvelope<CommandResult>.Ok(ok with { DesignFiles = new DesignFileSet { Design = "DSN-1", Version = 1, Sha256 = sha, Files = files } });
                default:
                    return ResponseEnvelope<CommandResult>.Ok(ok);
            }
        }
    }

    [Fact]
    public async Task AnImageNodeDrawsItsArtForAnotherNodesDesignReadThroughTheCache()
    {
        var node = new FarNode();
        var cache = new DesignFileCache(Temp());
        var reads = new DesignReads(null, "gui", () => { })
        {
            Filter = new NodeFilter { Choices = [Se1, De1] },
            Cache = cache,
            Send = (_, _) => throw new InvalidOperationException("this node is not asked for the other node's design"),
            SenderFor = _ => (c, _) => Task.FromResult(node.Answer(c)),
        };

        var page = await reads.PageAsync($"{De1.Key}/DSN-1", null, Ct);

        page.ShouldNotBeNull();
        page.Problem.ShouldBeNull();
        page.Folder.ShouldNotBeNull().ShouldStartWith(cache.Root);
        var (pixels, frame) = Paint(page);
        var (inside, outside) = Red(pixels, frame);
        inside.ShouldBeGreaterThan(1000, "the art the other node sent is drawn from the cache's folder");
        outside.ShouldBe(0);
    }
}
