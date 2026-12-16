---
name: flight-watch
description: "Watch this machine's pilot node as its controller: unblock flights that are stuck, clear cards that went stale, and fix the flight system itself by hand PR when it is the cause, instead of filing a flight for it. Use when the user says flight watch, watch the flights, unblock the flights or mind the node, or runs /loop /flight-watch. Installed by pilot (pilot-node setup, setting user-skills)."
---

# flight-watch: keep this node's flights moving, and fix what stops them

This is the person's own session watching the node, not a session the node started. So the merge guard lets it queue a
hand PR, and a command only the person may give takes its `why` (say whose brief it acts on).

## How it runs

- One invocation is one sweep. A standing watch runs as `/loop /flight-watch` with no interval: each sweep ends with a
  wake-up matched to what is in the air, and the session sleeps in between. A goal-style Stop hook would instead keep the
  session busy with nothing to do, spending the same account the flights fly on.
- Invoked on its own when the user asked for a watch (not a single look), start the loop skill with `/flight-watch` as its
  prompt and make the first sweep there.
- Pace: about 10 minutes while a leg, a review or a merge is close to something you will act on; 20 to 30 minutes when
  everything waits on a hold or on the person. Never a `while true` script: a watch script has a deadline (#870).

## A sweep, cheapest first

1. `pilot status` (mcp `status`): each flight's place (flying, in review, at the gate, layover, circling, on hold) with what it waits for, a `waiting (n): <reason>` list of the flights admission holds, the 5-hour and 7-day lines, the hold, and the live
   sessions. `pilot sessions` adds those ended in the last 24 hours; its `--all` is every session the node ever had
   (thousands of rows), so read that only through a grep.
2. `pilot cards`: every open card.
3. `pilot jobs`: a job failed, or running far past others of its kind.
4. The node's log since the last sweep, through `pilot logs node --tail <n>` (any machine; it names the file too): grep the
   flight codes, and `ran [0-9]{6,} ms` for a command that ran for minutes.
5. A PR's place in a merge queue only through the merge-queue skill (`mq.sh status <pr>`), never `gh pr view`.

A wait of your own between sweeps (a PR landing, a job ending) reads over REST: `gh api repos/<owner>/<repo>/pulls/<n>` for
merged or closed (`--jq '{state,merged}'`), `gh api repos/<owner>/<repo>/commits/<sha>/check-runs` for a failure (the sha is
`.head.sha` of that pulls call), the node's job log for a job. Not `mq.sh` or `gh pr checks` every
minute: those are GraphQL, and every node and session spends the account's one GraphQL hour (#1503; it ran out on 2026-11-30).

## Unblocking

Decide each one from the facts, not from the card's wording.

- **By design, leave it:** waiting for its repo under `one-flight-per-repo`, a hold on the 5-hour or 7-day window, a job
  waiting for a slot, a review behind the reviewer cap. Say so once; never press around a gate.
- **Stale, clear it:** a card whose PR merged or closed, whose worktree or session is gone, or whose flight landed. Check
  the fact first (`gh api repos/<owner>/<repo>/pulls/<n> --jq '{state,merged,merged_at}'`, the folder), then `pilot dismiss <card>` with the fact as its
  reason. Do not hand a stale card to the person.
- **Stuck, press the step:** a flight whose legs are done with no PR, a reviewer not started half an hour after its repo
  freed, a session idle with its leg unfinished and nothing told it. Press the one command that moves it (`pilot flight
  review`, `pilot answer <card> <n>`, `pilot say`) with a `why` naming the evidence. The step that should have happened by
  itself is then a flight-system issue (below).
- **The person's:** a decision no evidence settles, such as spending the week or a design choice. Decide when an option
  meets what the issue asks; otherwise push it to the person once (a push notification naming the card and what it holds),
  and do not ask again while it is open.
- Never merge or enqueue a flight's PR: the node queues its flights. A PR the person reserved for themselves is not yours.

## Fixing the flight system

The watch exists to find these: a step the node should have taken itself, a card its own buttons cannot clear, a command
running far past its usual time, the same card raised again.

- **The second repeat is an alarm.** Measure it that hour (node.log timings, job logs, the store) and find the cause. Never
  call it flaky, and never raise a timeout or a retry count to hide it.
- **One fix per problem.** Search the open issues and flights first (`gh issue list --search`, `pilot status`). If a flight
  owns it, steer that one (a note, its priority); do not write a second fix beside it.
- **Otherwise fix it here, by hand, not as a flight:** a worktree on a new branch from `origin/main` (never the shared
  checkout's main), the change and its test, the Release build and the named tests (through `pilot run` so they take their
  turn with the flights' jobs), a PR, then `pilot review pr <owner/repo#n>`. The node lands it on a passing review once
  its checks are green (its merge queue, or a merge where there is none). Do not also run `mq.sh ready` or enqueue it:
  that races the node and can land the PR before its review.
- Too large to fix inside the watch: an issue with the evidence (card ids, log lines with their times, job ids, numbers),
  filed through the node (`pilot issue create`) so it can fly.

## Reporting

A sweep that did something ends with a short report: what moved, what was cleared and why, what was fixed or filed (with
its PR or issue), and what waits on the person. Every number says what it is: PR #1520 (PIL1486's PR), card c35500 (a
head-moved card), job j10662 (the full test run). A quiet sweep says only that nothing changed.
