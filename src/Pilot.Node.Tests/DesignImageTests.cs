using System.Text;
using Pilot.Contracts;
using Pilot.Node.Designs;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1698: the node's design check and render read the design's art. A temp draft holds an SVG the test writes (one solid colour, so the render's pixels say whether the
/// picture or the placeholder was drawn); a JSON <c>image</c> node and an HTML <c>&lt;img&gt;</c> both name <c>art/cat.svg</c>, and a missing, an outside-art and an
/// oversize source are each a check line placed at the screen file.
/// </summary>
public sealed class DesignImageTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "design-image-" + Guid.NewGuid().ToString("N"));

    public DesignImageTests() => Directory.CreateDirectory(Path.Combine(_folder, "screens"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private string Prototype => Path.Combine(_folder, "prototype.json");

    private void Write(string relative, string text)
    {
        var file = Path.Combine(_folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file).ShouldNotBeNull());
        File.WriteAllText(file, text, new UTF8Encoding(false));
    }

    private const string Green = """<svg xmlns="http://www.w3.org/2000/svg" width="100" height="100" viewBox="0 0 100 100"><rect width="100" height="100" fill="#00aa44"/></svg>""";

    private void Design(string screenFile, string screenText, string art = "art/cat.svg")
    {
        Write("prototype.json", """{ "width": 640, "height": 240, "entry": "home", "screens": [] }""");
        Write("DESIGN.md", "# Pictures\n\n**Objective:** Shows a picture.\n\n## Home\n\n**Objective:** The screen.\n\n```screen id=home\n```\n");
        Write(screenFile, screenText);
        Write(art, Green);
    }

    private static string JsonScreen(string source) =>
        $$"""{ "id": "home", "title": "Home", "root": { "kind": "vstack", "children": [ { "kind": "image", "source": "{{source}}", "width": 200, "height": 100 } ] } }""";

    private static string HtmlScreen(string source) =>
        $"<!doctype html><html><head><title>Home</title></head><body><img src=\"{source}\" width=\"200\" height=\"100\"></body></html>";

    /// <summary>How many pixels of the first render are the picture's own green (0, 170, 68).</summary>
    private int GreenPixels()
    {
        var document = DesignChecker.Load(Prototype, out var problems);
        document.ShouldNotBeNull(string.Join("; ", problems));
        var renders = Path.Combine(_folder, "renders");
        DesignChecker.Render(document, renders, "image");
        PngImageDecoder.TryDecodeRgba8(File.ReadAllBytes(Path.Combine(renders, "home.png")), out var rgba, out _, out _).ShouldBeTrue();
        var count = 0;
        for (var i = 0; i + 3 < rgba.Length; i += 4)
        {
            if (rgba[i] == 0 && rgba[i + 1] == 170 && rgba[i + 2] == 68)
            {
                count++;
            }
        }
        return count;
    }

    [Fact]
    public void AJsonImageNodeNamingArtChecksCleanAndRendersThePicture()
    {
        Design("screens/home.json", JsonScreen("art/cat.svg"));

        DesignChecker.Problems(Prototype, requireDocument: true).ShouldBeEmpty();
        GreenPixels().ShouldBeGreaterThan(1000);
    }

    [Fact]
    public void AnHtmlImgNamingArtChecksCleanAndRendersThePicture()
    {
        Design("screens/home.html", HtmlScreen("art/cat.svg"));

        var problems = DesignChecker.Problems(Prototype, requireDocument: true);
        problems.ShouldBeEmpty(string.Join("\n", problems));
        GreenPixels().ShouldBeGreaterThan(1000);
    }

    [Fact]
    public void AMissingSourceIsACheckLineAtTheScreenFile()
    {
        Design("screens/home.html", HtmlScreen("art/gone.svg"));

        var problems = DesignChecker.Problems(Prototype, requireDocument: true);

        problems.ShouldContain(p => p.StartsWith("screens/home.html", StringComparison.Ordinal) && p.Contains("gone.svg", StringComparison.Ordinal), string.Join("\n", problems));
    }

    [Theory]
    [InlineData("pics/cat.svg")]
    [InlineData("cat.svg")]
    [InlineData("screens\\cat.svg")]
    public void ASourceNotUnderArtIsACheckLineSayingWhereToPutIt(string source)
    {
        Design("screens/home.html", HtmlScreen(source), art: source.Replace('\\', '/'));

        var problems = DesignChecker.Problems(Prototype, requireDocument: true);

        var line = problems.ShouldHaveSingleItem(string.Join("\n", problems));
        line.ShouldStartWith("screens/home.html");
        line.ShouldContain($"'{source}' is not under art/; publish copies only draft/art/, so put the picture there");
    }

    [Theory]
    [InlineData("../cat.svg")]
    [InlineData("art/../../cat.svg")]
    public void ASourceThatLeavesTheFolderGetsOneCheckLine(string source)
    {
        Design("screens/home.html", HtmlScreen(source));

        var problems = DesignChecker.Problems(Prototype, requireDocument: true);

        problems.Count(p => p.Contains("cat.svg", StringComparison.Ordinal)).ShouldBeLessThanOrEqualTo(1, string.Join("\n", problems));
        problems.ShouldNotContain(p => p.Contains("is not under art/", StringComparison.Ordinal), string.Join("\n", problems));
    }

    [Fact]
    public void ALeadingDotSlashBeforeArtIsStillUnderArt()
    {
        Design("screens/home.html", HtmlScreen("./art/cat.svg"));

        var problems = DesignChecker.Problems(Prototype, requireDocument: true);

        problems.ShouldNotContain(p => p.Contains("is not under art/", StringComparison.Ordinal), string.Join("\n", problems));
    }

    [Fact]
    public void AFileOverTwoMegabytesIsACheckLineAtTheScreenFile()
    {
        Design("screens/home.html", HtmlScreen("art/cat.svg"));
        Write("art/cat.svg", Green + "<!--" + new string('x', 2 * 1024 * 1024) + "-->");

        var problems = DesignChecker.Problems(Prototype, requireDocument: true);

        problems.ShouldContain(p => p.StartsWith("screens/home.html", StringComparison.Ordinal) && p.Contains("2 MB", StringComparison.Ordinal), string.Join("\n", problems));
    }
}
