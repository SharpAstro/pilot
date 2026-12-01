using Pilot.Contracts;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The jobs a stop of a session named by its row id must reach: a copy's job as well (pilot #1564).</summary>
public sealed class SessionJobsTests
{
    private static SessionRow Row(string id, string sessionId) => new()
    {
        Id = id, SessionId = sessionId, Name = "du1-tia1-one", Kind = SessionKind.Background, Cwd = "/r", Role = SessionRole.Worker,
        ContextTokens = 0, ContextWindow = 1, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UnixEpoch,
    };

    [Fact]
    public void ARowResumedAsACopyGivesTheCopysJobThenItsOwnId() =>
        SessionJobs.ToStop([Row("3ae0b115", "541a1a11-0000-4000-8000-000000000000")], "3ae0b115").ShouldBe(["541a1a11", "3ae0b115"]);

    [Fact]
    public void ARowWhoseSessionIdStartsWithItsIdGivesTheIdOnly() =>
        SessionJobs.ToStop([Row("3ae0b115", "3ae0b115-0000-4000-8000-000000000000")], "3ae0b115").ShouldBe(["3ae0b115"]);

    [Fact]
    public void AnIdNoRowKnowsGivesItself() =>
        SessionJobs.ToStop([Row("3ae0b115", "541a1a11-0000")], "zzzz9999").ShouldBe(["zzzz9999"]);

    [Fact]
    public void ACurrentJobIsTheRowIdForAShortSessionIdAndTheFirstEightCharactersOtherwise()
    {
        SessionJobs.CurrentJobOf(Row("s1", "s1")).ShouldBe("s1");
        SessionJobs.CurrentJobOf(Row("3ae0b115", "541a1a11-0000")).ShouldBe("541a1a11");
    }
}
