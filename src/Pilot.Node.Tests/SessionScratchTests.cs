using System.Text.Json;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Finding the scratch Claude Code keeps per session in the temp folder, and whose it is (#2146), on a tree of its own.</summary>
public sealed class SessionScratchTests : IDisposable
{
    private const string First = "aaaaaaaa-0000-4000-8000-000000000000";
    private const string Second = "bbbbbbbb-0000-4000-8000-000000000000";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2ss-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SessionScratch _scratch = new();

    public SessionScratchTests() => Directory.CreateDirectory(Temp);

    private string Temp => Path.Combine(_root, "temp");

    private ClaudeProfile Profile => new(Path.Combine(_root, "profile"));

    public void Dispose() => RemovalQueue.TryDelete(_root, out _);

    private string Folder(params string[] parts)
    {
        var folder = Path.Combine([Temp, "claude", .. parts]);
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>The line of a transcript that gives a session its scratchpad.</summary>
    internal static string Environment(string scratchpad) =>
        JsonSerializer.Serialize(new { type = "attachment", attachment = new { type = "environment", scratchpadDirectory = scratchpad } });

    /// <summary>The path of the scratchpad <c>s/&lt;digits&gt;</c>, as a user folder written in its short form gives it.</summary>
    internal static string Scratchpad(string digits) => $@"C:\Users\SEBAST~1\AppData\Local\Temp\claude\s\{digits}\scratchpad";

    /// <summary>Writes the transcript of <paramref name="session"/> in a profile, its lines as given.</summary>
    internal static string Transcript(string profileRoot, string session, params string[] lines)
    {
        var project = Path.Combine(profileRoot, "projects", "p");
        Directory.CreateDirectory(project);
        var file = Path.Combine(project, session + ".jsonl");
        File.WriteAllText(file, string.Concat(lines.Select(l => l + "\n")));
        return file;
    }

    private IReadOnlyList<string> OwnersOf(string folder) =>
        _scratch.Find(Temp, Profile, Ct).Single(f => f.Path == folder).Owners;

    [Fact]
    public void BothLayoutsAreListedAndNothingElseIs()
    {
        var byId = Folder("proj", First);
        var numbered = Folder("s", "123456789012");
        Folder("proj", "not-a-guid");
        Folder("s", "12ab");
        Folder("bundled-skills", "x");
        Folder("bash-edit-diff");
        File.WriteAllText(Path.Combine(Temp, "claude", "cache-break-state-1.json"), "{}");
        File.WriteAllText(Path.Combine(Temp, "claude", "proj", Second), "a file, not a folder");

        _scratch.Find(Temp, Profile, Ct).Select(f => f.Path).ShouldBe([byId, numbered], ignoreOrder: true);
        OwnersOf(byId).ShouldBe([First]);
        OwnersOf(numbered).ShouldBeEmpty();
    }

    [Fact]
    public void ATempFolderWithNoClaudeFolderListsNothing() => _scratch.Find(Temp, Profile, Ct).ShouldBeEmpty();

    [Fact]
    public void TheOwnerOfANumberedFolderIsEverySessionWhoseEnvironmentAttachmentNamesItWhateverTheUserFolderLooksLike()
    {
        var folder = Folder("s", "111111111111");
        Transcript(Profile.Root, First, """{"type":"user"}""", Environment(Scratchpad("111111111111")));
        Transcript(Profile.Root, Second, Environment("/home/someone/tmp/claude/s/111111111111/scratchpad"));

        OwnersOf(folder).ShouldBe([First, Second], ignoreOrder: true);
    }

    [Fact]
    public void APathAMessageAToolResultOrARequestBlobNamesIsOnlyAMention()
    {
        var folder = Folder("s", "222222222222");
        var path = Scratchpad("222222222222");
        Transcript(Profile.Root, First,
            JsonSerializer.Serialize(new { type = "user", message = new { content = Environment(path) } }),
            JsonSerializer.Serialize(new { type = "user", scratchpadDirectory = path }),
            JsonSerializer.Serialize(new { type = "attachment", attachment = new { type = "tool_result", scratchpadDirectory = path } }),
            JsonSerializer.Serialize(new { type = "api-request-blob", attachment = new { type = "environment", scratchpadDirectory = path } }),
            "not json scratchpadDirectory");

        OwnersOf(folder).ShouldBeEmpty();
    }

    [Fact]
    public void AnAttachmentDeepInTheHeadIsFoundAndOnePastTheBoundIsNot()
    {
        var deep = Folder("s", "333333333333");
        var far = Folder("s", "444444444444");
        Transcript(Profile.Root, First, new string('x', 1_200_000), Environment(Scratchpad("333333333333")));
        Transcript(Profile.Root, Second, new string('x', SessionScratch.ReadBound), Environment(Scratchpad("444444444444")));

        OwnersOf(deep).ShouldBe([First]);
        OwnersOf(far).ShouldBeEmpty();
    }

    [Fact]
    public void ATranscriptIsReadAgainOnlyWhenItHadNoOwnerAndHasGrown()
    {
        var folder = Folder("s", "555555555555");
        var line = Environment(Scratchpad("555555555555"));
        var file = Transcript(Profile.Root, First, new string(' ', line.Length));
        OwnersOf(folder).ShouldBeEmpty();

        // As long as before: not read again, whatever it holds now.
        Transcript(Profile.Root, First, line);
        OwnersOf(folder).ShouldBeEmpty();

        File.AppendAllText(file, "{}\n");
        OwnersOf(folder).ShouldBe([First]);

        // What was found is kept.
        Transcript(Profile.Root, First, "{}", "{}", "{}", new string(' ', line.Length * 2));
        OwnersOf(folder).ShouldBe([First]);
    }

    [Fact]
    public void ATranscriptAnotherProcessIsWritingIsStillRead()
    {
        var folder = Folder("s", "666666666666");
        var file = Transcript(Profile.Root, First, Environment(Scratchpad("666666666666")));
        using var writing = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);

        OwnersOf(folder).ShouldBe([First]);
    }

    [Fact]
    public void ALinkAtAnyLevelIsNotEntered()
    {
        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(Path.Combine(elsewhere, First));
        Directory.CreateDirectory(Path.Combine(elsewhere, "777777777777"));
        Folder("proj");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(Temp, "claude", "linked"), elsewhere);
            Directory.CreateSymbolicLink(Path.Combine(Temp, "claude", "proj", Second), elsewhere);
            Directory.CreateSymbolicLink(Path.Combine(Temp, "claude", "s"), elsewhere);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Assert.Skip("a symbolic link cannot be made here: " + ex.Message);
        }

        _scratch.Find(Temp, Profile, Ct).ShouldBeEmpty();
    }
}
