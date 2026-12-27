using System.Diagnostics;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A head described in words (pilot #691): identical, up to date with the base, newer by N commits, behind the base. Built from a
/// temp git repo; the words lead and the shas follow.
/// </summary>
[Trait("Category", "Slow")]
public sealed class HeadWordsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hw-" + Guid.NewGuid().ToString("N")[..8]);

    public HeadWordsTests()
    {
        Directory.CreateDirectory(_dir);
        G("init", "-q", "-b", "main");
        Write("a.txt", "a\n");
        Commit("start");
        G("checkout", "-q", "-b", "flight");
        Write("code.cs", "class C\n{\n    int x = 1;\n}\n");
        Commit("the flight's code");
    }

    public void Dispose()
    {
        TestDirs.DeleteTree(_dir);
    }

    private string G(params string[] args)
    {
        return HelperGit.Run(_dir, ["-c", "user.email=t@example.com", "-c", "user.name=t", .. args]);
    }

    private void Write(string file, string text) => File.WriteAllText(Path.Combine(_dir, file), text);

    private void Commit(string message)
    {
        G("add", "-A");
        G("commit", "-q", "-m", message);
    }

    private Task<HeadWords> Describe(string reviewed, string head) =>
        HeadWords.DescribeAsync(new GitCli(), _dir, "main", "main", reviewed, head, Ct);

    private string Head => G("rev-parse", "HEAD");

    [Fact]
    public async Task TheReviewedHeadIsIdenticalAndSaysNothingMore()
    {
        var head = Head;

        var words = await Describe(head, head);

        words.Relation.ShouldBe(HeadRelation.Identical);
        words.Repinnable.ShouldBeTrue();
        words.Words.ShouldBe("identical to what was reviewed");
    }

    [Fact]
    public async Task ABaseMergedInSinceTheReviewIsUpToDateWithTheBaseWordsFirstShasAfter()
    {
        var reviewed = Head;
        G("checkout", "-q", "main");
        Write("base.txt", "base\n");
        Commit("base moves");
        G("checkout", "-q", "flight");
        G("merge", "--no-ff", "-q", "-m", "merge of main", "main");
        var head = Head;

        var words = await Describe(reviewed, head);

        words.Relation.ShouldBe(HeadRelation.UpToDateWithBase);
        words.Repinnable.ShouldBeTrue();
        words.Text.ShouldBe($"up to date with main: main merged in since review, code unchanged ({CommitRefs.Short(head)} · reviewed {CommitRefs.Short(reviewed)})");
        words.Text.IndexOf("up to date", StringComparison.Ordinal).ShouldBeLessThan(words.Text.IndexOf(CommitRefs.Short(head), StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACodeChangeIsNewerByCommitsWithTheirSubjectsAndAsksForAReview()
    {
        var reviewed = Head;
        Write("code.cs", "class C\n{\n    int x = 2;\n}\n");
        Commit("Fix the parser");
        Write("other.cs", "class D { }\n");
        Commit("Add D");

        var words = await Describe(reviewed, Head);

        words.Relation.ShouldBe(HeadRelation.Newer);
        words.Repinnable.ShouldBeFalse();
        words.Words.ShouldBe("newer than the review: 2 commits (Add D; Fix the parser)");
    }

    [Fact]
    public async Task ADocumentationChangeIsNewerButItsCodeIsUnchangedSoItIsRepinnable()
    {
        var reviewed = Head;
        Write("CHANGELOG.md", "one\n\ntwo\n");
        Commit("CHANGELOG blank line");

        var words = await Describe(reviewed, Head);

        words.Relation.ShouldBe(HeadRelation.Newer);
        words.CodeUnchanged.ShouldBeTrue();
        words.Repinnable.ShouldBeTrue();
        words.Words.ShouldContain("CHANGELOG blank line");
    }

    // A blank is code as any other character is: an indentation, the end of a line, a return that ends a comment in the middle of one.
    [Theory]
    [InlineData("code.cs", "class C\n{\n        int x = 1;\n}\n")]
    [InlineData("code.cs", "class C\n{\n    int x = 1;   \n}\n")]
    [InlineData("code.cs", "class C\n{\n    int x = 1;\n\n}\n")]
    [InlineData("code.cs", "class C\r\n{\r\n    int x = 1;\r\n}\r\n")]
    public async Task AChangeOfBlanksAloneIsReadAgain(string file, string text)
    {
        G("config", "core.autocrlf", "false");
        var reviewed = Head;
        Write(file, text);
        Commit("blanks");

        (await Describe(reviewed, Head)).Repinnable.ShouldBeFalse();
    }

    // What a commit holds decides nothing about how it is compared: not a name git writes quoted, not one that reads as a pathspec, not an
    // attribute that says a file is no text, not a mode, a link or a submodule's pointer.
    [Theory]
    [InlineData("src/\u00dcberzug.cs", "class B { }\n")]
    [InlineData("src/[a].cs", "class B { }\n")]
    [InlineData("a file, with spaces.cs", "class B { }\n")]
    [InlineData("marked.cs", "class B { }\n")]
    public async Task ACodeChangeIsOneWhateverTheFileIsCalledAndWhateverAnAttributeSaysOfIt(string file, string text)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "src"));
        Write(".gitattributes", "marked.cs -diff\n");
        Write(file, "class A { }\n");
        Commit("its first content");
        var reviewed = Head;
        Write(file, text);
        Commit("its second");

        var words = await Describe(reviewed, Head);

        words.CodeUnchanged.ShouldBeFalse();
        words.Repinnable.ShouldBeFalse();
    }

    [Fact]
    public async Task ANewFileAModeALinkAndASubmoduleAreCode()
    {
        var reviewed = Head;
        Write("\u00fcber.cs", "class A { }\n");
        Commit("a new file");
        (await Describe(reviewed, Head)).Repinnable.ShouldBeFalse();

        reviewed = Head;
        G("update-index", "--chmod=+x", "code.cs");
        G("commit", "-q", "-m", "a script now");
        (await Describe(reviewed, Head)).Repinnable.ShouldBeFalse();

        reviewed = Head;
        G("update-index", "--add", "--cacheinfo", $"120000,{G("rev-parse", "HEAD:a.txt")},link.md");
        G("commit", "-q", "-m", "a link with a document's name");
        (await Describe(reviewed, Head)).Repinnable.ShouldBeFalse();

        G("update-index", "--add", "--cacheinfo", $"160000,{reviewed},lib");
        G("commit", "-q", "-m", "a submodule");
        reviewed = Head;
        G("update-index", "--cacheinfo", $"160000,{G("rev-parse", "main")},lib");
        G("commit", "-q", "-m", "its pointer moves");
        (await Describe(reviewed, Head)).Repinnable.ShouldBeFalse();
    }

    // Markdown is documentation, and so no code, but for what a session is told to follow.
    [Theory]
    [InlineData("README.md", true)]
    [InlineData("docs/guide.md", true)]
    [InlineData("CLAUDE.md", false)]
    [InlineData("src/part/claude.md", false)]
    [InlineData("AGENTS.md", false)]
    [InlineData("PILOT.md", false)]
    [InlineData(".claude/rules.md", false)]
    [InlineData(".github/copilot-instructions.md", false)]
    [InlineData("plugin/skills/release/notes.md", false)]
    [InlineData("plugin/agents/reviewer.md", false)]
    [InlineData("code.cs", false)]
    public async Task WhatASessionIsToldToFollowIsCodeAndOtherMarkdownIsNot(string file, bool documentation)
    {
        HeadWords.IsDocumentation(file).ShouldBe(documentation);
        var reviewed = Head;
        Directory.CreateDirectory(PathFolder.Of(Path.Combine(_dir, file)));
        Write(file, "something else\n");
        Commit("one text");

        (await Describe(reviewed, Head)).Repinnable.ShouldBe(documentation);
    }

    // Where both changed a file, the head is what was read and its base when git put the two together and nothing was added by hand (a flight keeps its pass
    // then). In words it is newer all the same: each side was read alone.
    [Theory]
    [InlineData("", true)]
    [InlineData("one more line\n", false)]
    public async Task AFileThatBothChangedIsReadAgainAlsoWhereGitMergesIt(string byHand, bool gitsOwn)
    {
        Write("both.txt", "1\n2\n3\n4\n5\n6\n7\n8\n9\n");
        Commit("a file of both");
        G("checkout", "-q", "main");
        G("merge", "-q", "--ff-only", "flight");
        G("checkout", "-q", "flight");
        Write("both.txt", "1 of the flight\n2\n3\n4\n5\n6\n7\n8\n9\n");
        Commit("the flight's end of it");
        var reviewed = Head;
        G("checkout", "-q", "main");
        Write("both.txt", "1\n2\n3\n4\n5\n6\n7\n8\n9 of the base\n");
        Commit("the base's end of it");
        G("checkout", "-q", "flight");
        G("merge", "--no-ff", "--no-commit", "-q", "main");
        Write("both.txt", "1 of the flight\n2\n3\n4\n5\n6\n7\n8\n9 of the base\n" + byHand);
        Commit("merge of main");
        G("rev-list", "--count", "--no-merges", "--first-parent", $"{reviewed}..HEAD").ShouldBe("0", "a merge commit is all there is past the head read");

        var words = await Describe(reviewed, Head);

        words.CodeUnchanged.ShouldBeFalse();
        words.Repinnable.ShouldBeFalse();
        (await TreeDiff.PastTheBaseAsync(new GitCli(), _dir, "main", reviewed, Head, Ct)).ShouldNotBeNull().Count.ShouldBe(gitsOwn ? 0 : 1);
    }

    // Nor where the two do not merge by themselves, whichever side was kept.
    [Fact]
    public async Task AConflictWithTheBaseIsReadAgainHoweverItWasSettled()
    {
        Write("a.txt", "a\nof the flight\n");
        Commit("a file of the base's too");
        var reviewed = Head;
        G("checkout", "-q", "main");
        Write("a.txt", "a\nof the base\n");
        Commit("the base changes it");
        G("checkout", "-q", "flight");
        G("merge", "--no-ff", "-q", "-s", "ours", "-m", "merge of main, its change left out", "main");
        G("diff", "--name-only", reviewed, "HEAD").ShouldBeEmpty();

        var words = await Describe(reviewed, Head);

        words.CodeUnchanged.ShouldBeFalse();
        words.Repinnable.ShouldBeFalse();
    }

    [Fact]
    public async Task AHeadBehindItsBaseSaysByHowManyCommitsAndANotBehindOneSaysNothing()
    {
        var head = Head;
        (await HeadWords.BehindAsync(new GitCli(), _dir, "main", "main", head, Ct)).ShouldBeNull();
        G("checkout", "-q", "main");
        Write("b.txt", "b\n");
        Commit("one");
        Write("c.txt", "c\n");
        Commit("two");
        G("checkout", "-q", "flight");

        (await HeadWords.BehindAsync(new GitCli(), _dir, "main", "main", head, Ct)).ShouldBe("behind main by 2 commits");
    }

    [Fact]
    public async Task ACommitTheRepoLacksIsUnknownNotAnError()
    {
        var words = await Describe(new string('a', 40), Head);

        words.Relation.ShouldBe(HeadRelation.Unknown);
        words.Repinnable.ShouldBeFalse();
    }
}
