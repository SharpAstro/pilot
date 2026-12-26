using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A reply or a resolution that lands on a finding's review thread while the PR's fixer works is relayed to it, once (pilot #1970, tianwen#2829).</summary>
public sealed class FixerThreadRelayTests : PrFixTestsBase
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    private protected override TimeSpan ThreadEvery => Every;

    private List<(string Id, string Text)> Said()
    {
        var said = new List<(string Id, string Text)>();
        _reviews.ResumeFixer = (id, text, _) => { said.Add((id, text)); return Task.FromResult<string?>(null); };
        return said;
    }

    private string Added() => _git.RunAsync(["show", "--name-only", "--format=", _github.Prs["acme/widget#7"].Head], WidgetClone, Ct).GetAwaiter().GetResult().Output.Trim();

    private ReviewThread Thread(bool resolved, params ReviewThreadComment[] replies) => new("T1", Added(), 1, 1, resolved, resolved ? "grace" : null,
        [new ReviewThreadComment(1, "pilot", "wrong", DateTimeOffset.UnixEpoch, FakeGitHub.ThisReview), .. replies]);

    private static ReviewThreadComment Reply(long id, string words, string association = "COLLABORATOR") =>
        new(id, "grace", words, DateTimeOffset.UnixEpoch.AddHours(1), FakeGitHub.ThisReview, association);

    private async Task WorkingFixer(string? finding = null)
    {
        _clock.Freeze();
        await Review("acme/widget#7", "changes", finding ?? $"{Added()}:1 wrong");
        _state.PutSession(FixerSession(SessionState.Working));
    }

    [Fact]
    public async Task AReplyPostedAfterTheStartReachesTheWorkingFixerOnceAcrossSweepsAndAFreshPrReviews()
    {
        var said = Said();
        await WorkingFixer();
        var job = Row.FixerJob.ShouldNotBeNull();
        _github.Threads["acme/widget#7"] = [Thread(false, Reply(2, "leave it as it is"))];

        await _reviews.SweepAsync(Ct);

        var one = said.ShouldHaveSingleItem();
        one.Id.ShouldBe(job);
        one.Text.ShouldContain($"{Added()}:1");
        one.Text.ShouldContain("grace: leave it as it is");
        one.Text.ShouldContain("Follow the reply");
        one.Text.ShouldNotContain("--");
        Row.FixThreadsSaid.ShouldNotBeNull().ShouldContain("comment:2");

        _clock.Advance(Every);
        await _reviews.SweepAsync(Ct);
        said.Count.ShouldBe(1, "a second sweep does not say it again");

        var fresh = new PrReviews(_state, _workers, _github, _git, new Planes(_git), new RepoCatalog(_state, _options), _options, _clock) { ThreadReadEvery = TimeSpan.Zero };
        var again = new List<string>();
        fresh.ResumeFixer = (_, text, _) => { again.Add(text); return Task.FromResult<string?>(null); };
        await fresh.SweepAsync(Ct);
        again.ShouldBeEmpty("a PrReviews built afresh from the stored row does not say it again");
    }

    // Anybody may reply on a public repo; a fixer is told what somebody with a say in it wrote.
    [Theory]
    [InlineData("NONE")]
    [InlineData("CONTRIBUTOR")]
    [InlineData(null)]
    public async Task AReplyBySomebodyWithNoSayInTheRepoIsNeitherInTheBriefNorRelayed(string? association)
    {
        var said = Said();
        _github.Threads["acme/widget#7"] = [Thread(false, Reply(2, "words of a passer-by", association!))];
        await WorkingFixer();
        Fixers.ShouldHaveSingleItem().Brief.ShouldNotContain("words of a passer-by");
        _github.Threads["acme/widget#7"] = [Thread(false, Reply(2, "words of a passer-by", association!), Reply(3, "more of them", association!))];

        await _reviews.SweepAsync(Ct);

        said.ShouldBeEmpty();
        Row.FixThreadsSaid.ShouldBeEmpty();
    }

    [Fact]
    public async Task AReplyTheBriefAlreadyCarriedIsNotSaid()
    {
        var said = Said();
        _github.Threads["acme/widget#7"] = [Thread(false, Reply(2, "leave it as it is"))];
        await WorkingFixer();
        Fixers.ShouldHaveSingleItem().Brief.ShouldContain("leave it as it is");

        await _reviews.SweepAsync(Ct);

        said.ShouldBeEmpty();
    }

    [Fact]
    public async Task AResolutionWithNoReplyIsSaid()
    {
        var said = Said();
        await WorkingFixer();
        _github.Threads["acme/widget#7"] = [Thread(true)];

        await _reviews.SweepAsync(Ct);

        said.ShouldHaveSingleItem().Text.ShouldContain("resolved by grace");
        Row.FixThreadsSaid.ShouldNotBeNull().ShouldContain("resolved:T1");
    }

    [Fact]
    public async Task AReviewWithNoInlineFindingGetsNoThreadRead()
    {
        var said = Said();
        await WorkingFixer($"{Added()}:900 beyond the diff");
        Row.Findings.ShouldNotContain(f => f.Inline);
        var before = _github.ThreadReads;

        await _reviews.SweepAsync(Ct);

        _github.ThreadReads.ShouldBe(before);
        said.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFixerIsReadAtMostOncePerThreadReadEvery()
    {
        Said();
        await WorkingFixer();
        var before = _github.ThreadReads;

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);
        _github.ThreadReads.ShouldBe(before + 1);

        _clock.Advance(Every);
        await _reviews.SweepAsync(Ct);
        _github.ThreadReads.ShouldBe(before + 2);
    }

    [Fact]
    public async Task ARefusedDeliveryIsSaidAgainAtTheNextLook()
    {
        var said = new List<string>();
        var refuse = true;
        _reviews.ResumeFixer = (_, text, _) => { said.Add(text); return Task.FromResult<string?>(refuse ? "no such session" : null); };
        await WorkingFixer();
        _github.Threads["acme/widget#7"] = [Thread(false, Reply(2, "leave it as it is"))];

        await _reviews.SweepAsync(Ct);
        said.Count.ShouldBe(1);
        (Row.FixThreadsSaid ?? []).ShouldNotContain("comment:2");

        refuse = false;
        _clock.Advance(Every);
        await _reviews.SweepAsync(Ct);

        said.Count.ShouldBe(2);
        Row.FixThreadsSaid.ShouldNotBeNull().ShouldContain("comment:2");
    }
}
