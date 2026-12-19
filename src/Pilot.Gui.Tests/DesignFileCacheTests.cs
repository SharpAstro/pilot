using System.Security.Cryptography;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1164: another node's design opens from files that node sent (<c>design-files</c>) into a cache, by node, design and version, and never from a path the node named.
/// The nodes are fakes behind the <see cref="DesignReads.SenderFor"/> seam; the cache is a temp folder and its clock a fake.
/// </summary>
public sealed class DesignFileCacheTests : IDisposable
{
    private static readonly NodeMark Se1 = new("node.sock", "node.sock", "SE1", true);
    private static readonly NodeMark De1 = new("10.0.0.9:47731", "10.0.0.9:47731", "DE1", Here: false);
    private static readonly string Key = $"{De1.Key}/DSN-1";
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = T0;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly System.Collections.Concurrent.ConcurrentBag<string> _folders = [];

    private string Temp()
    {
        var folder = Directory.CreateTempSubdirectory("pilot-design-cache-").FullName;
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

    private sealed class FarNode(string folderItNames)
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<CommandRequest> Asked = [];
        public DesignFileEntry[] VersionFiles = [];
        public DesignFileEntry[]? DraftFiles;
        public string? Error;

        public ResponseEnvelope<CommandResult> Answer(CommandRequest c)
        {
            Asked.Enqueue(c);
            var ok = new CommandResult { Seq = 1, Verb = c.Verb, Target = c.Target, Who = c.Who ?? "", Ok = true };
            switch (c.Verb)
            {
                case Verbs.DesignShow:
                    return ResponseEnvelope<CommandResult>.Ok(ok with
                    {
                        Design = new DesignDetail
                        {
                            Row = new DesignRow { Id = "DSN-1", Title = "Theirs", Current = 1, Versions = 1 },
                            Folder = folderItNames,
                            DraftFolder = Path.Combine(folderItNames, "draft"),
                            CurrentFolder = Path.Combine(folderItNames, "versions", "v1"),
                        },
                    });
                case Verbs.DesignFiles when Error is { } error:
                    return ResponseEnvelope<CommandResult>.Ok(ok with { Ok = false, Error = error });
                case Verbs.DesignFiles when c.Args is ["draft", ..]:
                    if (DraftFiles is not { } draft)
                    {
                        return ResponseEnvelope<CommandResult>.Ok(ok with { Ok = false, Error = "DSN-1 has no draft" });
                    }
                    var draftSet = SetOf(null, draft);
                    return ResponseEnvelope<CommandResult>.Ok(ok with { DesignFiles = c.Args.Length > 1 && c.Args[1] == draftSet.Sha256 ? draftSet with { Unchanged = true, Files = [] } : draftSet });
                case Verbs.DesignFiles:
                    return ResponseEnvelope<CommandResult>.Ok(ok with { DesignFiles = SetOf(1, VersionFiles) });
                default:
                    return ResponseEnvelope<CommandResult>.Ok(ok);
            }
        }

        private static DesignFileSet SetOf(int? version, DesignFileEntry[] files) =>
            new() { Design = "DSN-1", Version = version, Sha256 = Convert.ToHexStringLower(SHA256.HashData(files.SelectMany(f => f.Bytes).ToArray())), Files = files };
    }

    private static DesignFileEntry File(string path, string text) => new() { Path = path, Bytes = System.Text.Encoding.UTF8.GetBytes(text) };

    private static DesignFileEntry Sample() => new() { Path = "prototype.json", Bytes = System.IO.File.ReadAllBytes(PageData.SamplePrototypePath) };

    private static DesignReads Reads(FarNode node, DesignFileCache? cache, NodeMark? only = null) => new(null, "gui", () => { })
    {
        Filter = new NodeFilter { Choices = [Se1, De1] },
        Cache = cache,
        Send = (_, _) => throw new InvalidOperationException("this node is not asked for the other node's design"),
        SenderFor = _ => (c, _) => Task.FromResult(node.Answer(c)),
    };

    [Fact]
    public async Task ADesignOpensFromTheBytesTheNodeSentNotFromThePathItNamed()
    {
        // DE1 and SE1 share a user name: the folder DE1 names for DSN-1 exists here and holds another design.
        var imposter = Temp();
        var version = Path.Combine(imposter, "versions", "v1");
        Directory.CreateDirectory(version);
        System.IO.File.WriteAllText(Path.Combine(version, "prototype.json"), """{ "width": 100, "height": 100, "entry": "elsewhere", "screens": [ { "id": "elsewhere", "title": "Elsewhere", "root": { "kind": "text", "text": "wrong design" } } ] }""");
        var node = new FarNode(imposter) { VersionFiles = [Sample(), File("NOTES.md", "their notes")] };
        var cache = new DesignFileCache(Temp());

        var page = await Reads(node, cache).PageAsync(Key, null, Ct);

        page.ShouldNotBeNull();
        page.Problem.ShouldBeNull();
        page.Document.ShouldNotBeNull().Screens.Any(s => s.Id == "home").ShouldBeTrue("the prototype DE1 sent");
        page.Document.Screens.Any(s => s.Id == "elsewhere").ShouldBeFalse("never the one at the path DE1 named");
        page.Detail.Folder.ShouldNotBeNull().ShouldStartWith(cache.Root);
        page.Detail.CurrentFolder.ShouldNotBeNull().ShouldStartWith(cache.Root);
        page.Node.ShouldBe(De1);
        page.Key.ShouldBe(Key);
        page.Is(Key).ShouldBeTrue();
        page.Is("DSN-1").ShouldBeFalse("DSN-1 alone is this window's own design");
        page.Notes.ShouldBe("their notes");
    }

    [Fact]
    public async Task AVersionIsFetchedOnceAndTheDraftIsAskedWithTheHashHeld()
    {
        var node = new FarNode(Temp()) { VersionFiles = [Sample()], DraftFiles = [File("DESIGN.md", "# Theirs\n\nobjective")] };
        var reads = Reads(node, new DesignFileCache(Temp()));

        (await reads.PageAsync(Key, null, Ct)).ShouldNotBeNull().Draft.ShouldNotBeNull();
        (await reads.PageAsync(Key, null, Ct)).ShouldNotBeNull().Draft.ShouldNotBeNull("an unchanged draft stays");

        var asked = node.Asked.Where(c => c.Verb == Verbs.DesignFiles).ToArray();
        asked.Count(c => c.Args is ["1", ..]).ShouldBe(1, "a version never changes: fetched once");
        var drafts = asked.Where(c => c.Args is ["draft", ..]).ToArray();
        drafts.Length.ShouldBe(2);
        drafts[0].Args[1].ShouldBe("");
        drafts[1].Args[1].ShouldNotBeEmpty("the second ask carries the hash held");
    }

    [Fact]
    public async Task OnlyPathsTheSharedRuleAllowsAreWritten()
    {
        var node = new FarNode(Temp()) { VersionFiles = [Sample(), File("../evil.txt", "x"), File("extra.txt", "x"), File("renders/../escape.png", "x"), File("renders/home.png", "png"), File("/abs.txt", "x")] };
        var cache = new DesignFileCache(Temp());

        await Reads(node, cache).PageAsync(Key, null, Ct);

        var written = Directory.EnumerateFiles(cache.Root, "*", SearchOption.AllDirectories).Select(f => Path.GetFileName(f)).ToArray();
        written.ShouldContain("prototype.json");
        written.ShouldContain("home.png");
        written.ShouldNotContain("evil.txt");
        written.ShouldNotContain("extra.txt");
        written.ShouldNotContain("escape.png");
        written.ShouldNotContain("abs.txt");
        System.IO.File.Exists(Path.Combine(Path.GetDirectoryName(cache.Root) ?? "", "evil.txt")).ShouldBeFalse();
    }

    [Fact]
    public async Task ANodeWithoutDesignFilesSaysWhichNodeHasToBeUpdated()
    {
        var node = new FarNode(Temp()) { Error = "Unknown verb design-files" };

        var page = await Reads(node, new DesignFileCache(Temp())).PageAsync(Key, null, Ct);

        page.ShouldNotBeNull().Document.ShouldBeNull();
        page.Problem.ShouldNotBeNull().ShouldContain("DE1 has to be updated");
    }

    [Fact]
    public async Task EntriesNotOpenedForThirtyDaysGoAtStart()
    {
        var clock = new Clock();
        var node = new FarNode(Temp()) { VersionFiles = [Sample()] };
        var cache = new DesignFileCache(Temp(), clock);
        await Reads(node, cache).PageAsync(Key, null, Ct);
        var folder = cache.FolderOf(De1, "DSN-1");
        Directory.Exists(folder).ShouldBeTrue();

        clock.Now = T0.AddDays(29);
        cache.Sweep();
        Directory.Exists(folder).ShouldBeTrue("29 days is not yet 30");

        clock.Now = T0.AddDays(29).AddHours(23);
        await Reads(node, cache).PageAsync(Key, null, Ct);
        clock.Now = T0.AddDays(29).AddHours(23).AddDays(29);
        cache.Sweep();
        Directory.Exists(folder).ShouldBeTrue("opening it again moved the 30 days");

        clock.Now = clock.Now.AddDays(2);
        cache.Sweep();
        Directory.Exists(folder).ShouldBeFalse();
    }

    [Fact]
    public async Task TwoWindowsFetchingTheSameVersionLeaveOneWholeCopy()
    {
        var root = Temp();
        var node = new FarNode(Temp()) { VersionFiles = [Sample(), File("NOTES.md", "n")] };
        await Task.WhenAll(Reads(node, new DesignFileCache(root)).PageAsync(Key, null, Ct), Reads(node, new DesignFileCache(root)).PageAsync(Key, null, Ct));

        var cache = new DesignFileCache(root);
        cache.HasVersion(De1, "DSN-1", 1).ShouldBeTrue();
        Directory.EnumerateFiles(Path.Combine(cache.FolderOf(De1, "DSN-1"), "versions", "v1")).Count().ShouldBe(2);
    }

    [Fact]
    public async Task AnArtFileInASubfolderIsWrittenToTheCache()
    {
        var node = new FarNode(Temp()) { VersionFiles = [Sample(), File("art/sub/dog.png", "png")] };
        var cache = new DesignFileCache(Temp());

        await Reads(node, cache).PageAsync(Key, null, Ct);

        Directory.EnumerateFiles(cache.Root, "dog.png", SearchOption.AllDirectories).ShouldHaveSingleItem().ShouldEndWith(Path.Combine("art", "sub", "dog.png"));
    }
}
