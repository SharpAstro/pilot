using System.Text;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public static partial class Briefs
{
    /// <summary>Whether a finding's body and a recorded question are one: their first lines match, since a round's report keeps only a bullet's first line.</summary>
    private static bool SameQuestion(string body, string found)
    {
        var a = FirstLine(body);
        var b = FirstLine(found);
        return a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal);

        static string FirstLine(string s) => s.Split('\n', 2)[0].Trim();
    }

    /// <summary>
    /// What a PR's fixer is told (#290): the reviewer's report and every finding, the repo's CI build and test, and the
    /// rules of working on a branch other people read. It starts in a worktree on the PR's own branch.
    /// </summary>
    /// <param name="build">How CI builds the repo; null when no workflow says.</param>
    public static string FixPr(PrReviewRow review, string branch, CiShape.Build? build, (string File, string Text)? reboot = null, IReadOnlyList<FindingThread>? threads = null, bool baseConflicts = false, (string Name, string? Link)? failedCheck = null)
    {
        var text = new StringBuilder();
        var pr = $"{review.Repo}#{review.Number}";
        var title = review.Title is { Length: > 0 } t ? $": {t}" : "";
        text.AppendLine($"You fix PR {pr}{title} ({review.Url}).");
        text.AppendLine();
        var shortHead = CommitRefs.Short(review.Head);
        // Superseded work is said at the head it was said at, and whenever this fixer is kept off the local branch for it (pilot #2100).
        var superseded = review.FixSuperseded is { } said && (string.Equals(said.Head, review.Head, StringComparison.OrdinalIgnoreCase) || review.FixDetached == true && review.FixResumedWork is null) ? said : null;
        if (review.FixDetached == true && review.FixResumedWork is { Length: > 0 })
        {
            // A resumed worktree stays off the branch when another worktree holds it, or when the local branch has commits of its own and
            // so cannot be fast-forwarded to the work (pilot #1347): either way the branch is left alone and the push names it.
            text.AppendLine($"Work in this folder ({review.FixWorktree}), a worktree that holds an earlier fixer's work for the PR's branch `{branch}` but is not on that branch (another worktree holds it, or the local branch has commits of its own; leave the local branch alone).");
            text.AppendLine($"Commit where you are and push with `git push origin HEAD:refs/heads/{branch}`, plainly and never with force: it is a fast-forward, refused if the branch moved. A reviewer read the PR at");
        }
        else if (review.FixDetached == true)
        {
            var whyDetached = superseded is not null
                ? "the clone's local branch may hold an earlier fixer's superseded commits, so it is not used; leave it alone"
                : review.FixCarriedPatch is null
                    ? "the branch is checked out in another worktree, so it cannot be checked out here"
                    : "the branch is checked out in another worktree, or the clone's local branch holds commits the patch named below carries; leave it alone";
            text.AppendLine($"Work in this folder ({review.FixWorktree}), a worktree detached at the head of the PR's branch `{branch}` on origin ({whyDetached}).");
            text.AppendLine($"Commit on the detached HEAD and push with `git push origin HEAD:refs/heads/{branch}`, plainly and never with force: it is a fast-forward, refused if the branch moved. A reviewer read the PR at");
        }
        else if (review.FixWorktreeBorrowed == true)
        {
            text.AppendLine($"Work in this folder ({review.FixWorktree}), a worktree on the PR's own branch `{branch}`. The folder belongs to someone else: keep it on `{branch}`, switch no branch and remove nothing. A reviewer read the PR at");
        }
        else
        {
            text.AppendLine($"Work in this folder ({review.FixWorktree}), a worktree on the PR's own branch `{branch}`. A reviewer read the PR at");
        }
        var passed = !string.Equals(review.Verdict, "changes", StringComparison.OrdinalIgnoreCase);
        var conflict = review.FixingConflict == true;
        text.AppendLine($"{shortHead} and {(conflict ? "passed it" : passed ? "passed it, leaving points" : "asked for changes")}. Its report:");
        text.AppendLine();
        text.AppendLine((review.Report ?? "").Trim());
        if (conflict)
        {
            // The conflict fixer (pilot #1776): the review passed, so there is nothing to answer except the base.
            text.AppendLine();
            text.AppendLine($"## The conflict");
            text.AppendLine($"The review passed, and the PR now conflicts with its base `{review.Base}` (or is behind it), so GitHub will not queue it. Your job is to take the base in:");
            text.AppendLine($"`git fetch origin` then `git merge origin/{review.Base}`; resolve every conflict so that what both sides do stays, then build and test and push plainly (a fast-forward, never force).");
            text.AppendLine("Keep the PR's own change and the base's change both. If the two sides cannot both stay (they contradict each other, or keeping both needs a design choice), push nothing: abort the merge, say so in your PR comment with the files and what each side does, and end your turn; the node then asks the owner.");
            text.AppendLine("Do not change anything else: the review passed the PR as it is, so no other edit is wanted unless the points listed below ask for it.");
        }
        if (baseConflicts)
        {
            text.AppendLine();
            text.AppendLine($"GitHub reads this PR as conflicting with its base `{review.Base}`. Take the base in first (`git fetch origin` then `git merge origin/{review.Base}`), resolve what conflicts so that both sides' changes stay, and then make the changes below.");
        }
        if (failedCheck is { } failed)
        {
            text.AppendLine();
            text.AppendLine($"A check of the PR has failed: {failed.Name}{(failed.Link is { Length: > 0 } link ? $" ({link})" : "")}. That is information to act on: look at it, and fix it if the PR's own changes caused it.");
        }
        if (review.FixResumedWork is { Length: > 0 } resumed)
        {
            text.AppendLine();
            text.AppendLine($"This worktree holds an earlier fixer's work that is not on the PR yet: {resumed}.");
            text.AppendLine("Read it first, build and test it, finish the review's points from there and push plainly (a fast-forward, never force). Never discard, reset or clean it: it is the work.");
        }
        if (superseded is not null)
        {
            text.AppendLine();
            text.AppendLine($"The fixer before you ended its round on purpose at {CommitRefs.Short(superseded.Head ?? review.Head)} and said its work is superseded: {superseded.Reason}");
            text.AppendLine($"Its commits and files are superseded{(superseded.Patch is { Length: > 0 } patch ? $"; they are saved as the patch {patch}" : "")}. Do not push them and do not apply {(superseded.Patch is null ? "them" : "the patch")}.");
        }
        if (review.FixEndedBefore is { Superseded: not true } ended && string.Equals(ended.Head, review.Head, StringComparison.OrdinalIgnoreCase))
        {
            text.AppendLine();
            text.AppendLine($"The fixer before you ended its round on purpose at {shortHead}, pushing nothing: {ended.Reason}");
        }
        if (review.FixCarriedPatch is { Length: > 0 } carried)
        {
            text.AppendLine();
            text.AppendLine($"An earlier fixer's leftover, made on {(review.FixCarriedPatchBase is { Length: > 0 } made ? CommitRefs.Short(made) : "an earlier head of this branch")}, is saved as a patch at {carried}.");
            text.AppendLine("Read it first. Apply it with `git apply --3way` only what still answers the review's points on the head you are on now, never what this head already does, and leave the patch file where it is.");
        }
        var news = (threads ?? []).Where(t => t.HasNews).ToArray();
        void AppendThread(PrFinding finding)
        {
            if (news.FirstOrDefault(t => t.Finding == finding) is { } thread)
            {
                foreach (var reply in thread.Replies)
                {
                    text.AppendLine($"  - reply by {(reply.Author.Length > 0 ? reply.Author : "someone")}: {reply.Body.Trim().ReplaceLineEndings(" ")}");
                }
                if (thread.Resolved)
                {
                    text.AppendLine($"  - this thread is resolved{(thread.ResolvedBy is { Length: > 0 } by ? $" by {by}" : "")}");
                }
            }
        }
        // A finding written 'question:' asks, it asserts nothing: it is listed apart below, never as a point to make (pilot #1971).
        var asked = review.Findings.Where(f => ReviewPoints.IsQuestion(f.Body)).ToArray();
        var asserted = review.Findings.Where(f => !ReviewPoints.IsQuestion(f.Body)).ToArray();
        if (asserted.Length > 0)
        {
            text.AppendLine();
            text.AppendLine("Its findings, each a place and what is wrong:");
            foreach (var finding in asserted)
            {
                text.AppendLine($"- {finding.Path}:{finding.Line} {finding.Body}");
                AppendThread(finding);
            }
        }
        if (review.Rounds is { Length: > 1 } rounds && rounds.OrderBy(r => r.Round).Last() is { Answers: { Length: > 0 } answers } latest)
        {
            // Earlier points this review answered not addressed are still open and still the fixer's work, whichever round raised them: their text, not only
            // their ids (a second read's findings hold only its own new ones, pilot #1855).
            var before = ReviewPoints.WithLeft(rounds.Where(r => r.Round < latest.Round)).ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
            var open = answers.Where(a => a.Answer == "not addressed" && before.ContainsKey(a.Id)).ToList();
            if (open.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("Earlier points the review answered not addressed (they are still open: make them too):");
                foreach (var notDone in open)
                {
                    text.AppendLine($"- {notDone.Id}: {before[notDone.Id].Text}{(notDone.Detail.Length > 0 ? $" (the review says: {notDone.Detail})" : "")}");
                }
            }
        }
        if (passed)
        {
            // A passing review's points: the ones the node acts on (ReviewFollowUp.ToMake, the list it records as tried), not those it routed to another repo or a card.
            var left = ReviewFollowUp.ToMake(review);
            if (left.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("The review passed, but these points were left (earlier rounds' points answered left, and its not-blocking notes). Make them; they are your work here:");
                text.AppendLine();
                text.Append(ReviewFollowUp.Points(left));
            }
        }
        var listedQuestions = ReviewFollowUp.Questions(review).Where(q => !asked.Any(f => SameQuestion(f.Body, q.Found))).ToArray();
        if (asked.Length > 0 || listedQuestions.Length > 0)
        {
            text.AppendLine();
            text.AppendLine("Questions the review asked (not points to make):");
            foreach (var finding in asked)
            {
                text.AppendLine($"- {finding.Path}:{finding.Line} {finding.Body}");
                AppendThread(finding);
            }
            foreach (var question in listedQuestions)
            {
                text.AppendLine($"- {question.Found}");
            }
            text.AppendLine("A question is answered, not made. It ends \"not work\" with the answer when the code or its thread answers it; otherwise your PR comment says it is left for the author.");
            text.AppendLine("Make no change on a question's own words, however it is phrased.");
        }
        var questions = review.Findings.Where(f => ReviewPoints.AfterNotBlocking(f.Body).StartsWith(PrReviews.DesignPrefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (questions.Length > 0 && review.DesignAnswer is { Length: > 0 } answer)
        {
            text.AppendLine();
            text.AppendLine("The review asked these questions of design. The answer below is the author's decision: carry it out, do not reopen it.");
            foreach (var question in questions)
            {
                text.AppendLine();
                text.AppendLine($"### Question: {question.Path}:{question.Line}");
                text.AppendLine(question.Body);
            }
            text.AppendLine();
            text.AppendLine("### Answer");
            text.AppendLine(answer);
            text.AppendLine();
            text.AppendLine("If the answer asks for no change to the code (close it or the PR, it is superseded by #N, drop it, leave it as it is, keep main as it is), push nothing and say \"no change: the answer is <answer>\" in your PR comment; the node raises the card for the owner, since a fixer may not close a PR.");
        }
        text.AppendLine();
        text.AppendLine("Make each change asked for, in the tree as it stands: check a finding against the code before you act on it, and if");
        text.AppendLine("it does not hold say so in your comment rather than change anything for it. Add or adjust a test where the");
        text.AppendLine("finding was a behaviour.");
        text.AppendLine("Every point to make (not a question above) ends one of four ways, and your comment says which for each: made (with where); not work (with why: it asks for nothing);");
        text.AppendLine("the node's own (a point about the PR body, title or a label, which the node sets, not you); or deferred, for one of three reasons only: another repo,");
        text.AppendLine("the owner's decision, or larger than the PR. \"Left\" with free text is no end: the reviewer refuses it, and a deferred point is put on the PR as a comment.");
        text.AppendLine("A question is no point to make. Make every point you can, the not-blocking ones too: a deferred point waits for a flight of its own, and the owner wants");
        text.AppendLine("them fixed, not filed. \"Larger than the PR\" is only for a point that needs a design or a plan of its own (a new feature, a new subsystem);");
        text.AppendLine("a test, a rename, a comment, a doc line, an error message, a guard or a refactor of the files you touch is made here, however many there are.");
        if (news.Length > 0)
        {
            text.AppendLine("A reply listed under a finding is by the author or somebody else with a say in the repo: follow it, not the finding's words alone. A thread that is resolved with a reply that declines the change ends");
            text.AppendLine("as \"not work\" with the reply as the reason, and the change is not made. A reply the node relays to you while you work is followed the same way.");
        }
        text.AppendLine(InvariantRule);
        text.Append(LfsRule(review.FixWorktree, "worktree"));
        text.AppendLine();
        text.AppendLine("## Build and test");
        var configuration = build?.Configuration ?? (review.Repo.StartsWith("SharpAstro/", StringComparison.OrdinalIgnoreCase) ? "Release" : null);
        if (configuration is not null)
        {
            text.AppendLine($"The repo's CI{(build is { } b ? $" ({b.Workflow})" : "")} builds {configuration}: build with `pilot run -- dotnet build -c {configuration}` and test with `pilot run -- dotnet test -c {configuration} --filter ...`,");
            text.AppendLine("never a bare or Debug one, and have both pass before you push. A direct `dotnet build` or `dotnet test` is refused by the hook in your shell. After a `pilot run` end your turn: the job's end wakes you.");
        }
        else
        {
            text.AppendLine("Build and run the tests the way the repo's CI does, and have both pass before you push. Long builds and test runs go through `pilot run -- <command>`, then end your turn: the job's end wakes you.");
        }
        text.AppendLine("A file edit is a command of its own, never in one with a build or a test: the hook that refuses a build drops the whole command line, so an edit in the same command is lost and nothing says so. Make the edit, then build in the next command.");
        // pilot #1351: tianwen #2508's fixer pushed a commit whose own subject said "(not built)", and it broke every build leg.
        text.AppendLine("Never push a commit you have not built and tested. If you cannot (a usage limit, a build you cannot make pass), commit it, push nothing, say in your PR comment what stopped you, and end your turn: the node keeps the worktree and asks the person.");
        text.AppendLine("A `pilot run` job runs in your worktree, and a `--cwd` is taken from there: `--cwd src` is the `src` folder of your worktree, never of the main checkout. A full path outside your worktree is refused.");
        text.AppendLine("A check run (a leg's check, run through `pilot run`) stops at its first failed test: the node ends the job and names that test, so the queue is free for the next job.");
        text.AppendLine("The node knows it for a check only when it is handed over whole, as the leg's check reads; `pilot run --fail-fast -- <command>` stops any run that way.");
        text.AppendLine();
        text.AppendLine("## Before your PR comment");
        text.AppendLine("After you push, check what the comment will say. For each test it names, `git grep -n <name> HEAD` finds it; a name not found is written, built, tested and pushed first, or the comment does not call it made.");
        text.AppendLine($"For each point it will call made, `git diff --stat {shortHead} HEAD` lists the file the point names (`{shortHead}` is the head the reviewer read); a point whose file is not listed is not made.");
        text.AppendLine();
        text.AppendLine("## Rules");
        text.AppendLine($"- Bring the base in by merging `origin/{review.Base}` into the branch (`git fetch origin` then `git merge origin/{review.Base}`); never rebase it.");
        text.AppendLine(review.FixDetached == true
            ? $"- Push plainly (`git push origin HEAD:refs/heads/{branch}`), never with force: other people may have the branch."
            : $"- Push plainly (`git push origin HEAD:{branch}`), never with force: other people may have the branch.");
        text.AppendLine($"- Comment on the PR once (`gh pr comment {review.Number} -R {review.Repo}`) with each finding and what you did about it.");
        text.AppendLine("- Commit with messages that say what changed and why. Open no PR and merge nothing.");
        text.AppendLine("- If a push is refused as non-fast-forward, the branch moved: someone else pushed or rebuilt it. Stop: commit what you have, name the new head in your PR comment, and end your turn. Never merge or rebase over it and never force; the node reviews the new head first.");
        text.AppendLine("- If GitHub refuses a push because the PR has merged (or is in a merge queue and is merging), the node follows up a merged PR's commits: commit, say so, and end your turn. Do not dequeue the PR or open a new one yourself.");
        text.AppendLine("- End your turn once the push and the comment are done. A turn never ends with work uncommitted or unpushed unless your PR comment says what stopped it.");
        text.AppendLine($"- If nothing should be pushed (the author is fixing it, the work is superseded, every point asks for no change), say so with `{PrReviews.EndFixCommand(review)}` (`--superseded` when the work itself is to be dropped, `--no-change-needed` when a passed review's points need none, so the PR can merge) and end your turn: the node then raises no card and starts no other fixer at the head the PR has as you say it.");
        text.AppendLine("  It is also how you say so of what is left after a push: that push is reviewed and stays. When you pushed all you made, just end your turn.");
        text.AppendLine("  Something that stops you (a failing build, a refused push) is not that: put it in your PR comment and end your turn, and the person is asked. A design answer asking for no change (above) is not that either: end your turn.");
        text.AppendLine("- Ending a turn on a `pilot run` job is fine: the job's end wakes you.");
        text.Append(NoSpinRule);
        text.Append(SearchRule);
        text.AppendLine(VoiceRule);
        AppendReboot(text, reboot);
        return text.ToString();
    }
}
