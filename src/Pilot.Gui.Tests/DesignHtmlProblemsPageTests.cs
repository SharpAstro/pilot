using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>PIL1703: the Designs page shows a problem of an HTML screen as the placed line, <c>screens/&lt;id&gt;.html:&lt;line&gt;:&lt;col&gt;: &lt;message&gt;</c>.</summary>
public sealed class DesignHtmlProblemsPageTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "design-html-page-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private DesignPage Page(string homeHtml)
    {
        var version = Path.Combine(_folder, "versions", "v1");
        Directory.CreateDirectory(Path.Combine(version, "screens"));
        File.WriteAllText(Path.Combine(version, "prototype.json"), """{ "width": 640, "height": 240, "entry": "home", "screens": [] }""");
        File.WriteAllText(Path.Combine(version, "screens", "home.html"), homeHtml);
        var detail = new DesignDetail { Row = new DesignRow { Id = "DSN-1", Current = 1, Versions = 1 }, Folder = _folder };
        return DesignPages.Load(detail);
    }

    /// <summary>A screen's picture is one of the design's own files: a screen called something else than a plain name has none, whatever lies where that leads.</summary>
    [Fact]
    public void AScreenCalledAPathHasNoPicture()
    {
        var version = Path.Combine(_folder, "versions", "v1");
        Directory.CreateDirectory(Path.Combine(version, "renders"));
        File.WriteAllText(Path.Combine(version, "prototype.json"),
            """{ "width": 640, "height": 240, "entry": "home", "screens": [{ "id": "home", "root": { "kind": "button", "text": "a", "action": "goto:../other" } }, { "id": "../other", "root": { "kind": "text", "text": "b" } }] }""");
        File.WriteAllBytes(Path.Combine(version, "renders", "home.png"), [1]);
        File.WriteAllBytes(Path.Combine(version, "other.png"), [2]);

        var page = DesignPages.Load(new DesignDetail { Row = new DesignRow { Id = "DSN-1", Current = 1, Versions = 1 }, Folder = _folder });

        page.Problem.ShouldBeNull();
        page.Renders.Select(r => (r.Screen, Path.GetFileName(r.File))).ShouldBe([("home", "home.png"), ("../other", null)]);
    }

    [Fact]
    public void ATranslatorProblemIsShownAtItsHtmlLine()
    {
        var page = Page("<html>\n<body>\n<blink>x</blink>\n</body>\n</html>");

        page.Document.ShouldBeNull();
        page.Problem.ShouldNotBeNull();
        page.Problem.ShouldStartWith("screens/home.html:3:1: ");
    }

    [Fact]
    public void ALoaderProblemIsShownAtTheHtmlTooAndACleanScreenHasNone()
    {
        var page = Page("<html>\n<body>\n<button data-action=\"goto:nowhere\">Go</button>\n</body>\n</html>");
        page.Problem.ShouldNotBeNull();
        page.Problem.ShouldStartWith("screens/home.html:3:");
        page.Problem.ShouldContain("nowhere");

        var clean = Page("<html>\n<body>\n<p>Hello</p>\n</body>\n</html>");
        clean.Problem.ShouldBeNull();
        clean.Document.ShouldNotBeNull();
    }
}
