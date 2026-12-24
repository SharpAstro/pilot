using System.Globalization;
using System.Net;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>What an idea's text says about its images: markers, Markdown and HTML, and the rows read from them.</summary>
public sealed class IdeaImageParseTests
{
    [Fact]
    public void IdeaImagesFindsMarkersMarkdownAndImgTagsInTheOrderTheyStand()
    {
        var body = """
            first ![pasted](pilot-attachment:abc123def456.png) then <img alt="a diagram" src="https://example.com/d.png" width="40">
            and ![on github](https://github.com/user-attachments/assets/82E4C3BD-bcc7-48f9-9e8b-05902edc5bf8 "title") last
            """;

        var images = IdeaImages.In(body);

        images.ShouldBe([
            new IdeaImage("pasted", "pilot-attachment:abc123def456.png", "abc123def456"),
            new IdeaImage("a diagram", "https://example.com/d.png", null),
            new IdeaImage("on github", "https://github.com/user-attachments/assets/82E4C3BD-bcc7-48f9-9e8b-05902edc5bf8", "82e4c3bdbcc748f99e8b05902edc5bf8"),
        ]);
    }

    [Theory]
    [InlineData("https://github.com/user-attachments/assets/82e4c3bd-bcc7-48f9-9e8b-05902edc5bf8/more")]
    [InlineData("https://github.com/user-attachments/files/82e4c3bd-bcc7-48f9-9e8b-05902edc5bf8")]
    [InlineData("https://example.com/user-attachments/assets/82e4c3bd-bcc7-48f9-9e8b-05902edc5bf8")]
    [InlineData("pilot-attachment:abc123def456.png")]
    public void OnlyAPictureAttachedOnGitHubHasAnAssetId(string url) => IdeaImages.AssetOf(url).ShouldBeNull();

    [Fact]
    public void ABodyWithoutImagesHasNoneAndAMarkerIsWrittenAsTheClientsWriteIt()
    {
        IdeaImages.In("").ShouldBeEmpty();
        IdeaImages.In("a [link](https://x.y) and text").ShouldBeEmpty();
        IdeaImages.Marker("my [shot]", "abc", "png").ShouldBe("![my shot](pilot-attachment:abc.png)");
    }

    [Fact]
    public void AnIdeaRowListsTheImagesOfItsBody()
    {
        var at = new DateTimeOffset(2026, 10, 30, 9, 0, 0, TimeSpan.Zero);
        var issue = new MilestoneIssue(7, "Look", "see ![shot](pilot-attachment:abc123def456.png)", true, IdeaIds.Milestone, at, at, "sebgod", "https://github.com/SharpAstro/pilot/issues/7");
        var plain = new MilestoneIssue(8, "Plain", "nothing", true, IdeaIds.Milestone, at, at, "sebgod", "https://github.com/SharpAstro/pilot/issues/8");

        var rows = IdeaRows.Of("pilot", [issue, plain], [], at);

        rows.Single(r => r.Id == "I7").Images.ShouldBe([new IdeaImage("shot", "pilot-attachment:abc123def456.png", "abc123def456")]);
        rows.Single(r => r.Id == "I8").Images.ShouldBeEmpty();
        new IdeaRow { Id = "I1", Repo = "pilot", Title = "t", State = IdeaState.Noted }.Images.ShouldBeEmpty();
    }
}

/// <summary>
/// What gh's answers say while files are committed through the git data API: the sha of each object made, and whether a branch is there already.
/// </summary>
public sealed class IdeaImageGitHubAnswerTests
{
    private const string Blob = """{"url":"https://api.github.com/repos/SharpAstro/pilot/git/blobs/3a0f86fb8db8eea7ccbb9a95f325ddbedfb25e15","sha":"3a0f86fb8db8eea7ccbb9a95f325ddbedfb25e15"}""";

    private const string Tree = """
        {"sha":"cd8274d15fa3ae2ab983129fb037999f264ba9a7","url":"https://api.github.com/repos/SharpAstro/pilot/git/trees/cd8274d15fa3ae2ab983129fb037999f264ba9a7",
         "tree":[{"path":"ideas/abc123def456.png","mode":"100644","type":"blob","size":12,"sha":"3a0f86fb8db8eea7ccbb9a95f325ddbedfb25e15","url":"https://api.github.com/repos/SharpAstro/pilot/git/blobs/3a0f86fb8db8eea7ccbb9a95f325ddbedfb25e15"}],
         "truncated":false}
        """;

    private const string Commit = """
        {"sha":"7638417db6d59f3c431d3e1f261cc637155684cd","node_id":"C_kwDOabc","url":"https://api.github.com/repos/SharpAstro/pilot/git/commits/7638417db6d59f3c431d3e1f261cc637155684cd",
         "html_url":"https://github.com/SharpAstro/pilot/commit/7638417db6d59f3c431d3e1f261cc637155684cd",
         "author":{"name":"sebgod","email":"s@example.com","date":"2026-10-30T09:00:00Z"},"committer":{"name":"sebgod","email":"s@example.com","date":"2026-10-30T09:00:00Z"},
         "tree":{"sha":"cd8274d15fa3ae2ab983129fb037999f264ba9a7","url":"https://api.github.com/repos/SharpAstro/pilot/git/trees/cd8274d15fa3ae2ab983129fb037999f264ba9a7"},
         "message":"Idea image abc123def456","parents":[],"verification":{"verified":false,"reason":"unsigned","signature":null,"payload":null}}
        """;

    private const string Ref = """
        {"ref":"refs/heads/pilot-attachments","node_id":"REF_kwDOabc","url":"https://api.github.com/repos/SharpAstro/pilot/git/refs/heads/pilot-attachments",
         "object":{"sha":"7638417db6d59f3c431d3e1f261cc637155684cd","type":"commit","url":"https://api.github.com/repos/SharpAstro/pilot/git/commits/7638417db6d59f3c431d3e1f261cc637155684cd"}}
        """;

    [Fact]
    public void ABlobTreeOrCommitSaysItsOwnShaAndARefTheCommitItPointsAt()
    {
        GhCli.ParseGitSha("git/blobs", Blob).ShouldBe("3a0f86fb8db8eea7ccbb9a95f325ddbedfb25e15");
        GhCli.ParseGitSha("git/trees", Tree).ShouldBe("cd8274d15fa3ae2ab983129fb037999f264ba9a7");
        GhCli.ParseGitSha("git/commits", Commit).ShouldBe("7638417db6d59f3c431d3e1f261cc637155684cd");
        GhCli.ParseGitSha("git/refs", Ref).ShouldBe("7638417db6d59f3c431d3e1f261cc637155684cd");
    }

    [Fact]
    public void AnAnswerWithoutTheShaWhereItBelongsSaysNone()
    {
        // A ref answer has no sha of its own at the top, which is what made the branch's first image fail.
        GhCli.ParseGitSha("git/commits", Ref).ShouldBeNull();
        GhCli.ParseGitSha("git/refs", Commit).ShouldBeNull();
        GhCli.ParseGitSha("git/blobs", """{"message":"Not Found","documentation_url":"https://docs.github.com/rest/git/blobs#create-a-blob","status":"404"}""").ShouldBeNull();
        GhCli.ParseGitSha("git/refs", "[]").ShouldBeNull();
        GhCli.ParseGitSha("git/blobs", "").ShouldBeNull();
    }

    [Fact]
    public void AGetThatAnsweredFoundItA404FoundNoneAndAnyOtherRefusalSaysNothing()
    {
        GhCli.ParseFound(0, "").ShouldBe(true);
        GhCli.ParseFound(1, "gh: Not Found (HTTP 404)\n").ShouldBe(false);
        GhCli.ParseFound(1, "gh: Bad credentials (HTTP 401)\n").ShouldBeNull();
        GhCli.ParseFound(1, "error connecting to api.github.com\ncheck your internet connection or https://githubstatus.com\n").ShouldBeNull();
    }
}

/// <summary>An image pasted into an idea: uploaded to the node, served by id, and filed on GitHub with the idea.</summary>
public sealed class IdeaImageTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2im-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly SeededRepos _repos;
    private readonly FakeGitHub _github = new();
    private readonly Attachments _attachments;
    private readonly IdeaCommander _commander;

    public IdeaImageTests()
    {
        _repos = new SeededRepos(_root);
        _repos.Seed("pilot");
        _attachments = new Attachments(Path.Combine(_root, "data"));
        var planes = _repos.Planes();
        var flights = new FlightCommander(_state, planes, TimeProvider.System, github: _github);
        var catalog = new RepoCatalog(_state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root]));
        _commander = new IdeaCommander(_state, planes, catalog, _github, new FakeIdeaMerger(), new FakeIdeaTidier(), new FakeIdeaRepoChooser(), flights, TimeProvider.System)
        {
            Attachments = _attachments,
        };
    }

    private string Repo => Path.Combine(_root, "pilot");

    public void Dispose() => _repos.Dispose();

    private Task<CommandResult> Note(string text) =>
        _commander.RunAsync(new CommandRequest { Verb = Verbs.NoteIdea, Target = Verbs.RepoTarget(IdeaIds.DefaultRepo), Args = [text], Who = "tests" }, Ct);

    private Task<CommandResult> Edit(MilestoneIssue issue, string text) =>
        _commander.RunAsync(new CommandRequest
        {
            Verb = Verbs.EditIdea,
            Target = IdeaIds.Target(IdeaIds.DefaultRepo, issue.Number),
            Args = [issue.UpdatedAt.ToString("O", CultureInfo.InvariantCulture), text],
            Who = "tests",
        }, Ct);

    private const string Old = "https://github.com/user-attachments/assets/82e4c3bd-bcc7-48f9-9e8b-05902edc5bf8";

    private string BodyNow() => _github.MilestoneIssuesOf[Repo].Values.ShouldHaveSingleItem().Body;

    private static string Copy(string url) => IdeaImages.AssetOf(url).ShouldNotBeNull();

    [Fact]
    public async Task NoteIdeaAttachesAPastedImageOnceAndPutsItsLinkWhereTheMarkersWere()
    {
        var id = _attachments.AddIdeaImage(Png, "png");

        var result = await Note($"A look\n\nbefore ![shot]({IdeaImages.Scheme}{id}.png) between ![again]({IdeaImages.Scheme}{id}.png) after");

        result.Ok.ShouldBeTrue(result.Error);
        var picture = _github.Attached.ShouldHaveSingleItem();
        picture.Name.ShouldBe($"{id}.png");
        picture.Bytes.ShouldBe(Png);
        BodyNow().ShouldBe($"before ![shot]({picture.Url}) between ![again]({picture.Url}) after");
        // The row names the picture by its link, and this node shows it from the copy it had, with nothing read from GitHub.
        _state.Ideas().Single().Images.Select(i => i.Copy).ShouldBe([Copy(picture.Url), Copy(picture.Url)]);
        _attachments.FindIdeaImage(Copy(picture.Url)).ShouldNotBeNull().Ext.ShouldBe("png");
        result.Idea.ShouldNotBeNull().Body.ShouldBe(BodyNow());
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task NoteIdeaTakesAMarkerThatIsTheWholeFirstLineAsBodyAndTheNextTextAsTitle()
    {
        var id = _attachments.AddIdeaImage(Png, "png");

        var result = await Note($"![screenshot]({IdeaImages.Scheme}{id}.png)\nThe real title\nmore words");

        result.Ok.ShouldBeTrue(result.Error);
        _github.IssuesCreated.ShouldHaveSingleItem().Title.ShouldBe("The real title");
        BodyNow().ShouldBe($"![screenshot]({_github.Attached.ShouldHaveSingleItem().Url})\nmore words");
    }

    [Fact]
    public async Task NoteIdeaTakesAMarkerInsideTheFirstLineOutOfTheTitle()
    {
        var id = _attachments.AddIdeaImage(Png, "png");

        var result = await Note($"Fix the ![screenshot]({IdeaImages.Scheme}{id}.png) glitch\nbody");

        result.Ok.ShouldBeTrue(result.Error);
        _github.IssuesCreated.ShouldHaveSingleItem().Title.ShouldBe("Fix the glitch");
        BodyNow().ShouldBe($"![screenshot]({_github.Attached.ShouldHaveSingleItem().Url})\nbody");
    }

    [Fact]
    public async Task NoteIdeaRefusesAPictureItCannotAttachAndFilesNothing()
    {
        var bmp = _attachments.AddIdeaImage(Png, "bmp");

        (await Note("A look\n\n![gone](pilot-attachment:ffffffffffff.png)")).Error.ShouldNotBeNull().ShouldContain("ffffffffffff");
        (await Note($"A look\n\n![old]({IdeaImages.Scheme}{bmp}.bmp)")).Error.ShouldNotBeNull().ShouldContain("png, jpg, gif or webp");

        _github.AttachCalls.ShouldBeEmpty();
        _github.IssuesCreated.ShouldBeEmpty();
    }

    [Fact]
    public async Task EditIdeaKeepsAnImageAlreadyThereAndAttachesOnlyTheNewOne()
    {
        var issue = _github.AddIssue(Repo, "A look", IdeaIds.Milestone, body: $"old ![first]({Old})");
        var fresh = _attachments.AddIdeaImage(Png, "png");

        var result = await Edit(issue, $"A look\n\nold ![first]({Old}) and ![second]({IdeaImages.Scheme}{fresh}.png)");

        result.Ok.ShouldBeTrue(result.Error);
        var picture = _github.Attached.ShouldHaveSingleItem();
        picture.Name.ShouldBe($"{fresh}.png");
        BodyNow().ShouldBe($"old ![first]({Old}) and ![second]({picture.Url})");
    }

    [Fact]
    public async Task EditIdeaWithOnlyLinkedImagesAttachesNothing()
    {
        var issue = _github.AddIssue(Repo, "A look", IdeaIds.Milestone, body: $"![first]({Old})");

        (await Edit(issue, $"A look\n\n![first]({Old}) reworded")).Ok.ShouldBeTrue();

        _github.AttachCalls.ShouldBeEmpty();
        _github.Edits.ShouldHaveSingleItem().Body.ShouldBe($"![first]({Old}) reworded");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task APictureThatDoesNotUploadKeepsItsMarkerAndACardUploadsItAgain(int uploadedFirst)
    {
        var one = _attachments.AddIdeaImage(Png, "png");
        var two = _attachments.AddIdeaImage(Png, "png");
        _github.AttachRoom = uploadedFirst;

        var result = await Note($"A look\n\n![one]({IdeaImages.Scheme}{one}.png)\n![two]({IdeaImages.Scheme}{two}.png)");

        // The idea is noted, once, whatever became of its pictures: nobody types it again.
        result.Ok.ShouldBeTrue(result.Error);
        _github.IssuesCreated.ShouldHaveSingleItem();
        BodyNow().ShouldNotContain("](./");
        BodyNow().ShouldEndWith($"![two]({IdeaImages.Scheme}{two}.png)");
        var card = _state.Cards(openOnly: true).ShouldHaveSingleItem();
        card.Kind.ShouldBe(CardKinds.IdeaPictures);
        card.Title.ShouldBe("pilot I1: its pictures are not on GitHub");
        card.Detail.ShouldNotBeNull().ShouldContain(_github.AttachFails);

        _github.AttachRoom = int.MaxValue;
        var again = card.Choices.ShouldHaveSingleItem();
        again.Label.ShouldBe("Upload again");
        (await _commander.RunAsync(new CommandRequest { Verb = again.Verb, Target = again.Target, Args = again.Args, Who = "tests" }, Ct)).Ok.ShouldBeTrue();

        _github.Attached.Select(a => a.Name).ShouldBe([$"{one}.png", $"{two}.png"]);
        BodyNow().ShouldBe($"![one]({_github.Attached.First().Url})\n![two]({_github.Attached.Last().Url})");
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    /// <summary>A note whose one picture did not upload: the issue keeps its marker and the card stands.</summary>
    private async Task<(string Picture, CardRow Card)> NoteWithAFailedPicture()
    {
        var id = _attachments.AddIdeaImage(Png, "png");
        _github.AttachRoom = 0;
        (await Note($"A look\n\n![one]({IdeaImages.Scheme}{id}.png)")).Ok.ShouldBeTrue();
        _github.AttachRoom = int.MaxValue;
        return (id, _state.Cards(openOnly: true).ShouldHaveSingleItem());
    }

    private Task<CommandResult> Press(CardRow card)
    {
        var choice = card.Choices.ShouldHaveSingleItem();
        return _commander.RunAsync(new CommandRequest { Verb = choice.Verb, Target = choice.Target, Args = choice.Args, Who = "tests" }, Ct);
    }

    private MilestoneIssue IssueNow() => _github.MilestoneIssuesOf[Repo].Values.ShouldHaveSingleItem();

    [Fact]
    public async Task UploadAgainIsRefusedWhenThisNodeHoldsNoCopyOfAPictureAndTheCardStays()
    {
        var (_, card) = await NoteWithAFailedPicture();
        _github.ChangeElsewhere(Repo, IssueNow().Number, i => i with { Body = i.Body + "\n![two](pilot-attachment:ffffffffffff.png)" });
        var calls = _github.AttachCalls.Count;

        var result = await Press(card);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("ffffffffffff");
        result.Error.ShouldContain("paste it again");
        _github.AttachCalls.Count.ShouldBe(calls);
        _state.Cards(openOnly: true).ShouldHaveSingleItem().Id.ShouldBe(card.Id);
    }

    [Fact]
    public async Task UploadAgainSendsThePicturesOfTheTextGitHubHoldsWhenPressed()
    {
        var (id, card) = await NoteWithAFailedPicture();
        _github.ChangeElsewhere(Repo, IssueNow().Number, i => i with { Body = "new words\n" + i.Body });

        (await Press(card)).Ok.ShouldBeTrue();

        BodyNow().ShouldBe($"new words\n![one]({_github.Attached.ShouldHaveSingleItem().Url})");
        _github.Attached.Single().Name.ShouldBe($"{id}.png");
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task APictureLeftAsAFileNameByAFailedRestoreKeepsItsCardAndIsSentByUploadAgain()
    {
        var one = _attachments.AddIdeaImage(Png, "png");
        var two = _attachments.AddIdeaImage(Png, "png");
        _github.AttachRoom = 1;
        _github.EditIssueFails = "rate limited";

        (await Note($"A look\n\n![one]({IdeaImages.Scheme}{one}.png)\n![two]({IdeaImages.Scheme}{two}.png)")).Ok.ShouldBeTrue();

        BodyNow().ShouldEndWith($"![two](./{two}.png)");
        var card = _state.Cards(openOnly: true).ShouldHaveSingleItem();
        // The repo watch reads that text: a picture is still to be sent.
        _state.ClosePictureCardsNothingIsLeftFor(IdeaIds.DefaultRepo, [new IdeaRow { Id = IdeaIds.Id(IssueNow().Number), Repo = IdeaIds.DefaultRepo, Title = "A look", Body = BodyNow(), State = IdeaState.Noted, UpdatedAt = card.At.AddSeconds(1) }]);
        _state.Cards(openOnly: true).ShouldHaveSingleItem();

        _github.AttachRoom = int.MaxValue;
        _github.EditIssueFails = null;
        (await Press(card)).Ok.ShouldBeTrue();

        BodyNow().ShouldBe($"![one]({_github.Attached.First().Url})\n![two]({_github.Attached.Last().Url})");
        _github.Attached.Select(a => a.Name).ShouldBe([$"{one}.png", $"{two}.png"]);
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task UploadAgainPressedOnAnIdeaMovedOutOfTheIdeasClosesItsCard()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: FakeRepoGit.Empty(_root), repoRoots: [_root]);
        var id = (await node.Client.UploadAttachmentAsync(Png, "png", Ct)).Response.ShouldNotBeNull();
        node.GitHub.AttachRoom = 0;
        var noted = await node.Client.SendAsync(new CommandRequest { Verb = Verbs.NoteIdea, Target = Verbs.RepoTarget(IdeaIds.DefaultRepo), Args = [$"A look\n\n![one]({IdeaImages.Scheme}{id}.png)"], Who = "tests" }, Ct);
        noted.Success.ShouldBeTrue(noted.Error);
        var card = node.State.Cards(openOnly: true).Single(c => c.Kind == CardKinds.IdeaPictures);
        var issue = node.GitHub.MilestoneIssuesOf.Values.ShouldHaveSingleItem().Values.ShouldHaveSingleItem();
        node.GitHub.ChangeElsewhere(Repo, issue.Number, i => i with { Milestone = "v2" });

        var pressed = await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [card.Choices[0].Label], Who = "controller" }, Ct);

        pressed.Success.ShouldBeTrue(pressed.Error);
        node.State.Cards(openOnly: true).ShouldNotContain(c => c.Id == card.Id);
        var said = node.State.Cards().Single(c => c.Kind == CardKinds.IdeaPictures && c.Bin == CardBin.Handled);
        said.Title.ShouldEndWith("no picture was sent");
        said.Choices.ShouldBeEmpty();
        node.GitHub.AttachCalls.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ASaveThatTakesThePictureOutClosesTheCard()
    {
        await NoteWithAFailedPicture();

        (await Edit(IssueNow(), "A look\n\nno picture")).Ok.ShouldBeTrue();

        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task DroppingTheIdeaClosesTheCard()
    {
        await NoteWithAFailedPicture();

        (await _commander.RunAsync(new CommandRequest { Verb = Verbs.DropIdea, Target = IdeaIds.Target(IdeaIds.DefaultRepo, IssueNow().Number), Args = ["not wanted"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();

        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task AReadOfAnEditMadeOnGitHubThatTookThePictureOutClosesTheCardAndAnOlderReadDoesNot()
    {
        var (_, card) = await NoteWithAFailedPicture();
        IdeaRow Read(DateTimeOffset at) => new() { Id = IdeaIds.Id(IssueNow().Number), Repo = IdeaIds.DefaultRepo, Title = "A look", Body = "no picture", State = IdeaState.Noted, UpdatedAt = at };

        _state.ClosePictureCardsNothingIsLeftFor(IdeaIds.DefaultRepo, [Read(card.At.AddSeconds(-1))]);
        _state.Cards(openOnly: true).ShouldHaveSingleItem();

        _state.ClosePictureCardsNothingIsLeftFor(IdeaIds.DefaultRepo, [Read(card.At.AddSeconds(1))]);
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task AMarkerTheIssueHoldsAlreadyDoesNotStopAnEditOnANodeWithoutItsCopy()
    {
        var issue = _github.AddIssue(Repo, "A look", IdeaIds.Milestone, body: "![one](pilot-attachment:ffffffffffff.png)");

        var result = await Edit(issue, "A look\n\n![one](pilot-attachment:ffffffffffff.png) reworded");

        result.Ok.ShouldBeTrue(result.Error);
        BodyNow().ShouldBe("![one](pilot-attachment:ffffffffffff.png) reworded");
        (await Edit(IssueNow(), "A look\n\n![two](pilot-attachment:eeeeeeeeeeee.png)")).Error.ShouldNotBeNull().ShouldContain("eeeeeeeeeeee");
    }

    [Fact]
    public async Task AnEditMadeWhileAFailingUploadRanIsNotWrittenOver()
    {
        var id = _attachments.AddIdeaImage(Png, "png");
        _github.AttachRoom = 0;
        _github.WhileAttaching = () => _github.ChangeElsewhere(Repo, IssueNow().Number, i => i with { Body = "theirs" });

        (await Note($"A look\n\n![one]({IdeaImages.Scheme}{id}.png)")).Ok.ShouldBeTrue();

        BodyNow().ShouldBe("theirs");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task AFailedUploadAgainKeepsAnEditMadeWhileItRanInATextThatStillNamesAFile(int uploadedFirst)
    {
        var one = _attachments.AddIdeaImage(Png, "png");
        var two = _attachments.AddIdeaImage(Png, "png");
        // Neither picture went up, and the save that puts the markers back failed too: GitHub holds the file names.
        var issue = _github.AddIssue(Repo, "A look", IdeaIds.Milestone, body: $"![one](./{one}.png)\n![two](./{two}.png)");
        _github.AttachRoom = uploadedFirst;
        if (uploadedFirst == 0)
        {
            // gh writes nothing when nothing went up, so what somebody saves meanwhile is what GitHub holds.
            _github.WhileAttaching = () => _github.ChangeElsewhere(Repo, issue.Number, i => i with { Body = i.Body + "\ntheirs" });
        }

        (await _commander.RunAsync(new CommandRequest { Verb = Verbs.EditIdea, Target = IdeaIds.Target(IdeaIds.DefaultRepo, issue.Number), Args = [Verbs.UploadPicturesArg], Who = "tests" }, Ct)).Ok.ShouldBeTrue();

        BodyNow().ShouldBe(uploadedFirst == 0
            ? $"![one]({IdeaImages.Scheme}{one}.png)\n![two]({IdeaImages.Scheme}{two}.png)\ntheirs"
            : $"![one]({_github.Attached.ShouldHaveSingleItem().Url})\n![two]({IdeaImages.Scheme}{two}.png)");
        _state.Cards(openOnly: true).ShouldHaveSingleItem().Kind.ShouldBe(CardKinds.IdeaPictures);
    }

    [Fact]
    public async Task AnUploadIsKeptAndServedBackByIdAndAnOversizeOrWrongExtensionIsRefused()
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        var uploaded = await node.Client.UploadAttachmentAsync(Png, "png", Ct);
        uploaded.Success.ShouldBeTrue(uploaded.Error);
        var id = uploaded.Response.ShouldNotBeNull();
        File.Exists(Path.Combine(node.Options.DataFolder, "attachments", Attachments.IdeaOwner, id + ".png")).ShouldBeTrue();

        var served = await node.Client.GetAttachmentAsync(id, Ct);
        (served.Status, served.ContentType).ShouldBe((HttpStatusCode.OK, "image/png"));
        served.Bytes.ShouldBe(Png);
        (await node.Client.GetAttachmentAsync("nosuchid", Ct)).Status.ShouldBe(HttpStatusCode.NotFound);

        var big = await node.Client.UploadAttachmentAsync(new byte[IdeaImages.MaxBytes + 1], "png", Ct);
        (big.Success, big.StatusCode).ShouldBe((false, 413));
        var wrong = await node.Client.UploadAttachmentAsync(Png, "exe", Ct);
        (wrong.Success, wrong.StatusCode).ShouldBe((false, 400));
        (await node.Client.UploadAttachmentAsync([], "png", Ct)).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task AnImageOnlyOnGitHubIsFetchedOnceAndKept()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: FakeRepoGit.Empty(_root));
        var tianwen = Path.Combine(_root, "tianwen");
        Directory.CreateDirectory(Path.Combine(tianwen, ".git"));
        node.State.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = tianwen, Issue = 1, Branch = "flight/tia1", Worktree = _root, Base = "origin/main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        });
        var at = new DateTimeOffset(2026, 10, 30, 9, 0, 0, TimeSpan.Zero);
        node.GitHub.Attached.Enqueue((5, "shot.png", Old, Png));
        node.State.PutIdeas("tianwen", IdeaRows.Of("tianwen", [new MilestoneIssue(5, "Look", $"![s]({Old})", true, IdeaIds.Milestone, at, at, "sebgod", "https://github.com/SharpAstro/tianwen/issues/5")], [], at));

        var first = await node.Client.GetAttachmentAsync(Copy(Old), Ct);
        var second = await node.Client.GetAttachmentAsync(Copy(Old), Ct);

        (first.Status, first.ContentType).ShouldBe((HttpStatusCode.OK, "image/png"));
        first.Bytes.ShouldBe(Png);
        second.Bytes.ShouldBe(Png);
        node.GitHub.PictureReads.ShouldHaveSingleItem().ShouldBe((5, Copy(Old)));
        (await node.Client.GetAttachmentAsync("ffffffffffff", Ct)).Status.ShouldBe(HttpStatusCode.NotFound);
    }
}
