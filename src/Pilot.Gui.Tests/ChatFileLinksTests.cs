using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// A file the watchtower names in a chat is a link that opens it in an editor at its line, and never runs it (PIL1860): a rendered chat with every
/// file link clicked, the opener and the file check faked. No real process is started; the one real folder is the test's own temp one, removed after.
/// </summary>
public sealed class ChatFileLinksTests
{
    private const string Answer =
        @"Open C:\repo\src\Foo.cs:12 and /home/me/b.py, then src/Pilot.Ui/ChatLinks.cs:20 and `docs/plan.md`." + "\n\n"
        + "A script: tools/run.ps1:3 and the web https://example.org/docs.\n\n"
        + "```\nsrc/InFence.cs:9\n```\n";

    private static FileRef Foo => new("C:/repo/src/Foo.cs", 12);

    [Fact]
    public void EveryFileReferenceIsALinkWithTheAwayMarkAndTheOnesInAFencedBlockAreWords()
    {
        using var w = new ChatLinksTests.Window(Answer);
        var urls = w.Urls();
        urls.ShouldContain(Foo.Url);
        urls.ShouldContain(new FileRef("/home/me/b.py").Url);
        urls.ShouldContain(new FileRef("src/Pilot.Ui/ChatLinks.cs", 20).Url);
        urls.ShouldContain(new FileRef("docs/plan.md").Url, "a path alone in a code span is a link around it");
        urls.ShouldContain(new FileRef("tools/run.ps1", 3).Url, "a script is linked like any file: the click opens it as text");
        urls.ShouldNotContain(u => u.Contains("InFence", StringComparison.Ordinal));
        // A long path is broken after its separators into several words, so the text is compared with its white space gone.
        var texts = string.Concat(w.Texts().Where(c => !char.IsWhiteSpace(c)));
        var away = string.Concat(Followable.Away.Where(c => !char.IsWhiteSpace(c)));
        texts.ShouldContain("src/Pilot.Ui/ChatLinks.cs:20" + away, Case.Sensitive);
        texts.ShouldContain("src/InFence.cs:9", Case.Sensitive);
        texts.ShouldNotContain("InFence.cs:9" + away, Case.Sensitive);
    }

    [Fact]
    public void AClickGivesTheOpenerThePathAndLineAndNeverReachesTheWebOrCardOpeners()
    {
        using var w = new ChatLinksTests.Window(Answer);
        var opened = new List<FileRef>();
        w.Chrome.Chat.OpenFileLink = opened.Add;
        w.Frame();
        foreach (var url in new[] { Foo.Url, new FileRef("/home/me/b.py").Url, new FileRef("src/Pilot.Ui/ChatLinks.cs", 20).Url, new FileRef("tools/run.ps1", 3).Url })
        {
            w.Click(url);
        }
        opened.ShouldBe([Foo, new FileRef("/home/me/b.py"), new FileRef("src/Pilot.Ui/ChatLinks.cs", 20), new FileRef("tools/run.ps1", 3)]);
        w.Web.ShouldBeEmpty("a file link never goes to the web or shell opener");
        w.Chrome.Cards.HighlightedCard.ShouldBeNull();
    }

    [Fact]
    public void AFileLinkWithNoOpenerDoesNothing()
    {
        using var w = new ChatLinksTests.Window(Answer);
        w.Click(Foo.Url);
        w.Web.ShouldBeEmpty();
    }

    [Fact]
    public void AFileMissingOnThisMachineIsSaidInAToastAndNoEditorStarts()
    {
        using var w = new ChatLinksTests.Window(Answer);
        var started = new List<EditorChoice>();
        w.Chrome.Chat.OpenFileLink = file =>
        {
            if (FileOpening.Open(w.Chrome.FileRequest(file), _ => false, (p, l) => EditorChoice.Run("editor", p), c => { started.Add(c); return null; }) is { } said)
            {
                w.Chrome.SayFile(said);
            }
        };
        w.Frame();
        w.Click(Foo.Url);
        w.Frame();
        started.ShouldBeEmpty();
        w.Chrome.Notifications.History.Select(n => n.Text).ShouldContain(t => t.Contains("C:/repo/src/Foo.cs", StringComparison.Ordinal) && t.Contains("not on this machine", StringComparison.Ordinal));
        w.Chrome.Notifications.History.Select(n => n.Title).ShouldContain(FileOpening.Title);
    }

    // ----- finding the file: the pure part, fakes for the disk and the editor -----

    private static FileRequest Request(FileRef file, params string[] checkouts) => new(file, null, checkouts);

    private static string Where(string folder, string rel) => Path.GetFullPath(Path.Combine(folder, rel.Replace('/', Path.DirectorySeparatorChar)));

    private static (string? Said, List<EditorChoice> Started) Run(FileRequest request, Func<string, bool> exists)
    {
        var started = new List<EditorChoice>();
        var said = FileOpening.Open(request, exists, (p, l) => EditorChoice.Run("editor", p, l?.ToString() ?? ""), c => { started.Add(c); return null; });
        return (said, started);
    }

    [Fact]
    public void AnAbsolutePathThatExistsOpensAsWrittenAtItsLine()
    {
        var (said, started) = Run(Request(Foo), p => p == "C:/repo/src/Foo.cs");
        said.ShouldBeNull();
        started.Single().Arguments.ShouldBe(["C:/repo/src/Foo.cs", "12"]);
    }

    [Fact]
    public void ARelativePathOpensOnlyWhenExactlyOneCheckoutHoldsIt()
    {
        var a = Path.Combine(Path.GetTempPath(), "pilot-fake-a");
        var b = Path.Combine(Path.GetTempPath(), "pilot-fake-b");
        var file = new FileRef("src/Foo.cs", 5);

        var (one, started) = Run(Request(file, a, b), p => p == Where(b, "src/Foo.cs"));
        one.ShouldBeNull();
        started.Single().Arguments[0].ShouldBe(Where(b, "src/Foo.cs"));

        var (twice, none) = Run(Request(file, a, b, a), _ => true);
        twice.ShouldNotBeNull().ShouldContain(Where(a, "src/Foo.cs"));
        twice.ShouldContain(Where(b, "src/Foo.cs"));
        twice.ShouldContain("more than one");
        none.ShouldBeEmpty("an ambiguous file is not opened");

        var (missing, nothing) = Run(Request(file, a, b), _ => false);
        missing.ShouldNotBeNull().ShouldContain("src/Foo.cs");
        missing.ShouldContain(a);
        missing.ShouldContain(b);
        nothing.ShouldBeEmpty();

        var (noCheckout, _) = Run(Request(file), _ => true);
        noCheckout.ShouldNotBeNull().ShouldContain("no flight of this node");
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("src/../../secret.txt")]
    public void ARelativePathReachingOutOfTheCheckoutIsRefusedWithoutLookingAtTheDisk(string path)
    {
        var (said, started) = Run(Request(new FileRef(path), Path.GetTempPath()), _ => throw new InvalidOperationException("the disk was read"));
        said.ShouldNotBeNull().ShouldContain("outside");
        started.ShouldBeEmpty();
    }

    [Fact]
    public void AFileNamedInAnotherNodesChatIsSaidToBeOnThatNodeAndNotOpened()
    {
        var (said, started) = Run(new FileRequest(Foo, "DE1", [Path.GetTempPath()]), _ => true);
        said.ShouldNotBeNull().ShouldContain("DE1");
        started.ShouldBeEmpty();
    }

    [Fact]
    public void ARelativePathIsFoundOnTheRealDiskInATempCheckoutThatIsRemovedAfter()
    {
        var root = Path.Combine(Path.GetTempPath(), "pilot-file-links-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "src"));
            File.WriteAllText(Path.Combine(root, "src", "Foo.cs"), "class Foo {}");
            var (said, started) = Run(Request(new FileRef("src/Foo.cs", 1), root), File.Exists);
            said.ShouldBeNull();
            started.Single().Arguments[0].ShouldBe(Path.GetFullPath(Path.Combine(root, "src", "Foo.cs")));
            Run(Request(new FileRef("src/Nope.cs", 1), root), File.Exists).Said.ShouldNotBeNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TheChromeHandsTheOffThreadPartDistinctCheckoutsOfItsOwnNodesFlightsOnly()
    {
        using var w = new ChatLinksTests.Window(Answer);
        w.Frame();
        var request = w.Chrome.FileRequest(Foo);
        request.ForeignNode.ShouldBeNull();
        request.Checkouts.Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(request.Checkouts.Count);
    }
}
