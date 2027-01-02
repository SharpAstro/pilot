# PILOT.md

What a plane can and cannot do in this repo. The node quotes this page whole into the planner, worker and reviewer
briefs, so it stays short. The program is the solution under `src/`; v1 (`pilot.py`, `web/`, `plugins/`, `tests/`) is Python and
is neither built nor tested by CI.

## What a plane can and cannot do

- A plane is a git worktree at `<repo>/.claude/worktrees/<code>` on `flight/<code>`. Work and commit only there. Do not
  push, open a PR or merge; the controller lands the flight. Leave nothing uncommitted in the plane, and put scratch
  output outside it.
- Sibling clones are not yours. **A plane builds against the published packages, as CI does**: the one `SharpAstroRoot` probe in
  `src/Directory.Build.props` is opt-in (`UseLocalSiblings=true`), so nothing in a plane compiles a sibling's source (only the main clone does) and
  its jobs never wait on another repo's build. A project names a sibling as one `<SiblingReference Include="<package id>" />` (`src/Directory.Build.targets`);
  `.Debug` twins go only in programs and test projects (`SiblingDebugTwinIds`). Another repo's work is no step here: `pilot follow-up <owner/name> --title ...` (add `--package` when this flight needs it released first), never `gh issue create`.
- Exceptions are named: a flight whose issue carries `pilot: sibling source` builds on the sibling clones (the node runs
  its jobs with `UseLocalSiblings=true` and holds the clones while they build). A feature that needs an unreleased sibling
  otherwise takes that sibling's preview (prerelease) package. A consumer connected to a producer flies once the
  producer's package is on nuget.org, and its leg bumps the pin to that version.
- The live node is the controller's, one per machine. A plane must not start, stop or restart it, install an update,
  or run `pilot-node setup`: it would touch the real socket, settings and store under `%LOCALAPPDATA%\pilot2\`. Tests
  run a node in memory or on a temporary socket; use those.
- A GUI or TUI window cannot be started from a plane and looked at: there is no display to rely on, and a window that opens must show
  what it is. Plan a local-only start (the GUI, the node, anything needing the real machine) only with the way round named: the
  CPU-rendered tests (`Pilot.Gui.Tests`) draw a page from a sample snapshot with no display and no GPU.
- **GUI lane:** `pilot run --gui -- <plain command>`: one job per machine, at Normal; `PILOT_JOB_ARTIFACTS` files show in `pilot job <id>`, fetched by `pilot job <id> artifact <name>`.
  The inspector is in Release builds but off: only `DIR_INSPECTOR=1` and `DIR_INSPECTOR_TOKEN` (set in this lane) start it. Prove what a test can headless first.
- **Captures are never committed** (`NoCommittedPicturesTests`). A leg records them (`pilot artifact <path> <title>`) and the node shows them in the PR; a hand PR takes `gh pr edit <n> --attach <file>`.
- Never wait with a job that sleeps or polls: it holds a slot of the queue and blocks every job behind it. Use
  `pilot leg wait --for-file <path> [--until <time>]` and end the turn; the node wakes the leg once. Long builds and
  test runs go through `pilot run -- <command>`, which runs in the folder it was called from or in `--cwd <folder>`. On another node, `pilot run --node <X> --cwd <full path on X> -- <command>`: your own node hands it over, keeps the leg from being nudged and wakes you when it ends. A VSTest `dotnet test` there gets a line per test (`--logger 'console;verbosity=normal'`) and `--blame-hang-timeout 5m --blame-hang-dump-type none` unless it gives its own, and a `--whole-suite` run gets `--filter 'Category!=Slow'` (#964).
- The machine is shared with other flights, so a job may wait its turn first. That costs the leg nothing. A job a session hands the node, and a leg check, is reviewed before it runs: a destructive line needs an `# evidence:` comment naming the thing deleted and how it was shown safe, or a guard that exits before it; an overwrite inside your own session's scratch folder (`<Claude profile>/jobs/<id>/tmp`), written by full path, or inside a folder the script itself makes new in this run, needs neither, a delete still does.
- A worker tests and builds with `pilot test <TestClass>...` and `pilot build [<project>]` (the node composes CI's commands and runs them as jobs), and runs git with `pilot git status|diff|log|commit|fetch|merge|sync`; any other long command goes through `pilot run -- <command>`, and the leg's check is the node's. A hook refuses a `dotnet test` or the build of a solution or test project run directly and names the way. The node also looks every few minutes for strays in
  its own process tree (a job's or session's leftovers), raises a card for each with the kill command, and ends only
  what it launched once its owner has ended. A process of yours that outlives its job or session is flagged.

## How a flight merges

- main's merge queue **squashes** each PR into one commit (the ruleset's `merge_method` is `SQUASH`), so a branch's own history
  never matters: merge commits, a conflict-resolving merge of main, many small commits all land as one. A rebase that would conflict is no reason to hold a PR.
- Take main by a merge (`git fetch origin`, then `git merge origin/main`), never by a rebase, and never push with `--force`. A repo whose queue rebases says so in its own PILOT.md; tianwen's squashes too since 2026-11-08.
- The node deletes a landed flight's branch, locally and on origin, once its PR merged and the plane is gone; one holding commits past the merge is kept with a card.
- A fix round answering a review's findings is not a review round (#1371): the node holds a flight's review loop and a hand PR's fix rounds alike only when it stops converging (a blocking settled point back, blocking point open after two fix rounds, no named file touched) or at the 8-round guard; the card names which (a pr-fix-capped card for a PR: Allow one more fix round; `pilot flight allow-round` for a flight) and allowing lets exactly one more.

## Sessions and the watchtower

- A watchtower the node started is known by its **session id**, whatever it is called now. Any other role is read from
  the name when the node first sees the session, and kept by row after that, so a later rename does not lose it. Claude
  Code retitles a session after its work, and a resume or a compaction can continue it under a new id; a rename or a
  retitle is never a reason to stop or replace a session (#560). A name still counts at first sight, so do not name
  something `*-watchtower` that is not one.
- A resume keeps the name and model the node started the session with. Resumes and messages go through the node's own path
  (`SessionMessenger`, which builds them with `ClaudeCliDelivery`), never a bare `claude --resume`.
- Only the node stops a session, and it records why in its session ledger. The reason starts with a `SessionEndReasons`
  constant (`pilot session end` stores `<by>: <why>`): a replaced watchtower, a duplicate, a flight that landed or merged,
  or `pilot session end` from a person or the watchtower. A session that finishes or crashes on its own is out of scope;
  the ledger closes it as finished or crashed. A session never stops another with `claude stop`.
- A reboot made ready (`pilot node reboot request`, #916) puts the node in maintenance mode and tells every live session it
  started to **commit and push** what it can and write its own file in `<data>/reboot/`: where it stopped; what is pushed and what is
  not; what it waits on; the exact next step. Names: `flight-<code>-reboot-<stamp>.md` (the one at work on the flight),
  `flight-<code>-<role>-reboot-…` (its planner, validator, reviewer), `pr-<repo>-<n>-reboot-…`, `watchtower-reboot-…`. A file counts
  once it has text and its turn is over; a silent session gets one the node writes after `reboot-bound` (5 minutes). The node ends it
  without cancelling its jobs and puts back what it held (a leg to Planned, a review queued, nothing spent); `done` or `cancel` leaves
  maintenance mode and the sweeps start each session again, briefed from its file. A flight in the air moves with its files to any willing node once saved, or stays, said on the status; a job past the bound is stopped and queued again. The node never reboots the machine. The windows show it from the node's row (`NodeRow.Reboot`): a band on Home and Flights in place of the maintenance line (Cancel, then Resume once rebooted) and Prepare to reboot, after a confirm step, on a Fleet row.
- With `pilot settings set autopilot on` (the person's, per node, off by default) the watchtower (Sonnet) runs with the standing goal of
  #1285 and an `investigator` session (Opus, `investigator-range`) decides what would ring the person; `src/README.md` has the rest.
- A watch script has a deadline or an until-condition, never `while true`; check for the old one before re-arming (#870).
- One live watchtower per node. A change to how the node finds, messages, resumes or stops a session keeps `OneWatchtowerTests`, `WatchtowerTests` and `ResumeOptionsTests` passing.
- What a device may see and do over a remote connection is a list of what is allowed (`docs/remote-connections.md`). A new route, change, command or card button is refused remotely until it is put on its list (`RemoteGate.OpenRemotely`, `NodeState.IsSentRemotely`, `RemoteRules`, and `RemoteOpen`, which the device goes by as well), and an invariant test fails when it is on none. Nothing that came remotely counts as the person's word (`Standing.IsThePersons`), and nothing is carried out before its line is in the audit log.
- The fleet summary is made by the one-off no-tools call of the summary model, never asked of the watchtower (#1412): the node
  has it remade after changes while a client is attached, asks nothing with none or during a usage hold, and `pilot summarise`
  and the panel's Refresh ask at once. A failed call is said on the kept row (`SummaryRow.NotFollowing`).

## Stored records

An update starts on the store the last release wrote, and the JSON reader sets a member missing from it to null whatever its
initialiser says (beta 1718 stopped every node so, on `AdmissionRow.WaitingOnPerson`).

- A member added to a stored record (snapshot, journal events, settings, job and session rows) is nullable, or defaulted
  in its setter (`init => field = value ?? []`). A kind or field an older reader would drop also bumps `FileJournal.StoreContract`.
- `StoreCompatibilityTests` loads each store under `src/Pilot.Node.Tests/Fixtures/Store/<version>/`, written by that release's
  code, and fails naming `Type.Member` for a null its type forbids. How a fixture is refreshed: `src/README.md`, "Stored records".

## Build and check

Always `-c Release`, as CI does; a Debug build of a consumer of a Release package can fail with a misleading
`CS0234` about a missing `Diagnostics` namespace.

```bash
cd src
dotnet build Pilot.slnx -c Release
dotnet test Pilot.Node.Tests -c Release --no-build
dotnet test Pilot.Gui.Tests -c Release --no-build
```

- A `Pilot.Node.Tests` test over 5 s fails on CI (GITHUB_ACTIONS=true or PILOT_TEST_TIME_STRICT=1) unless tagged `[Trait("Category", "Slow")]`; elsewhere a `slow-test:` line on stderr reports it without failing, since a loaded machine inflates wall clock.
- A git run costs 100 to 400 ms on Windows, so the git-backed `Pilot.Node.Tests` bases (`ReviewTestsBase`, `LegCommanderTestsBase`, `OverlapTestsBase`, `PrMarksTestsBase`, `LegHoldTestsBase`, `PrFixTestsBase`)
  run on `FakeRepoGit`, an in-memory git (`TestGit`), unless the test is about git itself: a test calls `RealGit()` first, or a class passes
  `realGit: true`. A command the model cannot answer throws, so the test says it needs real git; `PILOT_TEST_REAL_GIT=1` runs everything on real
  git, and `FakeRepoGitTests.TheModelAnswersAsGitDoes` holds the model to git's answers.
- The process-start guard (#933): a `Pilot.Node.Tests` test outside `Category=Slow` or `Integration` that starts a real process (through `TestEnvironment`'s observer: git, gh, claude, a job shell) fails, naming the kind and the command. A unit test runs on fakes (`FakeRepoGit`, `FakeJobLauncher`); a test that needs a real process is tagged Slow with its reason. `PILOT_TEST_PROCESS_GUARD=report` keeps the old report-only mode, and a report that lists a test fails CI's Test job.
- Repo-wide guard tests carry `[Trait("Category", "Invariant")]` and run in seconds (`--filter Category=Invariant`); a new repo-wide guard gets the trait too. In `Pilot.Gui.Tests` the cheap page-wide guards carry it (`GuiInvariantTraitTests` lists them); the page sweeps do not, and run in CI. The node widens a leg's check, and a PR fixer's filtered `dotnet test` run, with `|Category=Invariant`, so a guard failing in such a run is one you did not ask for but CI would refuse. At finish the node also widens the leg's check to the test projects its change reaches (#1635): for each non-test project the flight's diff changes, each test project that references it (directly or through other projects, read from the `*.csproj` ProjectReference graph) runs the test classes that read the changed types, with Slow tests left out, plus its invariants. Past 25 such classes in one project the check takes the 25 reading the rarest changed types (a class ranks by the sum of 1/readers over the changed types it reads, readers being how many classes read that type), and the done report names how many classes it left to CI.
- CI builds the whole solution and runs exactly two test projects, `Pilot.Node.Tests` and `Pilot.Gui.Tests`, on
  ubuntu and windows (win-x64). A check that matches CI runs both; a narrower one filters with
  `--filter FullyQualifiedName~<Name>`. A leg's check filters by `FullyQualifiedName`, so it runs the Slow tests of the classes its filter names (the Slow trait is a `Category`, which that filter does not exclude): they prove the leg's change. At finish the node also adds the Slow classes (up to 12 per test project, the rest left to CI in the report) that name a verb the change handles (a changed line naming `Verbs.X`, or a change in a method a `case Verbs.X:` section or `Verbs.X =>` arm calls, up to 3 callers up) or a card kind a changed method raises, so a refusal or a card text is proved by the Slow classes that call it. A check whose test host never answered its launch (#861) is retried once as a fresh job. A term of the check whose tests a base commit removed or renamed is replaced or dropped at finish and named in the done report (#2288).
- Tests are xunit.v3 with Shouldly. Code targets `net10.0`; there is no `global.json`. No null-forgiving `x!`, `#nullable disable` or nullable pragma anywhere under `src` (`NoNullForgivingTests`, Invariant): use `is { } x`, `?? throw new InvalidOperationException("what was missing")`, a non-nullable or `required` member, or a constructor that sets the field.
- No AOT publish runs on a push to main. Native AOT is only in `release.yml`, on a `v<major>.<minor>.<patch>` tag, so
  trim and AOT analyzer warnings do not show in an ordinary build.
- `MAJOR.MINOR` is written once, as `VersionMajorMinor` in `src/Directory.Build.props`. Do not hand-edit anything
  derived from it.
- v1 has its own offline suite, `python -m unittest discover tests`. Run it only when a leg changes v1. The command is
  `python`, never `python3`, and the shell is `pwsh`, never `powershell`.

## Measuring

- A number about the node's behaviour comes from a test or from the node's own state read through the CLI
  (`pilot status`, `pilot jobs`), not from starting a second node.
- Rendering is measured by the CPU-rendered GUI tests and the text-over-text overlap check that runs in them, not by
  a screenshot of a live window.
- The wire is versioned (`NodeWire.Version`); a change to a contract type is checked by the contracts' tests and the
  node and CLI tests that use it.

## Done-when kinds and what each needs

- **Build and test passes:** the Release build and the named test filter, run in `src`. Name the project and the
  filter; a bare `dotnet test` at the repo root is not the check.
- **A file exists or has a property** (line count, no em-dashes, a section present): a test or a short command that
  reads it. Prefer a test that finds the repo root by walking up from the test's directory to the one holding
  `Pilot.slnx` under `src`.
- **A page or window looks right:** needs the CPU render of a Gui test; a live window is the controller's to look at.
  Say so in the Done-when instead of promising a screenshot.
- **A behaviour of the live node, an update, or a fleet peer:** cannot be checked from a plane. Check it by a test
  against the in-memory node and say that the live run is the controller's.
- **A change in a sibling repo or a published package:** not checkable here; it is its own flight. A restore failing
  NU1101 or NU1102 on a package a sibling is publishing is held by the node, not fixed in the plane. An NU1102 on a version nuget.org already lists is NuGet's HTTP cache (about 30 minutes), which the node reruns past once; one on a version it does not list yet is held, whoever publishes it.
- **Docs only** (`README.md`, `src/README.md`, this file): the Release build still runs, since CI does for any change
  under `src`, and a PR touching nothing of `src` skips the build and passes the gate.

## Human verification

- Checks only a person can make (hardware, UI, real-window feel: what tests and CPU captures cannot settle) are filed as
  issues in the milestone `Human verification: UI that needs eyes` (milestone 12 in pilot).
- Only a flight whose issue carries the `pilot: human verification` label files them, from the `## Human verification`
  heading of the reviewer's report. Without the label nothing is filed.
- Each issue says what to do and what to look for. The controller closes it once checked; a worker never does.

## Writing

No em-dashes, and no `--` in their place: a full stop, a comma, a semicolon or parentheses. This holds for prose,
comments and commit messages.
