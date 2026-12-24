using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Which picture got which link, read from the text gh saved, and what gh and GitHub answer about pictures.</summary>
public sealed class PicturePostTests : IDisposable
{
    private const string A = "https://github.com/user-attachments/assets/82e4c3bd-bcc7-48f9-9e8b-05902edc5bf8";
    private const string B = "https://github.com/user-attachments/assets/7265fe5c-4763-4bfa-9855-6f7ec989414a";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2pp-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose() => TestDirs.DeleteTree(_root);

    [Fact]
    public void EachFileIsPairedWithTheLinkThatTookItsPlace() =>
        PicturePost.LinksIn("", "![x](./one.png) words ![y](https://e.com/z.png) ![x](./two.png)", $"![x]({A}) words ![y](https://e.com/z.png) ![x]({B})")
            .ShouldBe([("one.png", A), ("two.png", B)]);

    [Fact]
    public void AFileThatStayedAsItWasHasNoLink() =>
        PicturePost.LinksIn("", "![x](./one.png) ![x](./two.png)", $"![x]({A}) ![x](./two.png)").ShouldBe([("one.png", A)]);

    [Fact]
    public void ASaveThatWroteNothingGivesNoOldPicturesLinkToANewOne() =>
        // The PR showed an earlier capture of the same title: gh uploaded nothing and left that text.
        PicturePost.LinksIn($"list: x\n\n![x]({A})", "list: x\n\n![x](./new.png)", $"list: x\n\n![x]({A})").ShouldBeEmpty();

    [Fact]
    public void ATextSomebodyElseSavedInBetweenPairsNothing() =>
        PicturePost.LinksIn("", "![x](./one.png)", $"![mine]({B}) ![x]({A})").ShouldBeEmpty();

    [Fact]
    public async Task MoreThanGhTakesAtOnceGoesUpInSeveralSavesAndEachKeepsTheLinksBeforeIt()
    {
        Directory.CreateDirectory(_root);
        var github = new FakeGitHub();
        var ids = Enumerable.Range(0, PicturePost.AtOnce + 3).Select(i => $"pic{i}").ToArray();
        foreach (var id in ids)
        {
            File.WriteAllBytes(Path.Combine(_root, id + ".png"), [1]);
        }
        var body = string.Join('\n', ids.Select(id => IdeaImages.Marker(id, id, "png")));

        var posted = await PicturePost.SaveAsync(github, "/r/pilot", pullRequest: true, 7, "", body, (id, ext) => Path.Combine(_root, $"{id}.{ext}"), TestContext.Current.CancellationToken);

        posted.Failure.ShouldBeNull();
        posted.Links.Keys.ShouldBe(ids, ignoreOrder: true);
        github.AttachCalls.Select(c => c.Files).ShouldBe([PicturePost.AtOnce, 3]);
        posted.Body.ShouldBe(PicturePost.Linked(body, posted.Links));
        github.PrBodies[7].ShouldBe(posted.Body);
        github.Attached.Count.ShouldBe(ids.Length);
    }

    [Fact]
    public void TheSignedLinkOfAPictureIsReadFromTheTextGitHubRenders()
    {
        // As GitHub rendered SharpAstro/FC.SDK#29, the signatures cut short.
        const string html = """
            <p><a target="_blank" href="https://private-user-images.githubusercontent.com/66874517/706464636-82e4c3bd-bcc7-48f9-9e8b-05902edc5bf8.png?jwt=eyJ0.a"><img width="350" height="165" alt="scan-found" src="https://private-user-images.githubusercontent.com/66874517/706464636-82e4c3bd-bcc7-48f9-9e8b-05902edc5bf8.png?jwt=eyJ0.a&amp;x=1" style="max-width: 100%;"></a></p>
            <p><img width="350" height="165" alt="scan-missed" src="https://private-user-images.githubusercontent.com/66874517/706464475-7265fe5c-4763-4bfa-9855-6f7ec989414a.png?jwt=eyJ0.b"></p>
            """;

        var found = GhCli.SignedPicture(html, IdeaImages.AssetOf(A).ShouldNotBeNull()).ShouldNotBeNull();
        (found.Url.OriginalString, found.Ext).ShouldBe(("https://private-user-images.githubusercontent.com/66874517/706464636-82e4c3bd-bcc7-48f9-9e8b-05902edc5bf8.png?jwt=eyJ0.a&x=1", "png"));
        GhCli.SignedPicture(html, IdeaImages.AssetOf(B).ShouldNotBeNull()).ShouldNotBeNull().Url.Query.ShouldBe("?jwt=eyJ0.b");
        GhCli.SignedPicture(html, new string('0', 32)).ShouldBeNull();
        // Only GitHub's own picture host is ever asked: anybody can write an img tag into an issue.
        GhCli.SignedPicture(html.Replace("private-user-images.githubusercontent.com", "example.com", StringComparison.Ordinal), IdeaImages.AssetOf(A).ShouldNotBeNull()).ShouldBeNull();
    }

    [Fact]
    public void GhSaysItsVersion()
    {
        GhCli.VersionOf("gh version 2.108.0 (2026-12-16)\nhttps://github.com/cli/cli/releases/tag/v2.108.0\n").ShouldBe(new Version(2, 108, 0));
        GhCli.VersionOf("not logged in").ShouldBeNull();
    }
}
