using System.Text;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public static partial class Briefs
{
    /// <param name="plan">The depth the node chose (#74); null reviews at standard depth, said no more than that.</param>
    /// <param name="again">The last round and what changed since its head: a re-review reads only that range; null reads the whole diff.</param>
    public static string Review(FlightRow flight, IReadOnlyList<LegRow> legs, PlaneState plane, string run, ReviewPlan? plan = null, string? machine = null, ReReview? again = null, string? pilotMd = null, DesignRef? design = null, (string File, string Text)? reboot = null)
    {
        var depth = plan?.Depth ?? ReviewDepth.Standard;
        var text = new StringBuilder();
        var title = flight.Title is { Length: > 0 } t ? $": {t}" : "";
        text.AppendLine($"You review flight {flight.Code} ({flight.Repo} {flight.Item.Display}{title}) before it is offered for merging.");
        text.AppendLine();
        text.AppendLine($"Work in this folder, the flight's plane ({flight.Worktree}), on its branch `{flight.Branch}`, against `{flight.Base}`.");
        if (again is null)
        {
            text.AppendLine($"Read the whole diff (`git diff {plane.Against(flight.Base)}...HEAD`), and rerun what proves each leg's Done-when. Do not edit,");
        }
        else
        {
            text.AppendLine($"This is round {again.Last.Round + 1}: round {again.Last.Round} read {(again.Last.Head is { Length: > 0 } h ? $"`{h}`" : "an earlier head")} and said {again.Last.Verdict.ToString().ToLowerInvariant()}.");
            text.AppendLine($"Read only what changed since: `git diff {again.Last.Head}..HEAD`, not the whole PR. The first review was the thorough one; this round");
            text.AppendLine("answers its list. First settle every earlier point below (see \"Earlier points\"), then read the changed lines for bugs they bring,");
            text.AppendLine("and rerun what proves each leg's Done-when. Do not edit,");
        }
        text.AppendLine("commit, push or merge anything: you judge the work as it stands, and a redo of the leg (a go-around) makes any change.");
        text.Append(BranchHistoryRule);
        text.Append(NoSpinRule);
        text.Append(SearchRule);
        text.Append(CommandShapeRule);
        text.Append(NamingRule(machine, flight.Code.ToLowerInvariant()));
        text.Append(LfsRule(flight.Worktree));
        text.Append(BaseRulesRule(plane.Against(flight.Base), flight.RepoPath));
        text.Append(PilotMdSection(pilotMd));
        text.Append(DesignVersion(flight, DesignRole.Reviewer, design));
        var reading = Trackers.Reading(flight.Tracker);
        if (reading.Reminder(flight.Item) is { } item)
        {
            text.AppendLine(item);
        }
        if (reading.Voices is { } voices)
        {
            text.AppendLine($"Where you read the {reading.Noun} ({reading.Read(flight.Issue)}){(flight.PullRequest is { } number ? $" or the PR's discussion ({RepoVoices.ReadPr(null, number)})" : "")}: {voices}");
        }
        // The controller's rule of 20 Oct is the standard depth: one session's reading, very light on subagents. The node
        // picks a lighter or deeper one from usage headroom, priority and the diff (#74), and says which, and why.
        if (plan is not null)
        {
            text.AppendLine();
            text.AppendLine($"Depth: {depth.ToString().ToLowerInvariant()} ({plan.Why}).");
        }
        switch (depth)
        {
            case ReviewDepth.Light:
                text.AppendLine("Review lightly: one pass, no subagents. Read the diff, rerun only the checks that prove each Done-when, and");
                text.AppendLine("go no further; the account's usage is high and this review must not spend what is left.");
                break;
            case ReviewDepth.Deep:
                text.AppendLine($"Review deeply: this diff is large and there is headroom. Read it all yourself first, then you may start up to {ReviewPlan.MaxSubagents}");
                text.AppendLine("subagents, each on one focused question (a claim a leg's report makes, or a risky part of the diff) to check");
                text.AppendLine("against the tree. Give each its question and the files to read, not the whole review; you weigh what they find");
                text.AppendLine("and give the verdict yourself.");
                break;
            default:
                text.AppendLine("Do the review yourself, in this session: no subagents, or one at most for a single narrow question. Fanning");
                text.AppendLine("out reviewers costs many times the tokens and is not what this review is for.");
                break;
        }
        text.AppendLine();
        text.AppendLine("Legs, each done:");
        foreach (var leg in legs.OrderBy(l => l.Order))
        {
            text.AppendLine($"- {leg.Name}: {leg.Goal} Done when: {leg.DoneWhen}{(leg.Check is { Length: > 0 } c ? $" (check: `{c}`)" : "")}");
            if (leg.Report is { Length: > 0 } report)
            {
                text.AppendLine($"  Its finish report now: {report.Split('\n')[0].TrimEnd('\r')}");
            }
        }
        // pilot #1235: PIL1229's review blocked three rounds on a body sentence its worker had already corrected in the leg's report.
        text.AppendLine("The PR body's line for each leg is that leg's finish report, as above: the node's record, which it writes into the body on every push. Judge a");
        text.AppendLine("claim against the report and the body alike. A body that lags the report is the node's lag (answer it `node's own`), not the worker's point.");
        if (again is not null)
        {
            text.AppendLine();
            AppendEarlierPoints(text, again.Rounds);
            if (again.Range.Commits.Trim().Length > 0)
            {
                text.AppendLine();
                text.AppendLine("Commits since:");
                text.AppendLine(again.Range.Commits.Trim());
            }
            if (again.Range.DiffStat.Trim().Length > 0)
            {
                text.AppendLine();
                text.AppendLine("Files changed since:");
                text.AppendLine(again.Range.DiffStat.Trim());
            }
        }
        else
        {
            if (plane.Commits.Trim().Length > 0)
            {
                text.AppendLine();
                text.AppendLine("Commits:");
                text.AppendLine(plane.Commits.Trim());
            }
            if (plane.DiffStat.Trim().Length > 0)
            {
                text.AppendLine();
                text.AppendLine("Files:");
                text.AppendLine(plane.DiffStat.Trim());
            }
        }
        text.AppendLine();
        // TIA1814's reviewers ran tianwen's whole suite themselves (10,127 tests, 40 minutes on a busy machine) while CI had it
        // green, filled their context waiting and reading, and stopped without a verdict three times (2026-10-26).
        text.AppendLine("When `gh pr checks` answers with GitHub's rate limit, read CI over REST, outside the GraphQL bucket: `gh api repos/{owner}/{repo}/commits/<head>/check-runs`");
        text.AppendLine("(each run's name, conclusion and html_url) and `gh api repos/{owner}/{repo}/actions/jobs/<id>/logs` for a failed job's log. A review never passes");
        text.AppendLine("or asks for changes on CI it did not read: CI you could not read is said in the verdict.");
        text.AppendLine("Do not run the whole test suite: the full suite is CI's, and `gh pr checks` says how it went (pilot #752). Your own run is");
        text.AppendLine("the Release build, the tests the flight added or changed, and `Category=Invariant`; rerun the legs' checks only where they");
        text.AppendLine($"say more than that. Each goes through `{run} run -- <command>` so the node holds the job and wakes you with its end.");
        text.AppendLine("A check run stops at its first failed test (the node ends the job and names that test), so the queue is free for the next job.");
        text.AppendLine($"The node knows it for a check only when it is handed over whole, as the leg's check reads; `{run} run --fail-fast -- <command>`");
        text.AppendLine("stops any run that way, a check split into its commands too.");
        text.AppendLine(JobShellRule);
        text.AppendLine();
        text.AppendLine("Look for: a Done-when that does not hold, bugs and regressions, tests that do not test what they say, and");
        text.AppendLine("anything the issue asked for that is missing. Style alone is no reason for changes.");
        text.AppendLine();
        text.AppendLine("Sort every finding under one of two headings. `## Blocking`: what must change before the merge (a Done-when that does");
        text.AppendLine("not hold, a bug, a regression, a test that proves nothing, something the issue asked for that is missing). `## Not blocking`:");
        text.AppendLine("nits and suggestions (naming, style, a comment, a small tidy-up), which a review-notes round makes in this PR. Findings that are all not blocking are a");
        text.AppendLine("pass with notes: the node plans a review-notes leg that makes the small ones in this PR.");
        text.AppendLine(CiStatusRule);
        if (again is null)
        {
            text.AppendLine();
            text.AppendLine("This is the first review, and the thorough one: read the whole diff and raise everything you find now. Later rounds only answer");
            text.AppendLine("your list point by point and read the lines the fix round changed, so what you leave out here is not looked for again.");
        }
        else
        {
            AppendAnswerTable(text, again);
        }
        text.AppendLine(SelfTriggeringCiRule);
        if (flight.HumanVerification)
        {
            text.AppendLine();
            text.AppendLine("This flight's issue carries the `pilot: human verification` label. A check only a person can make (it cannot be settled by a");
            text.AppendLine("test or a CPU-rendered capture: hardware, a live window, how it feels) goes under a third heading, `## Human verification`,");
            text.AppendLine("one list item each. The item's first line is a short title; under it, a `Do:` line (exactly what to do) and a `Done when:`");
            text.AppendLine("line (what to look for). Carry over such checks the legs' reports name. The node files each item as an issue for the");
            text.AppendLine("controller. They never block: do not put them under `## Blocking`, and they do not change your verdict.");
        }
        text.AppendLine(AttachmentRule(run));
        text.AppendLine(OtherRepoRule(run));
        text.AppendLine(ReportRule(run));
        text.AppendLine(VoiceRule);
        text.AppendLine();
        text.AppendLine("## Your verdict");
        text.AppendLine($"- Ready: `{run} review pass \"<what you checked, in a line or two>\"`. With only not blocking findings, still `pass`, and");
        text.AppendLine("  put them under `## Not blocking` in the report: a pass with notes.");
        text.AppendLine($"- Not ready: `{run} review changes \"<each change asked for, concretely>\"`, with at least one finding under `## Blocking`; `changes`");
        text.AppendLine("  without one is refused. A fresh worker is told the report as is.");
        // PIL383: the flight's page draws the report as Markdown, as the transcript does; PIL294's #357 report was one run of
        // "1) … 2) …" with every name bare, and read as a wall.
        text.AppendLine("Write the report (`changes`, and `pass` where it has findings) as Markdown: one list item per finding, each starting");
        text.AppendLine("with a short first line that says what is wrong, then the detail on the lines under it. Put every code name, path");
        text.AppendLine("(`path/to/File.cs:42`) and command in backticks. The page shows the first lines of each finding and the rest on");
        text.AppendLine("\"Show all\", so the first line has to stand on its own.");
        // A backtick inside double quotes is a command substitution in Bash and the escape character in PowerShell: the code names
        // the report is asked to carry would vanish, or run. A quoted here-string passes the text as it is.
        text.AppendLine("Pass the Markdown report intact, backticks and all: in Bash a quoted heredoc, `review changes \"$(cat <<'EOF'` then the");
        text.AppendLine("report and `EOF` and `)\"` on lines of their own; in PowerShell a single-quoted here-string, `@'` and `'@` on lines of");
        text.AppendLine("their own around the report. Never put it between plain double quotes, where a backtick runs or escapes.");
        text.AppendLine("Then end your turn with the same verdict.");
        AppendReboot(text, reboot);
        return text.ToString();
    }

    /// <summary>Every point of every earlier round, numbered, as a flight's and a PR's re-review brief both list them.</summary>
    internal static void AppendEarlierPoints(StringBuilder text, IReadOnlyList<ReviewRound> rounds, bool secondRead = false)
    {
        var points = ReviewPoints.ToAnswer(rounds, secondRead);
        var lastRound = rounds.Count == 0 ? 0 : rounds.Max(r => r.Round);
        var left = ReviewPoints.LeftPoints(rounds);
        text.AppendLine($"Earlier points, every one of every round ({rounds.Count}), blocking and not blocking:");
        foreach (var round in rounds.OrderBy(r => r.Round))
        {
            var mine = points.Where(p => p.Round == round.Round).ToList();
            text.AppendLine($"Round {round.Round} ({round.Verdict.ToString().ToLowerInvariant()}){(mine.Count == 0 ? ", no points:" : ":")}");
            if (mine.Count == 0 && !(secondRead && round.Round == lastRound))
            {
                text.AppendLine(round.Findings.Trim());
            }
            foreach (var p in mine)
            {
                var kind = ReviewPoints.IsQuestion(p.Text) ? "question, " : "";
                text.AppendLine($"- {p.Id} ({kind}{(p.Blocking ? "blocking" : "not blocking")}): {p.Text}");
            }
            foreach (var p in left.Where(p => p.Round == round.Round))
            {
                text.AppendLine($"- {p.Id} (left for the follow-up, not blocking): {p.Text}");
            }
        }
    }

    /// <summary>CI that is pending or running is a status the node waits on, never a finding (#1699).</summary>
    internal const string CiStatusRule = "CI that is pending, queued or still running is a status, never a finding: the node's CI gate waits on it before the merge. Read CI's result when it is there; if it is not, say so in the verdict's summary line, never under `## Blocking` or `## Not blocking` (a note that only says CI had not finished is dropped by the node).";

    internal static void AppendAnswerTable(StringBuilder text, ReReview again, string what = "flight")
    {
        var first = ReviewPoints.Number(again.Rounds).FirstOrDefault()?.Id ?? "R1.1";
        // A PR no flight owns files no follow-up issue (its points are made by a fixer or go on the PR); a flight's re-review keeps the filing.
        var ownsPr = what == "PR";
        text.AppendLine();
        text.AppendLine($"This is a re-review, and its one job is the list above. The report opens with `## {ReviewPoints.AnswerHeading}`: a table with one row for every");
        text.AppendLine("point, none left out, columns `Point | Answer | Where or reason`, e.g. `| " + first + " | addressed | src/Foo.cs:42 |`. Every point ends one of four ways (pilot #1226), each answer being one of:");
        text.AppendLine("- `addressed`: fixed, with where (`file:line`, or the commit). Check it by reading the code or running it; the fixer's word is not a check.");
        text.AppendLine("- `not work: <why>`: the point asks for nothing to be done (a question, praise, a restatement, text that is fine as it is). It is settled and files nothing.");
        text.AppendLine($"- `node's own`: the {what}'s PR body, title or label. The node sets those, not a fixer; it is settled and files nothing.");
        text.AppendLine($"- `deferred: another repo`, `deferred: owner decision` or `deferred: larger than the {what}`: the only three reasons a point may wait.");
        text.AppendLine(ownsPr
            ? $"  A point deferred to another repo gets an issue there and an owner decision becomes a card; one deferred as larger than the {what} is put on the PR as one comment, no issue is filed for it."
            : $"  Every deferred point goes into one follow-up issue for the {what}, which the node files from your table.");
        text.AppendLine("  A bare `left` (and any other free-text answer) is no end and is refused.");
        text.AppendLine($"  `deferred: larger than the {what}` holds only for a point that needs a design or a plan of its own. A fixer that deferred a test, a rename, a comment,");
        text.AppendLine("  a doc line, a guard or a refactor of the files it touched as larger has not addressed it: answer it `not addressed`, so the next round makes it.");
        text.AppendLine("- `not addressed`: no fix and no reason. This blocks the merge.");
        if (ReviewPoints.ToAnswer(again.Rounds, false).Any(p => ReviewPoints.IsQuestion(p.Text)))
        {
            text.AppendLine("A point marked (question, ...) asked and asserted nothing: it ends `not work: a question` with the answer the code, its thread or the author gave, never `addressed` because the code changed after it (pilot #1971).");
        }
        text.AppendLine("\"Still open\", \"unchanged\", \"for later\" and \"to do\" with no reason are refused: a point is settled or it blocks. A point you do not");
        text.AppendLine("mention is refused too, by name.");
        if (ReviewPoints.LeftPoints(again.Rounds).Count > 0)
        {
            text.AppendLine("An `L` point was left for the follow-up by an earlier round and ends as any point does. `not addressed` keeps it in the follow-up and blocks nothing;");
            text.AppendLine("to make one block, restate it under `## Blocking` with its key.");
        }
        if (!ownsPr)
        {
            // A flight's re-review judges two things only (pilot #1699): each earlier point, and whether the round's own diff has a bug.
            text.AppendLine($"A re-review judges two things only: each earlier point above, and whether the lines changed since `{again.Last.Head}` have a bug. The new findings: a fault in those lines blocks, under `## Blocking`.");
            text.AppendLine($"A new finding in text the fix round did not touch is raised only when it must block: start it with `{ReviewPoints.MustBlockMarker} <kind>`, the kind being one of");
            text.AppendLine($"{string.Join(", ", ReviewPoints.MustBlockKinds)}. A new not-blocking nit (style, wrapping, a blank line, a looser assertion) is not raised: it belonged in round 1, and if it matters it is blocking.");
            text.AppendLine("Anything raised under `## Not blocking` in a re-review is recorded and holds nothing: no note, no review-notes leg, no later round. CI that is pending or running is never a finding.");
            text.AppendLine("A finding that needs a design or a plan of its own goes under `## Blocking` without the prefix, then give `changes`, and the node takes the round as a pass and files it as the follow-up issue.");
            return;
        }
        // A PR's reviewer gives findings as --finding arguments, not under headings, so a finding says in its own words that it is not blocking (pilot #2112).
        text.AppendLine($"Then the new findings. A fault in the lines changed since `{again.Last.Head}` blocks as always. A new finding in text the fix round");
        text.AppendLine($"did not touch blocks only when it must: start it with `{ReviewPoints.MustBlockMarker} <kind>`, the kind being one of");
        text.AppendLine($"{string.Join(", ", ReviewPoints.MustBlockKinds)}. Any other finding in untouched text is a note: start it with `{ReviewPoints.NotBlockingPrefix}`.");
        text.AppendLine("A finding that needs a design or a plan of its own takes the prefix too, unless it must block: the node takes no round of a PR");
        text.AppendLine("as a pass for one, and a finding without the prefix under `changes` is the fixer's to make. A choice for the author starts `design:` (below).");
    }
}
