using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1441 item 3: a ready-to-merge card carried the re-review's whole Earlier points table (13 rows on c32503, under a title about checks
/// running), and it stayed as the card turned to "checks are running". The card keeps the verdict and the findings, and says the answered
/// points as one line.
/// </summary>
public sealed class ReadyCardAnswersTests
{
    private const string Report = """
        Verdict: pass. The fetch is said now, and the test covers both answers.

        ## Earlier points

        | Point | Answer | Where |
        |---|---|---|
        | PIL892:R1.1 | addressed | Planes.cs:40 |
        | PIL892:R1.2 | addressed | PlaneBaseFetchTests.cs:12 |
        | PIL892:R1.3 | not work | a question |

        ## Not blocking

        - The log line could name the remote.
        """;

    [Fact]
    public void TheEarlierPointsSectionIsOneLineAndTheRestStays()
    {
        var text = ReviewPoints.WithoutAnswers(Report);

        text.ShouldContain("Verdict: pass. The fetch is said now");
        text.ShouldContain("## Not blocking");
        text.ShouldContain("- The log line could name the remote.");
        text.ShouldNotContain("PIL892:R1.1");
        text.ShouldNotContain("| Point |");
        text.ShouldContain("Earlier points: 3 answered, left out of this card.");
    }

    [Fact]
    public void AReportWithNoEarlierPointsIsUnchanged()
    {
        const string plain = "Verdict: pass.\n\n## Not blocking\n\n- A note.";

        ReviewPoints.WithoutAnswers(plain).ShouldBe(plain);
    }

    [Fact]
    public void TheSectionAtTheEndRunsToTheEnd()
    {
        var text = ReviewPoints.WithoutAnswers("Verdict: pass.\n\n### Earlier points (round 2)\n\n| Point | Answer |\n|---|---|\n| R1.1 | addressed |\n| R1.2 | addressed |");

        text.ShouldBe("Verdict: pass.\nEarlier points: 2 answered, left out of this card.");
    }
}
