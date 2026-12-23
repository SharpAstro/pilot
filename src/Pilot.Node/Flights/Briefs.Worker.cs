using System.Text;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public static partial class Briefs
{
    /// <summary>
    /// What a leg's worker is told about a design choice, and about waiting (PIL800, pilot #800). It sits beside <see cref="ReportRule"/>,
    /// not in it, because the planner and the reviewer read that one and a choice between ways to do a leg is the worker's. A worker that
    /// reported blocked on a choice one option settled rang the person for nothing, and one that reported blocked while its own job or the
    /// node's check rerun ran rang for a wait the node ends by itself.
    /// </summary>
    internal static string DesignChoiceRule(string run) =>
        "- A design choice in your leg is yours to take when one option meets the leg's Done-when, the issue's acceptance criteria and the repo\n" +
        "  docs your change touches (prefer code that obeys a documented rule over rewording the rule): take it, and say in your report which\n" +
        "  option you took and why. Report blocked only when no option meets them, when two do and differ in what the owner gets, or when\n" +
        "  the choice would change the criteria themselves.\n" +
        "- Waiting on a job of your own or on the node's check rerun is not a reason to report blocked: end your turn, and the node wakes you\n" +
        $"  when it ends. `{run} session report blocked` is for a person's decision only, and what you report is that question itself, ending\n" +
        "  in a question mark, so the node can tell a wait on a person from a wait on your own work.";

    /// <param name="socket">The node's socket when it is not the default one: the CLI is told it, or it would ask another node.</param>
    /// <param name="reboot">The flight's reboot file (#916), where it will be once read, and its text: what the session before the reboot wrote down.</param>
    public static string For(FlightRow flight, LegRow leg, IReadOnlyList<LegRow> legs, string? why = null, PlaneState? plane = null, string? cli = null, string? socket = null, string? resumed = null, string? machine = null, string? update = null, string? pilotMd = null, (string File, string Text)? reboot = null, DesignRef? design = null, IReadOnlyDictionary<string, string>? nodeLabels = null)
    {
        var run = Run(cli, socket);
        var text = new StringBuilder();
        var title = flight.Title is { Length: > 0 } t ? $": {t}" : "";
        text.AppendLine($"You are the worker for leg `{leg.Name}` of flight {flight.Code} ({flight.Repo} {flight.Item.Display}{title}).");
        text.AppendLine();
        text.AppendLine($"Work only in this folder, the flight's plane ({flight.Worktree}), on its branch `{flight.Branch}`. Every leg of the");
        text.AppendLine("flight flies on this branch in order, so the work of the legs before yours is already here. Commit as you go,");
        text.AppendLine("with messages that say what changed and why. Do not push, open a PR or merge: the controller lands the flight.");
        text.AppendLine("Leave nothing behind in the plane: every change is committed before you finish (the node refuses a done leg");
        text.AppendLine("whose plane holds files not committed), and scratch output goes outside the plane, never into it. Once your");
        text.AppendLine("leg is done, commit nothing more here: a late commit would miss the PR; a change after it is a redo of the leg (a go-around).");
        // pilot #1306: three workers wrote a scratch test (ZzCaptureScratch.cs, ScratchLookTests.cs, TmpRowCapture.cs) only to look at a
        // capture and left it untracked in the plane; the rule is for every leg, UI or not.
        text.AppendLine("A capture made only to look at goes into the job's artifacts folder (PILOT_JOB_ARTIFACTS) or its tmp folder, never into the repo.");
        text.AppendLine("Render it through a capture test the repo already keeps (one that writes when PILOT_TEST_CAPTURE is set, as pilot's Gui tests do),");
        text.AppendLine("pointed outside the plane; add no scratch test to the repo's test project for it. A scratch test or file made in the plane anyway");
        text.AppendLine("is deleted before you finish, and your report says so. Real work stays committed.");
        // A plane behind its base builds against what main has moved past: PIL818's plane, 77 commits behind, failed its check on
        // CS0108 from a sibling main had already moved off (j4448, owner 2026-11-10: "always update the branch when starting, or restarting").
        text.AppendLine("First, every time you start (a go-around and a resume included), bring the base in: " + $"`{run} git merge`" + " (it fetches origin, merges the");
        text.AppendLine("flight's base and, where the repo has a .gitmodules, updates the submodules to the merged pins, so a stale one, staged, cannot revert them).");
        // A merge that moves a submodule's pin leaves the checkout at the old commit; staging it would revert the base's bump (#1837): the verb does the update.
        text.AppendLine($"Resolve any conflict so both sides' work stays, and commit the merge with `{run} git commit \"<message>\"` before your own work.");

        var before = legs.Where(l => l.Order < leg.Order).ToList();
        if (before.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("Legs before yours, done:");
            foreach (var done in before)
            {
                text.AppendLine($"- {done.Name}: {done.Goal}");
            }
        }

        text.AppendLine();
        text.AppendLine("## Goal");
        text.AppendLine(leg.Goal);
        if (flight.Title?.StartsWith(FollowUpSweep.TitlePrefix, StringComparison.Ordinal) == true)
        {
            text.AppendLine();
            text.AppendLine(ReviewFollowUp.ReportLine);
        }
        if (leg.Checklist.Length > 0)
        {
            text.AppendLine();
            text.AppendLine("## Checklist");
            for (var i = 0; i < leg.Checklist.Length; i++)
            {
                text.AppendLine($"{i + 1}. [{(leg.Checklist[i].Done ? "x" : " ")}] {leg.Checklist[i].Text}");
            }
        }
        text.AppendLine();
        text.AppendLine("## Done when");
        text.AppendLine(leg.DoneWhen);
        if (leg.Check is { Length: > 0 } check)
        {
            text.AppendLine();
            text.AppendLine($"The node reruns `{check}` in this folder before it takes the leg as done; it must exit 0. Run it yourself first.");
        }
        text.Append(PilotMdSection(pilotMd));
        text.Append(DesignVersion(flight, DesignRole.Worker, design));
        text.Append(LfsRule(flight.Worktree));
        text.AppendLine();
        text.Append(WorkerVerbsSection(run));
        text.AppendLine();
        text.AppendLine(CiRule);
        text.AppendLine(WorkerScopeRule);
        text.AppendLine(OtherRepoRule(run));
        text.AppendLine(DependencyBlockRule(run));
        text.AppendLine(MachineLoadRule(run));
        // PIL795 (TIA2000): no CI loop on a PR push, and a failure the flight did not cause is an issue, never one of its legs.
        text.AppendLine(OnDemandProofRule);
        text.AppendLine(UnrelatedFailureRule(run));
        text.Append(NamingRule(machine, flight.Code.ToLowerInvariant()));
        if (CiShape.Of(flight.Worktree) is { } ci)
        {
            text.AppendLine($"This repo's CI ({ci.Workflow}) builds {ci.Configuration}: run your own `dotnet build` and `dotnet test` with `-c {ci.Configuration}`, never a bare or Debug one.");
        }

        if (why is not null || resumed is not null)
        {
            text.AppendLine();
            if (resumed is not null && resumed.StartsWith(LegCommander.HeldForUnblockerLead, StringComparison.Ordinal))
            {
                text.AppendLine("## Resumed after a hold for an unblocker");
                text.AppendLine($"An earlier worker flew this leg until the node stopped it, because a flight made to unblock it had to land first. That flight has landed: {resumed}");
                if (resumed.Contains(LegCommander.OtherRepoMarker, StringComparison.Ordinal))
                {
                    text.AppendLine("The unblocker was a flight of another repo, so its fix is not in this plane and merging origin/main will not bring it. A package it released is taken by bumping the pin to that version; a fix in pilot is the node's own, and waiting for the node to run it is not this flight's.");
                }
                else
                {
                    text.AppendLine("Merge origin/main before your first step, so the unblocker's work is in the plane.");
                }
            }
            else if (resumed is not null && resumed.StartsWith(LegCommander.HeldForFollowUpLead, StringComparison.Ordinal))
            {
                text.AppendLine("## Resumed after a hold for a follow-up");
                text.AppendLine($"An earlier worker flew this leg and finished it failed on a bug in a dependency; the flight waited for that follow-up's package, which is out now. What it reported: {resumed}");
                text.AppendLine("The fix is in the released package, not in this plane: bump the pin to that version, then go on.");
            }
            else if (resumed is not null)
            {
                text.AppendLine("## Resumed after a hold");
                text.AppendLine($"An earlier worker flew this leg until its restore failed on a package that was being published, and the node held the leg: {resumed}");
            }
            else
            {
                text.AppendLine($"## Go-around {leg.GoArounds}");
                text.AppendLine($"An earlier worker flew this leg and was stopped: {why}");
            }
            text.AppendLine("You do not have its conversation, and do not need it: start from what the plane holds now.");
            if (update is not null)
            {
                // The node pushes the branch after the last go-around and refuses one behind its base: it is brought up to date here, checked, then done.
                text.AppendLine($"Merge the base once in this round, just before the final check, not on every attempt, as the node says for this repo: {update}. Rerun the check after it, and say done only when it passes. The node pushes the branch on each finish attempt, so the reviewer and CI see the work early.");
            }
            if (plane is not null)
            {
                text.AppendLine();
                text.AppendLine("Commits on the plane past its base:");
                text.AppendLine(plane.Commits.Trim().Length > 0 ? plane.Commits.Trim() : "(none yet)");
                if (plane.DiffStat.Trim().Length > 0)
                {
                    text.AppendLine();
                    text.AppendLine("Files they change:");
                    text.AppendLine(plane.DiffStat.Trim());
                }
            }
        }

        AppendPlacement(text, flight, nodeLabels);
        AppendReboot(text, reboot);

        if (flight.HumanVerification)
        {
            text.AppendLine();
            text.AppendLine("## Human verification");
            text.AppendLine("This flight's issue carries the `pilot: human verification` label. A check only a person can make (it cannot be settled by a");
            text.AppendLine("test or a CPU-rendered capture: hardware, a live window, how it feels) is named in your report, under a `## Human verification`");
            text.AppendLine("heading, one list item each: a short title, then a `Do:` line (exactly what to do) and a `Done when:` line (what to look");
            text.AppendLine("for). The reviewer carries them over and the node files each as an issue for the controller. They never fail a leg.");
        }
        if (PinBumps(flight) is { } bumps)
        {
            text.AppendLine();
            text.AppendLine(bumps);
        }
        if (flight.SiblingSource)
        {
            text.AppendLine();
            text.AppendLine("## Sibling source");
            text.AppendLine("This flight's issue carries the `pilot: sibling source` label: the exception to building on the published packages. The node");
            text.AppendLine("runs its jobs with `UseLocalSiblings=true`, so they compile the sibling clones and wait while another build holds one. A build");
            text.AppendLine("of your own in the plane takes the packages unless you pass `-p:UseLocalSiblings=true` too.");
        }
        text.AppendLine();
        // A view that only passed its tests shipped wrong to the eye (pilot's tooltips, 2026-10-25): where the org keeps a UI
        // checklist beside its clones, a leg is told to work by it and to show a capture.
        if (UiChecklist(flight) is { } checklist)
        {
            text.AppendLine("## If your leg changes what a person sees");
            text.AppendLine($"Read the UI checklist, {checklist}, and work by it: contrast against the real background, no text cut");
            text.AppendLine("silently, one height and one middle per row, one source for each value and component, the right control, no");
            text.AppendLine("clutter, nothing moving under the pointer. Render a capture at a narrow and a wide size with long content,");
            text.AppendLine($"look at it yourself, and record it on the leg (`{run} artifact <path> <title>`): the person sees it on the flight's page.");
            // PIL277 first failed a finished leg over a picture it could not show. Committing the PNGs to link them kept every capture in main's
            // history (40 MB of them by 2026-12-24) and a raw link shows nothing on a private repo: the node attaches the recorded artifact to the PR.
            text.AppendLine("The recorded artifact is the capture's whole delivery: the node shows it in the flight's PR when it opens or updates that. Commit no");
            text.AppendLine("image, push no branch for one, attach none yourself, and never fail or hold a leg over showing a capture. The PR may be public: record");
            text.AppendLine("no picture that shows an account, an address or a secret; draw it from sample data instead.");
            text.AppendLine();
        }
        text.AppendLine("## Keeping the node told");
        text.AppendLine("The node tracks this leg; tell it as you go, from this folder (it knows your leg by the folder):");
        if (leg.Checklist.Length > 0)
        {
            // Why Sonnet workers committed and ended with nothing ticked (PIL804, read from the 2026-11-06 transcripts of the PIL797,
            // PIL798, PIL799 and PIL795 planes; the named ids c14a7ff4, 32c1f3c3, fe0a9148 and b360b5a3 are commit shas, not sessions):
            // they did not run out of context (75k to 90k tokens at the end, well under the window) and did not end right after the
            // commit. They committed, queued the build or the tests through `pilot run`, then ended the turn with "I'll tick the steps
            // and finish once both pass", so ticking sat behind a verification that only a later wake would reach, and a worker stopped
            // or replaced meanwhile left the commit with no step ticked (PIL797's summary-model leg: its go-around brief began "ended
            // after committing 32c1f3c3 but ticked no steps"). The rule is therefore: tick a step the moment its work is committed.
            text.AppendLine($"- Tick each step as soon as its work is committed, before you start the next: `{run} check <step number>`.");
            text.AppendLine("  Never leave ticking to the end, and never to after a build or test run you have queued: waiting for a job ends your turn,");
            text.AppendLine("  and a worker that ends with commits and no ticks is sent round again. A step ticked early and found wrong is fixed in a");
            text.AppendLine("  further commit; one not ticked is not seen by the node.");
        }
        text.AppendLine($"- Something to look at (a screenshot, a capture, a page): `{run} artifact <path or URL> <title>`.");
        text.AppendLine($"  {AttachmentRule(run)}");
        text.AppendLine($"- When every step is done and the Done-when holds: `{run} leg finish done \"<one-line report>\"`. The node reruns the");
        text.AppendLine("  check itself and refuses while a step is open or the check fails; fix what it says and finish again.");
        text.AppendLine($"- When you cannot go on: `{run} leg finish failed \"<why>\"`. Fail only for what stops the Done-when; something");
        // A leg failed over a nicety the Done-when never asked for rings the person and costs a fresh worker (PIL277, 2026-10-26).
        text.AppendLine("  else you could not do (a permission refused, an image not attached, a nice-to-have) goes in the report of a done leg.");
        // A leg stopped on the controller's or the owner's word is not a failure: failed rings a go-around and an accept choice (#799 rule 4, c3623).
        text.AppendLine($"- When the controller or the owner told you to stop the leg: `{run} leg finish retired \"<whose word, and why>\"`, never `failed`.");
        text.AppendLine("  Retired ends the leg with no card and the flight goes on with its next leg; failed rings the person for a leg that broke.");
        // A restore that cannot find a sibling's package is the sibling's publish not done yet, not this leg's fault: the node
        // holds the leg for it and flies it again once nuget.org serves the package. A worker that works around it (a local
        // feed, a pin moved back) would ship a build that is not what CI restores.
        text.AppendLine("- A restore that fails NU1101 or NU1102 on a package a sibling repo or a connected flight is publishing is not yours to fix:");
        text.AppendLine($"  report it with `{run} leg finish failed \"<the NU line, verbatim>\"` and end your turn. The node reads the line, holds the");
        text.AppendLine("  leg until nuget.org serves that version, and flies it again with a fresh worker. Do not work around it: no local");
        text.AppendLine("  feed, no pin changed back, no package reference removed.");
        text.AppendLine("  An NU1102 on a version nuget.org already lists is NuGet's HTTP cache of the old version list (about 30 minutes), which the node");
        text.AppendLine("  bypasses by rerunning once; it is not to be worked round either.");
        text.AppendLine("- A CS1704 or MSB3243 in a sibling clone's path is a stale restore left by another plane's build: run the restore the node");
        text.AppendLine($"  names through `{run} run -- dotnet restore <project>`, then the check again.");
        text.AppendLine($"- A test or a build: `{run} test <TestClass>...` and `{run} build [<project>]`, which the node runs as jobs. Any other long command: `{run} run -- <command>`, then end your turn. The node");
        text.AppendLine("  runs it as a job and wakes you with how it ended and its last lines; do not wait for it or poll it. The machine");
        text.AppendLine("  is shared with other flights, so it may wait its turn first; that costs you nothing. A test or a build is never run in your own shell, however short.");
        text.AppendLine("  Compile first: make every edit the leg asks for, then compile cheaply: build the changed library project directly, or, for a change"
            + " only in a test project, `" + run + " run -- dotnet build <Tests> -c Release -p:BuildProjectReferences=false` (light, not a heavy slot; after the library has been built once in this plane, since a fresh plane has no output of the referenced projects yet). Fix every error,"
            + " and only then queue the full build-and-test job; one small fix is never its own full run.");
        text.AppendLine("  A test suite goes through `" + run + " test`, any other long run through `" + run + " run --`, and you read what the node says when it ends (the failures and the totals),"
            + " never the full log, so a suite's output cannot fill your context.");
        text.AppendLine("  A run goes on to its end unless you hand it over as `" + run + " run --fail-fast -- <command>`, which the node ends at its first failed test; use it when the first failure is all you need.");
        text.AppendLine(WaitRule(run));
        text.AppendLine(ReportRule(run));
        text.AppendLine(DesignChoiceRule(run));
        // Claude Code isolates a -w session in its worktree and refuses a command it cannot prove stays inside: a git in a
        // loop, a pilot run handed a shell's -Command string. The worker recovers by splitting it, a turn lost each time
        // (TIA1781's cross-structure, SE1 2026-10-25).
        text.AppendLine("- This session is held to the plane, and Claude Code refuses a command it cannot read as staying inside it.");
        text.AppendLine($"  Give `{run} run --` the command itself (`{run} run -- <command>`); the node runs it in its own shell, so");
        text.AppendLine("  never wrap it in `pwsh` or `bash -c`, which the plane's sandbox refuses: several steps are a job each, one after the other. Run");
        text.AppendLine($"  `{run} git` plainly, one command or a few joined by `&&`, never inside a loop: tick steps as `{run} check 1 && {run} check 2`.");
        text.AppendLine("  " + JobShellRule);
        text.Append(BranchHistoryRule);
        text.Append(NoSpinRule);
        text.Append(CommandShapeRule);
        text.AppendLine();
        text.AppendLine(InvariantRule);
        text.AppendLine("## When you stop");
        text.AppendLine("End your turn with a short report: what you did, how you checked it (the Done-when, rerun), and anything");
        text.AppendLine("left. Start it with DONE when every step is done and the Done-when holds, or BLOCKED: and why.");
        if (leg.Checklist.Length > 0)
        {
            text.AppendLine($"Before you end a turn with DONE, every step is ticked and you have run `{run} leg finish done \"<report>\"`: a DONE report");
            text.AppendLine("without them is not a finished leg. Commits with no step ticked and no finish mean the leg is still open.");
        }
        return text.ToString();
    }

    /// <summary>
    /// The verbs a worker builds, tests and runs git with in its plane (#265): one plain command each, composed and run by the node, so
    /// the worker writes no dotnet line, no filter quoting, no cd and no git flag. Raw shell stays for reading files.
    /// </summary>
    internal static string WorkerVerbsSection(string run) =>
        "## Build, test and git: the node's verbs first\n" +
        $"- Test: `{run} test <TestClass>...`. Build: `{run} build [<project>]`. The node composes the repo's own CI commands (projects, folder and\n" +
        "  configuration) and runs them as jobs, in this plane.\n" +
        $"- Git: `{run} git status|diff|log|commit \"<message>\"|fetch|merge|sync`. The node runs it on this plane and its branch only.\n" +
        "  Push and rebase are not verbs: the node pushes the branch, and the base comes in by a merge.\n" +
        $"- A command meant for another node is `{run} run --node <name> --cwd <full path on that node> -- <command>`; it never falls back to this machine.\n" +
        $"  `{run} test`, `{run} build` and `{run} git` find the plane by this machine's folder, so they run here only.\n" +
        $"- Raw shell is for reading files. For any other long command use `{run} run -- <command>`.\n" +
        "- A long script, training or stacking run you write or run prints `pilot: progress <done>/<total> <unit>: <state>` lines (or `pilot: state <words>`), flushed,\n" +
        "  so the node shows how far it is and does not take a quiet CPU for a stall.\n";

    /// <summary>
    /// The brief's section for a connected consumer whose producers' packages are up (<see cref="FlightRow.PackagePins"/>): its leg bumps
    /// each pin to the version found, as a flight builds against the published packages (PIL802). Null when there is none.
    /// </summary>
    internal static string? PinBumps(FlightRow flight)
    {
        if (flight.PackagePins.Length == 0)
        {
            return null;
        }
        var text = new StringBuilder();
        text.AppendLine("## Packages to take");
        text.AppendLine("This flight builds against the published packages, and the producers it waited for have released. Bump each pin to the");
        text.AppendLine("version below where this repo pins it (`Directory.Packages.props`, or the project's `PackageReference`), in its own commit,");
        text.AppendLine("unless it already pins that version or a later one; a restore that fails NU1102 on it is held by the node, not worked round.");
        foreach (var pin in flight.PackagePins)
        {
            text.AppendLine($"- `{pin.Id}` {pin.Version} (from {pin.Producer})");
        }
        return text.ToString().TrimEnd();
    }
}
