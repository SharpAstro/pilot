using System.Security.Cryptography;
using System.Text;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Designs;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1703: a design's screen may be <c>screens/&lt;id&gt;.html</c> sharing <c>screens/style.css</c>. DesignFiles assembles it through DIR.Lib's
/// HtmlPrototype.TranslateScreen beside the JSON screens, and every problem (the translator's and the loader's) is placed at its file, line and column.
/// </summary>
public sealed class DesignHtmlScreensTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "design-html-" + Guid.NewGuid().ToString("N"));

    public DesignHtmlScreensTests() => Directory.CreateDirectory(Path.Combine(_folder, "screens"));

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

    private const string Header = """{ "width": 640, "height": 240, "entry": "home", "screens": [] }""";

    private const string Document = """
        # Two kinds

        **Objective:** Shows an HTML and a JSON screen side by side.

        ## Home

        **Objective:** The HTML screen.

        ```screen id=home
        ```

        ## Other

        **Objective:** The JSON screen.

        ```screen id=other
        ```
        """;

    private const string HomeHtml = """
        <!doctype html>
        <html>
        <head><title>Home</title><link rel="stylesheet" href="style.css"></head>
        <body>
        <h1>Hello</h1>
        <p>World</p>
        <button data-action="goto:other">Go</button>
        </body>
        </html>
        """;

    private const string Style = "body { background: #101010; }\nh1 { color: #ff0000; }\n";

    private const string OtherJson = """{ "id": "other", "title": "Other", "root": { "kind": "vstack", "children": [ { "kind": "text", "text": "Back" }, { "kind": "button", "text": "Home", "action": "goto:home" } ] } }""";

    private void Mixed()
    {
        Write("prototype.json", Header);
        Write("DESIGN.md", Document);
        Write("screens/home.html", HomeHtml);
        Write("screens/style.css", Style);
        Write("screens/other.json", OtherJson);
    }

    [Fact]
    public void AnHtmlScreenLoadsChecksCleanAndRenders()
    {
        Mixed();

        DesignChecker.Problems(Prototype, requireDocument: true).ShouldBeEmpty();
        var document = DesignChecker.Load(Prototype, out var problems);
        document.ShouldNotBeNull(string.Join("; ", problems));
        document.Screens.Select(s => s.Id).ShouldBe(["home", "other"]);

        var renders = Path.Combine(_folder, "renders");
        DesignChecker.Render(document, renders, "html");
        Directory.EnumerateFiles(renders, "*.png").Select(Path.GetFileName).Order().ShouldBe(["home.png", "other.png"]);
    }

    [Fact]
    public void ASetWidthOnFormControlsChecksCleanAndRendersUnderContentBoxSizing()
    {
        // DIR.Lib 11.125 (DIR.Lib#378) sizes a set width as a content box for text inputs and ranges, and as a border box for
        // buttons, selects and progress bars; a design that sets a width and a padding on each must stay a clean, drawable screen.
        Mixed();
        Write("screens/home.html", """
            <!doctype html>
            <html>
            <head><title>Home</title><link rel="stylesheet" href="style.css"></head>
            <body>
            <input type="text" class="w">
            <input type="range" class="w">
            <select class="w"><option>One</option><option>Two</option></select>
            <progress class="w" value="3" max="10"></progress>
            <button class="w" data-action="goto:other">Go</button>
            </body>
            </html>
            """);
        Write("screens/style.css", "body { background: #101010; padding: 16px; }\n.w { width: 200px; padding: 8px; }\n");

        var problems = DesignChecker.Problems(Prototype, requireDocument: true);
        problems.ShouldBeEmpty(string.Join("\n", problems));
        var document = DesignChecker.Load(Prototype, out var loadProblems);
        document.ShouldNotBeNull(string.Join("; ", loadProblems));

        var renders = Path.Combine(_folder, "renders");
        DesignChecker.Render(document, renders, "html");
        File.Exists(Path.Combine(renders, "home.png")).ShouldBeTrue();
    }

    [Fact]
    public void AMixedDesignKeepsTheDocumentsFrameOrder()
    {
        Mixed();
        // A file-name order would put "home" first too, so name the frames the other way round.
        Write("DESIGN.md", Document.Replace("id=home", "id=TEMP").Replace("id=other", "id=home").Replace("id=TEMP", "id=other"));

        var document = DesignChecker.Load(Prototype, out var problems);
        document.ShouldNotBeNull(string.Join("; ", problems));
        document.Screens.Select(s => s.Id).ShouldBe(["other", "home"]);
        DesignFiles.ScreenFileIds(Prototype).ShouldBe(["home", "other"]);
    }

    [Fact]
    public void ATranslatorProblemIsPlacedAtTheHtmlFile()
    {
        Mixed();
        Write("screens/home.html", HomeHtml.Replace("<p>World</p>", "<blink>World</blink>"));

        var problems = DesignChecker.Problems(Prototype);
        problems.ShouldContain(p => p.StartsWith("screens/home.html:6:1: ", StringComparison.Ordinal) && p.Contains("<blink>", StringComparison.Ordinal), string.Join("\n", problems));
    }

    [Fact]
    public void AProblemInsideTheStylesheetIsPlacedAtStyleCss()
    {
        Mixed();
        Write("screens/style.css", "body { background: #101010; }\nh1 { margin: 4px; }\n");

        var problems = DesignChecker.Problems(Prototype);
        problems.ShouldContain(p => p.StartsWith("screens/style.css:2:", StringComparison.Ordinal) && p.Contains("margin", StringComparison.Ordinal), string.Join("\n", problems));
    }

    [Fact]
    public void ALoaderProblemOfTheAssembledDocumentIsPlacedBackAtTheHtml()
    {
        Mixed();
        Write("screens/home.html", HomeHtml.Replace("goto:other", "goto:nowhere"));

        var problems = DesignChecker.Problems(Prototype);
        problems.ShouldContain(p => p.StartsWith("screens/home.html:", StringComparison.Ordinal) && p.Contains("nowhere", StringComparison.Ordinal), string.Join("\n", problems));
        problems.ShouldNotContain(p => p.StartsWith("$.screens[0]", StringComparison.Ordinal));
    }

    [Fact]
    public void AJsonScreensLoaderProblemKeepsItsJsonPath()
    {
        Mixed();
        Write("screens/other.json", OtherJson.Replace("goto:home", "goto:nowhere"));

        var problems = DesignChecker.Problems(Prototype);
        problems.ShouldContain(p => p.StartsWith("$.screens[1]", StringComparison.Ordinal) && p.Contains("nowhere", StringComparison.Ordinal), string.Join("\n", problems));
    }

    [Fact]
    public void AnIdInBothAJsonAndAnHtmlFileIsAProblemNamingBoth()
    {
        Mixed();
        Write("screens/home.json", OtherJson.Replace("\"other\"", "\"home\"").Replace("goto:home", "goto:other"));

        var problems = DesignChecker.Problems(Prototype);
        problems.Length.ShouldBe(1, string.Join("\n", problems));
        problems[0].ShouldContain("screens/home.json");
        problems[0].ShouldContain("screens/home.html");
        problems[0].ShouldContain("keep one");
        DesignFiles.ScreenFileIds(Prototype).ShouldBe(["home", "other"]);
    }

    [Fact]
    public void ADocumentNamesTheRealFileOfAScreenNoFrameNames()
    {
        Mixed();
        Write("DESIGN.md", Document[..Document.IndexOf("## Other", StringComparison.Ordinal)]);

        var problems = DesignChecker.Problems(Prototype);
        problems.ShouldContain("DESIGN.md | - | screen: screens/other.json is named by no frame block; add a cell for it or remove it");

        Write("DESIGN.md", Document.Replace("id=home", "id=gone"));
        DesignChecker.Problems(Prototype).ShouldContain(p => p.Contains("screens/home.html is named by no frame block", StringComparison.Ordinal));
        DesignChecker.Problems(Prototype).ShouldContain(p => p.Contains("which has no screen file (screens/gone.html or screens/gone.json)", StringComparison.Ordinal));
    }

    [Fact]
    public void Sha256OfAJsonOnlyDesignIsWhatItWasAndMovesWithAnHtmlOrStyleEdit()
    {
        Write("prototype.json", Header);
        Write("screens/other.json", OtherJson);
        // The hash as computed before HTML screens: the prototype's bytes, then each .json file's name and bytes in ordinal name order.
        using var before = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        before.AppendData(File.ReadAllBytes(Prototype));
        before.AppendData(Encoding.UTF8.GetBytes("\nother.json\n"));
        before.AppendData(File.ReadAllBytes(Path.Combine(_folder, "screens", "other.json")));
        var expected = Convert.ToHexStringLower(before.GetHashAndReset());
        DesignFiles.Sha256Of(Prototype).ShouldBe(expected);

        Write("screens/home.html", HomeHtml);
        var withHtml = DesignFiles.Sha256Of(Prototype);
        withHtml.ShouldNotBe(expected);
        Write("screens/home.html", HomeHtml.Replace("World", "Moon"));
        var edited = DesignFiles.Sha256Of(Prototype);
        edited.ShouldNotBe(withHtml);

        Write("screens/style.css", Style);
        var styled = DesignFiles.Sha256Of(Prototype);
        styled.ShouldNotBe(edited);
        Write("screens/style.css", Style.Replace("#ff0000", "#00ff00"));
        DesignFiles.Sha256Of(Prototype).ShouldNotBe(styled);
    }

    [Fact]
    public async Task TheCheckOfTheNodeCarriesThePlacedLine()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(ct);
        async Task<(int Exit, string Output)> Pilot(params string[] args)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var exit = await PilotCommand.RunAsync(["--node-socket", node.SocketPath, .. args], node.Folder, output, error, ct);
            return (exit, output.ToString() + error);
        }

        await Pilot("design", "new", "--", "brief");
        await Pilot("design", "draft", "DSN-1");
        var draft = Path.Combine(node.Options.DataFolder, "designs", "DSN-1", "draft");
        File.WriteAllText(Path.Combine(draft, "prototype.json"), Header);
        Directory.CreateDirectory(Path.Combine(draft, "screens"));
        foreach (var json in Directory.EnumerateFiles(Path.Combine(draft, "screens"), "*.json"))
        {
            File.Delete(json);
        }
        File.WriteAllText(Path.Combine(draft, "screens", "style.css"), Style);
        File.WriteAllText(Path.Combine(draft, "screens", "home.html"), HomeHtml.Replace("<p>World</p>", "<blink>World</blink>"));

        var (exit, said) = await Pilot("design", "check", "DSN-1");
        exit.ShouldBe(1, said);
        said.ShouldContain("screens/home.html:6:1: ");
    }
}
