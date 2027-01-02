using System.Text;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public static partial class Briefs
{
    /// <summary>
    /// What a PR's reviewer is told (#113): the flight reviewer's brief for a PR with no legs and no Done-when, so the PR's
    /// own description and the tree say what it claims. It reads and runs, changes nothing and posts nothing; its verdict
    /// goes to the node, whose card carries it to the controller.
    /// </summary>
    /// <param name="earlier">The rounds the PR's earlier reviews gave (pilot #1107); a re-review lists their points and answers them first.</param>
    /// <param name="login">The gh login a review goes out under, when gh said it: on that login's own PR, only a comment.</param>
    public static string ReviewPr(PrReviewRow review, PlaneState plane, string? login, string run, string? machine = null, IReadOnlyList<ReviewRound>? earlier = null, (string File, string Text)? reboot = null)
    {
        var text = new StringBuilder();
        var pr = $"{review.Repo}#{review.Number}";
        var title = review.Title is { Length: > 0 } t ? $": {t}" : "";
        var by = review.Author is { Length: > 0 } a ? $", by {a}" : "";
        text.AppendLine($"You review PR {pr}{title}{by} ({review.Url}).");
        text.AppendLine();
        text.AppendLine($"Work in this folder ({review.Worktree}), a worktree pinned at the PR's head {CommitRefs.Short(review.Head)}");
        text.AppendLine($"(detached), against `origin/{review.Base}`. Read the PR's description and its discussion first");
        text.AppendLine($"({RepoVoices.ReadPr(review.Repo, review.Number)}), then the whole diff (`git diff {plane.Against($"origin/{review.Base}")}...HEAD`).");
        text.AppendLine($"Of the PR's discussion and its issue: {RepoVoices.Rule}");
        text.AppendLine("Check each claim, the description's and the code's, against the tree as it stands here, not against the diff");
        text.AppendLine("alone: open the files around a change, follow its callers, and run what proves or disproves it where you can.");
        text.AppendLine("Do not edit, commit, push or merge anything, and post nothing to GitHub (no review, no comment): the controller");
        text.AppendLine("reads your verdict and posts it.");
        text.AppendLine("A `pilot run` job runs in your worktree, and a `--cwd` is taken from there: `--cwd src` is the `src` folder of your worktree, never of the main checkout. A full path outside your worktree is refused.");
        text.Append(BranchHistoryRule);
        text.Append(NoSpinRule);
        text.Append(SearchRule);
        text.Append(CommandShapeRule);
        text.Append(NamingRule(machine, $"review-{review.Number}"));
        text.Append(LfsRule(review.Worktree, "worktree"));
        text.Append(BaseRulesRule(plane.Against($"origin/{review.Base}"), review.ClonePath));
        // As for a flight's review (20 Oct): one session's reading, very light on subagents; its depth follows #74 later.
        text.AppendLine("Do the review yourself, in this session: no subagents, or one at most for a single narrow question. Fanning");
        text.AppendLine("out reviewers costs many times the tokens and is not what this review is for.");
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
        var secondRead = review.DesignReads == 2 && earlier is { Count: > 0 };
        if (secondRead && earlier is not null)
        {
            AppendSecondRead(text, earlier);
        }
        if (earlier is { Count: > 0 } && ReviewPoints.ToAnswer(earlier, secondRead).Count > 0)
        {
            // A re-review after a fixer's push answers the list first (pilot #1107), as a flight's does.
            text.AppendLine();
            AppendEarlierPoints(text, earlier, secondRead);
            if (!secondRead && earlier.Any(r => string.Equals(r.Head, review.Head, StringComparison.OrdinalIgnoreCase)))
            {
                text.AppendLine($"The head has not moved since an earlier round read it ({CommitRefs.Short(review.Head)}): each point keeps its blocking or not-blocking call. Answer an open point in the table");
                text.AppendLine($"and do not file it again; the node refuses a blocking finding on the line of an earlier not-blocking one, unless it starts with `{ReviewPoints.MustBlockMarker}`.");
            }
            AppendAnswerTable(text, new ReReview(earlier.OrderBy(r => r.Round).Last(), new PlaneState("", "")) { Rounds = earlier }, "PR");
            text.AppendLine($"Here the report is the summary argument of `{run} review`: put the `## {ReviewPoints.AnswerHeading}` table at its start, and the new findings");
            text.AppendLine("as `--finding` arguments as usual, with a `path:line` in each. The node refuses the verdict, and asks you again, while a point has no row.");
        }
        text.AppendLine();
        text.AppendLine("Look for: bugs and regressions, a claim the code does not bear out, tests that do not test what they say, and");
        text.AppendLine("anything the PR says it does that is missing. Style alone is no finding.");
        text.AppendLine(SelfTriggeringCiRule);
        text.AppendLine("Never assert a defect you cannot prove from the tree: one you suspect and cannot show is a finding that");
        text.AppendLine($"starts with `{ReviewPoints.QuestionPrefix}`. A question goes to the author in its thread and starts no fixer; a `design:` finding is the controller's. Each finding names its file and line in the PR's head (`path/to/File.cs:42`), what is wrong");
        text.AppendLine("and how you know.");
        text.AppendLine();
        text.AppendLine("## Your verdict");
        text.AppendLine($"`{run} review <verdict> \"<a summary in a line or two, and any finding on no line>\" --finding \"<path:line> <what is wrong>\"`");
        text.AppendLine("from this folder, with one `--finding` for each finding on a line (its path from the repo's root). The controller");
        text.AppendLine("posts it as one review: each finding whose line is in the diff an inline comment there, the rest in its body, so");
        text.AppendLine("write each as the comment the author will read. The verdict is one of:");
        text.AppendLine("- `approve`: it is right as it is (questions and nits may still go with it).");
        text.AppendLine("- `changes`: a finding you can prove must be fixed before it merges.");
        text.AppendLine("- `comment`: neither: questions, or findings that should not hold it up.");
        text.AppendLine($"Start a finding that need not be fixed before the merge with `{ReviewPoints.NotBlockingPrefix}`. It keeps its number, is answered in the next review,");
        text.AppendLine("and does not hold the fix loop.");
        text.AppendLine($"With `changes`, add `{Verbs.AuthorFixingFlag} \"<what they said>\"` when the PR's author has said, in the PR's discussion or to you, that they are making");
        text.AppendLine("the changes at this head: no session is then started to make them. Never on a guess, such as from a branch or a worktree you see.");
        text.AppendLine("A `changes` verdict on the owner's PR starts a session that makes the changes. Start a finding with `design:` when it is");
        text.AppendLine("a question of design or direction (a choice for the author, not a defect to fix): such a finding goes to the");
        text.AppendLine("controller and starts no fixer. Write it on one line as `design: <the question> Option: <choice> => <what follows>`,");
        text.AppendLine("with 2 to 4 concrete options (each `Option: <choice> => <consequence in a line>`) and `Option*:` for the one you recommend.");
        text.AppendLine("End each option with `misses: <the criteria it fails, or none>`. The criteria are the PR's issue acceptance criteria, the PR's");
        text.AppendLine("description and the repo docs the PR touches (README, CLAUDE.md, PILOT.md, a doc the diff edits). Check each option against them");
        text.AppendLine("before you write it: name the criterion it fails in words the author can look up (the AC, the sentence of the doc), never a");
        text.AppendLine("vague \"worse\". The node takes the one option that misses none, records the decision and posts it on the PR. When no option misses none, or two or more miss none and differ in what the owner gets,");
        text.AppendLine("a second reviewer reads the question once more, and the controller is rung only if it is still open after that read. So prefer the");
        text.AppendLine("option that makes the code obey a documented rule over the one that rewords the rule, and write `misses: none` on no option");
        text.AppendLine("when the question would change the criteria themselves (a different AC, a rewritten doc): that is the controller's to decide.");
        text.AppendLine("Example: `design: Which ladder does the fallback follow? Option*: follow the documented ladder => the code changes, the doc stays");
        text.AppendLine("misses: none Option: reword the doc to match the code => the ladder changes misses: the AC that the code follows the documented ladder`.");
        var own = login is { Length: > 0 } && string.Equals(login, review.Author, StringComparison.OrdinalIgnoreCase);
        if (own)
        {
            text.AppendLine($"This PR is {login}'s own, and the review goes out as {login}: GitHub posts it as a comment, but give your real");
            text.AppendLine("verdict all the same: the PR's status and label say it.");
        }
        text.AppendLine("Give it once. Then end your turn with the same verdict.");
        text.AppendLine(AttachmentRule(run));
        text.AppendLine(VoiceRule);
        AppendReboot(text, reboot);
        return text.ToString();
    }

    /// <summary>
    /// The second read of a design question (pilot #1855): the first read left a question the criteria did not settle, and this reviewer's job is to settle it
    /// before the owner is rung. It lists each open question with its options and what each misses, and says how to settle it, never by inventing an option.
    /// </summary>
    private static void AppendSecondRead(StringBuilder text, IReadOnlyList<ReviewRound> rounds)
    {
        var questions = ReviewPoints.OpenQuestions(rounds);
        text.AppendLine();
        text.AppendLine("## This is a second read: settle the open design question");
        text.AppendLine("An earlier review of this PR asked the question(s) of design below and found no single option that reaches the criteria, so it did not decide them.");
        text.AppendLine("Your job is to settle each one so the owner need not be rung. For each question:");
        text.AppendLine($"- Check each option's misses against {DesignQuestion.Criteria}: the PR's issue (read the way the PR is, above), the PR's description, the repo's docs, CLAUDE.md and PILOT.md.");
        text.AppendLine("- Look for a documented rule, or an answer in the PR's conversation (comments and reviews) by somebody with a say in the repo, that settles it, and offer a better option than those listed if there is one.");
        text.AppendLine("- Settled: write the design finding again, with exactly one option and `misses: none`. The node then takes it, records and posts the decision and starts the fixer.");
        text.AppendLine("- No longer a question (the criteria or the code already answer it, or it was never one): leave it out, and say why in the summary line.");
        text.AppendLine("- Still the owner's to decide: write the design finding again, saying in it what only the owner can decide. The node then rings the owner once.");
        text.AppendLine("Never invent an option that reaches the criteria just to avoid the ring: a question that only the owner can answer stays a question.");
        text.AppendLine("The questions, each as the earlier review wrote it:");
        foreach (var question in questions)
        {
            var parsed = PrFinding.Parse(question.Text) is { } finding ? DesignQuestion.Parse(finding) : null;
            text.AppendLine($"- {question.Text}");
            if (parsed is null)
            {
                continue;
            }
            foreach (var option in parsed.Options)
            {
                text.AppendLine($"    - option: {option.Text}{(option.Consequence.Length > 0 ? $" => {option.Consequence}" : "")}; misses: {option.Misses ?? "not said"}");
            }
        }
        text.AppendLine("These questions are not points to answer in the table below. Its other points stand at the same head as before and are answered as usual.");
    }
}
