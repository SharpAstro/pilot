using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A flight's PR shows the pictures its legs recorded, each uploaded once.</summary>
public sealed class PrCapturesTests : ReviewTestsBase
{
    public PrCapturesTests() => _legs.Attachments = new Attachments(Path.Combine(_root, "data"));

    private string Shot(string name, byte mark)
    {
        var path = Path.Combine(_root, "shots", name);
        Directory.CreateDirectory(PathFolder.Of(path));
        File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47, mark]);
        return path;
    }

    private async Task<FlightRow> Flown()
    {
        var flight = await NewFlight("41", "parser");
        await Fly(flight, "parser");
        return flight;
    }

    private async Task Record(FlightRow flight, string location, string title) =>
        (await Run(Verbs.AddArtifact, Verbs.LegTarget(flight.Code, "parser"), "worker", location, title)).Error.ShouldBeNull();

    private async Task<int> Push(FlightRow flight)
    {
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        return _state.Flights().Single(f => f.Code == flight.Code).PullRequest.ShouldNotBeNull();
    }

    [Fact]
    public async Task ThePicturesALegRecordedAreInThePrAndTheNextPushUploadsNothing()
    {
        var flight = await Flown();
        await Record(flight, Shot("dark.png", 1), "The list, dark [1280]");
        await Record(flight, Shot("light.png", 2), "The list, light");
        await Record(flight, "https://example.com/page", "A page");

        var number = await Push(flight);

        _github.Attached.Select(a => a.Bytes[^1]).ShouldBe([(byte)1, (byte)2]);
        var urls = _github.Attached.Select(a => a.Url).ToArray();
        var section = $"<!-- pilot:captures -->\n## Captures\n\nparser: The list, dark 1280\n\n![The list, dark 1280]({urls[0]})\n\nparser: The list, light\n\n![The list, light]({urls[1]})\n\n<!-- /pilot:captures -->";
        _github.PrBodies[number].ShouldEndWith(section);
        _state.Legs(flight.Code).Single().Artifacts.Select(a => a.GitHubUrl).ShouldBe([urls[0], urls[1], null]);

        // A person writes around the section in the browser, which saves with its own line endings.
        _github.PrBodies[number] = $"Mine.\r\n\r\n{section.ReplaceLineEndings("\r\n")}\r\n\r\nMine too.";
        await Push(flight);

        _github.Attached.Count.ShouldBe(2);
        _github.AttachCalls.Count.ShouldBe(1);
        _github.PrBodies[number].ShouldStartWith("Mine.");
        _github.PrBodies[number].ShouldEndWith("Mine too.");
    }

    [Fact]
    public async Task APictureRecordedAgainReplacesTheOneThePrShowedAndTheOtherKeepsItsLink()
    {
        var flight = await Flown();
        await Record(flight, Shot("a.png", 1), "The list");
        await Record(flight, Shot("b.png", 2), "The card");
        var number = await Push(flight);
        var first = _github.Attached.Select(a => a.Url).ToArray();

        await Record(flight, Shot("a.png", 3), "The list");
        await Push(flight);

        _github.Attached.Count.ShouldBe(3);
        var newest = _github.Attached.Last();
        newest.Bytes[^1].ShouldBe((byte)3);
        var body = _github.PrBodies[number];
        body.ShouldContain($"![The list]({newest.Url})");
        body.ShouldContain($"![The card]({first[1]})");
        body.ShouldNotContain(first[0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task APictureThatDoesNotUploadIsLeftOutAndTheNextPushTriesItAgain(int uploadedFirst)
    {
        var flight = await Flown();
        await Record(flight, Shot("a.png", 1), "The list");
        await Record(flight, Shot("b.png", 2), "The card");
        _github.AttachRoom = uploadedFirst;

        // The PR opens whatever becomes of its pictures.
        var number = await Push(flight);

        var body = await _github.PullRequestBodyAsync(flight.RepoPath, number, TestContext.Current.CancellationToken) ?? "";
        body.ShouldNotContain("](./");
        body.ShouldNotContain(IdeaImages.Scheme);
        body.Contains("The list", StringComparison.Ordinal).ShouldBe(uploadedFirst == 1);
        body.ShouldNotContain("The card");

        _github.AttachRoom = int.MaxValue;
        await Push(flight);

        _github.Attached.Select(a => a.Bytes[^1]).ShouldBe([(byte)1, (byte)2]);
        _github.PrBodies[number].ShouldContain($"![The card]({_github.Attached.Last().Url})");
    }

    [Fact]
    public async Task APictureThatWentUpKeepsItsLinkWhenGitHubRefusesToTidyThePrsBody()
    {
        var flight = await Flown();
        await Record(flight, Shot("a.png", 1), "The list");
        await Record(flight, Shot("b.png", 2), "The card");
        _github.AttachRoom = 1;
        _github.PrBodyEditFails = "GitHub refused";

        await Push(flight);

        var url = _github.Attached.ShouldHaveSingleItem().Url;
        _state.Legs(flight.Code).Single().Artifacts.Select(a => a.GitHubUrl).ShouldBe([url, null]);
    }

    [Fact]
    public async Task AFlightThatRecordedNoPictureHasNoSectionAndNoUpload()
    {
        var flight = await Flown();
        await Record(flight, "https://example.com/page", "A page");

        await Push(flight);

        _github.AttachCalls.ShouldBeEmpty();
        _github.PrBodyEdits.ShouldBeEmpty();
    }
}
