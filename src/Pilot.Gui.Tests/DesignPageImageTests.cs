using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1698: the Designs page plays a version's art. A version whose image node names art/cat.svg draws the picture (its colour, not the placeholder box) inside its
/// frame, for this node's design read from its version folder and for another node's design read through the window's cache. The version folder holds a solid magenta
/// SVG the test writes; the CPU render paints the page and the magenta pixels are counted inside the frame and outside it.
/// </summary>
public sealed class DesignPageImageTests : IDisposable
{
    private const int W = 1400, H = 900;
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    private static readonly NodeMark Se1 = new("node.sock", "node.sock", "SE1", true);
    private static readonly NodeMark De1 = new("10.0.0.9:47731", "10.0.0.9:47731", "DE1", Here: false);

    private const string MagentaSvg = """<svg xmlns="http://www.w3.org/2000/svg" width="40" height="40" viewBox="0 0 40 40"><rect width="40" height="40" fill="#ff00ff"/></svg>""";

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
    private static bool IsMagenta(byte[] p, int i) => p[i] > 200 && p[i + 1] < 60 && p[i + 2] > 200;

    private static (int Inside, int Outside) Magenta(byte[] pixels, RectInt frame)
    {
        int inside = 0, outside = 0;
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                if (!IsMagenta(pixels, (y * W + x) * 4))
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
            File.WriteAllText(Path.Combine(version, "art", "cat.svg"), MagentaSvg);
        }
        var detail = new DesignDetail
        {
            Row = new DesignRow { Id = "DSN-7", Title = "Art", Current = 1, Versions = 1, At = Now },
            Folder = folder,
            Versions = [new DesignVersionRow { Number = 1, At = Now, Why = "brief" }],
        };
        return DesignPages.Load(detail);
    }

    // SharpAstro.Png has no APNG writer (DIR.Lib's own tests say the same), so this wraps PngWriter output in acTL, fcTL and fdAT chunks the way
    // DIR.Lib.Tests' PrototypeImageFixtures does: two full-canvas 40 x 40 frames, magenta then green, 100 ms each, looping for ever.
    private static byte[] TwoFrameApng()
    {
        static byte[] Solid(byte r, byte g, byte b)
        {
            var rgba = new byte[40 * 40 * 4];
            for (var i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = r;
                rgba[i + 1] = g;
                rgba[i + 2] = b;
                rgba[i + 3] = 255;
            }
            return rgba;
        }

        static void Chunk(Stream s, string type, byte[] data)
        {
            var header = new byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header, (uint)data.Length);
            System.Text.Encoding.ASCII.GetBytes(type, header.AsSpan(4));
            s.Write(header);
            s.Write(data);
            var crc = 0xFFFFFFFFu;
            foreach (var b in header.AsSpan(4).ToArray().Concat(data))
            {
                crc ^= b;
                for (var k = 0; k < 8; k++)
                {
                    crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
                }
            }
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header, crc ^ 0xFFFFFFFFu);
            s.Write(header.AsSpan(0, 4));
        }

        static byte[] Idat(byte[] png)
        {
            var joined = new MemoryStream();
            var pos = 8;
            while (pos + 8 <= png.Length)
            {
                var length = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos));
                if (System.Text.Encoding.ASCII.GetString(png, pos + 4, 4) == "IDAT")
                {
                    joined.Write(png, pos + 8, length);
                }
                pos += 12 + length;
            }
            return joined.ToArray();
        }

        static byte[] FrameControl(uint seq)
        {
            var d = new byte[26];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(d, seq);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(4), 40);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(8), 40);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(20), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(22), 10);
            return d;
        }

        var first = SharpAstro.Png.PngWriter.Encode(Solid(255, 0, 255), 40, 40);
        var second = SharpAstro.Png.PngWriter.Encode(Solid(0, 255, 0), 40, 40);
        var output = new MemoryStream();
        output.Write(first.AsSpan(0, 8));
        output.Write(first.AsSpan(8, 12 + 13));
        var actl = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(actl, 2);
        Chunk(output, "acTL", actl);
        Chunk(output, "fcTL", FrameControl(0));
        Chunk(output, "IDAT", Idat(first));
        Chunk(output, "fcTL", FrameControl(1));
        var idat = Idat(second);
        var fdat = new byte[4 + idat.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(fdat, 2);
        idat.CopyTo(fdat, 4);
        Chunk(output, "fdAT", fdat);
        Chunk(output, "IEND", []);
        return output.ToArray();
    }

    [Fact]
    public void AnAnimatedPngChangesFrameWithTheWindowsClockAndTheWindowIsToldItIsMoving()
    {
        var folder = Temp();
        var version = Path.Combine(folder, "versions", "v1");
        Directory.CreateDirectory(Path.Combine(version, "art"));
        File.WriteAllText(Path.Combine(version, "prototype.json"), Prototype.Replace("art/cat.svg", "art/blink.png"));
        File.WriteAllBytes(Path.Combine(version, "art", "blink.png"), TwoFrameApng());
        var detail = new DesignDetail
        {
            Row = new DesignRow { Id = "DSN-8", Title = "Blink", Current = 1, Versions = 1, At = Now },
            Folder = folder,
            Versions = [new DesignVersionRow { Number = 1, At = Now, Why = "brief" }],
        };
        var page = DesignPages.Load(detail);

        using var renderer = new RgbaImageRenderer(W, H);
        // pilot-gui's window Ui is the sessions view's (loop.Ui = view.Ui), shared with every page.
        var view = new SessionsView<RgbaImage>(renderer);
        var chrome = new PilotChrome<RgbaImage>(renderer, view) { FontPath = SessionsCapture.FontPath };
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.Show(PilotPage.Designs);
        chrome.Designs.Open(page.Key);
        var data = PageData.For("sample");
        var screen = new DesignsScreen([page.Detail.Row], "test", Now, page);

        (int Inside, bool Moving) Frame(long ms)
        {
            // The window's own Ui is the one SdlVulkan's loop sets the clock on and reads IsMoving from.
            view.Ui.MotionMilliseconds = ms;
            chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, W, H), data.Machines, null, data.Spend, screen);
            var frame = chrome.Designs.FrameClipOf() ?? throw new InvalidOperationException("no frame was painted");
            return (Magenta([.. renderer.Surface.Pixels], frame).Inside, view.Ui.IsMoving);
        }

        var (first, firstMoving) = Frame(1000);
        var (later, laterMoving) = Frame(1150);

        first.ShouldBeGreaterThan(1000, "frame 0 is magenta");
        later.ShouldBe(0, "100 ms on, frame 1 is green: the magenta is gone");
        firstMoving.ShouldBeTrue("an animated picture asks the window for another frame");
        laterMoving.ShouldBeTrue();
    }

    // Where a capture goes: the job's artifacts, else the folder PILOT_TEST_CAPTURE names a file in; null writes nothing.
    private static string? CaptureFolder() =>
        Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } job ? job
        : Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } c ? Path.GetDirectoryName(Path.GetFullPath(c)) : null;

    private static PilotChrome<RgbaImage> Chrome(RgbaImageRenderer renderer, DesignPage page, bool night)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.Night.On = night;
        chrome.Show(PilotPage.Designs);
        chrome.Designs.Open(page.Key);
        return chrome;
    }

    private static void Draw(PilotChrome<RgbaImage> chrome, DesignPage page, int width, int height)
    {
        var data = PageData.For("sample");
        var screen = new DesignsScreen([page.Detail.Row], "test", Now, page);
        chrome.Render(data.Sessions, data.Flights, data.Cards, data.Jobs, data.Fleet, data.Repos, data.PullRequests, new RectF32(0, 0, width, height), data.Machines, null, data.Spend, screen);
    }

    /// <summary>
    /// The page with art at a narrow and a wide window in each palette (the standard one and Night): the picture is inside its frame, nothing is cut or overlaps, and each
    /// capture is written when a job's artifacts or PILOT_TEST_CAPTURE name a place, to be looked at.
    /// </summary>
    [Theory]
    [InlineData(900, 700, false)]
    [InlineData(900, 700, true)]
    [InlineData(1600, 1000, false)]
    [InlineData(1600, 1000, true)]
    public void ThePageWithArtIsCapturedNarrowAndWideInEachPaletteWithThePictureInsideItsFrame(int width, int height, bool night)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var page = ThisNodesPage(withArt: true);
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        using var accent = Pilot.Ui.Palette.StandardForCapture(null);
        var chrome = Chrome(renderer, page, night);

        Draw(chrome, page, width, height);

        var pixels = renderer.Surface.Pixels.ToArray();
        var frame = chrome.Designs.FrameClipOf() ?? throw new InvalidOperationException("no frame was painted");
        var (inside, outside) = MagentaIn(pixels, width, height, frame);
        inside.ShouldBeGreaterThan(500, "the SVG's colour is drawn");
        outside.ShouldBe(0, "nothing of the picture lies outside the frame");
        var screen = new DesignsScreen([page.Detail.Row], "test", Now, page);
        var arranged = DIR.Lib.Layout.Engine.Arrange(chrome.Designs.Tree(screen), new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();

        if (CaptureFolder() is { } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, $"design-art-{(night ? "night" : "standard")}-{width}x{height}.png"), SharpAstro.Png.PngWriter.Encode(pixels, width, height));
        }
    }

    private static (int Inside, int Outside) MagentaIn(byte[] pixels, int width, int height, RectInt frame)
    {
        int inside = 0, outside = 0;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (!IsMagenta(pixels, (y * width + x) * 4))
                {
                    continue;
                }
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

    /// <summary>
    /// The page's frame time with and without the art, the same page painted many times on the CPU renderer at 1600 x 1000. The first paint reads the file; the rest are the
    /// steady state. The numbers are written beside the captures when a place is named (frame-time.txt); the bound is held only when PILOT_TEST_TIME_STRICT=1, since a loaded machine inflates wall-clock medians.
    /// </summary>
    [Fact]
    public void ThePageWithArtPaintsAsFastAsThePageWithoutIt()
    {
        const int width = 1600, height = 1000, runs = 40;
        var lines = new List<string>();
        var medians = new Dictionary<bool, double>();
        foreach (var withArt in new[] { false, true })
        {
            var page = ThisNodesPage(withArt);
            using var renderer = new RgbaImageRenderer(width, height);
            var chrome = Chrome(renderer, page, night: false);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Draw(chrome, page, width, height);
            var first = clock.Elapsed.TotalMilliseconds;
            var each = new List<double>();
            for (var i = 0; i < runs; i++)
            {
                clock.Restart();
                Draw(chrome, page, width, height);
                each.Add(clock.Elapsed.TotalMilliseconds);
            }
            each.Sort();
            medians[withArt] = each[each.Count / 2];
            lines.Add($"{(withArt ? "with art   " : "without art")}: first paint {first:0.0} ms, then median {each[each.Count / 2]:0.0} ms, fastest {each[0]:0.0} ms, slowest {each[^1]:0.0} ms over {runs} paints at {width} x {height}");
        }
        if (CaptureFolder() is { } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, "frame-time.txt"), lines);
        }
        if (Environment.GetEnvironmentVariable("PILOT_TEST_TIME_STRICT") == "1")
        {
            medians[true].ShouldBeLessThan(medians[false] * 3 + 20, string.Join(Environment.NewLine, lines));
        }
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

        var (inside, outside) = Magenta(pixels, frame);
        inside.ShouldBeGreaterThan(1000, "the SVG's colour is drawn, not the placeholder box");
        outside.ShouldBe(0, "nothing of the picture lies outside the frame");
    }

    [Fact]
    public void WithoutTheArtFileTheImageIsAPlaceholderAndNothingIsMagenta()
    {
        var (pixels, frame) = Paint(ThisNodesPage(withArt: false));

        var (inside, outside) = Magenta(pixels, frame);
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
                        new() { Path = "art/cat.svg", Bytes = System.Text.Encoding.UTF8.GetBytes(MagentaSvg) },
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
        var (inside, outside) = Magenta(pixels, frame);
        inside.ShouldBeGreaterThan(1000, "the art the other node sent is drawn from the cache's folder");
        outside.ShouldBe(0);
    }
}
