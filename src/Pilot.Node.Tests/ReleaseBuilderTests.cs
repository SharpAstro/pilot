using System.IO.Compression;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Pilot.Contracts;
using Pilot.Node.Updates;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A node installs what pilot's own workflow built, and nothing else: GitHub's attestation of the zip says so (<see cref="ReleaseBuilder"/>), asked
/// of gh before the zip is unpacked. gh's answers here are its own, of gh 2.108: a recording of its JSON (Fixtures/gh/attestation-verify) with the
/// names of the builder a test wants, and the words it ends with when it has none. No gh starts.
/// </summary>
public sealed class ReleaseBuilderTests : IDisposable
{
    private const string Rid = "test-rid";
    private const string Attestations = "https://api.github.com/repos/SharpAstro/pilot/attestations/sha256:b5c8?per_page=30&predicate_type=https%3A%2F%2Fslsa.dev%2Fprovenance%2Fv1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Node = NodeUpdater.Layout.Required[0];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2b-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _install;
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly StopWaitsForCommandsTests.Lines<NodeUpdater> _log = new();
    private readonly List<string[]> _asked = [];

    // What gh answers: its exit code, stdout and stderr.
    private (int Exit, string Output, string Error) _gh;

    public ReleaseBuilderTests()
    {
        _install = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
        Write(_install, "2.0.1", "old");
    }

    public void Dispose() => TestDirs.DeleteTree(_root);

    [Theory]
    [InlineData("2.0.2", "v2.0.2", "release.yml", "refs/tags/v2.0.2")]
    [InlineData("2.0.2-beta.5", "beta", "dotnet.yml", "refs/heads/main")]
    public async Task ABuildOfItsChannelsOwnWorkflowIsInstalled(string version, string tag, string workflow, string @ref)
    {
        _gh = (0, Verified(workflow, @ref), "");

        var installed = await Updater(version, tag).RunAsync(Install, Ct);

        installed.Ok.ShouldBeTrue(installed.Error);
        Installed().ShouldBe("new " + Node);
        // Asked once, of the zip itself, by everything that names the builder.
        _asked.ShouldHaveSingleItem().ShouldBe([
            "attestation", "verify", Path.Combine(_install, "update", $"pilot-{version}-{Rid}.zip"), "--repo", "SharpAstro/pilot",
            "--signer-workflow", $"SharpAstro/pilot/.github/workflows/{workflow}", "--source-ref", @ref, "--deny-self-hosted-runners", "--format", "json"]);
    }

    [Theory]
    [InlineData("Error: no attestations found")]
    [InlineData($"Error: HTTP 404: Not Found ({Attestations})")]
    // Another workflow's, or of a runner that is not GitHub's.
    [InlineData("Error: verifying with issuer \"sigstore.dev\"")]
    // Another branch's.
    [InlineData("Error: expected SourceRepositoryRef to be refs/tags/v2.0.2, got refs/heads/side")]
    public async Task ABuildWithNoValidAttestationIsNotInstalledAndOneCardSaysSo(string said)
    {
        _gh = (1, "", $"\n{said}\n");
        var auto = Updater();

        await auto.CheckAsync(Ct);
        await auto.CheckAsync(Ct);

        ShouldNotBeInstalled();
        var card = _state.Cards(openOnly: true).ShouldHaveSingleItem();
        (card.Bin, card.Kind).ShouldBe((CardBin.ForYou, NodeUpdater.Kind));
        card.Title.ShouldStartWith($"pilot 2.0.2 could not be installed: pilot-2.0.2-{Rid}.zip has no valid attestation");
        card.Detail.ShouldNotBeNull().ShouldStartWith($"pilot-2.0.2-{Rid}.zip has no valid attestation that SharpAstro/pilot's release.yml built it on refs/tags/v2.0.2: ");
        card.Detail.ShouldNotContain("per_page");
    }

    [Theory]
    [InlineData("release.yml.yml", "refs/tags/v2.0.2")]
    [InlineData("dotnet.yml", "refs/tags/v2.0.2")]
    [InlineData("release.yml", "refs/tags/v2.0.1")]
    [InlineData("release.yml", "refs/heads/main")]
    [InlineData("release.yml", "refs/tags/v2.0.2", "someone/pilot")]
    [InlineData("release.yml", "refs/tags/v2.0.2", "SharpAstro/pilot", "self-hosted")]
    public async Task AnAttestationIsReadForTheBuilderItNamesWhateverGhMadeOfIt(string workflow, string @ref, string repo = "SharpAstro/pilot", string runner = "github-hosted")
    {
        _gh = (0, Verified(workflow, @ref, repo, runner), "");

        var refused = await Updater().RunAsync(Install, Ct);

        refused.Error.ShouldNotBeNull().ShouldContain("has no valid attestation");
        ShouldNotBeInstalled();
    }

    [Theory]
    [InlineData(1, $"\nError: Get \"{Attestations}\": dial tcp: connectex: No connection could be made", "No connection could be made")]
    [InlineData(1, $"\nError: HTTP 503: Service Unavailable ({Attestations})", "HTTP 503")]
    [InlineData(1, $"\nError: HTTP 403: API rate limit exceeded for user ID 1. ({Attestations})", "rate limit")]
    [InlineData(1, "\nError: failed to choose verifier based on provided bundle issuer: public good verifier is not available (initialization may have failed)", "verifier is not available")]
    [InlineData(1, "error creating Sigstore verifier: no valid Sigstore verifiers could be initialized", "no valid Sigstore verifiers")]
    [InlineData(4, "To get started with GitHub CLI, please run:  gh auth login\nAlternatively, populate the GH_TOKEN environment variable", "gh auth login")]
    [InlineData(-1, "gh did not start: The system cannot find the file specified.", "gh did not start")]
    // gh says yes and writes nothing that can be read.
    [InlineData(0, "", "could not be read")]
    public async Task WhenGhCannotSayNothingIsInstalledAndTheNextLookAsksAgain(int exit, string error, string reason)
    {
        _gh = (exit, "", error);
        var auto = Updater();

        await auto.CheckAsync(Ct);
        await auto.CheckAsync(Ct);

        ShouldNotBeInstalled();
        _state.Cards().ShouldBeEmpty();
        _log.All.ShouldHaveSingleItem().ShouldContain(reason);
        // By hand the reason is the answer.
        (await auto.RunAsync(Install, Ct)).Error.ShouldNotBeNull().ShouldSatisfyAllConditions(
            e => e.ShouldStartWith($"asking who built pilot-2.0.2-{Rid}.zip: "), e => e.ShouldContain(reason), e => e.ShouldNotContain("no valid attestation"));

        _gh = (0, Verified("release.yml", "refs/tags/v2.0.2"), "");
        await auto.CheckAsync(Ct);

        Installed().ShouldBe("new " + Node);
    }

    // A gh from before the question stays that until somebody updates it, so the person is told, as of any update that could not be installed.
    [Theory]
    [InlineData("unknown flag: --source-ref\n\nUsage:  gh attestation verify [<file-path> | oci://<image-uri>] [flags]")]
    [InlineData("unknown command \"attestation\" for \"gh\"")]
    public async Task AGhTooOldToSayIsToldToThePerson(string error)
    {
        _gh = (1, "", error);
        var auto = Updater();

        await auto.CheckAsync(Ct);
        await auto.CheckAsync(Ct);

        ShouldNotBeInstalled();
        _state.Cards().ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain("this gh is too old");
    }

    [Fact]
    public void GhsRecordedAnswerNamesTheBuilderItIsOf()
    {
        void Read(ReleaseBuilder builder) => builder.Read("gh.zip", 0, GhRecordingTests.Recording("attestation-verify", "verified"), "");

        Read(new("cli/cli", "deployment.yml", "refs/heads/trunk"));
        Should.Throw<ReleaseInstallException>(() => Read(new("cli/cli", "deployment.yml", "refs/heads/main")));
        Should.Throw<ReleaseInstallException>(() => Read(new("cli/cli", "go.yml", "refs/heads/trunk")));
    }

    [Fact]
    public async Task AFolderGivenByHandIsTrustedAndNobodyIsAsked()
    {
        var folder = Path.Combine(_root, "feed");
        Directory.CreateDirectory(folder);
        File.Move(Zip("2.0.2"), Path.Combine(folder, $"pilot-2.0.2-{Rid}.zip"));
        var feed = new FolderReleaseFeed(folder, NodeUpdater.Layout.Product);
        var release = (await feed.LatestAsync(Ct)).ShouldNotBeNull();

        var (_, staged) = await ReleaseInstall.StageAsync(feed, release, _install, Rid, NodeUpdater.Layout, Ct);

        staged.Version.ShouldBe("2.0.2");
    }

    // A node asks for these files by name, so one that is renamed, or stops attesting, would leave every node without an update.
    [Theory]
    [Trait("Category", "Invariant")]
    [MemberData(nameof(Workflows))]
    public void TheWorkflowsANodeKnowsAttestTheZipsTheyMake(string file)
    {
        var text = File.ReadAllText(Path.Combine(RepoPaths.Root(), ".github", "workflows", file)).ReplaceLineEndings("\n");
        // The one job that makes the zips, from its name to the next job's.
        var job = Regex.Split(text, @"^  (?=[a-z-]+:$)", RegexOptions.Multiline).Single(j => j.Contains("release-zip.py", StringComparison.Ordinal));

        job.ShouldContain("      id-token: write\n");
        job.ShouldContain("      attestations: write\n");
        var steps = new[] { "release-zip.py", "uses: actions/attest-build-provenance@", "uses: actions/upload-artifact@" }.Select(s => job.IndexOf(s, StringComparison.Ordinal)).ToArray();
        steps.ShouldAllBe(at => at > 0);
        steps.ShouldBeInOrder();
    }

    public static TheoryData<string> Workflows => new() { NodeUpdater.Workflows.Release, NodeUpdater.Workflows.Beta };

    // gh's recorded answer, with another builder's names in it.
    private static string Verified(string workflow, string @ref, string repo = "SharpAstro/pilot", string runner = "github-hosted")
        => GhRecordingTests.Recording("attestation-verify", "verified").Replace("cli/cli", repo).Replace("deployment.yml", workflow).Replace("refs/heads/trunk", @ref).Replace("github-hosted", runner);

    private static CommandRequest Install { get; } = new() { Verb = Verbs.Update, Target = Verbs.NodeTarget, Args = [UpdateArgs.Install], Who = "cli" };

    private string Installed() => File.ReadAllText(Path.Combine(_install, Node));

    // The install is as it was, and of the zip nothing is unpacked.
    private void ShouldNotBeInstalled()
    {
        Installed().ShouldBe("old " + Node);
        Directory.GetFileSystemEntries(Path.Combine(_install, "update")).ShouldHaveSingleItem().ShouldEndWith(".zip");
    }

    // The node's updater on GitHub's feed, whose gh answers _gh and whose download is a copy of a zip made here.
    private NodeUpdater Updater(string version = "2.0.2", string tag = "v2.0.2")
    {
        var zip = Zip(version);
        var name = NodeUpdater.Layout.AssetName(version, Rid);
        var release = new Release(version, tag, "https://example.test/release") { Assets = [new ReleaseAsset(name, "https://example.test/" + name, ReleaseInstall.Sha256Of(zip))] };
        var github = new GhReleaseFeed(NodeUpdater.Repo, NodeUpdater.Workflows)
        {
            Run = (args, _, _) =>
            {
                // Nothing of the zip is unpacked when the question is put.
                Directory.GetFileSystemEntries(Path.Combine(_install, "update")).ShouldBe([args[2]]);
                _asked.Add(args);
                return Task.FromResult(_gh);
            },
        };
        return new NodeUpdater(_state, new NodeOptions(Path.Combine(_root, "node.sock"), _root, UpdatePolicy: UpdatePolicy.Auto), new Feed(release, zip, github), TimeProvider.System, new Lifetime(), _log)
        {
            InstallFolder = _install,
            Version = "2.0.1",
            RestartedBySystemd = _ => false,
            StartSuccessor = _ => true,
            Smoke = (_, _, _) => Task.FromResult<string?>(null),
        };
    }

    private string Zip(string version)
    {
        var folder = Path.Combine(_root, "made-" + version);
        Write(folder, version, "new");
        ZipFile.CreateFromDirectory(folder, folder + ".zip");
        return folder + ".zip";
    }

    // The files of a release and the marker that lists them.
    private static void Write(string folder, string version, string which)
    {
        Directory.CreateDirectory(folder);
        foreach (var name in NodeUpdater.Layout.Required)
        {
            File.WriteAllText(Path.Combine(folder, name), $"{which} {name}");
        }
        File.WriteAllText(Path.Combine(folder, ReleaseInstall.MarkerName), string.Join('\n', [$"{version} {Rid}", .. NodeUpdater.Layout.Required, ReleaseInstall.MarkerName]) + "\n");
    }

    private sealed class Feed(Release release, string zip, GhReleaseFeed github) : IReleaseFeed
    {
        public Task<Release?> LatestAsync(CancellationToken cancellationToken) => Task.FromResult<Release?>(release);

        public Task DownloadAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken)
        {
            File.Copy(zip, file, overwrite: true);
            return Task.CompletedTask;
        }

        public Task VerifyBuilderAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken) => github.VerifyBuilderAsync(release, asset, file, cancellationToken);
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }
}
